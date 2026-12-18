using System;
using System.Diagnostics;
using UnityEngine;

namespace Glor
{
    internal sealed class VegetationCandidates : IDisposable
    {
        private const float MinimumPadding = 6f;
        private const float MaximumPadding = 24f;
        private const float BoundsTolerance = 0.01f;
        private const int CellsPerBlock = 64;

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

        private readonly uint[] indices;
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

        internal VegetationCandidates(int cellCount)
        {
            indices = new uint[cellCount];
            Buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, cellCount, sizeof(uint));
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

        internal static Block[] BuildBlocks(VegetationField.Cell[] cells, float[] viewDistances)
        {
            // Cells are already ordered by their Morton codes. Keep that order within and across blocks.
            var blocks = new Block[(cells.Length + CellsPerBlock - 1) / CellsPerBlock];
            for (int i = 0; i < blocks.Length; i++)
            {
                int start = i * CellsPerBlock;
                int end = Math.Min(start + CellsPerBlock, cells.Length);
                Vector3 min = cells[start].bounds.min;
                Vector3 max = cells[start].bounds.max;
                float viewDistance = 0f;
                for (int cellIndex = start; cellIndex < end; cellIndex++)
                {
                    ref readonly var cell = ref cells[cellIndex];
                    min = Vector3.Min(min, cell.bounds.min);
                    max = Vector3.Max(max, cell.bounds.max);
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
                foreach (ref readonly var block in blocks.AsSpan())
                {
                    float expanded = block.ViewDistance * range + padding + BoundsTolerance;
                    if (block.Bounds.SqrDistance(eye) > expanded * expanded)
                        continue;
                    count = AppendCells(eye, range, cells, viewDistances, false, block.Start, block.End, count);
                }
            }
            else
            {
                count = AppendCells(eye, range, cells, viewDistances, useManagedBoundsDistance, 0, cells.Length, count);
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

        private int AppendCells(Vector3 eye, float range, VegetationField.Cell[] cells, float[] viewDistances,
            bool useManagedBoundsDistance, int start, int end, int count)
        {
            for (int i = start; i < end; i++)
            {
                ref readonly var cell = ref cells[i];
                float limit = viewDistances[cell.species] * range;
                if (cell.count == 0 || limit <= 0f)
                    continue;

                // Distance from an AABB can drop by at most the camera's displacement.
                // The GPU still applies the exact distance, frustum, LOD and shadow tests.
                float expanded = limit + padding + BoundsTolerance;
                float squaredDistance = useManagedBoundsDistance
                    ? SquaredDistance(cell.bounds, eye) : cell.bounds.SqrDistance(eye);
                if (squaredDistance <= expanded * expanded)
                    indices[count++] = (uint)i;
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

        public void Dispose() => Buffer.Dispose();
    }
}
