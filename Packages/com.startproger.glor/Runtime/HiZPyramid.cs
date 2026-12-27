using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace Glor
{
    internal sealed class HiZPyramid : IDisposable
    {
        private const int Threads = 8;
        private static readonly int SourceDepthId = Shader.PropertyToID("_SourceDepth");
        private static readonly int PyramidId = Shader.PropertyToID("_HiZ");
        private static readonly int ReversedDepthId = Shader.PropertyToID("_ReversedDepth");
        private static readonly int InputId = Shader.PropertyToID("_HiZInput");
        private static readonly int OutputId = Shader.PropertyToID("_HiZOutput");

        private readonly ComputeShader shader;
        private readonly int fromDepth;
        private readonly int reduce;

        internal GraphicsBuffer Depths { get; }
        internal Vector2Int SourceSize { get; }

        internal HiZPyramid(ComputeShader shader, int width, int height)
        {
            if (width <= 0 || height <= 0)
                throw new ArgumentOutOfRangeException(width <= 0 ? nameof(width) : nameof(height));

            this.shader = shader != null ? shader : throw new ArgumentNullException(nameof(shader));
            SourceSize = new Vector2Int(width, height);
            fromDepth = shader.FindKernel("ReduceSourceDepth");
            reduce = shader.FindKernel("ReduceHiZLevel");

            int count = 0;
            var size = SourceSize;
            do
            {
                size = NextSize(size);
                count = checked(count + size.x * size.y);
            } while (size != Vector2Int.one);

            Depths = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, sizeof(float));
        }

        // The source is single-sample, non-linear device depth with this pyramid's width and height.
        internal void Record(CommandBuffer commands, RenderTargetIdentifier depth,
            RenderTextureSubElement sourceElement, bool reversedDepth)
        {
            commands.SetComputeTextureParam(shader, fromDepth, SourceDepthId, depth, 0, sourceElement);
            commands.SetComputeIntParam(shader, ReversedDepthId, reversedDepth ? 1 : 0);
            commands.SetComputeBufferParam(shader, fromDepth, PyramidId, Depths);
            commands.SetComputeBufferParam(shader, reduce, PyramidId, Depths);

            int inputOffset = 0;
            int outputOffset = 0;
            var input = SourceSize;
            int kernel = fromDepth;
            while (true)
            {
                var output = NextSize(input);
                commands.SetComputeIntParams(shader, InputId, input.x, input.y, inputOffset);
                commands.SetComputeIntParams(shader, OutputId, output.x, output.y, outputOffset);
                commands.DispatchCompute(shader, kernel, Groups(output.x), Groups(output.y), 1);
                if (output == Vector2Int.one)
                    return;

                inputOffset = outputOffset;
                outputOffset += output.x * output.y;
                input = output;
                kernel = reduce;
            }
        }

        private static int Groups(int size) => (size - 1) / Threads + 1;
        private static Vector2Int NextSize(Vector2Int size) =>
            new Vector2Int((size.x - 1) / 2 + 1, (size.y - 1) / 2 + 1);

        public void Dispose() => Depths.Dispose();
    }
}
