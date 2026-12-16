using System;
using System.Runtime.InteropServices;
using Unity.Collections;
using UnityEngine;

namespace Glor
{
    internal sealed class PackedVegetation : IDisposable
    {
        internal const int Stride = 16;

        [StructLayout(LayoutKind.Sequential)]
        private struct Instance
        {
            public Vector3 position;
            public uint scaleAndYaw;
        }

        private static readonly int InstancesId = Shader.PropertyToID("_GlorInstances");
        private static readonly int FirstInstanceId = Shader.PropertyToID("_GlorFirstInstance");
        private static readonly int VisibleInstancesId = Shader.PropertyToID("_GlorVisibleInstances");
        private static readonly int UseVisibleInstancesId = Shader.PropertyToID("_GlorUseVisibleInstances");
        private static readonly int FieldToWorldId = Shader.PropertyToID("_GlorFieldToWorld");
        private static readonly int WorldToFieldId = Shader.PropertyToID("_GlorWorldToField");

        private readonly GraphicsBuffer buffer;
        private readonly Material[] materials;
        private readonly MaterialPropertyBlock properties = new MaterialPropertyBlock();

        private PackedVegetation(int count, int speciesCount)
        {
            materials = new Material[speciesCount];
            buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, Stride);
        }

        internal static PackedVegetation Create(NativeArray<int> words, VegetationField.Species[] species)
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

            var result = new PackedVegetation(words.Length / 4, species.Length);
            try
            {
                result.buffer.SetData(words.Reinterpret<Instance>(sizeof(int)));
                result.properties.SetBuffer(InstancesId, result.buffer);
                result.properties.SetBuffer(VisibleInstancesId, result.buffer);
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
                }
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        internal void SetFieldMatrices(Matrix4x4 fieldToWorld, Matrix4x4 worldToField)
        {
            properties.SetMatrix(FieldToWorldId, fieldToWorld);
            properties.SetMatrix(WorldToFieldId, worldToField);
        }

        internal void Draw(RenderParams parameters, Mesh mesh, int species, int first, int count)
        {
            properties.SetInt(FirstInstanceId, first);
            parameters.material = materials[species];
            parameters.matProps = properties;
            Graphics.RenderMeshPrimitives(parameters, mesh, 0, count);
        }

        internal void DrawIndirect(RenderParams parameters, Mesh mesh, int species, GraphicsBuffer commands,
            int command, GraphicsBuffer visible, int start, bool compact)
        {
            properties.SetInt(FirstInstanceId, compact ? command : start);
            properties.SetInt(UseVisibleInstancesId, compact ? 2 : 1);
            properties.SetBuffer(VisibleInstancesId, visible);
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
