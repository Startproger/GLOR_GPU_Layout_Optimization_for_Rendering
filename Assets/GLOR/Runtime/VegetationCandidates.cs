using System;
using System.Diagnostics;
using UnityEngine;

namespace Glor
{
    internal sealed class VegetationCandidates : IDisposable
    {
        private const float MinimumPadding = 6f;
        private const float MaximumPadding = 24f;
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

        internal void Update(Vector3 eye, float range, VegetationField.Cell[] cells, float[] viewDistances, bool useManagedBoundsDistance)
        {
            if (IsValid(eye, range))
                return;

            var timer = Stopwatch.StartNew();
            double now = Time.realtimeSinceStartupAsDouble;
            padding = GetPadding(eye, range, now);

            int count = 0;
            for (int i = 0; i < cells.Length; i++)
            {
                ref readonly var cell = ref cells[i];
                float limit = viewDistances[cell.species] * range;
                if (cell.count == 0 || limit <= 0f)
                    continue;

                // Distance from an AABB can drop by at most the camera's displacement.
                // The GPU still applies the exact distance, frustum, LOD and shadow tests.
                float expanded = limit + padding + 0.01f;
                float squaredDistance = useManagedBoundsDistance
                    ? SquaredDistance(cell.bounds, eye) : cell.bounds.SqrDistance(eye);
                if (squaredDistance <= expanded * expanded)
                    indices[count++] = (uint)i;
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
