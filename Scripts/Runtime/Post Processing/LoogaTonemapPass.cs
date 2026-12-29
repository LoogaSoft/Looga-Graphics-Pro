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
    /// The bloom composite (LoogaBloomPass) normally applies the exposure before URP post-processing; when it did not
    /// (LoogaExposureData.applied), this pass applies it. When LoogaCombinedPost turned URP post-processing off, this pass also adds the
    /// bloom (LoogaBloomData), the vignette of the URP volume and the dithering.
    /// </summary>
    internal sealed class LoogaTonemapPass : ScriptableRenderPass
    {
        private const string LocalExposureKeyword = "_LOOGA_LOCAL_EXPOSURE";
        private const string BloomKeyword = "_LOOGA_BLOOM";
        private const int LocalExposureTileSize = 32;
        private const int LocalExposureBins = 32;
        // The bins span this many stops on each side of middle gray after the exposure.
        private const float LocalExposureHalfRange = 12f;
        private const float MiddleGray = 0.18f;
        // The plain blur of local exposure spans half the screen width, as in Unreal Engine.
        private const float LocalExposureBlurWidth = 0.5f;
        private const GraphicsFormat GridFormat = GraphicsFormat.R32G32_SFloat;

        private static readonly int ModeId = Shader.PropertyToID("_TonemapMode");
        private static readonly int ExposurePendingId = Shader.PropertyToID("_LoogaExposurePending");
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
        private static readonly int LocalExposureLuminanceId = Shader.PropertyToID("_LoogaLocalExposureLuminance");
        private static readonly int LocalExposureParamsId = Shader.PropertyToID("_LoogaLocalExposureParams");
        private static readonly int LocalExposureGridScaleId = Shader.PropertyToID("_LoogaLocalExposureGridScale");
        private static readonly int LocalExposureThresholdsId = Shader.PropertyToID("_LoogaLocalExposureThresholds");

        private static readonly int BloomTextureId = Shader.PropertyToID("_LoogaBloomTexture");
        private static readonly int BloomTintId = Shader.PropertyToID("_LoogaBloomTint");
        private static readonly int LensDirtTextureId = Shader.PropertyToID("_LoogaLensDirtTexture");
        private static readonly int LensDirtScaleOffsetId = Shader.PropertyToID("_LoogaLensDirtScaleOffset");
        private static readonly int VignetteColorId = Shader.PropertyToID("_LoogaVignetteColor");
        private static readonly int VignetteId = Shader.PropertyToID("_LoogaVignette");
        private static readonly int DitherId = Shader.PropertyToID("_LoogaDither");

        private static readonly int SourceId = Shader.PropertyToID("_Source");
        private static readonly int BloomId = Shader.PropertyToID("_Bloom");
        private static readonly int GridId = Shader.PropertyToID("_Grid");
        private static readonly int GridOutputId = Shader.PropertyToID("_GridOutput");
        private static readonly int TileMeansId = Shader.PropertyToID("_TileMeans");
        private static readonly int TileMeansOutputId = Shader.PropertyToID("_TileMeansOutput");
        private static readonly int BlurredOutputId = Shader.PropertyToID("_BlurredOutput");
        private static readonly int SourceSizeId = Shader.PropertyToID("_SourceSize");
        private static readonly int GridSizeId = Shader.PropertyToID("_GridSize");
        private static readonly int LuminanceParamsId = Shader.PropertyToID("_LuminanceParams");
        private static readonly int BlurParamsId = Shader.PropertyToID("_BlurParams");

        private readonly ProfilingSampler _localExposureSampler = new("Looga Local Exposure");
        private Material _material;
        private LoogaPostProcessing _settings;
        private ComputeShader _localExposureCompute;
        private bool _combined;

        public LoogaTonemapPass()
        {
            renderPassEvent = RenderPassEvent.AfterRenderingPostProcessing;
            requiresIntermediateTexture = true;
        }

        /// <param name="localExposureCompute">Null when compute shaders are unavailable. Local exposure is then off.</param>
        /// <param name="combined">True: URP draws no post-processing for this camera (LoogaCombinedPost).</param>
        public void Setup(Material material, LoogaPostProcessing settings, ComputeShader localExposureCompute, bool combined)
        {
            _combined = combined;
            _material = material;
            _settings = settings;
            _localExposureCompute = localExposureCompute;
        }

        private sealed class PassData
        {
            public TextureHandle source;
            public TextureHandle destination;
            public Material material;
            public BufferHandle exposure;
            public TextureHandle bloom;
            public bool localExposure;
            public TextureHandle grid;
            public TextureHandle blurred;
        }

        private sealed class LocalExposurePassData
        {
            public ComputeShader compute;
            public TextureHandle source;
            // The bloom to add to the source, or a null handle.
            public TextureHandle bloom;
            public TextureHandle grid;
            public TextureHandle blurredGrid;
            public TextureHandle tileMeans;
            public TextureHandle tileRows;
            public TextureHandle blurred;
            public BufferHandle exposure;
            public Vector4 sourceSize;
            public Vector3Int gridSize;
            public Vector4 luminanceParams;
            public Vector4 blurParams;
        }

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            // LoogaExposurePass runs first for every camera that this pass runs for.
            if (_material == null || _settings == null || !frameData.Contains<LoogaExposureData>()) return;

            LoogaExposureData exposureData = frameData.Get<LoogaExposureData>();
            BufferHandle exposure = exposureData.exposure;
            float pending = exposureData.applied ? 0f : 1f;
            _material.SetFloat(ExposurePendingId, pending);
            UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
            TextureHandle sourceTexture = resourceData.activeColorTexture;
            TextureDesc copyDesc = renderGraph.GetTextureDesc(sourceTexture);
            // The apply writes the back buffer when it can. Otherwise it writes a new texture that becomes the camera color (no
            // full-screen copy, 0.09 ms at 4K). Only a back buffer source cannot be replaced: then the source is copied first and
            // the apply writes it back.
            bool direct = CanWriteBackBuffer(renderGraph, resourceData, frameData.Get<UniversalCameraData>(), copyDesc);
            bool swap = !direct && !resourceData.isActiveTargetBackBuffer;
            copyDesc.name = swap ? "Looga Tonemap Target" : "Looga Tonemap Source Copy";
            copyDesc.clearBuffer = false;
            TextureHandle copyTexture = direct ? resourceData.backBufferColor : renderGraph.CreateTexture(copyDesc);
            TextureHandle readTexture = direct || swap ? sourceTexture : copyTexture;
            TextureHandle writeTexture = direct || swap ? copyTexture : sourceTexture;

            _material.SetInteger(ModeId, (int)_settings.tonemapMode.value);
            _material.SetFloat(PostExposureId, Mathf.Pow(2.0f, _settings.postExposure.value));
            _material.SetFloat(BlackPointId, _settings.blackPoint.value);
            _material.SetFloat(WhitePointId, _settings.whitePoint.value);
            _material.SetFloat(ContrastId, _settings.contrast.value);
            _material.SetFloat(SaturationId, _settings.saturation.value);
            _material.SetFloat(SigmoidCurveId, _settings.sigmoidCurve.value);
            _material.SetFloat(ReinhardLimitId, _settings.reinhardLimit.value);
            _material.SetFloat(AgXLookId, (float)_settings.agxLook.value);

            LoogaBloomData bloomData = _combined && frameData.Contains<LoogaBloomData>() ? frameData.Get<LoogaBloomData>() : null;
            CoreUtils.SetKeyword(_material, BloomKeyword, bloomData != null);
            if (bloomData != null)
            {
                _material.SetVector(BloomTintId, bloomData.Tint);
                _material.SetTexture(LensDirtTextureId, bloomData.LensDirt);
                _material.SetVector(LensDirtScaleOffsetId, bloomData.LensDirtScaleOffset);
            }
            SetLensEffects(frameData.Get<UniversalCameraData>());

            if (!direct && !swap)
            {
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
            }

            // Compute kernels load single texels, so multisampled color has no local exposure.
            bool localExposure = _localExposureCompute != null && _settings.IsLocalExposureActive() &&
                copyDesc.msaaSamples == MSAASamples.None;
            CoreUtils.SetKeyword(_material, LocalExposureKeyword, localExposure);
            TextureHandle grid = default;
            TextureHandle blurred = default;
            if (localExposure)
            {
                RecordLocalExposure(renderGraph, readTexture,
                    bloomData != null ? bloomData.Bloom : TextureHandle.nullHandle, copyDesc, exposure, pending, out grid, out blurred);
            }

            using (IRasterRenderGraphBuilder builder =
                   renderGraph.AddRasterRenderPass("Looga Tonemap Apply", out PassData passData))
            {
                passData.source = readTexture;
                passData.destination = writeTexture;
                passData.material = _material;
                passData.exposure = exposure;
                passData.bloom = bloomData != null ? bloomData.Bloom : TextureHandle.nullHandle;
                passData.localExposure = localExposure;
                passData.grid = grid;
                passData.blurred = blurred;
                builder.UseTexture(readTexture, AccessFlags.Read);
                builder.UseBuffer(exposure, AccessFlags.Read);
                if (bloomData != null) builder.UseTexture(passData.bloom, AccessFlags.Read);
                if (localExposure)
                {
                    builder.UseTexture(grid, AccessFlags.Read);
                    builder.UseTexture(blurred, AccessFlags.Read);
                }
                builder.SetRenderAttachment(writeTexture, 0, direct ? AccessFlags.WriteAll : AccessFlags.Write);
                builder.SetRenderFunc((PassData data, RasterGraphContext context) =>
                {
                    data.material.SetBuffer(LoogaBloomKernels.ExposureId, (GraphicsBuffer)data.exposure);
                    if (data.bloom.IsValid()) data.material.SetTexture(BloomTextureId, (RTHandle)data.bloom);
                    if (data.localExposure)
                    {
                        data.material.SetTexture(LocalExposureGridId, (RTHandle)data.grid);
                        data.material.SetTexture(LocalExposureBlurredId, (RTHandle)data.blurred);
                    }
                    Blitter.BlitTexture(context.cmd, data.source, GetScaleBias(context, data), data.material, 0);
                });
            }

            // URP then draws the user interface on the back buffer and records no final blit.
            if (direct) resourceData.SwitchActiveTexturesToBackbuffer();
            else if (swap) resourceData.cameraColor = writeTexture;
        }

        // The conditions under which the final blit of URP only copies the picture. No later pass may need the camera color.
        private static bool CanWriteBackBuffer(RenderGraph renderGraph, UniversalResourceData resourceData,
            UniversalCameraData cameraData, TextureDesc source)
        {
#if UNITY_6000_7_OR_NEWER
            if (!LoogaCombinedPost.WritesToScreen || resourceData.isActiveTargetBackBuffer || cameraData.cameraType != CameraType.Game ||
                cameraData.renderType != CameraRenderType.Base || !cameraData.resolveFinalTarget || !cameraData.isDefaultViewport ||
                cameraData.xr.enabled || cameraData.isHDROutputActive || cameraData.captureActions != null ||
                HasFinalPass(cameraData) ||
                cameraData.targetTexture == null && Display.main.requiresSrgbBlitToBackbuffer ||
                UniversalRenderPipelineDebugDisplaySettings.Instance.AreAnySettingsActive)
            {
                return false;
            }
            RenderTargetInfo target = renderGraph.GetRenderTargetInfo(resourceData.backBufferColor);
            return target.msaaSamples == 1 && target.width == source.width && target.height == source.height;
#else
            return false;
#endif
        }

        // URP records its final pass after this one, from the camera color: for FXAA, and for the sharpening of its TAA. With an
        // upscaler that sharpens itself (FSR 3) the pass still runs, for the dithering.
        private static bool HasFinalPass(UniversalCameraData cameraData)
        {
            return cameraData.antialiasing == AntialiasingMode.FastApproximateAntialiasing ||
                cameraData.antialiasing == AntialiasingMode.TemporalAntiAliasing &&
                cameraData.camera.TryGetComponent(out UniversalAdditionalCameraData data) &&
                data.taaSettings.contrastAdaptiveSharpening > 0f;
        }

        // The back buffer can be upside down.
        private static Vector4 GetScaleBias(RasterGraphContext context, PassData data)
        {
#if UNITY_6000_7_OR_NEWER
            if (context.GetTextureUVOrigin(data.source) != context.GetTextureUVOrigin(data.destination)) return new Vector4(1f, -1f, 0f, 1f);
#endif
            return new Vector4(1f, 1f, 0f, 0f);
        }

        // The vignette and the dithering of URP, which does not draw them for a combined camera. The vignette has the values and the
        // curve of URP. Otherwise both do nothing here.
        private void SetLensEffects(UniversalCameraData cameraData)
        {
            Vector4 color = Vector4.zero;
            Vector4 shape = Vector4.zero;
            Vignette vignette = _combined ? VolumeManager.instance.stack.GetComponent<Vignette>() : null;
            if (vignette != null && vignette.IsActive())
            {
                color = vignette.color.value;
                color.w = vignette.rounded.value
                    ? cameraData.cameraTargetDescriptor.width / (float)cameraData.cameraTargetDescriptor.height
                    : 1f;
                Vector2 center = vignette.center.value;
                shape = new Vector4(center.x, center.y, vignette.intensity.value * 3f, vignette.smoothness.value * 5f);
            }
            _material.SetVector(VignetteColorId, color);
            _material.SetVector(VignetteId, shape);
            // The number of a new noise pattern in each frame, 0 = no dithering.
            _material.SetFloat(DitherId, _combined && cameraData.isDitheringEnabled ? Time.renderedFrameCount % 64 + 1 : 0f);
        }

        // bloom: a bloom that the source does not have yet, or a null handle.
        private void RecordLocalExposure(RenderGraph renderGraph, TextureHandle source, TextureHandle bloom, TextureDesc sourceDesc,
            BufferHandle exposure, float pending, out TextureHandle blurredGrid, out TextureHandle blurred)
        {
            var gridSize = new Vector3Int(
                (sourceDesc.width + LocalExposureTileSize - 1) / LocalExposureTileSize,
                (sourceDesc.height + LocalExposureTileSize - 1) / LocalExposureTileSize,
                LocalExposureBins);
            float center = Mathf.Log(MiddleGray, 2f);

            // Material settings for the tonemapper's slice of the grid. Highlights and Shadows lower the contrast of
            // regions above and below middle gray, and Detail raises the contrast of detail around them. The pivot is
            // Unreal's: middle gray x the eye adaptation compensation x 2^Middle Gray Bias (y, log2 without the
            // compensation, which the tonemapper reads from the exposure buffer).
            _material.SetVector(LocalExposureLuminanceId, new Vector4(center,
                center + _settings.localExposureMiddleGreyBias.value, LocalExposureHalfRange, LocalExposureBins));
            _material.SetVector(LocalExposureParamsId, new Vector4(
                1f - _settings.localExposureHighlights.value,
                1f - _settings.localExposureShadows.value,
                1f + _settings.localExposureDetail.value,
                _settings.localExposureSmoothness.value));
            _material.SetVector(LocalExposureThresholdsId, new Vector4(
                _settings.localExposureHighlightThreshold.value,
                _settings.localExposureShadowThreshold.value,
                _settings.localExposureHighlightThresholdStrength.value,
                _settings.localExposureShadowThresholdStrength.value));
            _material.SetVector(LocalExposureGridScaleId, new Vector4(
                (float)sourceDesc.width / (gridSize.x * LocalExposureTileSize),
                (float)sourceDesc.height / (gridSize.y * LocalExposureTileSize), 0f, 0f));

            using (IComputeRenderGraphBuilder builder =
                   renderGraph.AddComputePass("Looga Local Exposure", out LocalExposurePassData passData,
                       _localExposureSampler))
            {
                passData.compute = _localExposureCompute;
                passData.source = source;
                passData.bloom = bloom;
                passData.grid = CreateGrid(renderGraph, gridSize, "Looga Local Exposure Grid");
                passData.blurredGrid = CreateGrid(renderGraph, gridSize, "Looga Local Exposure Blurred Grid");
                passData.tileMeans = CreateTiles(renderGraph, gridSize, GraphicsFormat.R32G32_SFloat,
                    "Looga Local Exposure Tile Means");
                passData.tileRows = CreateTiles(renderGraph, gridSize, GraphicsFormat.R32G32_SFloat,
                    "Looga Local Exposure Tile Rows");
                passData.blurred = CreateTiles(renderGraph, gridSize, GraphicsFormat.R32_SFloat,
                    "Looga Local Exposure Blurred Luminance");
                passData.sourceSize = new Vector4(sourceDesc.width, sourceDesc.height, 0f, 0f);
                passData.gridSize = gridSize;
                passData.exposure = exposure;
                builder.UseBuffer(exposure, AccessFlags.Read);
                passData.luminanceParams = new Vector4(pending, center, LocalExposureHalfRange, 0f);
                // The radius is half the blur width, two sigmas wide.
                float radius = 0.5f * LocalExposureBlurWidth * gridSize.x;
                passData.blurParams = new Vector4(Mathf.Max(radius * 0.5f, 0.5f), Mathf.Ceil(radius), 0f, 0f);

                builder.UseTexture(source, AccessFlags.Read);
                if (bloom.IsValid()) builder.UseTexture(bloom, AccessFlags.Read);
                builder.UseTexture(passData.grid, AccessFlags.ReadWrite);
                builder.UseTexture(passData.blurredGrid, AccessFlags.Write);
                builder.UseTexture(passData.tileMeans, AccessFlags.ReadWrite);
                builder.UseTexture(passData.tileRows, AccessFlags.ReadWrite);
                builder.UseTexture(passData.blurred, AccessFlags.Write);
                builder.SetRenderFunc((LocalExposurePassData data, ComputeGraphContext context) =>
                    DispatchLocalExposure(data, context.cmd));

                blurredGrid = passData.blurredGrid;
                blurred = passData.blurred;
            }
        }

        private static void DispatchLocalExposure(LocalExposurePassData data, ComputeCommandBuffer cmd)
        {
            ComputeShader compute = data.compute;
            int build = compute.FindKernel(data.bloom.IsValid() ? "BuildGridWithBloom" : "BuildGrid");
            int blurGrid = compute.FindKernel("BlurGrid");
            int blurRows = compute.FindKernel("BlurLuminanceRows");
            int blurLuminance = compute.FindKernel("BlurLuminance");
            cmd.SetComputeVectorParam(compute, SourceSizeId, data.sourceSize);
            cmd.SetComputeVectorParam(compute, GridSizeId,
                new Vector4(data.gridSize.x, data.gridSize.y, data.gridSize.z, 0f));
            cmd.SetComputeVectorParam(compute, LuminanceParamsId, data.luminanceParams);
            cmd.SetComputeVectorParam(compute, BlurParamsId, data.blurParams);

            cmd.SetComputeTextureParam(compute, build, SourceId, data.source);
            if (data.bloom.IsValid()) cmd.SetComputeTextureParam(compute, build, BloomId, data.bloom);
            cmd.SetComputeBufferParam(compute, build, LoogaBloomKernels.ExposureId, data.exposure);
            cmd.SetComputeTextureParam(compute, build, GridOutputId, data.grid);
            cmd.SetComputeTextureParam(compute, build, TileMeansOutputId, data.tileMeans);
            cmd.DispatchCompute(compute, build, data.gridSize.x, data.gridSize.y, 1);

            cmd.SetComputeTextureParam(compute, blurGrid, GridId, data.grid);
            cmd.SetComputeTextureParam(compute, blurGrid, GridOutputId, data.blurredGrid);
            cmd.DispatchCompute(compute, blurGrid, (data.gridSize.x + 3) / 4, (data.gridSize.y + 3) / 4,
                (data.gridSize.z + 3) / 4);

            cmd.SetComputeTextureParam(compute, blurRows, TileMeansId, data.tileMeans);
            cmd.SetComputeTextureParam(compute, blurRows, TileMeansOutputId, data.tileRows);
            cmd.DispatchCompute(compute, blurRows, (data.gridSize.x + 7) / 8, (data.gridSize.y + 7) / 8, 1);

            cmd.SetComputeTextureParam(compute, blurLuminance, TileMeansId, data.tileRows);
            cmd.SetComputeTextureParam(compute, blurLuminance, BlurredOutputId, data.blurred);
            cmd.DispatchCompute(compute, blurLuminance, (data.gridSize.x + 7) / 8, (data.gridSize.y + 7) / 8, 1);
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
