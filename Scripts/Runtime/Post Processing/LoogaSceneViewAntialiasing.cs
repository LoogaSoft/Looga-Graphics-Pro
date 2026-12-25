#if UNITY_EDITOR
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.PostProcessing
{
    /// <summary>
    /// Per-user anti-aliasing settings for Scene view cameras. The settings exist only in the editor.
    /// URP renders the Scene view without anti-aliasing. The Looga Post Processing feature applies these settings.
    /// Game cameras and player builds do not use these settings.
    /// </summary>
    public static class LoogaSceneViewAntialiasing
    {
        private const string ModeKey = "LoogaSoft.SceneViewAntialiasing.Mode";
        private const string QualityKey = "LoogaSoft.SceneViewAntialiasing.Quality";
        private const string MsaaSamplesKey = "LoogaSoft.SceneViewAntialiasing.MsaaSamples";

        private static AntialiasingMode _mode;
        private static AntialiasingQuality _quality;
        private static int _msaaSamples;

        // The editor reads the preferences one time. Each render then reads the cached values.
        static LoogaSceneViewAntialiasing()
        {
            _mode = ToPostProcessMode((AntialiasingMode)EditorPrefs.GetInt(ModeKey,
                (int)AntialiasingMode.SubpixelMorphologicalAntiAliasing));
            _quality = ToQuality((AntialiasingQuality)EditorPrefs.GetInt(QualityKey, (int)AntialiasingQuality.High));
            _msaaSamples = ToSampleCount(EditorPrefs.GetInt(MsaaSamplesKey, 1));
        }

        /// <summary>
        /// Anti-aliasing of the Scene view: None, FXAA, SMAA or TAA. URP runs FXAA and SMAA; TAA is the Looga temporal pass
        /// (LoogaTemporalAntialiasing), which jitters the Scene view camera and keeps a history for it.
        /// </summary>
        public static AntialiasingMode Mode
        {
            get => _mode;
            set
            {
                _mode = ToPostProcessMode(value);
                EditorPrefs.SetInt(ModeKey, (int)_mode);
            }
        }

        /// <summary>
        /// SMAA quality of the Scene view. FXAA does not use a quality level.
        /// </summary>
        public static AntialiasingQuality Quality
        {
            get => _quality;
            set
            {
                _quality = ToQuality(value);
                EditorPrefs.SetInt(QualityKey, (int)_quality);
            }
        }

        /// <summary>
        /// MSAA samples of the Scene view: 1 (off), 2, 4 or 8. Experimental.
        /// Only renderers that support MSAA use this value. Deferred renderers do not support MSAA.
        /// </summary>
        public static int MsaaSamples
        {
            get => _msaaSamples;
            set
            {
                _msaaSamples = ToSampleCount(value);
                EditorPrefs.SetInt(MsaaSamplesKey, _msaaSamples);
            }
        }

        /// <summary>
        /// Applies the settings to a Scene view camera. Other camera types do not change.
        /// Call this before URP records the camera passes, for example in a feature's AddRenderPasses.
        /// </summary>
        /// <param name="renderer">Renderer of the camera.</param>
        /// <param name="cameraData">Camera data of the current render.</param>
        public static void Apply(ScriptableRenderer renderer, ref CameraData cameraData)
        {
            if (cameraData.cameraType != CameraType.SceneView) return;

            // TAA: URP keeps none; the Looga temporal pass resolves the Scene view.
            if (_mode is AntialiasingMode.FastApproximateAntialiasing or AntialiasingMode.SubpixelMorphologicalAntiAliasing)
            {
                cameraData.antialiasing = _mode;
                cameraData.antialiasingQuality = _quality;
            }

            if (_msaaSamples > 1 && SupportsMsaa(renderer))
            {
                RenderTextureDescriptor descriptor = cameraData.cameraTargetDescriptor;
                descriptor.msaaSamples = _msaaSamples;
                cameraData.cameraTargetDescriptor.msaaSamples =
                    Mathf.Max(1, SystemInfo.GetRenderTextureSupportedMSAASampleCount(descriptor));
            }
        }

        /// <summary>
        /// Returns true when the renderer can render the camera color with MSAA.
        /// </summary>
        public static bool SupportsMsaa(ScriptableRenderer renderer)
        {
            return renderer != null && renderer.supportedRenderingFeatures.msaa;
        }

        #region Validation
        private static AntialiasingMode ToPostProcessMode(AntialiasingMode mode)
        {
            return mode switch
            {
                AntialiasingMode.FastApproximateAntialiasing => mode,
                AntialiasingMode.SubpixelMorphologicalAntiAliasing => mode,
                AntialiasingMode.TemporalAntiAliasing => mode,
                _ => AntialiasingMode.None
            };
        }

        private static AntialiasingQuality ToQuality(AntialiasingQuality quality)
        {
            return (AntialiasingQuality)Mathf.Clamp((int)quality, (int)AntialiasingQuality.Low,
                (int)AntialiasingQuality.High);
        }

        private static int ToSampleCount(int samples)
        {
            return Mathf.Clamp(Mathf.ClosestPowerOfTwo(Mathf.Max(1, samples)), 1, 8);
        }
        #endregion
    }
}
#endif
