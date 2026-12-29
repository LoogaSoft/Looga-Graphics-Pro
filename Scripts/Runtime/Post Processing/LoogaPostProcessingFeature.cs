using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace LoogaSoft.PostProcessing
{
    /// <summary>
    /// Renders the effects of the Looga Post Processing volume override.
    /// The exposure (manual or auto histogram) runs first, before URP post-processing. The bloom composite applies it
    /// to the image, so URP post-processing and its color grading see the exposed image, as in Unreal. Bloom runs
    /// before URP post-processing in linear HDR. Tonemapping, with local exposure, runs after URP
    /// post-processing.
    /// When no effect needs URP post-processing, one pass does the bloom composite and the tonemapping (LoogaCombinedPost).
    /// Each pass runs only when the blended volume settings enable it and the camera has post-processing on.
    /// In the editor, the feature also applies the per-user Scene view anti-aliasing settings.
    /// </summary>
    [DisallowMultipleRendererFeature(FeatureDisplayName)]
    public sealed class LoogaPostProcessingFeature : ScriptableRendererFeature
    {
        private const string FeatureDisplayName = "Looga Post Processing";
        private const string BloomComputeName = "LoogaBloom";
        private const string BloomFFTComputeName = "LoogaBloomFFT";
        private const string LocalExposureComputeName = "LoogaLocalExposure";
        private const string ExposureComputeName = "LoogaExposure";
        private const string BloomCompositeShaderPath = "Hidden/LoogaSoft/BloomComposite";
        private const string TonemapShaderPath = "Hidden/LoogaSoft/Tonemapper";

        [Tooltip("Game cameras with TAA use the Looga temporal antialiasing in place of the TAA of URP: a longer history, calmer " +
            "and sharper leaves and grass.")]
        [SerializeField] private bool _temporalAntialiasing = true;

        // The feature keeps references to its shaders so that player builds include them.
        [SerializeField, HideInInspector] private ComputeShader _bloomCompute;
        [SerializeField, HideInInspector] private ComputeShader _bloomFFTCompute;
        [SerializeField, HideInInspector] private ComputeShader _localExposureCompute;
        [SerializeField, HideInInspector] private ComputeShader _exposureCompute;
        [SerializeField, HideInInspector] private Shader _bloomCompositeShader;
        [SerializeField, HideInInspector] private Shader _tonemapShader;

        private LoogaBloomKernels _bloomKernels;
        private LoogaBloomFFT _bloomFFT;
        private Material _bloomCompositeMaterial;
        private Material _tonemapMaterial;
        private LoogaExposurePass _exposurePass;
        private LoogaBloomPass _bloomPass;
        private LoogaTonemapPass _tonemapPass;
        private LoogaTemporalAntialiasingPass _temporalPass;
        private LoogaUpscaledPicturePass _upscaledPicturePass;
        private bool _listens;

        #region Built-in
#if UNITY_EDITOR
        private void OnValidate()
        {
            AssignEditorAssets();
            LoogaTemporalAntialiasing.FeatureSetting = _temporalAntialiasing;
        }
#endif
        #endregion

        public override void Create()
        {
            LoogaTemporalAntialiasing.FeatureSetting = _temporalAntialiasing;
#if UNITY_EDITOR
            AssignEditorAssets();
#endif
            name = FeatureDisplayName;
            _exposurePass ??= new LoogaExposurePass();
            _bloomPass ??= new LoogaBloomPass();
            _tonemapPass ??= new LoogaTonemapPass();
            if (_listens) return;

            _listens = true;
            RenderPipelineManager.beginCameraRendering += LoogaTemporalAntialiasing.BeginCamera;
            RenderPipelineManager.endCameraRendering += LoogaTemporalAntialiasing.EndCamera;
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            // Another feature that was disposed can have cleared it.
            LoogaTemporalAntialiasing.FeatureSetting = _temporalAntialiasing;
            CameraType cameraType = renderingData.cameraData.cameraType;
            if (cameraType != CameraType.Game && cameraType != CameraType.SceneView) return;
#if UNITY_EDITOR
            // Set again below when the temporal pass resolves this Scene view.
            if (cameraType == CameraType.SceneView) LoogaTemporalAntialiasing.SetSceneResolved(renderingData.cameraData.camera, false);
            // URP reads the anti-aliasing mode and the MSAA samples after the features add their passes.
            LoogaSceneViewAntialiasing.Apply(renderer, ref renderingData.cameraData);
#endif
            if (!renderingData.cameraData.postProcessEnabled) return;

            LoogaPostProcessing settings = VolumeManager.instance.stack?.GetComponent<LoogaPostProcessing>();
            if (settings == null) return;

            bool bloom = settings.IsBloomActive() && EnsureBloomResources();
            bool tonemap = settings.IsTonemapActive() &&
                EnsureMaterial(ref _tonemapMaterial, ref _tonemapShader, TonemapShaderPath);
            if (!bloom && !tonemap) return;

            // Enqueued first: the bloom runs at the same event and reads the exposure.
            _exposurePass ??= new LoogaExposurePass();
            _exposurePass.Setup(SystemInfo.supportsComputeShaders ? _exposureCompute : null, settings,
                renderingData.cameraData.camera);
            renderer.EnqueuePass(_exposurePass);
            bool temporal = false;
            if (LoogaTemporalAntialiasing.Replaces(renderingData.cameraData.camera, out _))
            {
                _temporalPass ??= new LoogaTemporalAntialiasingPass();
                temporal = _temporalPass.Setup(_exposurePass.GetBuffer(renderingData.cameraData.camera), renderingData.cameraData.camera);
                if (temporal) renderer.EnqueuePass(_temporalPass);
            }
#if UNITY_EDITOR
            // A Scene view jitters only while the pass resolves it.
            if (cameraType == CameraType.SceneView && temporal) LoogaTemporalAntialiasing.SetSceneResolved(renderingData.cameraData.camera, true);
#endif

            // The tonemap pass draws the effects of URP that it knows, so it must run. After this line postProcessEnabled can be false.
            bool combined = tonemap && LoogaCombinedPost.TryTakeOver(ref renderingData.cameraData, temporal);

            // The bloom composite also applies the exposure before URP post-processing, so it runs without bloom too.
            if (EnsureMaterial(ref _bloomCompositeMaterial, ref _bloomCompositeShader, BloomCompositeShaderPath))
            {
                _bloomPass ??= new LoogaBloomPass();
                _bloomPass.Setup(bloom ? _bloomKernels : null, bloom && settings.IsFFTBloom() ? EnsureBloomFFT() : null,
                    _bloomCompositeMaterial, settings, combined);
                renderer.EnqueuePass(_bloomPass);
            }

            // Before the tonemapping, which runs at the same event.
            Camera camera = renderingData.cameraData.camera;
            if (!temporal && LoogaUpscaledPicturePass.IsNeeded(renderingData.cameraData))
            {
                _upscaledPicturePass ??= new LoogaUpscaledPicturePass();
                if (_upscaledPicturePass.Setup(_exposurePass.GetBuffer(camera))) renderer.EnqueuePass(_upscaledPicturePass);
            }
            else
            {
                _upscaledPicturePass?.Release(camera);
            }

            if (tonemap)
            {
                _tonemapPass ??= new LoogaTonemapPass();
                _tonemapPass.Setup(_tonemapMaterial, settings,
                    SystemInfo.supportsComputeShaders ? _localExposureCompute : null, combined);
                renderer.EnqueuePass(_tonemapPass);
            }
        }

        /// <summary>
        /// The exposure buffer of a camera (float4; [0].x = the exposure multiplier of the scene values, y = the
        /// target, z = the metered average luminance in cd/m2), for diagnostics and effects that need the exposure on
        /// the GPU. Null before the camera's first frame with Looga post-processing.
        /// </summary>
        public GraphicsBuffer GetExposureBuffer(Camera camera)
        {
            return _exposurePass?.GetBuffer(camera);
        }

        protected override void Dispose(bool disposing)
        {
            CoreUtils.Destroy(_bloomCompositeMaterial);
            CoreUtils.Destroy(_tonemapMaterial);
            _bloomCompositeMaterial = null;
            _tonemapMaterial = null;
            _bloomKernels?.Dispose();
            _bloomKernels = null;
            _bloomFFT = null;
            _exposurePass?.Dispose();
            _exposurePass = null;
            _bloomPass?.Dispose();
            _bloomPass = null;
            _tonemapPass = null;
            _temporalPass?.Dispose();
            _temporalPass = null;
            _upscaledPicturePass?.Dispose();
            _upscaledPicturePass = null;
            if (_listens)
            {
                _listens = false;
                RenderPipelineManager.beginCameraRendering -= LoogaTemporalAntialiasing.BeginCamera;
                RenderPipelineManager.endCameraRendering -= LoogaTemporalAntialiasing.EndCamera;
                LoogaTemporalAntialiasing.Restore();
                LoogaTemporalAntialiasing.FeatureSetting = false;
            }
            base.Dispose(disposing);
        }

        #region Resources
        private bool EnsureBloomResources()
        {
            if (_bloomCompute == null || !SystemInfo.supportsComputeShaders) return false;
            if (_bloomKernels == null || _bloomKernels.Compute != _bloomCompute)
            {
                _bloomKernels?.Dispose();
                _bloomKernels = new LoogaBloomKernels(_bloomCompute);
            }
            return EnsureMaterial(ref _bloomCompositeMaterial, ref _bloomCompositeShader, BloomCompositeShaderPath);
        }

        // Returns null when the FFT compute shader is missing. The bloom then uses the pyramid.
        private LoogaBloomFFT EnsureBloomFFT()
        {
            if (_bloomFFTCompute == null) return null;
            if (_bloomFFT == null || _bloomFFT.Compute != _bloomFFTCompute)
            {
                _bloomFFT = new LoogaBloomFFT(_bloomFFTCompute);
            }
            return _bloomFFT;
        }

        private static bool EnsureMaterial(ref Material material, ref Shader shader, string shaderPath)
        {
            if (shader == null) shader = Shader.Find(shaderPath);
            if (shader == null) return false;
            if (material != null && material.shader == shader) return true;

            CoreUtils.Destroy(material);
            material = CoreUtils.CreateEngineMaterial(shader);
            return material != null;
        }

#if UNITY_EDITOR
        private void AssignEditorAssets()
        {
            bool changed = false;
            if (name != FeatureDisplayName)
            {
                name = FeatureDisplayName;
                changed = true;
            }
            changed |= AssignComputeShader(ref _bloomCompute, BloomComputeName);
            changed |= AssignComputeShader(ref _bloomFFTCompute, BloomFFTComputeName);
            changed |= AssignComputeShader(ref _localExposureCompute, LocalExposureComputeName);
            changed |= AssignComputeShader(ref _exposureCompute, ExposureComputeName);
            changed |= AssignShader(ref _bloomCompositeShader, BloomCompositeShaderPath);
            changed |= AssignShader(ref _tonemapShader, TonemapShaderPath);
            if (changed) EditorUtility.SetDirty(this);
        }

        private static bool AssignShader(ref Shader shader, string shaderPath)
        {
            if (shader != null) return false;
            shader = Shader.Find(shaderPath);
            return shader != null;
        }

        // The search matches names that contain the file name, so only an exact file name is accepted.
        private static bool AssignComputeShader(ref ComputeShader shader, string fileName)
        {
            if (shader != null) return false;
            foreach (string guid in AssetDatabase.FindAssets(fileName + " t:ComputeShader"))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (System.IO.Path.GetFileNameWithoutExtension(path) != fileName) continue;
                shader = AssetDatabase.LoadAssetAtPath<ComputeShader>(path);
                return shader != null;
            }
            return false;
        }
#endif
        #endregion
    }
}
