using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Shadows
{
    /// <summary>
    /// The bilateral denoise of the shadow resolve in compute (LoogaShadowDenoise.hlsl). One dispatch gives the result of the
    /// horizontal and the vertical denoise pass. The globals of the resolve must be set, and the targets need random write.
    /// </summary>
    internal sealed class LoogaShadowDenoise
    {
        private const string ShaderResource = "LoogaShadowDenoise";
        // The kernel with samples two pixels apart needs a wider tile border, so it has its own shader.
        private const string WideShaderResource = "LoogaShadowDenoiseWide";
        private const int TilePixels = 16;

        private static readonly int SourceId = Shader.PropertyToID("_LoogaDenoiseSource");
        private static readonly int FineTargetId = Shader.PropertyToID("_LoogaDenoiseFineTarget");
        private static readonly int BlockerTargetId = Shader.PropertyToID("_LoogaDenoiseBlockerTarget");
        private static readonly int SizeId = Shader.PropertyToID("_LoogaDenoiseSize");

        private ComputeShader _shader;
        private ComputeShader _wideShader;
        private int _fineKernel;
        private int _blockerKernel;
        private int _wideBlockerKernel;

        /// <summary>Loads the shaders. False without support: the pixel passes then denoise.</summary>
        public bool Prepare()
        {
            if (!SystemInfo.supportsComputeShaders) return false;
            if (_shader == null || _wideShader == null)
            {
                _shader = Resources.Load<ComputeShader>(ShaderResource);
                _wideShader = Resources.Load<ComputeShader>(WideShaderResource);
                if (_shader == null || _wideShader == null) return false;

                _fineKernel = _shader.FindKernel("LoogaDenoiseFineShadows");
                _blockerKernel = _shader.FindKernel("LoogaDenoiseBlockers");
                _wideBlockerKernel = _wideShader.FindKernel("LoogaDenoiseWideBlockers");
            }
            return _shader.IsSupported(_fineKernel) && _shader.IsSupported(_blockerKernel) &&
                _wideShader.IsSupported(_wideBlockerKernel);
        }

        /// <summary>
        /// The denoise of the half resolution blocker search: one pixel apart, then two pixels apart. The result is in blockers
        /// again. scratch: a texture of the same size.
        /// </summary>
        public void RecordBlockers(CommandBuffer cmd, RTHandle blockers, RTHandle scratch)
        {
            Dispatch(cmd, _shader, _blockerKernel, BlockerTargetId, blockers, scratch);
            Dispatch(cmd, _wideShader, _wideBlockerKernel, BlockerTargetId, scratch, blockers);
        }

        /// <summary>The denoise of the full resolution filter result (the mean of each 4 x 4 pixel tile).</summary>
        public void RecordFine(CommandBuffer cmd, RTHandle source, RTHandle target)
        {
            Dispatch(cmd, _shader, _fineKernel, FineTargetId, source, target);
        }

        private static void Dispatch(CommandBuffer cmd, ComputeShader shader, int kernel, int targetId, RTHandle source,
            RTHandle target)
        {
            RenderTexture texture = source.rt;
            cmd.SetComputeVectorParam(shader, SizeId,
                new Vector4(texture.width, texture.height, 1f / texture.width, 1f / texture.height));
            cmd.SetComputeTextureParam(shader, kernel, SourceId, source);
            cmd.SetComputeTextureParam(shader, kernel, targetId, target);
            cmd.DispatchCompute(shader, kernel, (texture.width + TilePixels - 1) / TilePixels,
                (texture.height + TilePixels - 1) / TilePixels, 1);
        }
    }
}
