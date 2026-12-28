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
        private static readonly int CompactRecordsId = Shader.PropertyToID("_GlorCompactRecords");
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

        internal bool UsesCompactTransforms { get; }
        internal bool IsQuantized => UsesCompactTransforms || buffer.stride == QuantizedStride;
        internal long BufferBytes => (long)buffer.count * buffer.stride;

        private PackedVegetation(int count, int speciesCount, int stride, bool compactTransforms)
        {
            materials = new Material[speciesCount];
            UsesCompactTransforms = compactTransforms;
            buffer = new GraphicsBuffer(compactTransforms ? GraphicsBuffer.Target.Raw : GraphicsBuffer.Target.Structured,
                count, stride);
        }

        internal static PackedVegetation Create(NativeArray<int> words, VegetationField.Species[] species,
            VegetationField.Cell[] cells = null, QuantizedInstance[] prepared = null, bool lodBlend = false,
            bool useWind = false, bool compactTransforms = false)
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

            var instances = prepared == null || compactTransforms ? words.Reinterpret<Instance>(sizeof(int)) : default;
            using var compact = compactTransforms ? PackCompactPositions(instances, cells, prepared) : default;
            bool useCompact = compact.IsCreated;
            using var quantized = !useCompact && prepared == null ? PackPositions(instances, cells) : default;
            bool useQuantized = useCompact || prepared != null || quantized.IsCreated;
            var result = new PackedVegetation(useCompact ? compact.Length : prepared?.Length ?? instances.Length,
                species.Length, useCompact ? sizeof(uint) : useQuantized ? QuantizedStride : Stride, useCompact);
            try
            {
                if (useCompact)
                {
                    result.buffer.SetData(compact);
                    result.properties.SetBuffer(CompactRecordsId, result.buffer);
                }
                else if (useQuantized)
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
                    if (useCompact)
                        result.materials[i].EnableKeyword("GLOR_COMPACT_TRANSFORMS");
                    else if (useQuantized)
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

        private static NativeArray<uint> PackCompactPositions(NativeArray<Instance> instances,
            VegetationField.Cell[] cells, QuantizedInstance[] prepared)
        {
            // The indirect draw passes the cell and local index as a single uint.
            if (cells == null || cells.Length > 1 << 18 || instances.Length == 0)
                return default;

            var narrow = new bool[cells.Length];
            long wordCount = cells.Length;
            for (int i = 0; i < cells.Length; i++)
            {
                var cell = cells[i];
                if (cell.count > 1 << 14)
                    return default;
                bool fits = true;
                for (int j = cell.first; j < cell.first + cell.count; j++)
                {
                    if (!TryEncodePosition(instances[j].position, cell.bounds, 16383u, 4095u, 16383u,
                            out _, out _, out _))
                    {
                        fits = false;
                        break;
                    }
                }
                narrow[i] = fits;
                wordCount += (long)cell.count * (fits ? 2 : 3);
            }
            if (wordCount >= (long)instances.Length * 3 || wordCount > int.MaxValue / sizeof(uint))
                return default;

            var packed = new NativeArray<uint>((int)wordCount, Allocator.Persistent,
                NativeArrayOptions.UninitializedMemory);
            bool complete = false;
            try
            {
                int cursor = cells.Length;
                for (int i = 0; i < cells.Length; i++)
                {
                    var cell = cells[i];
                    packed[i] = (uint)cursor | (narrow[i] ? 0u : 0x80000000u);
                    for (int j = cell.first; j < cell.first + cell.count; j++)
                    {
                        var instance = instances[j];
                        uint attributes = instance.scaleAndYaw & 0xFFFFFFu;
                        if (narrow[i])
                        {
                            TryEncodePosition(instance.position, cell.bounds, 16383u, 4095u, 16383u,
                                out uint x, out uint y, out uint z);
                            packed[cursor++] = x | (y << 14) | (z << 26);
                            packed[cursor++] = (z >> 6) | (attributes << 8);
                        }
                        else
                        {
                            QuantizedInstance full;
                            if (prepared != null)
                                full = prepared[j];
                            else
                            {
                                if (!TryEncodePosition(instance.position, cell.bounds,
                                        CoordinateMask, CoordinateMask, CoordinateMask, out uint x, out uint y, out uint z))
                                    return default;
                                full = MakeQuantizedInstance(x, y, z, attributes, i);
                            }
                            packed[cursor++] = full.xy;
                            packed[cursor++] = full.yzAttributes;
                            packed[cursor++] = full.attributesCell;
                        }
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
                    for (int j = cell.first; j < cell.first + cell.count; j++)
                    {
                        var instance = instances[j];
                        if (!TryEncodePosition(instance.position, cell.bounds, CoordinateMask, CoordinateMask,
                                CoordinateMask, out uint x, out uint y, out uint z))
                            return default;

                        // Three 18-bit coordinates, 24-bit scale/yaw and an 18-bit cell index.
                        uint attributes = instance.scaleAndYaw & 0xFFFFFFu;
                        packed[j] = MakeQuantizedInstance(x, y, z, attributes, i);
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

        private static QuantizedInstance MakeQuantizedInstance(uint x, uint y, uint z, uint attributes, int cell)
        {
            return new QuantizedInstance
            {
                xy = x | (y << 18),
                yzAttributes = (y >> 14) | (z << 4) | (attributes << 22),
                attributesCell = (attributes >> 10) | ((uint)cell << 14)
            };
        }

        private static bool TryEncodePosition(Vector3 position, Bounds bounds, uint xMask, uint yMask,
            uint zMask, out uint x, out uint y, out uint z)
        {
            Vector3 min = bounds.min;
            Vector3 size = bounds.size;
            x = EncodeCoordinate(position.x, min.x, size.x, xMask);
            y = EncodeCoordinate(position.y, min.y, size.y, yMask);
            z = EncodeCoordinate(position.z, min.z, size.z, zMask);
            Vector3 decoded = min + Vector3.Scale(size, new Vector3(x * (1f / xMask), y * (1f / yMask), z * (1f / zMask)));
            return (decoded - position).sqrMagnitude <= MaximumPositionError * MaximumPositionError;
        }

        private static uint EncodeCoordinate(float coordinate, float min, float size, uint mask)
        {
            if (size == 0f)
                return 0;
            return (uint)Mathf.RoundToInt(Mathf.Clamp01((coordinate - min) / size) * mask);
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
