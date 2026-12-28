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
        private const int ThreadsPerGroup = VegetationCandidates.CellsPerBlock;
        private const int MaxDispatchWidth = 65535;
        private const double ShrinkDelaySeconds = 3;
        private const double CandidateShrinkDelaySeconds = 2;
        private const float MaximumHeldRangeDifference = 0.5f;
        private static float[] CapacityRanges => VisibilityCapacity.Ranges;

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
        private struct GpuGroup
        {
            public Vector3 center;
            public float viewDistance;
            public Vector3 extents;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GpuSpecies
        {
            public float viewDistance;
            public float lodDistance;
            public uint start;
            public uint capacity;
            public uint meshFlags;
            public float shadowRangeScale;
            public float windPadding;
        }

        private sealed class CameraBuffers : IDisposable
        {
            internal readonly GraphicsBuffer Commands;
            internal GraphicsBuffer Visible { get; private set; }
            internal readonly GraphicsBuffer Reservations;
            internal readonly GraphicsBuffer GroupVisibility;
            internal readonly GraphicsBuffer LodAmounts;
            internal readonly GraphicsBuffer LodOffsets;
            internal readonly GraphicsBuffer HiZHistory;
            internal int HiZFrame;
            internal readonly VegetationCandidates Candidates;
            private int pendingShrink;
            private double shrinkSince;
            private float heldCandidateRange;
            private double belowHeldRangeSince = double.PositiveInfinity;

            internal CameraBuffers(Args[] commands, int indexCount, int reservationCount,
                int candidateCapacity, int cachedBlockCount, VegetationCandidateJobs.Geometry jobGeometry, int groupCount, bool temporalHiZ, bool lodBlend)
            {
                Commands = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw,
                    commands.Length, Args.size);
                try
                {
                    Commands.SetData(commands);
                    Visible = new GraphicsBuffer(GraphicsBuffer.Target.Structured, indexCount, sizeof(uint));
                    if (reservationCount > 0)
                        Reservations = new GraphicsBuffer(GraphicsBuffer.Target.Structured, reservationCount, 3 * sizeof(uint));
                    if (groupCount > 0)
                        GroupVisibility = new GraphicsBuffer(GraphicsBuffer.Target.Structured, groupCount, sizeof(uint));
                    if (lodBlend)
                    {
                        LodAmounts = new GraphicsBuffer(GraphicsBuffer.Target.Structured, reservationCount, sizeof(float));
                        LodOffsets = new GraphicsBuffer(GraphicsBuffer.Target.Structured, reservationCount, sizeof(uint));
                    }
                    if (temporalHiZ)
                    {
                        HiZHistory = new GraphicsBuffer(GraphicsBuffer.Target.Structured, reservationCount, sizeof(uint));
                        HiZHistory.SetData(new uint[reservationCount]);
                    }
                    if (candidateCapacity > 0)
                        Candidates = new VegetationCandidates(candidateCapacity, cachedBlockCount, jobGeometry);
                }
                catch
                {
                    Visible?.Dispose();
                    Reservations?.Dispose();
                    GroupVisibility?.Dispose();
                    HiZHistory?.Dispose();
                    LodAmounts?.Dispose();
                    LodOffsets?.Dispose();
                    Commands.Dispose();
                    throw;
                }
            }

            internal float SelectCandidateRange(float requestedRange, float targetRange)
            {
                if (!(requestedRange > 0f && requestedRange <= CapacityRanges[CapacityRanges.Length - 1]))
                {
                    heldCandidateRange = 0f;
                    belowHeldRangeSince = double.PositiveInfinity;
                    return targetRange;
                }

                // Grow immediately. Allow at most one extra tier while the range settles.
                if (targetRange >= heldCandidateRange || heldCandidateRange - targetRange > MaximumHeldRangeDifference)
                {
                    heldCandidateRange = targetRange;
                    belowHeldRangeSince = double.PositiveInfinity;
                    return heldCandidateRange;
                }

                double now = Time.realtimeSinceStartupAsDouble;
                if (double.IsPositiveInfinity(belowHeldRangeSince))
                    belowHeldRangeSince = now;
                else if (now - belowHeldRangeSince >= CandidateShrinkDelaySeconds)
                {
                    heldCandidateRange = targetRange;
                    belowHeldRangeSince = double.PositiveInfinity;
                }
                return heldCandidateRange;
            }

            internal void UpdateVisibleCapacity(int required)
            {
                int current = Visible.count;
                if (required <= current)
                {
                    if (4L * required > 3L * current)
                    {
                        pendingShrink = 0;
                        return;
                    }

                    double now = Time.realtimeSinceStartupAsDouble;
                    if (pendingShrink != required)
                    {
                        pendingShrink = required;
                        shrinkSince = now;
                        return;
                    }
                    if (now - shrinkSince < ShrinkDelaySeconds)
                        return;
                }

                // The compute passes regenerate offsets and indices before the next draw.
                var replacement = new GraphicsBuffer(GraphicsBuffer.Target.Structured, required, sizeof(uint));
                var previous = Visible;
                Visible = replacement;
                pendingShrink = 0;
                previous.Dispose();
            }

            public void Dispose()
            {
                Visible.Dispose();
                Reservations?.Dispose();
                GroupVisibility?.Dispose();
                HiZHistory?.Dispose();
                LodAmounts?.Dispose();
                LodOffsets?.Dispose();
                Candidates?.Dispose();
                Commands.Dispose();
            }
        }

        private readonly Dictionary<Camera, CameraBuffers> cameras = new Dictionary<Camera, CameraBuffers>();
        private readonly List<Camera> closedCameras = new List<Camera>();
        private readonly Vector4[] frustum = new Vector4[6];
        private readonly ComputeShader shader;
        private readonly CommandBuffer cullingCommands;
        private readonly int reset;
        private readonly int cull;
        private readonly int cullHiZ;
        private readonly bool temporalHiZ;
        private readonly int lodEligibleInstances;
        private bool LodBlend => lodEligibleInstances > 0;
        private readonly int buildOffsets;
        private readonly int writeVisible;
        private readonly int cullCandidates;
        private readonly int writeCandidates;
        private readonly bool chooseCulling;
        private readonly bool useManagedBoundsDistance;
        private readonly bool compact;
        private readonly VegetationField.Cell[] candidateCells;
        private readonly VegetationCandidates.Block[] candidateBlocks;
        private readonly VegetationCandidateJobs.Geometry candidateJobGeometry;
        private readonly int cachedBlockCount;
        private readonly float[] viewDistances;
        private readonly Bounds fieldBounds;
        private readonly Bounds?[] nonShadowSpeciesBounds;
        private readonly int capacity;
        private readonly int cellCount;
        private readonly int boundedCapacity;
        private readonly float boundedRange;
        private readonly int[] adaptiveCapacities;
        private readonly bool useCandidateHysteresis;
        private readonly bool bypassCandidatesWhenCovered;
        private readonly float minimumViewDistance;
        private readonly GraphicsBuffer cellBuffer;
        private readonly GraphicsBuffer speciesBuffer;
        private readonly GraphicsBuffer groupBuffer;
        private readonly GraphicsBuffer hiZRadii;
        private int GroupCount => groupBuffer?.count ?? 0;
        private readonly Args[] commands;
        private readonly Mesh[] meshes;
        private readonly int[] starts;

        private static readonly int GroupsId = Shader.PropertyToID("_Groups");
        private static readonly int GroupCountId = Shader.PropertyToID("_GroupCount");
        private static readonly int GroupDispatchWidthId = Shader.PropertyToID("_GroupDispatchWidth");
        private static readonly int LodAmountsId = Shader.PropertyToID("_LodAmounts");
        private static readonly int LodOffsetsId = Shader.PropertyToID("_LodOffsets");
        private static readonly int HiZHistoryId = Shader.PropertyToID("_HiZHistory");
        private static readonly int HiZFrameId = Shader.PropertyToID("_HiZFrame");
        private static readonly int HiZRadiiId = Shader.PropertyToID("_HiZRadii");
        private static readonly int HiZDepthsId = Shader.PropertyToID("_HiZDepths");
        private static readonly int HiZSizeId = Shader.PropertyToID("_HiZSourceSize");
        private static readonly int HiZLocalToClipId = Shader.PropertyToID("_HiZLocalToClip");
        private static readonly int HiZReversedId = Shader.PropertyToID("_HiZReversedDepth");
        private static readonly int GroupVisibilityId = Shader.PropertyToID("_GroupVisibility");
        private static readonly int CellsId = Shader.PropertyToID("_Cells");
        private static readonly int SpeciesId = Shader.PropertyToID("_Species");
        private static readonly int CommandsId = Shader.PropertyToID("_Commands");
        private static readonly int VisibleId = Shader.PropertyToID("_Visible");
        private static readonly int ReservationsId = Shader.PropertyToID("_Reservations");
        private static readonly int FrustumId = Shader.PropertyToID("_Frustum");
        private static readonly int EyeId = Shader.PropertyToID("_Eye");
        private static readonly int RangeId = Shader.PropertyToID("_Range");
        private static readonly int DensityId = Shader.PropertyToID("_Density");
        private static readonly int ShadowDistanceId = Shader.PropertyToID("_ShadowDistanceSquared");
        private static readonly int CellCountId = Shader.PropertyToID("_CellCount");
        private static readonly int CommandCountId = Shader.PropertyToID("_CommandCount");
        private static readonly int CandidateCountId = Shader.PropertyToID("_CandidateCount");
        private static readonly int CandidateCellsId = Shader.PropertyToID("_CandidateCells");

        private IndirectVegetation(ComputeShader source, VegetationField.Cell[] cells, VegetationField.Species[] species,
            VegetationField.RenderMode mode, float range, int[] preparedTable, bool batchCulling, bool cullNonShadowDrawsBySpecies,
            int groupSize, Bounds[] preparedGroupBounds, bool useHiZ, bool temporalHiZ, bool lodBlend, bool useWind, bool switchAfterLodBand, float[] shadowRangeScales)
        {
            this.temporalHiZ = temporalHiZ;
            bool groupCulling = groupSize != 0;
            compact = mode != VegetationField.RenderMode.Glor03;
            bool useBoundedCapacity = mode is VegetationField.RenderMode.Glor06 or
                VegetationField.RenderMode.Glor061 or VegetationField.RenderMode.Glor062 or
                VegetationField.RenderMode.Glor063 or VegetationField.RenderMode.Glor064 or
                VegetationField.RenderMode.Glor065 or VegetationField.RenderMode.Glor066 or VegetationField.RenderMode.Glor067 or VegetationField.RenderMode.Glor07 or VegetationField.RenderMode.Glor071 or VegetationField.RenderMode.Glor073;
            bool useAdaptiveCapacity = mode is VegetationField.RenderMode.Glor065 or VegetationField.RenderMode.Glor066 or VegetationField.RenderMode.Glor067 or VegetationField.RenderMode.Glor07 or VegetationField.RenderMode.Glor071 or VegetationField.RenderMode.Glor073;
            useCandidateHysteresis = mode is VegetationField.RenderMode.Glor066 or VegetationField.RenderMode.Glor067 or VegetationField.RenderMode.Glor07 or VegetationField.RenderMode.Glor071 or VegetationField.RenderMode.Glor073;
            bypassCandidatesWhenCovered = mode == VegetationField.RenderMode.Glor073;
            bool useJobs = mode == VegetationField.RenderMode.Glor064;
            bool alwaysUseCandidates = !groupCulling && (mode == VegetationField.RenderMode.Glor04 || (useBoundedCapacity && !useJobs));
            chooseCulling = mode == VegetationField.RenderMode.Glor05;
            useManagedBoundsDistance = mode == VegetationField.RenderMode.Glor061;
            if (alwaysUseCandidates || chooseCulling || useJobs)
                candidateCells = cells;
            if (candidateCells != null || groupCulling)
                viewDistances = new float[species.Length];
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

            if (cullNonShadowDrawsBySpecies)
                nonShadowSpeciesBounds = BuildNonShadowSpeciesBounds(cells, species);

            float shortestDistance = float.PositiveInfinity;
            commands = new Args[species.Length * SlotsPerSpecies];
            meshes = new Mesh[commands.Length];
            starts = new int[commands.Length];
            float maxWindPadding = 0f;
            for (int i = 0; i < species.Length; i++)
            {
                var type = species[i];
                uint flags = (type.nearMesh != null ? 1u : 0u) | (type.farMesh != null ? 2u : 0u);
                var info = gpuSpecies[i];
                info.viewDistance = VisibilityCapacity.EffectiveDistance(type);
                if (bypassCandidatesWhenCovered && info.capacity > 0 && info.viewDistance > 0f)
                    shortestDistance = Mathf.Min(shortestDistance, info.viewDistance);
                if (viewDistances != null)
                    viewDistances[i] = info.viewDistance;
                info.lodDistance = type.lodDistance;
                // Keep the near mesh until the original crossfade would have finished.
                if (switchAfterLodBand && PackedVegetation.CanBlendLod(type))
                    info.lodDistance += Mathf.Max(0.25f, type.lodDistance * 0.15f);
                info.start = (uint)capacity;
                if (lodBlend && PackedVegetation.CanBlendLod(type))
                {
                    flags |= 4u;
                    lodEligibleInstances = checked(lodEligibleInstances + (int)info.capacity);
                }
                if (type.AllowsShadowCasting)
                    flags |= 8u;
                info.meshFlags = flags;
                info.shadowRangeScale = shadowRangeScales?[i] ?? 1f;
                info.windPadding = useWind ? PackedVegetation.WindPadding(type) : 0f;
                maxWindPadding = Mathf.Max(maxWindPadding, info.windPadding);
                gpuSpecies[i] = info;

                for (int slot = 0; slot < SlotsPerSpecies; slot++)
                {
                    int command = i * SlotsPerSpecies + slot;
                    Mesh mesh = slot < 2 ? type.nearMesh : type.farMesh;
                    starts[command] = capacity;
                    capacity = checked(capacity + (int)info.capacity);
                    if (mesh == null || type.material == null || info.capacity == 0 ||
                        (slot % 2 == 1 && !type.AllowsShadowCasting))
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

            fieldBounds.Expand(new Vector3(2f * maxWindPadding, 0f, 2f * maxWindPadding));
            minimumViewDistance = shortestDistance;
            if (candidateCells != null && (mode is VegetationField.RenderMode.Glor062 or VegetationField.RenderMode.Glor063 ||
                useAdaptiveCapacity))
                candidateBlocks = VegetationCandidates.BuildBlocks(candidateCells, viewDistances);
            if (mode == VegetationField.RenderMode.Glor063 || useAdaptiveCapacity)
                cachedBlockCount = candidateBlocks?.Length ?? 0;

            boundedRange = range;
            boundedCapacity = useBoundedCapacity && !useAdaptiveCapacity
                ? VisibilityCapacity.Calculate(cells, viewDistances, range, IndexCapacity) : IndexCapacity;
            if (useAdaptiveCapacity)
            {
                adaptiveCapacities = preparedTable ?? VisibilityCapacity.CalculateTiers(cells, viewDistances, IndexCapacity);
            }
            try
            {
                if (useJobs)
                    candidateJobGeometry = new VegetationCandidateJobs.Geometry(cells, viewDistances,
                        VegetationCandidates.BuildBlocks(cells, viewDistances));
                shader = Object.Instantiate(source);
                shader.hideFlags = HideFlags.HideAndDontSave;
                if (batchCulling)
                    cullingCommands = new CommandBuffer { name = "GLOR vegetation culling" };
                reset = shader.FindKernel("ClearCounts");
                bool smallGroups = groupSize == VegetationCandidates.SmallCellsPerBlock;
                cull = shader.FindKernel(LodBlend ? (smallGroups ? "CountSmallGroupsLod" : "CountGroupedCellsLod") : groupCulling ? (smallGroups ? "CountSmallGroups" : "CountGroupedCells") : alwaysUseCandidates && !bypassCandidatesWhenCovered ? "CountCandidateCells" : compact ? "CountCells" : "CullCells");
                if (compact)
                {
                    buildOffsets = shader.FindKernel("BuildOffsets");
                    writeVisible = shader.FindKernel(LodBlend ? (smallGroups ? "WriteSmallGroupsLod" : "WriteGroupedCellsLod") : groupCulling ? (smallGroups ? "WriteSmallGroups" : "WriteGroupedCells") : alwaysUseCandidates && !bypassCandidatesWhenCovered ? "WriteCandidateVisible" : "WriteVisible");
                }
                cullCandidates = chooseCulling || useJobs || bypassCandidatesWhenCovered ? shader.FindKernel("CountCandidateCells") : cull;
                writeCandidates = chooseCulling || useJobs || bypassCandidatesWhenCovered ? shader.FindKernel("WriteCandidateVisible") : writeVisible;
                cellBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, cellCount, Marshal.SizeOf<GpuCell>());
                cellBuffer.SetData(gpuCells);
                speciesBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, gpuSpecies.Length, Marshal.SizeOf<GpuSpecies>());
                speciesBuffer.SetData(gpuSpecies);
                if (useHiZ)
                {
                    cullHiZ = shader.FindKernel(LodBlend
                        ? (smallGroups ? "CountSmallGroupsTemporalLod" : "CountGroupedCellsTemporalLod")
                        : temporalHiZ
                        ? (smallGroups ? "CountSmallGroupsTemporalHiZ" : "CountGroupedCellsTemporalHiZ")
                        : (smallGroups ? "CountSmallGroupsHiZ" : "CountGroupedCellsHiZ"));
                    var radii = new float[species.Length];
                    for (int i = 0; i < species.Length; i++)
                        radii[i] = Mathf.Max(MeshRadius(species[i].nearMesh), MeshRadius(species[i].farMesh)) * (255f / 64f) + 0.02f + gpuSpecies[i].windPadding;
                    hiZRadii = new GraphicsBuffer(GraphicsBuffer.Target.Structured, radii.Length, sizeof(float));
                    hiZRadii.SetData(radii);
                }
                if (groupCulling)
                {
                    int groupCount = (cellCount - 1) / groupSize + 1;
                    var bounds = preparedGroupBounds?.Length == groupCount
                        ? preparedGroupBounds : VegetationCandidates.BuildBlockBounds(cells, groupSize);
                    var groups = new GpuGroup[groupCount];
                    for (int i = 0; i < groupCount; i++)
                    {
                        groups[i].center = bounds[i].center;
                        groups[i].extents = bounds[i].extents;
                    }
                    for (int i = 0; i < cells.Length; i++)
                    {
                        int groupIndex = i / groupSize;
                        ref var group = ref groups[groupIndex];
                        var type = gpuSpecies[cells[i].species];
                        group.viewDistance = Mathf.Max(group.viewDistance, type.viewDistance);
                        var padding = new Vector3(type.windPadding, 0f, type.windPadding);
                        group.extents = Vector3.Max(group.extents, bounds[groupIndex].extents + padding);
                    }
                    groupBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, groups.Length, Marshal.SizeOf<GpuGroup>());
                    groupBuffer.SetData(groups);
                }
                BindFieldBuffers();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal static IndirectVegetation TryCreate(VegetationField.Cell[] cells, VegetationField.Species[] species,
            VegetationField.RenderMode mode, float range, int[] preparedTable, bool batchCulling, bool cullNonShadowDrawsBySpecies,
            int groupSize, Bounds[] preparedGroupBounds, bool useHiZ, bool temporalHiZ, bool lodBlend, bool useWind, bool switchAfterLodBand, float[] shadowRangeScales)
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
            ComputeShader source = GlorResourceCatalog.VegetationCull;
            return source == null ? null : new IndirectVegetation(source, cells, species, mode, range, preparedTable, batchCulling, cullNonShadowDrawsBySpecies, groupSize, preparedGroupBounds, useHiZ, temporalHiZ, lodBlend, useWind, switchAfterLodBand, shadowRangeScales);
        }

        private int IndexCapacity => compact ? capacity / SlotsPerSpecies : capacity;
        internal void BindInstanceCells(PackedVegetation packed) => packed.BindInstanceCells(cellBuffer);
        private int IndexHeaderCount => compact ? commands.Length : 0;
        private int ReservationCount => compact ? cellCount : 0;
        private int CandidateCapacity => candidateCells == null ? 0 : cellCount;
        internal long IndexBytes
        {
            get
            {
                long count = 0;
                foreach (var buffers in cameras.Values)
                    count += buffers.Visible.count - IndexHeaderCount;
                return count * sizeof(uint);
            }
        }
        internal long BufferBytes => (long)cellBuffer.count * cellBuffer.stride +
            (long)speciesBuffer.count * speciesBuffer.stride + IndexBytes +
            (long)GroupCount * (groupBuffer?.stride ?? 0) + (long)(hiZRadii?.count ?? 0) * sizeof(float) +
            cameras.Count * (((long)IndexHeaderCount + CandidateCapacity + GroupCount + (temporalHiZ ? cellCount : 0)) * sizeof(uint) + (long)ReservationCount * (LodBlend ? 5 : 3) * sizeof(uint) +
            (long)commands.Length * Args.size);

        private void BindFieldBuffers()
        {
            shader.SetBuffer(cull, CellsId, cellBuffer);
            shader.SetBuffer(cull, SpeciesId, speciesBuffer);
            if (compact)
                shader.SetBuffer(writeVisible, CellsId, cellBuffer);
            if (cullCandidates != cull)
            {
                shader.SetBuffer(cullCandidates, CellsId, cellBuffer);
                shader.SetBuffer(cullCandidates, SpeciesId, speciesBuffer);
                shader.SetBuffer(writeCandidates, CellsId, cellBuffer);
            }
            if (groupBuffer != null)
            {
                shader.SetBuffer(cull, GroupsId, groupBuffer);
                if (hiZRadii != null)
                {
                    shader.SetBuffer(cullHiZ, GroupsId, groupBuffer);
                    shader.SetBuffer(cullHiZ, CellsId, cellBuffer);
                    shader.SetBuffer(cullHiZ, SpeciesId, speciesBuffer);
                    shader.SetBuffer(cullHiZ, HiZRadiiId, hiZRadii);
                }
                shader.SetInt(GroupCountId, GroupCount);
                shader.SetInt(GroupDispatchWidthId, Math.Min(GroupCount, MaxDispatchWidth));
            }
            shader.SetInt(CellCountId, cellCount);
            shader.SetInt(CommandCountId, commands.Length);
        }

        private int RequiredIndexCapacity(float range, out float candidateRange)
        {
            candidateRange = range;
            if (!(range > 0f))
                return IndexCapacity;
            if (adaptiveCapacities == null)
                return range <= boundedRange ? boundedCapacity : IndexCapacity;

            for (int i = 0; i < CapacityRanges.Length; i++)
            {
                if (range <= CapacityRanges[i])
                {
                    candidateRange = CapacityRanges[i];
                    return adaptiveCapacities[i];
                }
            }
            return IndexCapacity;
        }

        private static Bounds?[] BuildNonShadowSpeciesBounds(VegetationField.Cell[] cells,
            VegetationField.Species[] species)
        {
            var bounds = new Bounds?[species.Length];
            foreach (var cell in cells)
            {
                if (cell.count == 0)
                    continue;
                if (bounds[cell.species] is Bounds combined)
                {
                    combined.Encapsulate(cell.bounds);
                    bounds[cell.species] = combined;
                }
                else
                    bounds[cell.species] = cell.bounds;
            }

            // Packed instances have a positive uniform scale in [0, 255/64] and can have any yaw.
            const float maximumScale = 255f / 64f;
            for (int i = 0; i < species.Length; i++)
            {
                if (!(bounds[i] is Bounds combined))
                    continue;

                float radius = Mathf.Max(MeshRadius(species[i].nearMesh), MeshRadius(species[i].farMesh));
                if (float.IsNaN(radius) || float.IsInfinity(radius))
                {
                    bounds[i] = null;
                    continue;
                }
                // The center and size term allows for floating-point bounds and plane calculations.
                float roundingMargin = 0.02f + (combined.center.magnitude + combined.extents.magnitude) * 2e-6f;
                combined.Expand(2f * (maximumScale * radius + roundingMargin));
                bounds[i] = combined;
            }
            return bounds;
        }

        private static float MeshRadius(Mesh mesh)
        {
            if (mesh == null)
                return 0f;
            Bounds bounds = mesh.bounds;
            Vector3 center = bounds.center;
            return (new Vector3(Mathf.Abs(center.x), Mathf.Abs(center.y), Mathf.Abs(center.z)) + bounds.extents).magnitude;
        }

        private bool IsNonShadowSpeciesOutside(Plane[] planes, int species) =>
            nonShadowSpeciesBounds != null && nonShadowSpeciesBounds[species] is Bounds bounds &&
            !GeometryUtility.TestPlanesAABB(planes, bounds);

        private bool CoversEntireField(Vector3 eye, float range)
        {
            float reach = minimumViewDistance * range;
            if (!(reach > 0f) || float.IsInfinity(reach))
                return false;

            // Every cell is inside the field bounds. If the farthest corner is in range,
            // the candidate list cannot remove a cell that could contribute a draw.
            Vector3 offset = eye - fieldBounds.center;
            Vector3 farthest = new Vector3(Mathf.Abs(offset.x), Mathf.Abs(offset.y), Mathf.Abs(offset.z)) +
                fieldBounds.extents;
            return farthest.sqrMagnitude < reach * reach;
        }

        internal int Submit(Camera camera, PackedVegetation packed, Plane[] planes, Vector3 eye,
            float range, float density, float shadowDistance, Matrix4x4 localToWorld, int layer,
            HiZPyramid pyramid, Matrix4x4 hiZLocalToClip)
        {
            int baseCapacity = RequiredIndexCapacity(range, out float candidateRange);
            int required = checked(baseCapacity + Math.Min(baseCapacity, lodEligibleInstances) + IndexHeaderCount);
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
                buffers = new CameraBuffers(commands, required, ReservationCount, CandidateCapacity, cachedBlockCount, candidateJobGeometry, GroupCount, temporalHiZ, LodBlend);
                cameras.Add(camera, buffers);
            }
            else if (adaptiveCapacities != null)
            {
                buffers.UpdateVisibleCapacity(required);
            }
            else if (buffers.Visible.count < required)
            {
                var larger = new CameraBuffers(commands, required, ReservationCount, CandidateCapacity, cachedBlockCount, candidateJobGeometry, GroupCount, temporalHiZ, LodBlend);
                cameras[camera] = larger;
                buffers.Dispose();
                buffers = larger;
            }

            for (int i = 0; i < planes.Length; i++)
            {
                Vector3 n = planes[i].normal;
                frustum[i] = new Vector4(n.x, n.y, n.z, planes[i].distance);
            }
            if (cullingCommands == null)
            {
                shader.SetVectorArray(FrustumId, frustum);
                shader.SetVector(EyeId, eye);
                shader.SetFloat(RangeId, range);
                shader.SetFloat(DensityId, Mathf.Clamp01(density));
                shader.SetFloat(ShadowDistanceId, shadowDistance * shadowDistance);
                shader.SetInt("_CompactTransforms", packed.UsesCompactTransforms ? 1 : 0);
#if UNITY_EDITOR
                // Switching pipelines can reimport the compute shader and clear its bindings.
                BindFieldBuffers();
#endif
            }
            int workCount = cellCount;
            int countKernel = cull;
            if (pyramid != null && hiZRadii != null)
            {
                countKernel = cullHiZ;
                shader.SetBuffer(cullHiZ, HiZDepthsId, pyramid.Depths);
                shader.SetInts(HiZSizeId, pyramid.SourceSize.x, pyramid.SourceSize.y);
                shader.SetInt(HiZReversedId, SystemInfo.usesReversedZBuffer ? 1 : 0);
                shader.SetMatrix(HiZLocalToClipId, hiZLocalToClip);
                if (temporalHiZ)
                {
                    buffers.HiZFrame = unchecked(buffers.HiZFrame + 1);
                    shader.SetInt(HiZFrameId, buffers.HiZFrame);
                    shader.SetBuffer(cullHiZ, HiZHistoryId, buffers.HiZHistory);
                }
            }
            int writeKernel = writeVisible;
            var candidates = buffers.Candidates;
            bool useCandidates = candidateJobGeometry != null
                ? candidates.UpdateFromJobs(eye, range)
                : candidates != null && (!bypassCandidatesWhenCovered || !CoversEntireField(eye, range)) &&
                    (!chooseCulling || candidates.ShouldUseCandidates(eye, range, cellCount));
            if (useCandidates)
            {
                if (candidateJobGeometry == null)
                {
                    if (useCandidateHysteresis)
                        candidateRange = buffers.SelectCandidateRange(range, candidateRange);
                    // This list may cover a larger radius. The shader receives the actual range.
                    candidates.Update(eye, candidateRange, candidateCells, viewDistances, useManagedBoundsDistance, candidateBlocks);
                }
                workCount = candidates.Count;
                countKernel = cullCandidates;
                writeKernel = writeCandidates;
            }
            if (candidates != null)
                candidates.CheckedCells = workCount;
            if (cullingCommands != null)
            {
                DispatchBatchedCulling(buffers, eye, range, density, shadowDistance, workCount);
                if (workCount == 0)
                    return 0;
            }
            else
            {
                if (useCandidates)
                {
                    shader.SetInt(CandidateCountId, workCount);
                    shader.SetBuffer(countKernel, CandidateCellsId, candidates.Buffer);
                    shader.SetBuffer(writeKernel, CandidateCellsId, candidates.Buffer);
                }
                shader.SetBuffer(reset, CommandsId, buffers.Commands);
                shader.Dispatch(reset, Groups(commands.Length), 1, 1);
                if (workCount == 0)
                {
                    return 0;
                }
                shader.SetBuffer(countKernel, CommandsId, buffers.Commands);
                if (compact)
                    shader.SetBuffer(countKernel, ReservationsId, buffers.Reservations);
                else
                    shader.SetBuffer(countKernel, VisibleId, buffers.Visible);
                int dispatchWidth = Groups(workCount);
                int dispatchHeight = 1;
                if (groupBuffer != null)
                {
                    dispatchWidth = Math.Min(GroupCount, MaxDispatchWidth);
                    dispatchHeight = (GroupCount - 1) / dispatchWidth + 1;
                    shader.SetBuffer(countKernel, GroupVisibilityId, buffers.GroupVisibility);
                    shader.SetBuffer(writeKernel, GroupVisibilityId, buffers.GroupVisibility);
                }
                if (LodBlend)
                {
                    shader.SetBuffer(countKernel, LodAmountsId, buffers.LodAmounts);
                    shader.SetBuffer(countKernel, LodOffsetsId, buffers.LodOffsets);
                    shader.SetBuffer(writeKernel, LodAmountsId, buffers.LodAmounts);
                    shader.SetBuffer(writeKernel, LodOffsetsId, buffers.LodOffsets);
                    packed.BindLodAmounts(buffers.LodAmounts);
                }
                shader.Dispatch(countKernel, dispatchWidth, dispatchHeight, 1);
                if (compact)
                {
                    shader.SetBuffer(buildOffsets, CommandsId, buffers.Commands);
                    shader.SetBuffer(buildOffsets, VisibleId, buffers.Visible);
                    shader.Dispatch(buildOffsets, 1, 1, 1);
                    shader.SetBuffer(writeKernel, ReservationsId, buffers.Reservations);
                    shader.SetBuffer(writeKernel, VisibleId, buffers.Visible);
                    shader.Dispatch(writeKernel, dispatchWidth, dispatchHeight, 1);
                }
            }

            Bounds bounds = VegetationField.ToWorldBounds(fieldBounds, localToWorld);
            int submitted = 0;
            int lastNonShadowSpecies = -1;
            bool nonShadowOutside = false;
            for (int i = 0; i < meshes.Length; i++)
            {
                if (meshes[i] == null)
                    continue;
                int speciesIndex = i / SlotsPerSpecies;
                if (nonShadowSpeciesBounds != null && i % 2 == 0)
                {
                    if (speciesIndex != lastNonShadowSpecies)
                    {
                        lastNonShadowSpecies = speciesIndex;
                        nonShadowOutside = IsNonShadowSpeciesOutside(planes, speciesIndex);
                    }
                    if (nonShadowOutside)
                        continue;
                }

                var parameters = new RenderParams(null)
                {
                    camera = camera, layer = layer, worldBounds = bounds, receiveShadows = true,
                    shadowCastingMode = i % 2 == 1 ? ShadowCastingMode.On : ShadowCastingMode.Off
                };
                packed.DrawIndirect(parameters, meshes[i], speciesIndex, buffers.Commands, i, buffers.Visible,
                    starts[i], compact, i % SlotsPerSpecies < 2 ? 1f : -1f);
                submitted++;
            }
            return submitted;
        }

        private void DispatchBatchedCulling(CameraBuffers buffers, Vector3 eye, float range, float density,
            float shadowDistance, int workCount)
        {
            // GLOR 0.7.4 uses the same compact candidate kernels as 0.7.1.
            CommandBuffer batch = cullingCommands;
            batch.Clear();
            batch.SetComputeVectorArrayParam(shader, FrustumId, frustum);
            batch.SetComputeVectorParam(shader, EyeId, eye);
            batch.SetComputeFloatParam(shader, RangeId, range);
            batch.SetComputeFloatParam(shader, DensityId, Mathf.Clamp01(density));
            batch.SetComputeFloatParam(shader, ShadowDistanceId, shadowDistance * shadowDistance);
            batch.SetComputeIntParam(shader, "_CompactTransforms", 0);
            batch.SetComputeIntParam(shader, CommandCountId, commands.Length);
            batch.SetComputeBufferParam(shader, reset, CommandsId, buffers.Commands);
            batch.DispatchCompute(shader, reset, Groups(commands.Length), 1, 1);

            if (workCount > 0)
            {
                GraphicsBuffer candidateBuffer = buffers.Candidates.Buffer;
                batch.SetComputeIntParam(shader, CandidateCountId, workCount);
                batch.SetComputeBufferParam(shader, cullCandidates, CellsId, cellBuffer);
                batch.SetComputeBufferParam(shader, cullCandidates, SpeciesId, speciesBuffer);
                batch.SetComputeBufferParam(shader, cullCandidates, CandidateCellsId, candidateBuffer);
                batch.SetComputeBufferParam(shader, cullCandidates, CommandsId, buffers.Commands);
                batch.SetComputeBufferParam(shader, cullCandidates, ReservationsId, buffers.Reservations);
                batch.DispatchCompute(shader, cullCandidates, Groups(workCount), 1, 1);
                batch.SetComputeBufferParam(shader, buildOffsets, CommandsId, buffers.Commands);
                batch.SetComputeBufferParam(shader, buildOffsets, VisibleId, buffers.Visible);
                batch.DispatchCompute(shader, buildOffsets, 1, 1, 1);
                batch.SetComputeBufferParam(shader, writeCandidates, CellsId, cellBuffer);
                batch.SetComputeBufferParam(shader, writeCandidates, CandidateCellsId, candidateBuffer);
                batch.SetComputeBufferParam(shader, writeCandidates, ReservationsId, buffers.Reservations);
                batch.SetComputeBufferParam(shader, writeCandidates, VisibleId, buffers.Visible);
                batch.DispatchCompute(shader, writeCandidates, Groups(workCount), 1, 1);
            }
            Graphics.ExecuteCommandBuffer(batch);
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

        internal (int gpuCells, int rebuilds, double rebuildMs) GetCandidateStats(Camera camera)
        {
            if (cameras.TryGetValue(camera, out CameraBuffers buffers) && buffers.Candidates != null)
                return (buffers.Candidates.CheckedCells, buffers.Candidates.Rebuilds, buffers.Candidates.RebuildMilliseconds);
            return (cellCount, 0, 0);
        }

        private static int Groups(int count) => (count + ThreadsPerGroup - 1) / ThreadsPerGroup;

        public void Dispose()
        {
            foreach (CameraBuffers buffers in cameras.Values)
                buffers.Dispose();
            cameras.Clear();
            cullingCommands?.Release();
            candidateJobGeometry?.Dispose();
            cellBuffer?.Dispose();
            speciesBuffer?.Dispose();
            groupBuffer?.Dispose();
            hiZRadii?.Dispose();
            if (shader == null)
                return;
            if (Application.isPlaying)
                Object.Destroy(shader);
            else
                Object.DestroyImmediate(shader);
        }
    }
}
