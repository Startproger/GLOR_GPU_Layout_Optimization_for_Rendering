using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;
using Args = UnityEngine.GraphicsBuffer.IndirectDrawIndexedArgs;
using Object = UnityEngine.Object;

namespace Glor
{
    internal sealed class IndirectVegetation : IDisposable
    {
        private const int SlotsPerSpecies = 4;
        private const int ThreadsPerGroup = 64;

        [StructLayout(LayoutKind.Sequential)]
        private struct GpuCell
        {
            public Vector3 center;
            public uint first;
            public Vector3 extents;
            public uint count;
            public uint species;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GpuSpecies
        {
            public float viewDistance;
            public float lodDistance;
            public uint start;
            public uint capacity;
            public uint meshFlags;
        }

        private sealed class CameraBuffers : IDisposable
        {
            internal readonly GraphicsBuffer Commands;
            internal readonly GraphicsBuffer Visible;

            internal CameraBuffers(Args[] commands, int capacity)
            {
                Commands = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw,
                    commands.Length, Args.size);
                try
                {
                    Commands.SetData(commands);
                    Visible = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, sizeof(uint));
                }
                catch
                {
                    Commands.Dispose();
                    throw;
                }
            }

            public void Dispose()
            {
                Visible.Dispose();
                Commands.Dispose();
            }
        }

        private readonly Dictionary<Camera, CameraBuffers> cameras = new Dictionary<Camera, CameraBuffers>();
        private readonly List<Camera> closedCameras = new List<Camera>();
        private readonly Vector4[] frustum = new Vector4[6];
        private readonly ComputeShader shader;
        private readonly int reset;
        private readonly int cull;
        private readonly Bounds fieldBounds;
        private readonly int capacity;
        private readonly int cellCount;
        private readonly GraphicsBuffer cellBuffer;
        private readonly GraphicsBuffer speciesBuffer;
        private readonly Args[] commands;
        private readonly Mesh[] meshes;
        private readonly int[] starts;

        private static readonly int CellsId = Shader.PropertyToID("_Cells");
        private static readonly int SpeciesId = Shader.PropertyToID("_Species");
        private static readonly int CommandsId = Shader.PropertyToID("_Commands");
        private static readonly int VisibleId = Shader.PropertyToID("_Visible");
        private static readonly int FrustumId = Shader.PropertyToID("_Frustum");
        private static readonly int EyeId = Shader.PropertyToID("_Eye");
        private static readonly int RangeId = Shader.PropertyToID("_Range");
        private static readonly int DensityId = Shader.PropertyToID("_Density");
        private static readonly int ShadowDistanceId = Shader.PropertyToID("_ShadowDistanceSquared");
        private static readonly int CellCountId = Shader.PropertyToID("_CellCount");
        private static readonly int CommandCountId = Shader.PropertyToID("_CommandCount");

        private IndirectVegetation(ComputeShader source, VegetationField.Cell[] cells, VegetationField.Species[] species)
        {
            cellCount = cells.Length;
            var gpuCells = new GpuCell[cellCount];
            var gpuSpecies = new GpuSpecies[species.Length];
            for (int i = 0; i < cellCount; i++)
            {
                var cell = cells[i];
                gpuCells[i] = new GpuCell
                {
                    center = cell.bounds.center, extents = cell.bounds.extents,
                    first = (uint)cell.first, count = (uint)cell.count, species = (uint)cell.species
                };
                gpuSpecies[cell.species].capacity += (uint)cell.count;
                if (i == 0) fieldBounds = cell.bounds;
                else fieldBounds.Encapsulate(cell.bounds);
            }

            commands = new Args[species.Length * SlotsPerSpecies];
            meshes = new Mesh[commands.Length];
            starts = new int[commands.Length];
            for (int i = 0; i < species.Length; i++)
            {
                var type = species[i];
                uint flags = (type.nearMesh != null ? 1u : 0u) | (type.farMesh != null ? 2u : 0u);
                var info = gpuSpecies[i];
                info.viewDistance = type.material == null ? 0f : type.viewDistance;
                info.lodDistance = type.lodDistance;
                info.start = (uint)capacity;
                info.meshFlags = flags;
                gpuSpecies[i] = info;

                for (int slot = 0; slot < SlotsPerSpecies; slot++)
                {
                    int command = i * SlotsPerSpecies + slot;
                    Mesh mesh = slot < 2 ? type.nearMesh : type.farMesh;
                    starts[command] = capacity;
                    capacity = checked(capacity + (int)info.capacity);
                    if (mesh == null || type.material == null || info.capacity == 0 ||
                        (slot % 2 == 1 && type.viewDistance > 100f))
                        continue;
                    meshes[command] = mesh;
                    commands[command] = new Args
                    {
                        indexCountPerInstance = mesh.GetIndexCount(0),
                        startIndex = mesh.GetIndexStart(0),
                        baseVertexIndex = mesh.GetBaseVertex(0)
                    };
                }
            }

            try
            {
                shader = Object.Instantiate(source);
                shader.hideFlags = HideFlags.HideAndDontSave;
                reset = shader.FindKernel("ClearCounts");
                cull = shader.FindKernel("CullCells");
                cellBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, cellCount, Marshal.SizeOf<GpuCell>());
                cellBuffer.SetData(gpuCells);
                speciesBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, gpuSpecies.Length, Marshal.SizeOf<GpuSpecies>());
                speciesBuffer.SetData(gpuSpecies);
                shader.SetBuffer(cull, CellsId, cellBuffer);
                shader.SetBuffer(cull, SpeciesId, speciesBuffer);
                shader.SetInt(CellCountId, cellCount);
                shader.SetInt(CommandCountId, commands.Length);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal static IndirectVegetation TryCreate(VegetationField.Cell[] cells, VegetationField.Species[] species)
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12 || !SystemInfo.supportsComputeShaders ||
                !SystemInfo.supportsIndirectArgumentsBuffer || Args.size != 20)
                return null;
            foreach (var type in species)
            {
                if (type.material != null && type.material.renderQueue > (int)RenderQueue.GeometryLast ||
                    type.nearMesh != null && type.nearMesh.subMeshCount == 0 ||
                    type.farMesh != null && type.farMesh.subMeshCount == 0)
                    return null;
            }
            ComputeShader source = Resources.Load<ComputeShader>("GLOR/VegetationCull");
            return source == null ? null : new IndirectVegetation(source, cells, species);
        }

        internal long BufferBytes => (long)cellBuffer.count * cellBuffer.stride +
            (long)speciesBuffer.count * speciesBuffer.stride +
            cameras.Count * ((long)capacity * sizeof(uint) + (long)commands.Length * Args.size);

        internal int Submit(Camera camera, PackedVegetation packed, Plane[] planes, Vector3 eye,
            float range, float density, float shadowDistance, Matrix4x4 localToWorld, int layer)
        {
            if (!cameras.TryGetValue(camera, out CameraBuffers buffers))
            {
                foreach (Camera other in cameras.Keys)
                    if (other == null)
                        closedCameras.Add(other);
                foreach (Camera closed in closedCameras)
                {
                    cameras[closed].Dispose();
                    cameras.Remove(closed);
                }
                closedCameras.Clear();
                buffers = new CameraBuffers(commands, capacity);
                cameras.Add(camera, buffers);
            }

            for (int i = 0; i < planes.Length; i++)
            {
                Vector3 n = planes[i].normal;
                frustum[i] = new Vector4(n.x, n.y, n.z, planes[i].distance);
            }
            shader.SetVectorArray(FrustumId, frustum);
            shader.SetVector(EyeId, eye);
            shader.SetFloat(RangeId, range);
            shader.SetFloat(DensityId, Mathf.Clamp01(density));
            shader.SetFloat(ShadowDistanceId, shadowDistance * shadowDistance);
            shader.SetBuffer(reset, CommandsId, buffers.Commands);
            shader.Dispatch(reset, Groups(commands.Length), 1, 1);
            shader.SetBuffer(cull, CommandsId, buffers.Commands);
            shader.SetBuffer(cull, VisibleId, buffers.Visible);
            shader.Dispatch(cull, Groups(cellCount), 1, 1);

            Bounds bounds = VegetationField.ToWorldBounds(fieldBounds, localToWorld);
            int submitted = 0;
            for (int i = 0; i < meshes.Length; i++)
            {
                if (meshes[i] == null)
                    continue;
                var parameters = new RenderParams(null)
                {
                    camera = camera, layer = layer, worldBounds = bounds, receiveShadows = true,
                    shadowCastingMode = i % 2 == 1 ? ShadowCastingMode.On : ShadowCastingMode.Off
                };
                packed.DrawIndirect(parameters, meshes[i], i / SlotsPerSpecies, buffers.Commands, i, buffers.Visible, starts[i]);
                submitted++;
            }
            return submitted;
        }

        internal (int instances, int draws) ReadDrawCounts(Camera camera)
        {
            if (!cameras.TryGetValue(camera, out CameraBuffers buffers))
                return default;
            var read = new Args[commands.Length];
            buffers.Commands.GetData(read);
            int instances = 0;
            int draws = 0;
            foreach (Args entry in read)
            {
                instances += (int)entry.instanceCount;
                if (entry.instanceCount > 0) draws++;
            }
            return (instances, draws);
        }

        private static int Groups(int count) => (count + ThreadsPerGroup - 1) / ThreadsPerGroup;

        public void Dispose()
        {
            foreach (CameraBuffers buffers in cameras.Values)
                buffers.Dispose();
            cameras.Clear();
            cellBuffer?.Dispose();
            speciesBuffer?.Dispose();
            if (shader == null)
                return;
            if (Application.isPlaying)
                Object.Destroy(shader);
            else
                Object.DestroyImmediate(shader);
        }
    }
}
