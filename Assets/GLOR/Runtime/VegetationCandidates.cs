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

        internal GraphicsBuffer Buffer { get; }
        internal int Count { get; private set; }
        internal int Rebuilds { get; private set; }
        internal double RebuildMilliseconds { get; private set; }

        internal VegetationCandidates(int cellCount)
        {
            indices = new uint[cellCount];
            Buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, cellCount, sizeof(uint));
        }

        internal void Update(Vector3 eye, float range, VegetationField.Cell[] cells, float[] viewDistances)
        {
            float movedSquared = (eye - anchor).sqrMagnitude;
            if (Rebuilds > 0 && range == lastRange && movedSquared <= padding * padding)
                return;

            var timer = Stopwatch.StartNew();
            double now = Time.realtimeSinceStartupAsDouble;
            double elapsed = now - lastBuild;
            if (Rebuilds > 0 && range == lastRange && elapsed >= 0.25 && movedSquared <= 4f * padding * padding)
            {
                float unitsPerSecond = Mathf.Sqrt(movedSquared) / (float)elapsed;
                padding = Mathf.Clamp(unitsPerSecond * 0.5f, MinimumPadding, MaximumPadding);
            }
            else
                padding = MinimumPadding;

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
                if (cell.bounds.SqrDistance(eye) <= expanded * expanded)
                    indices[count++] = (uint)i;
            }

            if (count > 0)
                Buffer.SetData(indices, 0, 0, count);
            Count = count;
            anchor = eye;
            lastBuild = now;
            lastRange = range;
            Rebuilds++;
            RebuildMilliseconds += timer.Elapsed.TotalMilliseconds;
        }

        public void Dispose() => Buffer.Dispose();
    }
}
