using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.PostProcessing
{
    /// <summary>
    /// Applies the Looga tonemap curve and color grading after URP post-processing.
    /// The pass copies the camera color and writes the graded result back to it. With local exposure, compute
    /// dispatches build a bilateral grid of the copy's log luminance first, and the tonemapper reads it.
    /// </summary>
    internal sealed class LoogaTonemapPass : ScriptableRenderPass
    {
        private const string LocalExposureKeyword = "_LOOGA_LOCAL_EXPOSURE";
        private const int LocalExposureTileSize = 32;
        private const int LocalExposureBins = 32;
        // The bins span this many stops on each side of middle gray after pre-exposure.
        private const float LocalExposureHalfRange = 12f;
        private const float MiddleGray = 0.18f;
        // The plain blur of local exposure spans half the screen width, as in Unreal Engine.
        private const float LocalExposureBlurWidth = 0.5f;
        private const GraphicsFormat GridFormat = GraphicsFormat.R32G32_SFloat;

        private static readonly int ModeId = Shader.PropertyToID("_TonemapMode");
        private static readonly int PreExposureId = Shader.PropertyToID("_PreExposure");
        private static readonly int PostExposureId = Shader.PropertyToID("_PostExposure");
        private static readonly int BlackPointId = Shader.PropertyToID("_BlackPoint");
        private static readonly int WhitePointId = Shader.PropertyToID("_WhitePoint");
        private static readonly int ContrastId = Shader.PropertyToID("_Contrast");
        private static readonly int SaturationId = Shader.PropertyToID("_Saturation");
        private static readonly int SigmoidCurveId = Shader.PropertyToID("_SigmoidCurve");
        private static readonly int ReinhardLimitId = Shader.PropertyToID("_ReinhardLimit");
        private static readonly int AgXLookId = Shader.PropertyToID("_AgXLook");

        private static readonly int LocalExposureGridId = Shader.PropertyToID("_LoogaLocalExposureGrid");
        private static readonly int LocalExposureBlurredId = Shader.PropertyToID("_LoogaLocalExposureBlurred");
        private static readonly int LocalExposureFrameMeanId = Shader.PropertyToID("_LoogaLocalExposureFrameMean");
        private static readonly int LocalExposureLuminanceId = Shader.PropertyToID("_LoogaLocalExposureLuminance");
        private static readonly int LocalExposureParamsId = Shader.PropertyToID("_LoogaLocalExposureParams");
        private static readonly int LocalExposureGridScaleId = Shader.PropertyToID("_LoogaLocalExposureGridScale");

        private static readonly int SourceId = Shader.PropertyToID("_Source");
        private static readonly int GridId = Shader.PropertyToID("_Grid");
        private static readonly int GridOutputId = Shader.PropertyToID("_GridOutput");
        private static readonly int TileMeansId = Shader.PropertyToID("_TileMeans");
        private static readonly int TileMeansOutputId = Shader.PropertyToID("_TileMeansOutput");
        private static readonly int BlurredOutputId = Shader.PropertyToID("_BlurredOutput");
        private static readonly int FrameMeanOutputId = Shader.PropertyToID("_FrameMeanOutput");
        private static readonly int SourceSizeId = Shader.PropertyToID("_SourceSize");
        private static readonly int GridSizeId = Shader.PropertyToID("_GridSize");
        private static readonly int LuminanceParamsId = Shader.PropertyToID("_LuminanceParams");
        private static readonly int BlurParamsId = Shader.PropertyToID("_BlurParams");

        private readonly ProfilingSampler _localExposureSampler = new("Looga Local Exposure");
        private Material _material;
        private LoogaPostProcessing _settings;
        private ComputeShader _localExposureCompute;

        public LoogaTonemapPass()
        {
            renderPassEvent = RenderPassEvent.AfterRenderingPostProcessing;
            requiresIntermediateTexture = true;
        }

        /// <param name="localExposureCompute">Null when compute shaders are unavailable. Local exposure is then off.</param>
        public void Setup(Material material, LoogaPostProcessing settings, ComputeShader localExposureCompute)
        {
            _material = material;
            _settings = settings;
            _localExposureCompute = localExposureCompute;
        }

        private sealed class PassData
        {
            public TextureHandle source;
            public Material material;
            public bool localExposure;
            public TextureHandle grid;
            public TextureHandle blurred;
            public TextureHandle frameMean;
        }

        private sealed class LocalExposurePassData
        {
            public ComputeShader compute;
            public TextureHandle source;
            public TextureHandle grid;
            public TextureHandle blurredGrid;
            public TextureHandle tileMeans;
            public TextureHandle blurred;
            public TextureHandle frameMean;
            public Vector4 sourceSize;
            public Vector3Int gridSize;
            public Vector4 luminanceParams;
            public Vector4 blurParams;
        }

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            if (_material == null || _settings == null) return;

            UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
            TextureHandle sourceTexture = resourceData.activeColorTexture;
            TextureDesc copyDesc = renderGraph.GetTextureDesc(sourceTexture);
            copyDesc.name = "Looga Tonemap Source Copy";
            copyDesc.clearBuffer = false;
            TextureHandle copyTexture = renderGraph.CreateTexture(copyDesc);

            float preExposure = Mathf.Pow(2.0f, _settings.preExposure.value);
            _material.SetInteger(ModeId, (int)_settings.tonemapMode.value);
            _material.SetFloat(PreExposureId, preExposure);
            _material.SetFloat(PostExposureId, Mathf.Pow(2.0f, _settings.postExposure.value));
            _material.SetFloat(BlackPointId, _settings.blackPoint.value);
            _material.SetFloat(WhitePointId, _settings.whitePoint.value);
            _material.SetFloat(ContrastId, _settings.contrast.value);
            _material.SetFloat(SaturationId, _settings.saturation.value);
            _material.SetFloat(SigmoidCurveId, _settings.sigmoidCurve.value);
            _material.SetFloat(ReinhardLimitId, _settings.reinhardLimit.value);
            _material.SetFloat(AgXLookId, (float)_settings.agxLook.value);

            using (IRasterRenderGraphBuilder builder =
                   renderGraph.AddRasterRenderPass("Looga Tonemap Copy", out PassData passData))
            {
                passData.source = sourceTexture;
                builder.UseTexture(sourceTexture, AccessFlags.Read);
                builder.SetRenderAttachment(copyTexture, 0, AccessFlags.Write);
                builder.SetRenderFunc((PassData data, RasterGraphContext context) =>
                {
                    Blitter.BlitTexture(context.cmd, data.source, new Vector4(1f, 1f, 0f, 0f), 0f, false);
                });
            }

            // Compute kernels load single texels, so multisampled color has no local exposure.
            bool localExposure = _localExposureCompute != null && _settings.IsLocalExposureActive() &&
                copyDesc.msaaSamples == MSAASamples.None;
            CoreUtils.SetKeyword(_material, LocalExposureKeyword, localExposure);
            TextureHandle grid = default;
            TextureHandle blurred = default;
            TextureHandle frameMean = default;
            if (localExposure)
                RecordLocalExposure(renderGraph, copyTexture, copyDesc, preExposure, out grid, out blurred, out frameMean);

            using (IRasterRenderGraphBuilder builder =
                   renderGraph.AddRasterRenderPass("Looga Tonemap Apply", out PassData passData))
            {
                passData.source = copyTexture;
                passData.material = _material;
                passData.localExposure = localExposure;
                passData.grid = grid;
                passData.blurred = blurred;
                passData.frameMean = frameMean;
                builder.UseTexture(copyTexture, AccessFlags.Read);
                if (localExposure)
                {
                    builder.UseTexture(grid, AccessFlags.Read);
                    builder.UseTexture(blurred, AccessFlags.Read);
                    builder.UseTexture(frameMean, AccessFlags.Read);
                }
                builder.SetRenderAttachment(sourceTexture, 0, AccessFlags.Write);
                builder.SetRenderFunc((PassData data, RasterGraphContext context) =>
                {
                    if (data.localExposure)
                    {
                        data.material.SetTexture(LocalExposureGridId, (RTHandle)data.grid);
                        data.material.SetTexture(LocalExposureBlurredId, (RTHandle)data.blurred);
                        data.material.SetTexture(LocalExposureFrameMeanId, (RTHandle)data.frameMean);
                    }
                    Blitter.BlitTexture(context.cmd, data.source, new Vector4(1f, 1f, 0f, 0f), data.material, 0);
                });
            }
        }

        private void RecordLocalExposure(RenderGraph renderGraph, TextureHandle source, TextureDesc sourceDesc,
            float preExposure, out TextureHandle blurredGrid, out TextureHandle blurred, out TextureHandle frameMean)
        {
            var gridSize = new Vector3Int(
                (sourceDesc.width + LocalExposureTileSize - 1) / LocalExposureTileSize,
                (sourceDesc.height + LocalExposureTileSize - 1) / LocalExposureTileSize,
                LocalExposureBins);
            float center = Mathf.Log(MiddleGray, 2f);

            // Material settings for the tonemapper's slice of the grid. Highlights and Shadows lower the contrast of
            // regions above and below the frame's mean, and Detail raises the contrast of detail around them.
            _material.SetVector(LocalExposureLuminanceId, new Vector4(center, 0f, LocalExposureHalfRange, LocalExposureBins));
            _material.SetVector(LocalExposureParamsId, new Vector4(
                1f - _settings.localExposureHighlights.value,
                1f - _settings.localExposureShadows.value,
                1f + _settings.localExposureDetail.value,
                _settings.localExposureSmoothness.value));
            _material.SetVector(LocalExposureGridScaleId, new Vector4(
                (float)sourceDesc.width / (gridSize.x * LocalExposureTileSize),
                (float)sourceDesc.height / (gridSize.y * LocalExposureTileSize), 0f, 0f));

            using (IComputeRenderGraphBuilder builder =
                   renderGraph.AddComputePass("Looga Local Exposure", out LocalExposurePassData passData,
                       _localExposureSampler))
            {
                passData.compute = _localExposureCompute;
                passData.source = source;
                passData.grid = CreateGrid(renderGraph, gridSize, "Looga Local Exposure Grid");
                passData.blurredGrid = CreateGrid(renderGraph, gridSize, "Looga Local Exposure Blurred Grid");
                passData.tileMeans = CreateTiles(renderGraph, gridSize, GraphicsFormat.R32G32_SFloat,
                    "Looga Local Exposure Tile Means");
                passData.blurred = CreateTiles(renderGraph, gridSize, GraphicsFormat.R32_SFloat,
                    "Looga Local Exposure Blurred Luminance");
                passData.frameMean = CreateTiles(renderGraph, new Vector3Int(1, 1, 1), GraphicsFormat.R32_SFloat,
                    "Looga Local Exposure Frame Mean");
                passData.sourceSize = new Vector4(sourceDesc.width, sourceDesc.height, 0f, 0f);
                passData.gridSize = gridSize;
                passData.luminanceParams = new Vector4(preExposure, center, LocalExposureHalfRange, 0f);
                // The radius is half the blur width, two sigmas wide.
                float radius = 0.5f * LocalExposureBlurWidth * gridSize.x;
                passData.blurParams = new Vector4(Mathf.Max(radius * 0.5f, 0.5f), Mathf.Ceil(radius), 0f, 0f);

                builder.UseTexture(source, AccessFlags.Read);
                builder.UseTexture(passData.grid, AccessFlags.ReadWrite);
                builder.UseTexture(passData.blurredGrid, AccessFlags.Write);
                builder.UseTexture(passData.tileMeans, AccessFlags.ReadWrite);
                builder.UseTexture(passData.blurred, AccessFlags.Write);
                builder.UseTexture(passData.frameMean, AccessFlags.Write);
                builder.SetRenderFunc((LocalExposurePassData data, ComputeGraphContext context) =>
                    DispatchLocalExposure(data, context.cmd));

                blurredGrid = passData.blurredGrid;
                blurred = passData.blurred;
                frameMean = passData.frameMean;
            }
        }

        private static void DispatchLocalExposure(LocalExposurePassData data, ComputeCommandBuffer cmd)
        {
            ComputeShader compute = data.compute;
            int build = compute.FindKernel("BuildGrid");
            int blurGrid = compute.FindKernel("BlurGrid");
            int blurLuminance = compute.FindKernel("BlurLuminance");
            int frameMean = compute.FindKernel("FrameMean");
            cmd.SetComputeVectorParam(compute, SourceSizeId, data.sourceSize);
            cmd.SetComputeVectorParam(compute, GridSizeId,
                new Vector4(data.gridSize.x, data.gridSize.y, data.gridSize.z, 0f));
            cmd.SetComputeVectorParam(compute, LuminanceParamsId, data.luminanceParams);
            cmd.SetComputeVectorParam(compute, BlurParamsId, data.blurParams);

            cmd.SetComputeTextureParam(compute, build, SourceId, data.source);
            cmd.SetComputeTextureParam(compute, build, GridOutputId, data.grid);
            cmd.SetComputeTextureParam(compute, build, TileMeansOutputId, data.tileMeans);
            cmd.DispatchCompute(compute, build, data.gridSize.x, data.gridSize.y, 1);

            cmd.SetComputeTextureParam(compute, blurGrid, GridId, data.grid);
            cmd.SetComputeTextureParam(compute, blurGrid, GridOutputId, data.blurredGrid);
            cmd.DispatchCompute(compute, blurGrid, (data.gridSize.x + 3) / 4, (data.gridSize.y + 3) / 4,
                (data.gridSize.z + 3) / 4);

            cmd.SetComputeTextureParam(compute, blurLuminance, TileMeansId, data.tileMeans);
            cmd.SetComputeTextureParam(compute, blurLuminance, BlurredOutputId, data.blurred);
            cmd.DispatchCompute(compute, blurLuminance, (data.gridSize.x + 7) / 8, (data.gridSize.y + 7) / 8, 1);

            cmd.SetComputeTextureParam(compute, frameMean, TileMeansId, data.tileMeans);
            cmd.SetComputeTextureParam(compute, frameMean, FrameMeanOutputId, data.frameMean);
            cmd.DispatchCompute(compute, frameMean, 1, 1, 1);
        }

        private static TextureHandle CreateGrid(RenderGraph renderGraph, Vector3Int size, string name)
        {
            return renderGraph.CreateTexture(new TextureDesc(size.x, size.y)
            {
                name = name,
                dimension = TextureDimension.Tex3D,
                slices = size.z,
                format = GridFormat,
                enableRandomWrite = true,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                clearBuffer = false
            });
        }

        private static TextureHandle CreateTiles(RenderGraph renderGraph, Vector3Int size, GraphicsFormat format,
            string name)
        {
            return renderGraph.CreateTexture(new TextureDesc(size.x, size.y)
            {
                name = name,
                format = format,
                enableRandomWrite = true,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                clearBuffer = false
            });
        }
    }
}
