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

        /// <summary>True when the URP STP upscaler is the upscaler. STP replaces the temporal antialiasing.</summary>
        public static bool UsesStp
        {
            get
            {
#if UNITY_6000_7_OR_NEWER
                return RenderPipelineManager.currentPipeline is UniversalRenderPipeline pipeline &&
                    pipeline.activeUpscalerName == STPIUpscaler.registeredName;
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
