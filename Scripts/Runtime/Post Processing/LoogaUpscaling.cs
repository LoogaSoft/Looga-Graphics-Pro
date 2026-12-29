using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
#if UNITY_6000_7_OR_NEWER && ENABLE_AMD && ENABLE_AMD_MODULE
using UnityEngine.AMD;
#endif

namespace LoogaSoft.PostProcessing
{
    /// <summary>The share of the output width and height at which the game cameras draw.</summary>
    public enum LoogaUpscalingMode
    {
        /// <summary>The upscaler and the render scale of the URP asset.</summary>
        Off,
        /// <summary>67 %.</summary>
        Quality,
        /// <summary>59 %.</summary>
        Balanced,
        /// <summary>50 %.</summary>
        Performance
    }

    /// <summary>
    /// Draws the game cameras at a lower resolution. AMD FSR 3 makes the full picture from several frames, so it also replaces the temporal
    /// antialiasing (<see cref="LoogaTemporalAntialiasing"/>). It runs after the exposure and the bloom, and before the tonemapping. It
    /// needs Unity 6.7, Direct3D 12, the AMD module of Unity, and FSR 3 in the upscaler list of the URP asset below the normal
    /// upscaler. The list also makes sure that a build contains FSR 3.
    /// </summary>
    public static class LoogaUpscaling
    {
#if UNITY_6000_7_OR_NEWER && ENABLE_AMD && ENABLE_AMD_MODULE
        private static bool? s_supported;
        private static string s_projectUpscaler;

        /// <summary>The mode now. A mode does nothing while <see cref="IsAvailable"/> is false.</summary>
        public static LoogaUpscalingMode Mode { get; private set; }

        /// <summary>True when this computer and the URP asset support the modes.</summary>
        public static bool IsAvailable
        {
            get
            {
                if (GetOptions() == null) return false;

                s_supported ??= SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D12 && new FSR3IUpscaler().isSupportedOnDevice;
                return s_supported.Value;
            }
        }

        public static void SetMode(LoogaUpscalingMode mode)
        {
            if (mode == Mode) return;

            if (Mode == LoogaUpscalingMode.Off)
            {
                s_projectUpscaler = LoogaUrpUpscaler.Current;
                RenderPipelineManager.activeRenderPipelineCreated += Apply;
            }
            Mode = mode;
            if (mode == LoogaUpscalingMode.Off)
            {
                RenderPipelineManager.activeRenderPipelineCreated -= Apply;
                LoogaUrpUpscaler.Set(string.IsNullOrEmpty(s_projectUpscaler) ? LoogaUrpUpscaler.Auto : s_projectUpscaler);
                return;
            }
            Apply();
        }

        // A new pipeline starts with the first upscaler of the asset, so this also runs for each new pipeline.
        private static void Apply()
        {
            if (!IsAvailable) return;

            FSR3Options options = GetOptions();
            options.resolutionMode = UpscalerResolutionMode.QualityMode;
            options.fsr3QualityMode = Mode switch
            {
                LoogaUpscalingMode.Balanced => FSR3Quality.Balanced,
                LoogaUpscalingMode.Performance => FSR3Quality.Performance,
                _ => FSR3Quality.Quality
            };
            LoogaUrpUpscaler.Set(FSR3IUpscaler.registeredId);
        }

        private static FSR3Options GetOptions()
        {
            return GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset asset
                ? asset.GetUpscalerOptions(FSR3IUpscaler.registeredId) as FSR3Options
                : null;
        }
#else
        public static LoogaUpscalingMode Mode => LoogaUpscalingMode.Off;
        public static bool IsAvailable => false;

        public static void SetMode(LoogaUpscalingMode mode)
        {
        }
#endif
    }
}
