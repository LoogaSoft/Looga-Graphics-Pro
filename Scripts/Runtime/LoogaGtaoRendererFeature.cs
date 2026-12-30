using LoogaSoft.Instancing;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace LoogaSoft.Lighting
{
    [DisallowMultipleRendererFeature("Looga GTAO")]
    public sealed class LoogaGtaoRendererFeature : ScriptableRendererFeature
    {
        private const string FeatureDisplayName = "Looga GTAO";
        private const float MinRadiusPixels = 4.0f;
        private const float MaxRadiusPixels = 180.0f;

        public enum GtaoDebugMode
        {
            Off = 0,
            Occlusion = 1,
            OcclusionLoss = 2,
            BentNormal = 3,
            BentNormalDifference = 4,
            MaterialAO = 5,
            CombinedAO = 6
        }

        [InspectorName("Enable")]
        [GraphicsOptionField("looga.ambient-occlusion")]
        public bool enable = true;

        [InspectorName("Generate Bent Normals")]
        public bool generateBentNormals = true;

        [InspectorName("Debug Mode")]
        public GtaoDebugMode debugMode;

        [InspectorName("Radius"), Range(0.05f, 3.0f)]
        public float radius = 0.3f;

        [InspectorName("Intensity"), Range(0.0f, 6.0f)]
        public float intensity = 1.0f;

        [InspectorName("Slice Count"), Range(1, 8)]
        public int sliceCount = 3;

        [InspectorName("Step Count"), Range(2, 16)]
        public int stepCount = 8;

        [InspectorName("Direct Light Strength"), Range(0.0f, 1.0f)]
        public float directLightStrength = 0.5f;

        [InspectorName("Indirect Light Strength"), Range(0.0f, 1.0f)]
        public float indirectLightStrength = 1.0f;

        [InspectorName("Blur Radius"), Range(0, 4)]
        public int blurRadius = 2;

        [InspectorName("Half Resolution")]
        [Tooltip("Computes and blurs GTAO at half width and height. A depth and normal aware upsample writes the " +
                 "full resolution result.")]
        [GraphicsOptionField("looga.ambient-occlusion")]
        public bool halfResolution;

        /// <summary>Temporary ambient occlusion quality of a graphics option.</summary>
        public struct QualityLevel
        {
            /// <summary>False turns the effect off.</summary>
            public bool Enabled;
            /// <summary>True calculates the effect at half resolution.</summary>
            public bool HalfResolution;
            /// <summary>The largest slice count. 0 keeps the count of the feature.</summary>
            public int MaximumSlices;
            /// <summary>The largest step count. 0 keeps the count of the feature.</summary>
            public int MaximumSteps;
        }

        /// <summary>
        /// Replaces the resolution and limits the sample counts of all features while it is set. It is not saved. Null uses
        /// the values of the feature.
        /// </summary>
        public static QualityLevel? QualityOverride { get; set; }

        private bool IsEnabled => enable && QualityOverride is not { Enabled: false };
        private bool UsesHalfResolution => QualityOverride?.HalfResolution ?? halfResolution;
        private int Slices => Limit(sliceCount, QualityOverride?.MaximumSlices ?? 0);
        private int Steps => Limit(stepCount, QualityOverride?.MaximumSteps ?? 0);

        private static int Limit(int value, int maximum)
        {
            return maximum > 0 ? Mathf.Min(value, maximum) : value;
        }

        [HideInInspector]
        public ComputeShader gtaoCompute;

        [HideInInspector]
        public ComputeShader blurCompute;

        private LoogaGtaoPass _pass;
        private LoogaNearFieldPass _nearFieldPass;

        private static readonly int GtaoEnabledId = Shader.PropertyToID("_LoogaGTBNEnabled");
        private static readonly int DebugModeId = Shader.PropertyToID("_LoogaGTBNDebugMode");
        private static readonly int DirectStrengthId = Shader.PropertyToID("_GTBNDirectLightStrength");
        private static readonly int IndirectStrengthId = Shader.PropertyToID("_GTBNIndirectLightStrength");
        private static readonly int BentNormalsEnabledId = Shader.PropertyToID("_LoogaBentNormalsEnabled");

#if UNITY_EDITOR
        private void OnValidate()
        {
            bool needsSave = false;

            if (name != FeatureDisplayName)
            {
                name = FeatureDisplayName;
                needsSave = true;
            }

            AssignCompute(ref gtaoCompute, "LoogaGTBN", ref needsSave);
            AssignCompute(ref blurCompute, "LoogaGTBNBlur", ref needsSave);

            if (needsSave)
                EditorUtility.SetDirty(this);
        }

        private static void AssignCompute(
            ref ComputeShader compute,
            string assetName,
            ref bool needsSave)
        {
            if (compute != null)
                return;

            string[] guids = AssetDatabase.FindAssets($"{assetName} t:ComputeShader");
            if (guids.Length == 0)
                return;

            string path = AssetDatabase.GUIDToAssetPath(guids[0]);
            compute = AssetDatabase.LoadAssetAtPath<ComputeShader>(path);
            needsSave = compute != null;
        }
#endif

        public override void Create()
        {
            name = FeatureDisplayName;
            _pass ??= new LoogaGtaoPass();
        }

        public override void AddRenderPasses(
            ScriptableRenderer renderer,
            ref RenderingData renderingData)
        {
            CameraType cameraType = renderingData.cameraData.cameraType;
            bool supportedCamera = cameraType == CameraType.Game || cameraType == CameraType.SceneView;

            if (!supportedCamera)
                return;

            if (!isActive || !IsEnabled ||
                !IsDeferredPlusRenderer(renderer) ||
                gtaoCompute == null || blurCompute == null)
            {
                DisableGlobals();
                return;
            }

            Shader.SetGlobalInteger(GtaoEnabledId, 1);
            Shader.SetGlobalInteger(DebugModeId, (int)debugMode);
            Shader.SetGlobalFloat(DirectStrengthId, directLightStrength);
            Shader.SetGlobalFloat(IndirectStrengthId, indirectLightStrength);
            Shader.SetGlobalInteger(BentNormalsEnabledId, generateBentNormals ? 1 : 0);

            if (NearField)
            {
                _nearFieldPass ??= new LoogaNearFieldPass();
                if (_nearFieldPass.Setup(new LoogaNearFieldPass.Settings
                    {
                        Radius = radius,
                        MinimumPixels = MinRadiusPixels,
                        MaximumPixels = MaxRadiusPixels,
                        Slices = Slices,
                        Steps = Limit(NearFieldSteps, QualityOverride?.MaximumSteps ?? 0),
                        Scale = UsesHalfResolution ? 2 : 1,
                        IndirectStrength = indirectLightStrength,
                        PublishesDirection = generateBentNormals,
                        HasOctahedralNormals = UsesAccurateGBufferNormals(renderer),
                        IsAsync = UsesAsyncCompute
                    }))
                {
                    renderer.EnqueuePass(_nearFieldPass);
                    return;
                }
            }

            _pass ??= new LoogaGtaoPass();
            _pass.Setup(
                gtaoCompute,
                blurCompute,
                this,
                UsesAccurateGBufferNormals(renderer));
            renderer.EnqueuePass(_pass);
        }

        protected override void Dispose(bool disposing)
        {
            DisableGlobals();
            _pass = null;
            _nearFieldPass = null;
            base.Dispose(disposing);
        }

        private static void DisableGlobals()
        {
            Shader.SetGlobalInteger(GtaoEnabledId, 0);
            Shader.SetGlobalInteger(DebugModeId, 0);
            Shader.SetGlobalFloat(DirectStrengthId, 0.0f);
            Shader.SetGlobalFloat(IndirectStrengthId, 0.0f);
            Shader.SetGlobalInteger(BentNormalsEnabledId, 0);
        }

        private static bool UsesAccurateGBufferNormals(ScriptableRenderer renderer)
        {
            return UrpRendererProperties.UsesAccurateGBufferNormals(renderer);
        }

        private static bool IsDeferredPlusRenderer(ScriptableRenderer renderer)
        {
            return UrpRendererProperties.IsDeferredPlus(renderer);
        }

        /// <summary>
        /// Computes the occlusion on the async compute queue while the GPU draws the shadow maps. The result is the same.
        /// It works only in a player: the Unity editor runs async compute on the graphics queue, where it has no gain.
        /// </summary>
        public static bool AsyncCompute { get; set; } = true;

        private static bool UsesAsyncCompute => AsyncCompute && !Application.isEditor && SystemInfo.supportsAsyncCompute;

        // Before Looga GI, which reads the result (LoogaOcclusionData). With async compute: one step after the virtual geometry resolve
        // (AfterRenderingGbuffer), which writes normals. Looga GI and the shadow passes come one step later.
        internal static RenderPassEvent GetEvent(bool isAsync)
        {
            return isAsync ? RenderPassEvent.AfterRenderingGbuffer + 1 : RenderPassEvent.BeforeRenderingDeferredLights - 3;
        }

        /// <summary>
        /// True (default): at half resolution, a prepare kernel stores the depth and the view-space normal of each half
        /// resolution texel once, and the slice samples read this small texture instead of the full resolution depth and
        /// G-buffer normal (graphics option "AO Reduced Samples"). False: each sample reads the full resolution textures
        /// (comparisons).
        /// </summary>
        public static bool ReducedSamples { get; set; } = true;

        /// <summary>
        /// True: the near field replaces GTAO. It finds the part of the light that nearby surfaces block, and also the light that they
        /// reflect in the last picture, which the global illumination adds (graphics option "Near Field"). False: GTAO (comparisons).
        /// </summary>
        public static bool NearField { get; set; } = true;

        /// <summary>The samples of the near field on each side of a slice.</summary>
        public static int NearFieldSteps { get; set; } = 4;

        private sealed class LoogaGtaoPass : ScriptableRenderPass
        {
            private ComputeShader _gtaoCompute;
            private ComputeShader _blurCompute;
            private LoogaGtaoRendererFeature _feature;
            private bool _useAccurateGBufferNormals;
            private BaseRenderFunc<PassData, ComputeGraphContext> _renderFunc;
            private int _gtaoKernel;
            private int _blurHorizontalKernel;
            private int _blurVerticalKernel;
            private int _upsampleKernel;
            private int _prepareSamplesKernel;

            private static readonly int GtaoTextureId = Shader.PropertyToID("_GTBNTexture");
            private static readonly int FullSizeId = Shader.PropertyToID("_GTBNFullSize");
            private static readonly int ResolutionScaleId = Shader.PropertyToID("_GTBNResolutionScale");
            private static readonly int GBufferNormalsAreOctId = Shader.PropertyToID("_LoogaGBufferNormalsAreOct");
            private static readonly int BentNormalsEnabledId = Shader.PropertyToID("_LoogaBentNormalsEnabled");
            private static readonly int ReducedSamplesId = Shader.PropertyToID("_LoogaGtaoReducedSamples");
            private static readonly int SamplesId = Shader.PropertyToID("_LoogaGtaoSamples");
            private static readonly int SamplesTargetId = Shader.PropertyToID("_RW_GtaoSamples");
            private static readonly int DepthTextureId = Shader.PropertyToID("_LoogaGtaoDepthTexture");

            public LoogaGtaoPass()
            {
                renderPassEvent = GetEvent(false);
            }

            public void Setup(
                ComputeShader gtaoCompute,
                ComputeShader blurCompute,
                LoogaGtaoRendererFeature feature,
                bool useAccurateGBufferNormals)
            {
                _gtaoCompute = gtaoCompute;
                _blurCompute = blurCompute;
                _feature = feature;
                _useAccurateGBufferNormals = useAccurateGBufferNormals;

                _gtaoKernel = _gtaoCompute.FindKernel("CSMain");
                _blurHorizontalKernel = _blurCompute.FindKernel("BlurHorizontal");
                _blurVerticalKernel = _blurCompute.FindKernel("BlurVertical");
                _upsampleKernel = _blurCompute.FindKernel("Upsample");
                _prepareSamplesKernel = _gtaoCompute.HasKernel("PrepareSamples") ? _gtaoCompute.FindKernel("PrepareSamples") : -1;
                renderPassEvent = GetEvent(UsesAsyncCompute);
            }

            public override void RecordRenderGraph(
                RenderGraph renderGraph,
                ContextContainer frameData)
            {
                if (_gtaoCompute == null || _blurCompute == null)
                    return;

                UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();

                RenderTextureDescriptor descriptor = cameraData.cameraTargetDescriptor;
                // A direction and a visibility from 0 to 1: 8 bits for each, as the ambient occlusion and the bent normal of
                // Unreal. Half floats take twice the memory (63 MB at 4K).
                descriptor.graphicsFormat = GraphicsFormat.R8G8B8A8_UNorm;
                descriptor.depthBufferBits = 0;
                descriptor.enableRandomWrite = true;
                int fullWidth = descriptor.width;
                int fullHeight = descriptor.height;

                // Half resolution computes and blurs on a grid of 2x2 blocks, then upsamples into the shared target.
                int resolutionScale = _feature.UsesHalfResolution ? 2 : 1;
                RenderTextureDescriptor workDescriptor = descriptor;
                workDescriptor.width = (fullWidth + resolutionScale - 1) / resolutionScale;
                workDescriptor.height = (fullHeight + resolutionScale - 1) / resolutionScale;

                TextureHandle gtaoTarget = renderGraph.CreateTexture(
                    new TextureDesc(descriptor)
                    {
                        name = "Looga GTAO Target",
                        enableRandomWrite = true
                    });
                TextureHandle workTarget = resolutionScale == 1 ? gtaoTarget : renderGraph.CreateTexture(
                    new TextureDesc(workDescriptor)
                    {
                        name = "Looga GTAO Half Target",
                        enableRandomWrite = true
                    });
                TextureHandle blurPingPong = renderGraph.CreateTexture(
                    new TextureDesc(workDescriptor)
                    {
                        name = "Looga GTAO Blur Ping Pong",
                        enableRandomWrite = true
                    });

                // The reduced samples (ReducedSamples) at half resolution; a 1 x 1 texture keeps the kernel input bound.
                bool reducedSamples = ReducedSamples && resolutionScale == 2 && _prepareSamplesKernel >= 0;
                int samplesWidth = reducedSamples ? workDescriptor.width : 1;
                int samplesHeight = reducedSamples ? workDescriptor.height : 1;
                TextureHandle samples = renderGraph.CreateTexture(
                    new TextureDesc(samplesWidth, samplesHeight)
                    {
                        name = "Looga GTAO Samples",
                        format = GraphicsFormat.R32G32_UInt,
                        enableRandomWrite = true
                    });

                using IComputeRenderGraphBuilder builder = renderGraph.AddComputePass<PassData>(
                    "Compute Looga GTAO",
                    out PassData passData);

                builder.EnableAsyncCompute(UsesAsyncCompute);
                passData.depthTexture = resourceData.activeDepthTexture;
                passData.normalsTexture = resourceData.gBuffer[2];
                passData.gtaoTarget = gtaoTarget;
                passData.workTarget = workTarget;
                passData.blurPingPong = blurPingPong;
                passData.samples = samples;
                passData.reducedSamples = reducedSamples;

                Matrix4x4 view = cameraData.camera.worldToCameraMatrix;
                Matrix4x4 projection = cameraData.camera.projectionMatrix;
                passData.projectionScale =
                    0.5f * cameraData.cameraTargetDescriptor.height * projection.m11;
                passData.targetWidth = fullWidth;
                passData.targetHeight = fullHeight;
                passData.workWidth = workDescriptor.width;
                passData.workHeight = workDescriptor.height;
                passData.resolutionScale = resolutionScale;

                if (passData.depthTexture.IsValid())
                    builder.UseTexture(passData.depthTexture, AccessFlags.Read);
                if (passData.normalsTexture.IsValid())
                    builder.UseTexture(passData.normalsTexture, AccessFlags.Read);

                builder.UseTexture(passData.gtaoTarget, AccessFlags.ReadWrite);
                if (resolutionScale != 1)
                    builder.UseTexture(passData.workTarget, AccessFlags.ReadWrite);
                builder.UseTexture(passData.blurPingPong, AccessFlags.ReadWrite);
                builder.UseTexture(passData.samples, AccessFlags.ReadWrite);
                builder.SetGlobalTextureAfterPass(gtaoTarget, GtaoTextureId);
                if (_feature.generateBentNormals)
                {
                    LoogaOcclusionData occlusion = frameData.GetOrCreate<LoogaOcclusionData>();
                    occlusion.Texture = gtaoTarget;
                    occlusion.IndirectStrength = _feature.indirectLightStrength;
                }
                builder.AllowGlobalStateModification(true);

                Matrix4x4 inverseProjection = projection.inverse;
                Vector3 GetViewRay(float ndcX, float ndcY)
                {
                    Vector4 viewPosition =
                        inverseProjection * new Vector4(ndcX, ndcY, 0.0f, 1.0f);
                    Vector3 ray = new Vector3(
                        viewPosition.x,
                        viewPosition.y,
                        viewPosition.z) / viewPosition.w;
                    return ray / -ray.z;
                }

                Vector3 bottomLeft = GetViewRay(-1.0f, -1.0f);
                passData.bottomLeftCorner = bottomLeft;
                passData.xExtent = GetViewRay(1.0f, -1.0f) - bottomLeft;
                passData.yExtent = GetViewRay(-1.0f, 1.0f) - bottomLeft;
                passData.viewMatrix = view;
                passData.inverseViewMatrix = cameraData.camera.cameraToWorldMatrix;
                passData.useAccurateGBufferNormals = _useAccurateGBufferNormals;
                passData.generateBentNormals = _feature.generateBentNormals;

                // The render function is cached. A new lambda for each frame allocates a delegate.
                builder.SetRenderFunc(_renderFunc ??= (PassData data, ComputeGraphContext context) =>
                {
                    ComputeCommandBuffer commandBuffer = context.cmd;
                    int threadGroupsX = Mathf.CeilToInt(data.workWidth / 8.0f);
                    int threadGroupsY = Mathf.CeilToInt(data.workHeight / 8.0f);
                    var fullSize = new Vector4(
                        data.targetWidth,
                        data.targetHeight,
                        1.0f / data.targetWidth,
                        1.0f / data.targetHeight);
                    commandBuffer.SetComputeVectorParam(_gtaoCompute, FullSizeId, fullSize);
                    commandBuffer.SetComputeIntParam(_gtaoCompute, ResolutionScaleId, data.resolutionScale);
                    commandBuffer.SetComputeVectorParam(_blurCompute, FullSizeId, fullSize);
                    commandBuffer.SetComputeIntParam(_blurCompute, ResolutionScaleId, data.resolutionScale);

                    commandBuffer.SetComputeMatrixParam(
                        _gtaoCompute,
                        "_ViewMatrix",
                        data.viewMatrix);
                    commandBuffer.SetComputeMatrixParam(
                        _gtaoCompute,
                        "_InvViewMatrix",
                        data.inverseViewMatrix);
                    commandBuffer.SetComputeVectorParam(
                        _gtaoCompute,
                        "_GTBNParams1",
                        new Vector4(
                            _feature.radius,
                            MaxRadiusPixels,
                            _feature.Slices,
                            _feature.Steps));
                    commandBuffer.SetComputeVectorParam(
                        _gtaoCompute,
                        "_GTBNParams2",
                        new Vector4(
                            _feature.intensity,
                            0.0f,
                            data.projectionScale,
                            MinRadiusPixels));
                    commandBuffer.SetComputeIntParam(
                        _gtaoCompute,
                        GBufferNormalsAreOctId,
                        data.useAccurateGBufferNormals ? 1 : 0);
                    commandBuffer.SetComputeIntParam(
                        _gtaoCompute,
                        BentNormalsEnabledId,
                        data.generateBentNormals ? 1 : 0);

                    if (data.depthTexture.IsValid())
                    {
                        // Bind each kernel explicitly. Do not overwrite URP's
                        // global scene depth for subsequent renderer passes.
                        commandBuffer.SetComputeTextureParam(_gtaoCompute, _gtaoKernel, "_LoogaGtaoDepthTexture", data.depthTexture);
                        commandBuffer.SetComputeTextureParam(_blurCompute, _blurHorizontalKernel, "_LoogaGtaoDepthTexture", data.depthTexture);
                        commandBuffer.SetComputeTextureParam(_blurCompute, _blurVerticalKernel, "_LoogaGtaoDepthTexture", data.depthTexture);
                        commandBuffer.SetComputeTextureParam(_blurCompute, _upsampleKernel, "_LoogaGtaoDepthTexture", data.depthTexture);
                    }
                    if (data.normalsTexture.IsValid())
                        commandBuffer.SetGlobalTexture("_GBuffer2", data.normalsTexture);

                    commandBuffer.SetComputeVectorParam(
                        _gtaoCompute,
                        "_CameraViewBottomLeftCorner",
                        data.bottomLeftCorner);
                    commandBuffer.SetComputeVectorParam(
                        _gtaoCompute,
                        "_CameraViewXExtent",
                        data.xExtent);
                    commandBuffer.SetComputeVectorParam(
                        _gtaoCompute,
                        "_CameraViewYExtent",
                        data.yExtent);
                    commandBuffer.SetComputeTextureParam(
                        _gtaoCompute,
                        _gtaoKernel,
                        "_RW_GTBNTarget",
                        data.workTarget);
                    commandBuffer.SetComputeIntParam(_gtaoCompute, ReducedSamplesId, data.reducedSamples ? 1 : 0);
                    commandBuffer.SetComputeTextureParam(_gtaoCompute, _gtaoKernel, SamplesId, data.samples);
                    if (data.reducedSamples)
                    {
                        if (data.depthTexture.IsValid())
                        {
                            commandBuffer.SetComputeTextureParam(_gtaoCompute, _prepareSamplesKernel, DepthTextureId,
                                data.depthTexture);
                        }
                        commandBuffer.SetComputeTextureParam(_gtaoCompute, _prepareSamplesKernel, SamplesTargetId,
                            data.samples);
                        commandBuffer.DispatchCompute(_gtaoCompute, _prepareSamplesKernel, threadGroupsX, threadGroupsY,
                            1);
                    }
                    commandBuffer.DispatchCompute(
                        _gtaoCompute,
                        _gtaoKernel,
                        threadGroupsX,
                        threadGroupsY,
                        1);

                    commandBuffer.SetComputeFloatParam(
                        _blurCompute,
                        "_BlurRadius",
                        _feature.blurRadius);
                    commandBuffer.SetComputeVectorParam(
                        _blurCompute,
                        "_BlurDirection",
                        new Vector2(1.0f, 0.0f));
                    commandBuffer.SetComputeIntParam(
                        _blurCompute,
                        GBufferNormalsAreOctId,
                        data.useAccurateGBufferNormals ? 1 : 0);
                    commandBuffer.SetComputeTextureParam(
                        _blurCompute,
                        _blurHorizontalKernel,
                        "_SourceTex",
                        data.workTarget);
                    commandBuffer.SetComputeTextureParam(
                        _blurCompute,
                        _blurHorizontalKernel,
                        "_RW_BlurTarget",
                        data.blurPingPong);
                    commandBuffer.DispatchCompute(
                        _blurCompute,
                        _blurHorizontalKernel,
                        threadGroupsX,
                        threadGroupsY,
                        1);

                    commandBuffer.SetComputeVectorParam(
                        _blurCompute,
                        "_BlurDirection",
                        new Vector2(0.0f, 1.0f));
                    commandBuffer.SetComputeTextureParam(
                        _blurCompute,
                        _blurVerticalKernel,
                        "_SourceTex",
                        data.blurPingPong);
                    commandBuffer.SetComputeTextureParam(
                        _blurCompute,
                        _blurVerticalKernel,
                        "_RW_BlurTarget",
                        data.workTarget);
                    commandBuffer.DispatchCompute(
                        _blurCompute,
                        _blurVerticalKernel,
                        threadGroupsX,
                        threadGroupsY,
                        1);

                    if (data.resolutionScale == 1)
                        return;

                    commandBuffer.SetComputeTextureParam(
                        _blurCompute,
                        _upsampleKernel,
                        "_SourceTex",
                        data.workTarget);
                    commandBuffer.SetComputeTextureParam(
                        _blurCompute,
                        _upsampleKernel,
                        "_RW_UpsampleTarget",
                        data.gtaoTarget);
                    commandBuffer.DispatchCompute(
                        _blurCompute,
                        _upsampleKernel,
                        Mathf.CeilToInt(data.targetWidth / 8.0f),
                        Mathf.CeilToInt(data.targetHeight / 8.0f),
                        1);
                });
            }

            private sealed class PassData
            {
                public TextureHandle depthTexture;
                public TextureHandle normalsTexture;
                public TextureHandle gtaoTarget;
                // The GTAO and blur target. It is gtaoTarget at full resolution.
                public TextureHandle workTarget;
                public TextureHandle blurPingPong;
                public TextureHandle samples;
                public bool reducedSamples;
                public Vector4 bottomLeftCorner;
                public Vector4 xExtent;
                public Vector4 yExtent;
                public Matrix4x4 viewMatrix;
                public Matrix4x4 inverseViewMatrix;
                public float projectionScale;
                public int targetWidth;
                public int targetHeight;
                public int workWidth;
                public int workHeight;
                public int resolutionScale;
                public bool useAccurateGBufferNormals;
                public bool generateBentNormals;
            }
        }
    }
}
