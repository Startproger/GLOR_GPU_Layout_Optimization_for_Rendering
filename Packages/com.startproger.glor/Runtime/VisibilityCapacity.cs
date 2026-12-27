using System;
using Unity.Collections;

namespace Glor
{
    internal static class VisibilityCapacity
    {
        // Bump when the tiers or capacity calculation change.
        internal const int TableRevision = 1;
        internal static readonly float[] Ranges = { 0.5f, 1f, 1.5f, 2f, 2.5f, 3f };
        private const double TileSize = 16;
        private const int MaxAxis = 512;

        internal static int[] CalculateTiers(VegetationField.Cell[] cells, float[] distances, int total)
        {
            var tiers = new int[Ranges.Length];
            int previous = 1;
            for (int i = 0; i < tiers.Length; i++)
            {
                previous = Math.Min(total, Math.Max(previous, Calculate(cells, distances, Ranges[i], total)));
                tiers[i] = previous;
            }
            return tiers;
        }

        internal static float EffectiveDistance(VegetationField.Species species) =>
            species.material == null ? 0f : species.viewDistance;

        internal static long FingerprintHeader(NativeArray<int> words, int headerLength)
        {
            // Only cell metadata and counts affect capacity. The instance records do not.
            unchecked
            {
                ulong fingerprint = 14695981039346656037UL;
                for (int i = 0; i < headerLength; i++)
                    fingerprint = (fingerprint ^ (uint)words[i]) * 1099511628211UL;
                return (long)fingerprint;
            }
        }

        internal static int Calculate(VegetationField.Cell[] cells, float[] distances, float range, int total)
        {
            if (!(range > 0) || float.IsInfinity(range))
                return total;

            var footprints = new (double minX, double maxX, double minZ, double maxZ, double radius)[cells.Length];
            int left = int.MaxValue, right = int.MinValue, bottom = int.MaxValue, top = int.MinValue;
            int everywhere = 0;
            for (int i = 0; i < cells.Length; i++)
            {
                var cell = cells[i];
                float radius = distances[cell.species] * range;
                if (radius <= 0 || cell.count == 0)
                    continue;
                var center = cell.bounds.center;
                var extents = cell.bounds.extents;
                double extent = Math.Max(Math.Abs(center.x) + extents.x, Math.Abs(center.z) + extents.z);
                if (!(extent <= 1e6) || !(radius <= 1024) || cell.count > 16_777_216)
                {
                    if (cell.count > 16_777_216)
                        return total;
                    everywhere += cell.count;
                    continue;
                }

                // Allow for rounding in the GPU's float AABB and squared-distance tests.
                double radiusWithMargin = radius + 0.01 + (extent + radius) * 2e-6;
                double minX = (double)center.x - extents.x, maxX = (double)center.x + extents.x;
                double minZ = (double)center.z - extents.z, maxZ = (double)center.z + extents.z;
                footprints[i] = (minX, maxX, minZ, maxZ, radiusWithMargin);
                left = Math.Min(left, Tile(minX - radiusWithMargin));
                right = Math.Max(right, Tile(maxX + radiusWithMargin));
                bottom = Math.Min(bottom, Tile(minZ - radiusWithMargin));
                top = Math.Max(top, Tile(maxZ + radiusWithMargin));
            }
            if (left > right)
                return Math.Max(1, everywhere);
            int width = right - left + 2, height = top - bottom + 1;
            if (width > MaxAxis || height > MaxAxis)
                return total;

            var differences = new int[width * height];
            for (int i = 0; i < cells.Length; i++)
            {
                var (minX, maxX, minZ, maxZ, radius) = footprints[i];
                if (radius == 0)
                    continue;
                int firstZ = Tile(minZ - radius), lastZ = Tile(maxZ + radius);
                for (int z = firstZ; z <= lastZ; z++)
                {
                    double gap = Math.Max(0, Math.Max(minZ - (z + 1) * TileSize, z * TileSize - maxZ));
                    double reach = Math.Sqrt(Math.Max(0, radius * radius - gap * gap));
                    int row = (z - bottom) * width;
                    differences[row + Tile(minX - reach) - left] += cells[i].count;
                    differences[row + Tile(maxX + reach) - left + 1] -= cells[i].count;
                }
            }

            // A tile includes every cell whose distance volume can touch it at any height.
            int peak = 0;
            for (int row = 0; row < differences.Length; row += width)
            {
                int count = 0;
                for (int x = 0; x < width; x++)
                    peak = Math.Max(peak, count += differences[row + x]);
            }
            return Math.Max(1, peak + everywhere);
        }

        private static int Tile(double coordinate) => (int)Math.Floor(coordinate / TileSize);
    }
}
