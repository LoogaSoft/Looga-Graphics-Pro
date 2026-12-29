using System;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.PostProcessing
{
    /// <summary>
    /// The upscaler of the URP pipeline. Unity 6.7 (URP 17.7) chooses it from the upscaler list of the pipeline by ID, and
    /// the upscaling filter of the pipeline asset is no longer used. Before Unity 6.7 the asset filter is the setting.
    /// An upscaler is a string: <see cref="Auto"/>, <see cref="Linear"/>, <see cref="Stp"/> or a value of
    /// <see cref="Current"/>.
    /// </summary>
    public static class LoogaUrpUpscaler
    {
#if UNITY_6000_7_OR_NEWER
        public const string Auto = "unity.auto";
        public const string Linear = "unity.bilinear";
        public const string Stp = "unity.stp";
#else
        public const string Auto = nameof(UpscalingFilterSelection.Auto);
        public const string Linear = nameof(UpscalingFilterSelection.Linear);
        public const string Stp = nameof(UpscalingFilterSelection.STP);
#endif

#if UNITY_6000_7_OR_NEWER
        // The upscalers that make the picture from one frame only. All others also do the work of the temporal antialiasing.
        private static readonly string[] s_spatialUpscalers = { Auto, Linear, "unity.point", "amd.fsr1" };
        private static string s_checkedName;
        private static bool s_isTemporal;
#endif

        /// <summary>True when the upscaler replaces the temporal antialiasing, for example STP or FSR 3.</summary>
        public static bool ReplacesTemporalAntialiasing
        {
            get
            {
#if UNITY_6000_7_OR_NEWER
                if (RenderPipelineManager.currentPipeline is not UniversalRenderPipeline pipeline) return false;

                string name = pipeline.activeUpscalerName;
                if (string.IsNullOrEmpty(name)) return false;
                if (name == s_checkedName) return s_isTemporal;

                s_checkedName = name;
                s_isTemporal = !Array.Exists(s_spatialUpscalers, id =>
                    UpscalerRegistry.s_RegisteredUpscalers.TryGetValue(id, out var upscaler) && upscaler.DisplayName == name);
                return s_isTemporal;
#else
                return Current == Stp;
#endif
            }
        }

        /// <summary>The upscaler now, or an empty string without a URP pipeline.</summary>
        public static string Current
        {
            get
            {
#if UNITY_6000_7_OR_NEWER
                if (RenderPipelineManager.currentPipeline is not UniversalRenderPipeline pipeline) return string.Empty;
                // Without an active upscaler (for example at render scale 1) URP uses its default, Auto.
                if (string.IsNullOrEmpty(pipeline.activeUpscalerName)) return Auto;
                foreach (var pair in UpscalerRegistry.s_RegisteredUpscalers)
                {
                    if (pair.Value.DisplayName == pipeline.activeUpscalerName) return pair.Key;
                }
                return Auto;
#else
                if (GraphicsSettings.currentRenderPipeline is not UniversalRenderPipelineAsset asset) return string.Empty;
#pragma warning disable CS0618 // The upscaling filter is the setting before Unity 6.7.
                return asset.upscalingFilter.ToString();
#pragma warning restore CS0618
#endif
            }
        }

        /// <summary>Makes an upscaler the upscaler of the pipeline. An empty or unknown upscaler changes nothing.</summary>
        public static void Set(string upscaler)
        {
            if (string.IsNullOrEmpty(upscaler)) return;
#if UNITY_6000_7_OR_NEWER
            if (RenderPipelineManager.currentPipeline is UniversalRenderPipeline pipeline) pipeline.SetUpscaler(upscaler);
#else
            if (GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset asset &&
                Enum.TryParse(upscaler, out UpscalingFilterSelection filter))
            {
#pragma warning disable CS0618 // The upscaling filter is the setting before Unity 6.7.
                asset.upscalingFilter = filter;
#pragma warning restore CS0618
            }
#endif
        }
    }
}
