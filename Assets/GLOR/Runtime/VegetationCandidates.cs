using System;
using System.Diagnostics;
using UnityEngine;

namespace Glor
{
    internal sealed class VegetationCandidates : IDisposable
    {
        private const float MinimumPadding = 6f;
        private const float MaximumPadding = 24f;
        internal const float BoundsTolerance = 0.01f;
        internal const float BlockReusePadding = 12f;
        internal const int CellsPerBlock = 64;
        internal const int SmallCellsPerBlock = 32;

        internal readonly struct Block
        {
            internal readonly Bounds Bounds;
            internal readonly float ViewDistance;
            internal readonly int Start;
            internal readonly int End;

            internal Block(Bounds bounds, float viewDistance, int start, int end)
            {
                Bounds = bounds;
                ViewDistance = viewDistance;
                Start = start;
                End = end;
            }
        }

        private struct CachedBlock
        {
            internal Vector3 Anchor;
            internal float Range;
            internal float Padding;
            internal int Count;
        }

        private readonly uint[] indices;
        private readonly uint[] cachedIndices;
        private readonly CachedBlock[] cachedBlocks;
        private readonly VegetationCandidateJobs jobs;
        private Vector3 anchor;
        private float padding = MinimumPadding;
        private float lastRange;
        private double lastBuild;
        private double lastRebuildMs;
        private Vector3 previousEye;
        private float movingAverage;
        private bool hasPreviousEye;

        internal GraphicsBuffer Buffer { get; }
        internal int Count { get; private set; }
        internal int Rebuilds { get; private set; }
        internal double RebuildMilliseconds { get; private set; }
        internal int CheckedCells { get; set; }

        internal VegetationCandidates(int cellCount, int cachedBlockCount, VegetationCandidateJobs.Geometry jobGeometry)
        {
            Buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, cellCount, sizeof(uint));
            try
            {
                if (jobGeometry != null)
                {
                    jobs = jobGeometry.CreateCameraCache();
                    return;
                }
                indices = new uint[cellCount];
                if (cachedBlockCount > 0)
                {
                    cachedBlocks = new CachedBlock[cachedBlockCount];
                    cachedIndices = new uint[cellCount];
                }
            }
            catch
            {
                Buffer.Dispose();
                throw;
            }
        }

        internal bool ShouldUseCandidates(Vector3 eye, float range, int cellCount)
        {
            float step = hasPreviousEye ? Vector3.Distance(previousEye, eye) : 0f;
            hasPreviousEye = true;
            previousEye = eye;
            movingAverage += 0.1f * (step - movingAverage);
            if (IsValid(eye, range))
                return Count < cellCount;

            // Start from the measured Time Ghost scale. The CPU sample adapts after each rebuild.
            const double gpuMsPerSkippedCell = 0.011 / 42755;
            double rebuildMs = Rebuilds == 0 ? 0.93 * cellCount / 42755 : lastRebuildMs;
            int skipped = Rebuilds == 0 ? cellCount : Math.Max(cellCount / 8, cellCount - Count);
            float predictedPadding = GetPadding(eye, range, Time.realtimeSinceStartupAsDouble);
            double framesBeforeRebuild = predictedPadding / Math.Max(step, movingAverage);
            return framesBeforeRebuild * skipped * gpuMsPerSkippedCell >= rebuildMs;
        }

        private bool IsValid(Vector3 eye, float range) =>
            Rebuilds > 0 && range == lastRange && (eye - anchor).sqrMagnitude <= padding * padding;

        private float GetPadding(Vector3 eye, float range, double now)
        {
            float movedSquared = (eye - anchor).sqrMagnitude;
            double elapsed = now - lastBuild;
            if (Rebuilds > 0 && range == lastRange && elapsed >= 0.25 && movedSquared <= 4f * padding * padding)
            {
                float unitsPerSecond = Mathf.Sqrt(movedSquared) / (float)elapsed;
                return Mathf.Clamp(unitsPerSecond * 0.5f, MinimumPadding, MaximumPadding);
            }
            return MinimumPadding;
        }

        internal static Bounds[] BuildBlockBounds(VegetationField.Cell[] cells, int groupSize = CellsPerBlock)
        {
            var blocks = BuildBlocks(cells, null, groupSize);
            var bounds = new Bounds[blocks.Length];
            for (int i = 0; i < bounds.Length; i++)
                bounds[i] = blocks[i].Bounds;
            return bounds;
        }

        internal static Bounds[] SelectSmallBlockBounds(VegetationField.Cell[] cells, Bounds[] large)
        {
            var small = BuildBlockBounds(cells, SmallCellsPerBlock);
            if (small.Length == large.Length)
                return small;

            var field = large[0];
            for (int i = 1; i < large.Length; i++)
                field.Encapsulate(large[i]);

            // Compare a set of 90-degree horizontal views spread over the field.
            // Each group test is charged as two cell tests to account for dispatch and synchronization.
            double largeWork = EstimatePlaneWork(large, CellsPerBlock, cells.Length, field);
            double smallWork = EstimatePlaneWork(small, SmallCellsPerBlock, cells.Length, field);
            return smallWork < largeWork ? small : null;
        }

        private static double EstimatePlaneWork(Bounds[] groups, int groupSize, int cells, Bounds field)
        {
            double work = 0;
            // Sample at most 512 groups for each view. This also keeps the unbaked load path bounded.
            int step = (groups.Length - 1) / 512 + 1;
            for (int x = -1; x <= 1; x++)
            for (int z = -1; z <= 1; z++)
            {
                var eye = field.center + new Vector3(x * field.extents.x, 0f, z * field.extents.z) * 0.65f;
                for (int azimuth = 0; azimuth < 8; azimuth++)
                {
                    float angle = azimuth * Mathf.PI * 0.25f;
                    var left = new Vector3(Mathf.Sin(angle + Mathf.PI * 0.25f), 0f, Mathf.Cos(angle + Mathf.PI * 0.25f));
                    var right = new Vector3(left.z * -1f, 0f, left.x);
                    for (int i = 0; i < groups.Length; i += step)
                    {
                        int weight = Math.Min(step, groups.Length - i);
                        work += 2.0 * weight;
                        var offset = groups[i].center - eye;
                        var extent = groups[i].extents;
                        if (Vector3.Dot(left, offset) + Mathf.Abs(left.x) * extent.x + Mathf.Abs(left.z) * extent.z >= 0f &&
                            Vector3.Dot(right, offset) + Mathf.Abs(right.x) * extent.x + Mathf.Abs(right.z) * extent.z >= 0f)
                            work += Math.Min((long)weight * groupSize, cells - i * groupSize);
                    }
                }
            }
            return work;
        }

        internal static Block[] BuildBlocks(VegetationField.Cell[] cells, float[] viewDistances, int groupSize = CellsPerBlock)
        {
            // Cells are already ordered by their Morton codes. Keep that order within and across blocks.
            var blocks = new Block[(cells.Length + groupSize - 1) / groupSize];
            for (int i = 0; i < blocks.Length; i++)
            {
                int start = i * groupSize;
                int end = Math.Min(start + groupSize, cells.Length);
                Vector3 min = cells[start].bounds.min;
                Vector3 max = cells[start].bounds.max;
                float viewDistance = 0f;
                for (int cellIndex = start; cellIndex < end; cellIndex++)
                {
                    ref readonly var cell = ref cells[cellIndex];
                    min = Vector3.Min(min, cell.bounds.min);
                    max = Vector3.Max(max, cell.bounds.max);
                    if (viewDistances != null)
                        viewDistance = Mathf.Max(viewDistance, viewDistances[cell.species]);
                }

                var bounds = new Bounds();
                bounds.SetMinMax(min, max);
                // Round the union outward, including when center and extents reconstruct large coordinates.
                Vector3 coordinateScale = Vector3.Max(Vector3.Max(max, -min), Vector3.one);
                bounds.Expand(coordinateScale * 0.000002f);
                blocks[i] = new Block(bounds, viewDistance, start, end);
            }
            return blocks;
        }

        internal void Update(Vector3 eye, float range, VegetationField.Cell[] cells, float[] viewDistances,
            bool useManagedBoundsDistance, Block[] blocks)
        {
            if (IsValid(eye, range))
                return;

            var timer = Stopwatch.StartNew();
            double now = Time.realtimeSinceStartupAsDouble;
            padding = GetPadding(eye, range, now);

            int count = 0;
            if (blocks != null && range > 0f)
            {
                for (int i = 0; i < blocks.Length; i++)
                {
                    ref readonly var block = ref blocks[i];
                    float expanded = block.ViewDistance * range + padding + BoundsTolerance;
                    if (block.Bounds.SqrDistance(eye) > expanded * expanded)
                        continue;
                    count = cachedBlocks == null
                        ? AppendCells(eye, range, cells, viewDistances, false, block.Start, block.End, padding, indices, count)
                        : AppendCachedBlock(i, block, eye, range, cells, viewDistances, count);
                }
            }
            else
            {
                count = AppendCells(eye, range, cells, viewDistances, useManagedBoundsDistance, 0, cells.Length,
                    padding, indices, count);
            }

            if (count > 0)
                Buffer.SetData(indices, 0, 0, count);
            Count = count;
            anchor = eye;
            lastBuild = now;
            lastRange = range;
            Rebuilds++;
            lastRebuildMs = timer.Elapsed.TotalMilliseconds;
            RebuildMilliseconds += lastRebuildMs;
        }

        internal bool UpdateFromJobs(Vector3 eye, float range)
        {
            if (!(range > 0f))
                return false;

            bool valid = IsValid(eye, range);
            if (!valid)
            {
                bool resultCoversEye = jobs.Covers(eye, range);
                long started = Stopwatch.GetTimestamp();
                if (jobs.TryComplete() && resultCoversEye)
                {
                    Count = jobs.Upload(Buffer);
                    anchor = jobs.Eye;
                    padding = jobs.Padding;
                    lastRange = range;
                    lastBuild = Time.realtimeSinceStartupAsDouble;
                    Rebuilds++;
                    lastRebuildMs = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
                    RebuildMilliseconds += lastRebuildMs;
                    valid = true;
                }
            }

            // Start the next list before movement exhausts the currently uploaded padding.
            if (!jobs.IsPending && (!valid || (eye - anchor).sqrMagnitude >= padding * padding * 0.25f))
                jobs.Schedule(eye, range, GetPadding(eye, range, Time.realtimeSinceStartupAsDouble));

            // The caller can cull all GPU cells while a candidate list is unavailable.
            return valid;
        }

        private int AppendCachedBlock(int blockIndex, in Block block, Vector3 eye, float range,
            VegetationField.Cell[] cells, float[] viewDistances, int count)
        {
            ref var cached = ref cachedBlocks[blockIndex];
            // The old list covers the new one if the remaining padding covers the anchor displacement.
            float remainingPadding = cached.Padding - padding;
            if (cached.Range != range || remainingPadding < 0f ||
                (eye - cached.Anchor).sqrMagnitude > remainingPadding * remainingPadding)
            {
                float cachePadding = padding + BlockReusePadding;
                int end = AppendCells(eye, range, cells, viewDistances, false, block.Start, block.End,
                    cachePadding, cachedIndices, block.Start);
                cached = new CachedBlock
                {
                    Anchor = eye,
                    Range = range,
                    Padding = cachePadding,
                    Count = end - block.Start
                };
            }

            Array.Copy(cachedIndices, block.Start, indices, count, cached.Count);
            return count + cached.Count;
        }

        private static int AppendCells(Vector3 eye, float range, VegetationField.Cell[] cells, float[] viewDistances,
            bool useManagedBoundsDistance, int start, int end, float candidatePadding, uint[] destination, int count)
        {
            for (int i = start; i < end; i++)
            {
                ref readonly var cell = ref cells[i];
                float limit = viewDistances[cell.species] * range;
                if (cell.count == 0 || limit <= 0f)
                    continue;

                // Distance from an AABB can drop by at most the camera's displacement.
                // The GPU still applies the exact distance, frustum, LOD and shadow tests.
                float expanded = limit + candidatePadding + BoundsTolerance;
                float squaredDistance = useManagedBoundsDistance
                    ? SquaredDistance(cell.bounds, eye) : cell.bounds.SqrDistance(eye);
                if (squaredDistance <= expanded * expanded)
                    destination[count++] = (uint)i;
            }

            return count;
        }

        // Keep the per-cell distance calculation in managed code during a rebuild.
        private static float SquaredDistance(Bounds bounds, Vector3 point)
        {
            Vector3 offset = point - bounds.center;
            Vector3 extents = bounds.extents;
            float x = Mathf.Max(Mathf.Abs(offset.x) - extents.x, 0f);
            float y = Mathf.Max(Mathf.Abs(offset.y) - extents.y, 0f);
            float z = Mathf.Max(Mathf.Abs(offset.z) - extents.z, 0f);
            return x * x + y * y + z * z;
        }

        public void Dispose()
        {
            jobs?.Dispose();
            Buffer.Dispose();
        }
    }
}
