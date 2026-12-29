using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.PostProcessing
{
    /// <summary>
    /// One pass for the end of the frame, as the tonemap pass of Unreal: LoogaTonemapPass adds the bloom, the exposure, the vignette
    /// and the dithering together with the tonemap curve, and URP records no post-processing for the camera. URP reads
    /// CameraData.postProcessEnabled again after the features add their passes, but then the jitter and the motion vectors of its TAA
    /// are already set up, so both stay. A camera with an effect that only URP has (for example color grading, depth of field or
    /// FXAA) keeps the separate passes.
    /// </summary>
    public static class LoogaCombinedPost
    {
        /// <summary>False: always the separate passes, for comparisons.</summary>
        public static bool Enabled { get; set; } = true;

        /// <summary>
        /// True: the tonemap pass writes the back buffer of a game camera, so URP does not copy the finished picture to it. False:
        /// always the copy of URP. A project with a render pass that reads the camera color after the tonemapping, or with the
        /// backdrop filters of UI Toolkit, needs false. It needs Unity 6.7.
        /// </summary>
        public static bool WritesToScreen { get; set; } = true;

        /// <summary>
        /// Turns the post-processing of URP off for this render when the Looga passes can draw all active effects. The caller must then
        /// draw the vignette and the dithering. temporal: the Looga temporal pass runs.
        /// </summary>
        internal static bool TryTakeOver(ref CameraData cameraData, bool temporal)
        {
            if (!Enabled || !CanTakeOver(ref cameraData, temporal)) return false;

            cameraData.postProcessEnabled = false;
            Instancing.LoogaPreviousPicture.SetPostProcessed(cameraData.camera);
            ReleaseUnusedHistory(ref cameraData);
            return true;
        }

        // URP makes the history of its TAA pass for each camera with TAA (63 MB at 4K), also when that pass does not run.
        // This frees only the GPU memory: URP keeps the texture object and does not make a new one, and Unity creates the
        // memory again at the next use.
        private static void ReleaseUnusedHistory(ref CameraData cameraData)
        {
            TaaHistory history = cameraData.historyManager?.GetHistoryForRead<TaaHistory>();
            RenderTexture texture = history?.GetAccumulationTexture()?.rt;
            if (texture && texture.IsCreated()) texture.Release();
        }

        private static bool CanTakeOver(ref CameraData cameraData, bool temporal)
        {
            bool plainAntialiasing = cameraData.antialiasing == AntialiasingMode.None ||
                cameraData.antialiasing == AntialiasingMode.TemporalAntiAliasing && temporal;
            if (!plainAntialiasing || cameraData.renderType != CameraRenderType.Base || !cameraData.resolveFinalTarget ||
                cameraData.xr.enabled || cameraData.isHDROutputActive || cameraData.isAlphaOutputEnabled ||
                !Mathf.Approximately(cameraData.renderScale, 1f) || cameraData.cameraTargetDescriptor.msaaSamples > 1)
            {
                return false;
            }
            // URP changes the noise of the probe volumes in each frame only while its TAA is on.
            if (ProbeReferenceVolume.instance.isInitialized) return false;
            if (UniversalRenderPipeline.asset.supportDataDrivenLensFlare && !LensFlareCommonSRP.Instance.IsEmpty()) return false;

            VolumeStack stack = VolumeManager.instance.stack;
            return !(IsActive<ColorAdjustments>(stack) || IsActive<WhiteBalance>(stack) || IsActive<SplitToning>(stack) ||
                IsActive<ChannelMixer>(stack) || IsActive<LiftGammaGain>(stack) || IsActive<ShadowsMidtonesHighlights>(stack) ||
                IsActive<ColorLookup>(stack) || IsActive<Tonemapping>(stack) || IsActive<Bloom>(stack) ||
                IsActive<DepthOfField>(stack) || IsActive<MotionBlur>(stack) || IsActive<PaniniProjection>(stack) ||
                IsActive<LensDistortion>(stack) || IsActive<ChromaticAberration>(stack) || IsActive<FilmGrain>(stack) ||
                IsActive<ScreenSpaceLensFlare>(stack) || HasCurves(stack));
        }

        private static bool IsActive<T>(VolumeStack stack) where T : VolumeComponent, IPostProcessComponent
        {
            T component = stack.GetComponent<T>();
            return component != null && component.IsActive();
        }

        // ColorCurves.IsActive is always true. A volume that sets a curve also sets its override state in the stack.
        private static bool HasCurves(VolumeStack stack)
        {
            ColorCurves curves = stack.GetComponent<ColorCurves>();
            if (curves == null) return false;

            foreach (VolumeParameter parameter in curves.parameters)
            {
                if (parameter.overrideState) return true;
            }
            return false;
        }
    }

    /// <summary>The bloom that LoogaTonemapPass adds to the picture (LoogaCombinedPost). Without it there is no bloom to add.</summary>
    internal sealed class LoogaBloomData : ContextItem
    {
        // The bloom with its intensity, at half size and before the exposure.
        public TextureHandle Bloom;
        // Color of the bloom in rgb, intensity of the lens dirt in a.
        public Vector4 Tint;
        public Texture LensDirt;
        public Vector4 LensDirtScaleOffset;

        public override void Reset()
        {
            Bloom = TextureHandle.nullHandle;
            LensDirt = null;
        }
    }
}
