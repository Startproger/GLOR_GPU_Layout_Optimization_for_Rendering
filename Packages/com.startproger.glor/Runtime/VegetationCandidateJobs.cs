using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Glor
{
    internal sealed class VegetationCandidateJobs : IDisposable
    {
        private struct DistanceBounds
        {
            internal float3 Center;
            internal float3 Extents;
            internal float ViewDistance;

            internal DistanceBounds(Bounds bounds, float viewDistance)
            {
                Center = bounds.center;
                Extents = bounds.extents;
                ViewDistance = viewDistance;
            }

            internal float DistanceSquared(float3 point)
            {
                float3 distance = math.max(math.abs(point - Center) - Extents, 0f);
                return math.lengthsq(distance);
            }
        }

        private struct Block
        {
            internal DistanceBounds Bounds;
            internal int Start, End;
        }

        internal sealed class Geometry : IDisposable
        {
            private NativeArray<DistanceBounds> cells;
            private NativeArray<Block> blocks;

            internal Geometry(VegetationField.Cell[] source, float[] viewDistances, VegetationCandidates.Block[] sourceBlocks)
            {
                try
                {
                    cells = new NativeArray<DistanceBounds>(source.Length, Allocator.Persistent);
                    for (int i = 0; i < source.Length; i++)
                    {
                        ref readonly var cell = ref source[i];
                        cells[i] = new DistanceBounds(cell.bounds, cell.count == 0 ? 0f : viewDistances[cell.species]);
                    }
                    blocks = new NativeArray<Block>(sourceBlocks.Length, Allocator.Persistent);
                    for (int i = 0; i < sourceBlocks.Length; i++)
                    {
                        ref readonly var block = ref sourceBlocks[i];
                        blocks[i] = new Block
                        {
                            Bounds = new DistanceBounds(block.Bounds, block.ViewDistance),
                            Start = block.Start,
                            End = block.End
                        };
                    }
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            internal VegetationCandidateJobs CreateCameraCache() => new VegetationCandidateJobs(cells, blocks);

            public void Dispose()
            {
                if (blocks.IsCreated) blocks.Dispose();
                if (cells.IsCreated) cells.Dispose();
            }
        }

        private struct CachedBlock
        {
            internal float3 Eye;
            internal float Range;
            internal float Padding;
            internal int Count;
        }

        [BurstCompile]
        private struct BuildCandidatesJob : IJob
        {
            [ReadOnly] internal NativeArray<DistanceBounds> Cells;
            [ReadOnly] internal NativeArray<Block> Blocks;
            internal NativeArray<CachedBlock> CachedBlocks;
            internal NativeArray<uint> CachedIndices;
            [WriteOnly] internal NativeArray<uint> Indices;
            [WriteOnly] internal NativeArray<int> ResultCount;
            internal float3 Eye;
            internal float Range;
            internal float Padding;

            public void Execute()
            {
                int count = 0;
                for (int i = 0; i < Blocks.Length; i++)
                {
                    var block = Blocks[i];
                    float expanded = block.Bounds.ViewDistance * Range + Padding + VegetationCandidates.BoundsTolerance;
                    if (block.Bounds.DistanceSquared(Eye) > expanded * expanded)
                        continue;

                    var cached = CachedBlocks[i];
                    float remainingPadding = cached.Padding - Padding;
                    if (cached.Range != Range || remainingPadding < 0f ||
                        math.distancesq(Eye, cached.Eye) > remainingPadding * remainingPadding)
                    {
                        float cachePadding = Padding + VegetationCandidates.BlockReusePadding;
                        int end = block.Start;
                        for (int cellIndex = block.Start; cellIndex < block.End; cellIndex++)
                        {
                            var cell = Cells[cellIndex];
                            float limit = cell.ViewDistance * Range;
                            if (limit <= 0f)
                                continue;
                            float cellExpanded = limit + cachePadding + VegetationCandidates.BoundsTolerance;
                            if (cell.DistanceSquared(Eye) <= cellExpanded * cellExpanded)
                                CachedIndices[end++] = (uint)cellIndex;
                        }
                        cached = new CachedBlock { Eye = Eye, Range = Range, Padding = cachePadding, Count = end - block.Start };
                        CachedBlocks[i] = cached;
                    }
                    NativeArray<uint>.Copy(CachedIndices, block.Start, Indices, count, cached.Count);
                    count += cached.Count;
                }
                ResultCount[0] = count;
            }
        }

        private BuildCandidatesJob job;
        private JobHandle handle;
        private bool scheduled;

        private VegetationCandidateJobs(NativeArray<DistanceBounds> cells, NativeArray<Block> blocks)
        {
            job.Cells = cells;
            job.Blocks = blocks;
            try
            {
                job.CachedBlocks = new NativeArray<CachedBlock>(blocks.Length, Allocator.Persistent);
                job.CachedIndices = new NativeArray<uint>(cells.Length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                job.Indices = new NativeArray<uint>(cells.Length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                job.ResultCount = new NativeArray<int>(1, Allocator.Persistent);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal bool Covers(Vector3 eye, float range) =>
            scheduled && range == job.Range && math.distancesq(eye, job.Eye) <= job.Padding * job.Padding;

        internal bool TryComplete()
        {
            if (!scheduled || !handle.IsCompleted)
                return false;
            handle.Complete();
            scheduled = false;
            return true;
        }

        internal int Upload(GraphicsBuffer buffer)
        {
            int count = job.ResultCount[0];
            if (count > 0)
                buffer.SetData(job.Indices, 0, 0, count);
            return count;
        }

        internal bool IsPending => scheduled;
        internal Vector3 Eye => job.Eye;
        internal float Padding => job.Padding;

        internal void Schedule(Vector3 eye, float range, float padding)
        {
            job.Eye = eye;
            job.Range = range;
            job.Padding = padding;
            handle = job.Schedule();
            scheduled = true;
            JobHandle.ScheduleBatchedJobs();
        }

        public void Dispose()
        {
            if (scheduled)
                handle.Complete();
            if (job.ResultCount.IsCreated) job.ResultCount.Dispose();
            if (job.Indices.IsCreated) job.Indices.Dispose();
            if (job.CachedIndices.IsCreated) job.CachedIndices.Dispose();
            if (job.CachedBlocks.IsCreated) job.CachedBlocks.Dispose();
        }
    }
}
