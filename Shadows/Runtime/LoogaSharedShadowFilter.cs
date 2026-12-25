using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Shadows
{
    /// <summary>
    /// The shadow filter for a part of the pixels (LoogaSharedShadowFilter.compute). It lists the pixels that filter, filters them, and
    /// writes the shadow of all pixels into the filter target. The globals of the resolve must be set.
    /// </summary>
    internal sealed class LoogaSharedShadowFilter
    {
        private const string ShaderResource = "LoogaSharedShadowFilter";
        // A share group covers 16 x 16 pixels.
        private const int ShareGroupPixels = 16;

        private static readonly int ShareId = Shader.PropertyToID("_LoogaShare");
        private static readonly int ShareDepthId = Shader.PropertyToID("_LoogaShareDepth");
        private static readonly int PixelsId = Shader.PropertyToID("_LoogaSharedPixels");
        private static readonly int CountId = Shader.PropertyToID("_LoogaSharedCount");
        private static readonly int ArgumentsId = Shader.PropertyToID("_LoogaSharedArguments");
        private static readonly int FilteredId = Shader.PropertyToID("_LoogaFilteredShadow");
        private static readonly int PenumbraId = Shader.PropertyToID("_LoogaPenumbraTexture");
        private static readonly int PenumbraTexelSizeId = Shader.PropertyToID("_LoogaPenumbraTexture_TexelSize");
        private static readonly uint[] NoPixels = new uint[1];

        private readonly int[] _share = new int[4];
        private ComputeShader _shader;
        private int _shareKernel;
        private int _argumentsKernel;
        private int _filterKernel;
        private GraphicsBuffer _pixels;
        private GraphicsBuffer _count;
        private GraphicsBuffer _arguments;

        /// <summary>Loads the shader. False without support: the pixel pass then filters all pixels.</summary>
        public bool Prepare()
        {
            if (!SystemInfo.supportsComputeShaders || !SystemInfo.supportsIndirectArgumentsBuffer) return false;
            if (_shader == null)
            {
                _shader = Resources.Load<ComputeShader>(ShaderResource);
                if (_shader == null) return false;

                _shareKernel = _shader.FindKernel("LoogaShareShadows");
                _argumentsKernel = _shader.FindKernel("LoogaSharedShadowArguments");
                _filterKernel = _shader.FindKernel("LoogaFilterSharedShadows");
            }
            return _shader.IsSupported(_shareKernel) && _shader.IsSupported(_argumentsKernel) && _shader.IsSupported(_filterKernel);
        }

        /// <summary>
        /// target: the filter target with random write. penumbra: the half resolution blocker search. depth: the largest difference of
        /// the eye depth in one surface, relative to the depth.
        /// </summary>
        public void Record(CommandBuffer cmd, RTHandle target, RTHandle penumbra, int pixelsPerShadow, int frame, float depth)
        {
            RenderTexture texture = target.rt;
            int pixels = texture.width * texture.height;
            if (_pixels == null || _pixels.count < pixels)
            {
                _pixels?.Release();
                _pixels = new GraphicsBuffer(GraphicsBuffer.Target.Structured, pixels, sizeof(uint)) { name = "Looga Shared Shadow Pixels" };
            }
            _count ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, sizeof(uint)) { name = "Looga Shared Shadow Count" };
            if (_arguments == null)
            {
                _arguments = new GraphicsBuffer(GraphicsBuffer.Target.Structured | GraphicsBuffer.Target.IndirectArguments, 3, sizeof(uint))
                {
                    name = "Looga Shared Shadow Arguments"
                };
                _arguments.SetData(new uint[3]);
            }

            _share[0] = pixelsPerShadow;
            _share[1] = frame;
            cmd.SetBufferData(_count, NoPixels);
            cmd.SetComputeIntParams(_shader, ShareId, _share);
            cmd.SetComputeFloatParam(_shader, ShareDepthId, depth);
            cmd.SetComputeBufferParam(_shader, _shareKernel, PixelsId, _pixels);
            cmd.SetComputeBufferParam(_shader, _shareKernel, CountId, _count);
            cmd.SetComputeTextureParam(_shader, _shareKernel, FilteredId, target);
            cmd.DispatchCompute(_shader, _shareKernel, (texture.width + ShareGroupPixels - 1) / ShareGroupPixels,
                (texture.height + ShareGroupPixels - 1) / ShareGroupPixels, 1);

            cmd.SetComputeBufferParam(_shader, _argumentsKernel, CountId, _count);
            cmd.SetComputeBufferParam(_shader, _argumentsKernel, ArgumentsId, _arguments);
            cmd.DispatchCompute(_shader, _argumentsKernel, 1, 1, 1);

            RenderTexture source = penumbra.rt;
            cmd.SetComputeVectorParam(_shader, PenumbraTexelSizeId,
                new Vector4(1f / source.width, 1f / source.height, source.width, source.height));
            cmd.SetComputeTextureParam(_shader, _filterKernel, PenumbraId, penumbra);
            cmd.SetComputeTextureParam(_shader, _filterKernel, FilteredId, target);
            cmd.SetComputeBufferParam(_shader, _filterKernel, PixelsId, _pixels);
            cmd.SetComputeBufferParam(_shader, _filterKernel, CountId, _count);
            cmd.DispatchCompute(_shader, _filterKernel, _arguments, 0);
        }

        public void Dispose()
        {
            _pixels?.Release();
            _count?.Release();
            _arguments?.Release();
            _pixels = null;
            _count = null;
            _arguments = null;
        }
    }
}
