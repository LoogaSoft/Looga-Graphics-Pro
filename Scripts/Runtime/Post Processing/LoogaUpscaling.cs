#if UNITY_6000_7_OR_NEWER && ENABLE_AMD && ENABLE_AMD_MODULE
#define LOOGA_FSR
#endif
#if UNITY_6000_7_OR_NEWER && ENABLE_NVIDIA && ENABLE_NVIDIA_MODULE
#define LOOGA_DLSS
#endif
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
#if LOOGA_FSR
using FSR3Quality = UnityEngine.AMD.FSR3Quality;
#endif
#if LOOGA_DLSS
using DLSSPreset = UnityEngine.NVIDIA.DLSSPreset;
using DLSSQuality = UnityEngine.NVIDIA.DLSSQuality;
#endif

namespace LoogaSoft.PostProcessing
{
    /// <summary>The share of the output width and height at which the game cameras draw.</summary>
    public enum LoogaUpscalingMode
    {
        /// <summary>The upscaler and the render scale of the URP asset.</summary>
        Off,
        /// <summary>A fast mode that fits the upscaler: Performance for DLSS, Balanced for the others.</summary>
        Automatic,
        /// <summary>100 %. The upscaler only smooths the edges.</summary>
        Native,
        /// <summary>67 %.</summary>
        Quality,
        /// <summary>59 %.</summary>
        Balanced,
        /// <summary>50 %.</summary>
        Performance,
        /// <summary>33 %.</summary>
        UltraPerformance
    }

    /// <summary>The upscaler that makes the full picture from several frames.</summary>
    public enum LoogaUpscalingMethod
    {
        None,
        /// <summary>AMD FSR 3. It runs on nearly all graphics cards.</summary>
        Fsr,
        /// <summary>NVIDIA DLSS. It needs an NVIDIA RTX card.</summary>
        Dlss
    }

    /// <summary>
    /// Draws the game cameras at a lower resolution. NVIDIA DLSS or AMD FSR 3 makes the full picture from several frames, so it also
    /// replaces the temporal antialiasing (<see cref="LoogaTemporalAntialiasing"/>). It runs after the exposure and the bloom, and before
    /// the tonemapping. It needs Unity 6.7 and Direct3D 12. Each upscaler also needs its module of Unity (NVIDIA or AMD) and an entry in the
    /// upscaler list of the URP asset below the normal upscaler. The list also makes sure that a build contains the upscaler.
    /// </summary>
    public static class LoogaUpscaling
    {
#if LOOGA_FSR || LOOGA_DLSS
#if LOOGA_FSR
        private static bool? s_fsrSupported;
        // The options that have the values of the mode now, and their values of the project.
        private static FSR3Options s_fsrOptions;
        private static (UpscalerResolutionMode ResolutionMode, FSR3Quality Quality) s_fsrProjectValues;
#endif
#if LOOGA_DLSS
        private static DLSSOptions s_dlssOptions;
        private static DlssValues s_dlssProjectValues;
#endif
        private static LoogaUpscalingMethod s_preferred;
        private static LoogaUpscalingMethod s_appliedMethod;
        private static string s_projectUpscaler;

        /// <summary>The mode now. A mode does nothing while <see cref="IsAvailable"/> is false.</summary>
        public static LoogaUpscalingMode Mode { get; private set; }

        /// <summary>
        /// The upscaler of the modes: <see cref="Preferred"/> when this computer and the URP asset support it, else the best one that they support.
        /// </summary>
        public static LoogaUpscalingMethod Method
        {
            get
            {
                if (IsSupported(s_preferred)) return s_preferred;
                // The picture of DLSS is steadier and sharper than that of FSR 3.
                if (IsSupported(LoogaUpscalingMethod.Dlss)) return LoogaUpscalingMethod.Dlss;
                return IsSupported(LoogaUpscalingMethod.Fsr) ? LoogaUpscalingMethod.Fsr : LoogaUpscalingMethod.None;
            }
        }

        /// <summary>The upscaler that the player chose. None (default): the best one for the graphics card.</summary>
        public static LoogaUpscalingMethod Preferred
        {
            get => s_preferred;
            set
            {
                if (value == s_preferred) return;

                s_preferred = value;
                if (Mode != LoogaUpscalingMode.Off) Apply();
            }
        }

        // The mode with a share of the output size.
        private static LoogaUpscalingMode SizeMode => Mode != LoogaUpscalingMode.Automatic ? Mode :
            Method == LoogaUpscalingMethod.Dlss ? LoogaUpscalingMode.Performance : LoogaUpscalingMode.Balanced;

        /// <summary>True when this computer and the URP asset support the modes.</summary>
        public static bool IsAvailable => Method != LoogaUpscalingMethod.None;

        /// <summary>True when this computer and the URP asset support the upscaler.</summary>
        public static bool IsSupported(LoogaUpscalingMethod method)
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12) return false;
#if LOOGA_DLSS
            // The render pipeline makes the NVIDIA device when it starts. Without an RTX card the device or the feature is missing.
            if (method == LoogaUpscalingMethod.Dlss)
            {
                return GetOptions<DLSSOptions>(DLSSIUpscaler.registeredId) != null && UnityEngine.NVIDIA.GraphicsDevice.device != null &&
                    UnityEngine.NVIDIA.GraphicsDevice.device.IsFeatureAvailable(UnityEngine.NVIDIA.GraphicsDeviceFeature.DLSS);
            }
#endif
#if LOOGA_FSR
            if (method == LoogaUpscalingMethod.Fsr)
            {
                return GetOptions<FSR3Options>(FSR3IUpscaler.registeredId) != null && (s_fsrSupported ??= new FSR3IUpscaler().isSupportedOnDevice);
            }
#endif
            return false;
        }

        public static void SetMode(LoogaUpscalingMode mode)
        {
            if (mode == Mode) return;

            if (Mode == LoogaUpscalingMode.Off)
            {
                s_projectUpscaler = LoogaUrpUpscaler.Current;
                RenderPipelineManager.activeRenderPipelineCreated += Apply;
                RenderPipelineManager.beginContextRendering += SetOptions;
                RenderPipelineManager.endContextRendering += RestoreOptions;
            }
            Mode = mode;
            if (mode == LoogaUpscalingMode.Off)
            {
                RenderPipelineManager.activeRenderPipelineCreated -= Apply;
                RenderPipelineManager.beginContextRendering -= SetOptions;
                RenderPipelineManager.endContextRendering -= RestoreOptions;
                RestoreOptions();
                LoogaUrpUpscaler.Set(string.IsNullOrEmpty(s_projectUpscaler) ? LoogaUrpUpscaler.Auto : s_projectUpscaler);
                return;
            }
            Apply();
        }

        // A new pipeline starts with the first upscaler of the asset, so this also runs for each new pipeline.
        private static void Apply()
        {
            s_appliedMethod = Method;
            switch (s_appliedMethod)
            {
#if LOOGA_DLSS
                case LoogaUpscalingMethod.Dlss:
                    LoogaUrpUpscaler.Set(DLSSIUpscaler.registeredId);
                    break;
#endif
#if LOOGA_FSR
                case LoogaUpscalingMethod.Fsr:
                    LoogaUrpUpscaler.Set(FSR3IUpscaler.registeredId);
                    break;
#endif
            }
        }

        #region Upscaler Options
        // URP reads the options from the URP asset. They have the values of the mode only while URP draws. At all other times they have the
        // values of the project, so the editor never shows or saves a choice of the player.
        private static void SetOptions(ScriptableRenderContext context, List<Camera> cameras)
        {
            // An exception can end a render without its end event.
            RestoreOptions();
#if LOOGA_DLSS
            if (s_appliedMethod == LoogaUpscalingMethod.Dlss && GetOptions<DLSSOptions>(DLSSIUpscaler.registeredId) is { } dlss)
            {
                s_dlssOptions = dlss;
                s_dlssProjectValues = new DlssValues(dlss);
                // Model K in all modes. The default model of Performance (M) costs about twice as much on RTX 20 and 30 cards.
                new DlssValues(DlssQuality, DLSSPreset.Preset_K).Write(dlss);
            }
#endif
#if LOOGA_FSR
            if (s_appliedMethod == LoogaUpscalingMethod.Fsr && GetOptions<FSR3Options>(FSR3IUpscaler.registeredId) is { } fsr)
            {
                s_fsrOptions = fsr;
                s_fsrProjectValues = (fsr.resolutionMode, fsr.fsr3QualityMode);
                fsr.resolutionMode = UpscalerResolutionMode.QualityMode;
                fsr.fsr3QualityMode = FsrQuality;
            }
#endif
        }

        private static void RestoreOptions(ScriptableRenderContext context, List<Camera> cameras)
        {
            RestoreOptions();
        }

        private static void RestoreOptions()
        {
#if LOOGA_DLSS
            if (s_dlssOptions != null) s_dlssProjectValues.Write(s_dlssOptions);
            s_dlssOptions = null;
#endif
#if LOOGA_FSR
            if (s_fsrOptions != null) (s_fsrOptions.resolutionMode, s_fsrOptions.fsr3QualityMode) = s_fsrProjectValues;
            s_fsrOptions = null;
#endif
        }

#if LOOGA_DLSS
        private static DLSSQuality DlssQuality => SizeMode switch
        {
            LoogaUpscalingMode.Native => DLSSQuality.DLAA,
            LoogaUpscalingMode.Balanced => DLSSQuality.Balanced,
            LoogaUpscalingMode.Performance => DLSSQuality.MaximumPerformance,
            LoogaUpscalingMode.UltraPerformance => DLSSQuality.UltraPerformance,
            _ => DLSSQuality.MaximumQuality
        };

        // The options of DLSS that a mode sets.
        private readonly struct DlssValues
        {
            private readonly UpscalerResolutionMode _resolutionMode;
            private readonly DLSSQuality _quality;
            private readonly DLSSPreset _presetNative;
            private readonly DLSSPreset _presetQuality;
            private readonly DLSSPreset _presetBalanced;
            private readonly DLSSPreset _presetPerformance;
            private readonly DLSSPreset _presetUltraPerformance;

            public DlssValues(DLSSQuality quality, DLSSPreset preset)
            {
                _resolutionMode = UpscalerResolutionMode.QualityMode;
                _quality = quality;
                _presetNative = _presetQuality = _presetBalanced = _presetPerformance = _presetUltraPerformance = preset;
            }

            public DlssValues(DLSSOptions options)
            {
                _resolutionMode = options.resolutionMode;
                _quality = options.dlssQualityMode;
                _presetNative = options.dlssRenderPresetDLAA;
                _presetQuality = options.dlssRenderPresetQuality;
                _presetBalanced = options.dlssRenderPresetBalanced;
                _presetPerformance = options.dlssRenderPresetPerformance;
                _presetUltraPerformance = options.dlssRenderPresetUltraPerformance;
            }

            public void Write(DLSSOptions options)
            {
                options.resolutionMode = _resolutionMode;
                options.dlssQualityMode = _quality;
                options.dlssRenderPresetDLAA = _presetNative;
                options.dlssRenderPresetQuality = _presetQuality;
                options.dlssRenderPresetBalanced = _presetBalanced;
                options.dlssRenderPresetPerformance = _presetPerformance;
                options.dlssRenderPresetUltraPerformance = _presetUltraPerformance;
            }
        }
#endif

#if LOOGA_FSR
        private static FSR3Quality FsrQuality => SizeMode switch
        {
            LoogaUpscalingMode.Native => FSR3Quality.NativeAA,
            LoogaUpscalingMode.Balanced => FSR3Quality.Balanced,
            LoogaUpscalingMode.Performance => FSR3Quality.Performance,
            LoogaUpscalingMode.UltraPerformance => FSR3Quality.UltraPerformance,
            _ => FSR3Quality.Quality
        };
#endif
        #endregion

        private static T GetOptions<T>(string upscaler) where T : UpscalerOptions
        {
            return GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset asset ? asset.GetUpscalerOptions(upscaler) as T : null;
        }
#else
        public static LoogaUpscalingMode Mode => LoogaUpscalingMode.Off;
        public static LoogaUpscalingMethod Method => LoogaUpscalingMethod.None;
        public static LoogaUpscalingMethod Preferred { get; set; }
        public static bool IsAvailable => false;

        public static bool IsSupported(LoogaUpscalingMethod method) => false;

        public static void SetMode(LoogaUpscalingMode mode)
        {
        }
#endif
    }
}
