using System;
using System.Runtime.InteropServices;
using Unity.Collections;
using UnityEngine;

namespace Glor
{
    internal sealed class PackedVegetation : IDisposable
    {
        internal const int Stride = 16;
        internal const int QuantizedStride = 12;
        private const uint CoordinateMask = (1u << 18) - 1;
        private const float MaximumPositionError = 0.002f;

        [StructLayout(LayoutKind.Sequential)]
        private struct Instance
        {
            public Vector3 position;
            public uint scaleAndYaw;
        }

        [Serializable, StructLayout(LayoutKind.Sequential)]
        internal struct QuantizedInstance
        {
            public uint xy;
            public uint yzAttributes;
            public uint attributesCell;
        }

        private static readonly int InstancesId = Shader.PropertyToID("_GlorInstances");
        private static readonly int QuantizedInstancesId = Shader.PropertyToID("_GlorQuantizedInstances");
        private static readonly int InstanceCellsId = Shader.PropertyToID("_GlorInstanceCells");
        private static readonly int LodAmountsId = Shader.PropertyToID("_GlorLodAmounts");
        private static readonly int LodRoleId = Shader.PropertyToID("_GlorLodRole");
        private static readonly int FirstInstanceId = Shader.PropertyToID("_GlorFirstInstance");
        private static readonly int VisibleInstancesId = Shader.PropertyToID("_GlorVisibleInstances");
        private static readonly int UseVisibleInstancesId = Shader.PropertyToID("_GlorUseVisibleInstances");
        private static readonly int FieldToWorldId = Shader.PropertyToID("_GlorFieldToWorld");
        private static readonly int WorldToFieldId = Shader.PropertyToID("_GlorWorldToField");

        private readonly GraphicsBuffer buffer;
        private static readonly int WindId = Shader.PropertyToID("_GlorWind");
        private static readonly int WindTimeId = Shader.PropertyToID("_GlorWindTime");
        private readonly Material[] materials;
        private Vector4[] windBySpecies;
        private readonly MaterialPropertyBlock properties = new MaterialPropertyBlock();

        internal bool IsQuantized => buffer.stride == QuantizedStride;
        internal long BufferBytes => (long)buffer.count * buffer.stride;

        private PackedVegetation(int count, int speciesCount, int stride)
        {
            materials = new Material[speciesCount];
            buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, stride);
        }

        internal static PackedVegetation Create(NativeArray<int> words, VegetationField.Species[] species,
            VegetationField.Cell[] cells = null, QuantizedInstance[] prepared = null, bool lodBlend = false, bool useWind = false)
        {
            if (SystemInfo.graphicsShaderLevel < 45)
            {
                Debug.LogWarning("GLOR 0.1 requires shader model 4.5. Using Unity instancing.");
                return null;
            }

            var shaders = new Shader[species.Length];
            for (int i = 0; i < species.Length; i++)
            {
                Material material = species[i].material;
                if (material == null)
                    continue;
                string shaderName = material.shader.name switch
                {
                    "Universal Render Pipeline/Lit" => "GLOR/PackedUrpLit",
                    "HDRP/Lit" => "GLOR/PackedHdrpLit",
                    _ => null
                };
                shaders[i] = shaderName == null ? null : Resources.Load<Shader>(shaderName);
                if (shaders[i] == null || !shaders[i].isSupported)
                {
                    Debug.LogWarning($"GLOR 0.1 has no supported shader for {material.shader.name}. Using Unity instancing.");
                    return null;
                }
            }

            var instances = prepared == null ? words.Reinterpret<Instance>(sizeof(int)) : default;
            using var quantized = prepared == null ? PackPositions(instances, cells) : default;
            bool useQuantized = prepared != null || quantized.IsCreated;
            var result = new PackedVegetation(prepared?.Length ?? instances.Length, species.Length,
                useQuantized ? QuantizedStride : Stride);
            try
            {
                if (useQuantized)
                {
                    if (prepared != null)
                        result.buffer.SetData(prepared);
                    else
                        result.buffer.SetData(quantized);
                    result.properties.SetBuffer(QuantizedInstancesId, result.buffer);
                }
                else
                {
                    result.buffer.SetData(instances);
                    result.properties.SetBuffer(InstancesId, result.buffer);
                    result.properties.SetBuffer(VisibleInstancesId, result.buffer);
                }
                if (useWind && useQuantized && Array.Exists(species, type => WindBend(type) > 0f))
                    result.windBySpecies = new Vector4[species.Length];
                for (int i = 0; i < species.Length; i++)
                {
                    if (shaders[i] == null)
                        continue;
                    Material source = species[i].material;
                    result.materials[i] = new Material(source)
                    {
                        shader = shaders[i],
                        shaderKeywords = source.shaderKeywords,
                        renderQueue = source.renderQueue,
                        enableInstancing = true,
                        hideFlags = HideFlags.HideAndDontSave
                    };
                    if (useQuantized)
                        result.materials[i].EnableKeyword("GLOR_QUANTIZED_INSTANCES");
                    float bend = result.windBySpecies != null ? WindBend(species[i]) : 0f;
                    if (bend > 0f)
                        result.windBySpecies[i] = new Vector4(bend, WindBase(species[i]), 0f, 0f);
                    if (useQuantized && lodBlend && CanBlendLod(species[i]))
                        result.materials[i].EnableKeyword("GLOR_LOD_CROSSFADE");
                }
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

#if UNITY_EDITOR
        internal static QuantizedInstance[] PreparePositions(NativeArray<int> words, VegetationField.Cell[] cells)
        {
            using var quantized = PackPositions(words.Reinterpret<Instance>(sizeof(int)), cells);
            return quantized.IsCreated ? quantized.ToArray() : null;
        }
#endif

        private static NativeArray<QuantizedInstance> PackPositions(NativeArray<Instance> instances,
            VegetationField.Cell[] cells)
        {
            if (cells == null || cells.Length > CoordinateMask + 1)
                return default;

            var packed = new NativeArray<QuantizedInstance>(instances.Length, Allocator.Persistent,
                NativeArrayOptions.UninitializedMemory);
            bool complete = false;
            try
            {
                for (int i = 0; i < cells.Length; i++)
                {
                    var cell = cells[i];
                    Vector3 size = cell.bounds.size;
                    Vector3 min = cell.bounds.min;
                    for (int j = cell.first; j < cell.first + cell.count; j++)
                    {
                        var instance = instances[j];
                        Vector3 p = instance.position;
                        uint x = EncodeCoordinate(p.x, min.x, size.x);
                        uint y = EncodeCoordinate(p.y, min.y, size.y);
                        uint z = EncodeCoordinate(p.z, min.z, size.z);
                        Vector3 decoded = min + Vector3.Scale(size, new Vector3(x, y, z) * (1f / CoordinateMask));
                        if (!((decoded - p).sqrMagnitude <= MaximumPositionError * MaximumPositionError))
                            return default;

                        // Three 18-bit coordinates, 24-bit scale/yaw and an 18-bit cell index.
                        uint attributes = instance.scaleAndYaw & 0xFFFFFFu;
                        packed[j] = new QuantizedInstance
                        {
                            xy = x | (y << 18),
                            yzAttributes = (y >> 14) | (z << 4) | (attributes << 22),
                            attributesCell = (attributes >> 10) | ((uint)i << 14)
                        };
                    }
                }
                complete = true;
                return packed;
            }
            finally
            {
                if (!complete)
                    packed.Dispose();
            }
        }

        private static uint EncodeCoordinate(float coordinate, float min, float size)
        {
            if (size == 0f)
                return 0;
            return (uint)Mathf.RoundToInt(Mathf.Clamp01((coordinate - min) / size) * CoordinateMask);
        }

        internal static bool CanBlendLod(VegetationField.Species type) =>
            type.nearMesh != null && type.farMesh != null && type.nearMesh != type.farMesh &&
            type.material != null && !float.IsNaN(type.lodDistance) && !float.IsInfinity(type.lodDistance) && type.lodDistance > 0f;

        private static float WindBend(VegetationField.Species type) =>
            type.material != null && type.nearMesh != null && float.IsFinite(type.windBend)
                ? Mathf.Clamp(type.windBend, 0f, .2f) : 0f;

        private static float WindBase(VegetationField.Species type) => type.nearMesh.bounds.min.y;

        internal static float WindPadding(VegetationField.Species type)
        {
            float bend = WindBend(type);
            if (bend <= 0f)
                return 0f;
            float pivot = WindBase(type);
            Bounds near = type.nearMesh.bounds;
            Bounds far = type.farMesh != null ? type.farMesh.bounds : near;
            float reach = Mathf.Max(Mathf.Max(near.max.y, far.max.y) - pivot, pivot - Mathf.Min(near.min.y, far.min.y));
            // Use the largest scale the packed format can represent.
            return reach * bend * (255f / 64f);
        }

        internal void BindLodAmounts(GraphicsBuffer amounts) => properties.SetBuffer(LodAmountsId, amounts);

        internal void BindInstanceCells(GraphicsBuffer cells) => properties.SetBuffer(InstanceCellsId, cells);

        internal void SetFieldMatrices(Matrix4x4 fieldToWorld, Matrix4x4 worldToField)
        {
            properties.SetMatrix(FieldToWorldId, fieldToWorld);
            properties.SetMatrix(WorldToFieldId, worldToField);
            if (windBySpecies != null)
            {
                const double angularSpeed = 1.7;
                double clock = Time.timeAsDouble;
                float now = (float)((clock * angularSpeed) % (2 * Math.PI));
                float previous = (float)(((clock - Time.deltaTime) * angularSpeed) % (2 * Math.PI));
                properties.SetVector(WindTimeId, new Vector4(now, previous, 0f, 0f));
            }
        }

        internal void Draw(RenderParams parameters, Mesh mesh, int species, int first, int count)
        {
            properties.SetInt(FirstInstanceId, first);
            parameters.material = materials[species];
            parameters.matProps = properties;
            Graphics.RenderMeshPrimitives(parameters, mesh, 0, count);
        }

        internal void DrawIndirect(RenderParams parameters, Mesh mesh, int species, GraphicsBuffer commands,
            int command, GraphicsBuffer visible, int start, bool compact, float lodRole)
        {
            properties.SetInt(FirstInstanceId, compact ? command : start);
            properties.SetInt(UseVisibleInstancesId, compact ? 2 : 1);
            properties.SetBuffer(VisibleInstancesId, visible);
            properties.SetFloat(LodRoleId, lodRole);
            if (windBySpecies != null)
                properties.SetVector(WindId, windBySpecies[species]);
            parameters.material = materials[species];
            parameters.matProps = properties;
            Graphics.RenderMeshIndirect(parameters, mesh, commands, 1, command);
        }

        public void Dispose()
        {
            buffer.Dispose();
            foreach (Material material in materials)
            {
                if (material == null)
                    continue;
                if (Application.isPlaying)
                    UnityEngine.Object.Destroy(material);
                else
                    UnityEngine.Object.DestroyImmediate(material);
            }
        }
    }
}
