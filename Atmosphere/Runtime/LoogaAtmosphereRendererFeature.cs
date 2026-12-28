using LoogaSoft.Shadows;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// Computes the sky atmosphere lookup textures and publishes the atmosphere shader globals.
    /// The transmittance and multiple scattering LUTs update when the atmosphere settings change.
    /// The sky view LUT, the aerial perspective volume and the distant sky light update for each Game and Scene
    /// camera before the skybox draws. Before the transparents, a full-screen pass applies the height fog, the aerial
    /// perspective and the volumetric fog to the opaque scene (the Unreal fog pass).
    /// Without an active <see cref="LoogaSkyAtmosphere"/> the feature does nothing.
    /// </summary>
    [DisallowMultipleRendererFeature("Looga Sky Atmosphere")]
    public sealed class LoogaAtmosphereRendererFeature : ScriptableRendererFeature
    {
        private const string FeatureDisplayName = "Looga Sky Atmosphere";
        private const string ComputeResource = "LoogaAtmosphereLuts";
        private const string CloudComputeResource = "LoogaCloudMap";
        private const string FogShaderResource = "Looga Atmosphere Fog";
        private const int CloudMapSize = 512;

        /// <summary>
        /// Event of the volumetric fog and the fog pass: after the shadow keyword passes at BeforeRenderingTransparents.
        /// </summary>
        public const RenderPassEvent FogPassEvent = (RenderPassEvent)((int)RenderPassEvent.BeforeRenderingTransparents + 1);

        public const int TransmittanceLutWidth = 256;
        public const int TransmittanceLutHeight = 64;
        public const int MultipleScatteringLutSize = 32;
        public const int SkyViewLutWidth = 192;
        public const int SkyViewLutHeight = 104;
        // Unreal camera aerial perspective volume: 32 x 32 texels, 16 slices over 96 km, 4 samples for each slice.
        public const int AerialPerspectiveSize = 32;
        public const int AerialPerspectiveSlices = 16;
        public const float AerialPerspectiveDepthKm = 96f;
        public const float AerialPerspectiveSamplesPerSlice = 4f;
        // Altitude in km of the distant sky light samples (Unreal r.SkyAtmosphere.DistantSkyLightLUT.Altitude).
        public const float DistantSkyLightAltitudeKm = 6f;

        /// <summary>Draws the light shafts of the sun light (Unreal r.LightShaftQuality). It is not saved.</summary>
        public static bool LightShafts { get; set; } = true;

        /// <summary>
        /// Makes the cells of the volumetric fog this many times wider, higher and deeper than the grid of the feature. 2 = an
        /// eighth of the cells. It is not saved.
        /// </summary>
        public static int VolumetricFogCellScale { get; set; } = 1;

        [Header("Volumetric Fog")]
        // Default: Unreal High (16 px, 64 slices). Epic (8, 128) needs 8x the memory: 168 MB for each camera at 1440p.
        [Tooltip("Screen pixels for each froxel column. Unreal High 16, Epic 8.")]
        [Range(4, 32)]
        [SerializeField] private int _volumetricFogGridPixelSize = 16;

        [Tooltip("Depth slices of the volumetric fog. Unreal High 64, Epic 128.")]
        [Range(16, 256)]
        [SerializeField] private int _volumetricFogGridSizeZ = 64;

        [Header("Local Fog Volumes")]
        [Tooltip("Distance in m from the camera before any local fog volume shows (Unreal default 10 m).")]
        [Min(0f)]
        [SerializeField] private float _localFogVolumeStartDistance = 10f;

        private ComputeShader _compute;
        private ComputeShader _cloudCompute;
        private LoogaVolumetricFogRenderer _volumetricFog;
        private LoogaLocalFogVolumeRenderer _localFogVolumes;
        private LoogaLightShaftsRenderer _lightShafts;
        private RenderTexture _cloudMap;
        private int _cloudMapSeed = int.MinValue;
        private LutPass _pass;
        private SkyLightPass _skyLightPass;
        private RTHandle _transmittanceLut;
        private RTHandle _multipleScatteringLut;
        private RTHandle _skyViewLut;
        private RTHandle _aerialPerspective;
        private GraphicsBuffer _distantSkyLight;
        private Material _fogMaterial;
        private FogPass _fogPass;
        private readonly LutState _state = new LutState();
        private LoogaSkyStarsRenderer _stars;
        private LoogaSkyBodyRenderer _bodies;
        private LoogaSkyCloudsRenderer _clouds;
        private LoogaSkyLightCapture _skyLight;
        private ReflectionPass _reflectionPass;

        // The atmosphere that the base LUTs hold. The pass updates it when it records a rebuild.
        private sealed class LutState
        {
            public EntityId AtmosphereId;
            public int AtmosphereVersion = -1;
        }

        #region Built-in
        static LoogaAtmosphereRendererFeature()
        {
            // The froxels of the volumetric fog read the shadow pages.
            LoogaShadowPageReaders.Add(static _ => LoogaSkyAtmosphere.Active && LoogaHeightFog.Active is { VolumetricFog: true });
        }

        public override void Create()
        {
            name = FeatureDisplayName;
            LoogaSkyCloudsRenderer.SetShadowOff();
            _pass ??= new LutPass();
            _skyLightPass ??= new SkyLightPass { renderPassEvent = RenderPassEvent.AfterRenderingOpaques };
            _reflectionPass ??= new ReflectionPass();
            _reflectionPass.renderPassEvent = RenderPassEvent.BeforeRenderingPrePasses;
            _fogPass ??= new FogPass();
            // After the passes that restore the main light shadow keywords for transparents (URP screen space shadows,
            // Looga Shadows pages): the volumetric fog reads the shadows at 3D positions with those keywords. URP
            // copies the opaque colour before this, so refraction reads the scene without fog.
            _fogPass.renderPassEvent = FogPassEvent;
            _fogPass.ConfigureInput(ScriptableRenderPassInput.Depth);
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            CameraType cameraType = renderingData.cameraData.cameraType;
            if (cameraType != CameraType.Game && cameraType != CameraType.SceneView) return;

            LoogaSkyAtmosphere atmosphere = LoogaSkyAtmosphere.Active;
            if (atmosphere == null)
            {
                // Transparent shaders read the fog globals: turn them off, or they keep the last atmosphere.
                LoogaAtmosphereFogGlobals.SetOff();
                LoogaSkyCloudsRenderer.SetShadowOff();
                return;
            }

            if (_compute == null)
            {
                _compute = Resources.Load<ComputeShader>(ComputeResource);
                if (_compute == null) return;
            }

            AllocateLuts();
            LoogaAtmosphereParameters parameters = atmosphere.GetParameters();
            LoogaAtmosphereShaderGlobals.Set(parameters, atmosphere.SkyLuminanceFactor);
            LoogaAtmosphereShaderGlobals.SetSun(LoogaDirectionalLight.ActiveSun);
            LoogaAtmosphereShaderGlobals.SetLuts(_transmittanceLut, _multipleScatteringLut, _skyViewLut);

            EntityId atmosphereId = atmosphere.GetEntityId();
            bool rebuildBaseLuts = atmosphereId != _state.AtmosphereId || atmosphere.Version != _state.AtmosphereVersion;

            float cameraHeight = renderingData.cameraData.camera.transform.position.y;
            float viewHeight = parameters.BottomRadius +
                Mathf.Max((cameraHeight - parameters.GroundHeight) * 0.001f, LoogaAtmosphereMath.PlanetRadiusOffset);

            Vector3 cameraPosition = renderingData.cameraData.camera.transform.position;
            LoogaCloudLayer cloudLayer = LoogaCloudLayer.Active;
            Texture cloudMap = cloudLayer == null ? null :
                cloudLayer.CloudMap != null ? cloudLayer.CloudMap : GetGeneratedCloudMap(cloudLayer.Seed);
            LoogaAtmosphereShaderGlobals.SetCloudLayer(cloudLayer, cloudMap, cameraPosition, LoogaSky.MotionTime);

            _pass.Setup(_compute, _transmittanceLut, _multipleScatteringLut, _skyViewLut, _state, rebuildBaseLuts,
                atmosphereId, atmosphere.Version, viewHeight);

            // Aerial perspective volume over the view frustum, from the matrices without the GPU flip and jitter.
            Camera camera = renderingData.cameraData.camera;
            Matrix4x4 viewProjection = camera.nonJitteredProjectionMatrix * camera.worldToCameraMatrix;
            float sliceLengthKm = AerialPerspectiveDepthKm / AerialPerspectiveSlices;
            _pass.SetAerialPerspective(_aerialPerspective, _distantSkyLight, GetFrustumCorners(camera),
                new Vector4(AerialPerspectiveSlices, sliceLengthKm, atmosphere.AerialPerspectiveStartDepth,
                    AerialPerspectiveSamplesPerSlice),
                new Vector4(atmosphere.AerialPerspectiveViewDistanceScale, DistantSkyLightAltitudeKm, 0f, 0f));
            LoogaAtmosphereFogGlobals.SetAerialPerspective(true, AerialPerspectiveSlices, sliceLengthKm,
                atmosphere.AerialPerspectiveStartDepth, viewProjection);

            // The sky light captures after the sky view LUT of one camera in each frame. Every camera reads the last
            // reflection: URP binds its own sky reflection for each camera, so an early pass binds ours again.
            _stars ??= new LoogaSkyStarsRenderer();
            _bodies ??= new LoogaSkyBodyRenderer();
            _clouds ??= new LoogaSkyCloudsRenderer();
            _skyLight ??= new LoogaSkyLightCapture(_stars, _bodies, _clouds);
            LoogaSkyLight skyLight = LoogaSkyLight.Active;
            bool capture = skyLight != null && _skyLight.ShouldCapture(skyLight, cameraType, viewHeight);
            // The LUTs need nothing of the scene, and clouds that start after the G-buffer read them.
            ScriptableRenderPass cloudPass = _clouds.Setup(camera, parameters);
            bool earlyClouds = cloudPass != null && LoogaSkyCloudsRenderer.StartsEarly;
            _pass.renderPassEvent = earlyClouds ? RenderPassEvent.AfterRenderingGbuffer : RenderPassEvent.AfterRenderingOpaques;
            renderer.EnqueuePass(_pass);
            if (earlyClouds) renderer.EnqueuePass(_clouds.EarlyPass);
            if (capture)
            {
                _skyLightPass.Setup(_skyLight, skyLight, viewHeight);
                renderer.EnqueuePass(_skyLightPass);
            }

            // The bodies cover the stars, so they draw after them.
            ScriptableRenderPass starPass = _stars.Setup();
            if (starPass != null) renderer.EnqueuePass(starPass);

            ScriptableRenderPass bodyPass = _bodies.Setup();
            if (bodyPass != null) renderer.EnqueuePass(bodyPass);

            // The clouds cover the stars and the bodies.
            if (cloudPass != null) renderer.EnqueuePass(cloudPass);

            RenderTexture reflection = skyLight != null && skyLight.RealTimeCapture ? _skyLight.Reflection : null;
            if (reflection != null)
            {
                _reflectionPass ??= new ReflectionPass { renderPassEvent = RenderPassEvent.BeforeRenderingPrePasses };
                _reflectionPass.Setup(reflection, skyLight.Intensity);
                renderer.EnqueuePass(_reflectionPass);
            }

            LoogaAtmosphereFogGlobals.SetHeightFog(LoogaHeightFog.Active, atmosphere.HeightFogContribution,
                LoogaDirectionalLight.ActiveSun, skyLight, reflection, reflection != null ? _skyLight.Haze : null, cameraPosition.y);

            LoogaVolumetricLighting lighting =
                LoogaAtmosphereFogGlobals.SetVolumetricLighting(LoogaDirectionalLight.ActiveSun, skyLight);
            _localFogVolumes ??= new LoogaLocalFogVolumeRenderer();
            _localFogVolumes.Setup(camera, _localFogVolumeStartDistance);

            // Light shafts: the occlusion pass goes before the fog pass, which reads it.
            _lightShafts ??= new LoogaLightShaftsRenderer();
            _lightShafts.Setup(LightShafts ? LoogaDirectionalLight.ActiveSun : null, camera, out bool shaftOcclusion, out bool shaftBloom);
            if (shaftOcclusion) renderer.EnqueuePass(_lightShafts.OcclusionPass);
            if (shaftBloom) renderer.EnqueuePass(_lightShafts.BloomPass);

            _volumetricFog ??= new LoogaVolumetricFogRenderer();
            RenderTextureDescriptor target = renderingData.cameraData.cameraTargetDescriptor;
            int cellScale = Mathf.Max(1, VolumetricFogCellScale);
            if (_volumetricFog.Setup(camera, target.width, target.height, _volumetricFogGridPixelSize * cellScale,
                    _volumetricFogGridSizeZ / cellScale, LoogaHeightFog.Active, lighting, _localFogVolumes, viewProjection,
                    GetFrustumCorners(camera)))
            {
                renderer.EnqueuePass(_volumetricFog.Pass);
            }
            if (GetFogMaterial() != null)
            {
                _fogPass.Setup(_fogMaterial, shaftOcclusion, cloudPass != null ? _clouds.PictureProperties : null);
                renderer.EnqueuePass(_fogPass);
            }
        }

        protected override void Dispose(bool disposing)
        {
            _transmittanceLut?.Release();
            _multipleScatteringLut?.Release();
            _skyViewLut?.Release();
            _aerialPerspective?.Release();
            _distantSkyLight?.Release();
            _transmittanceLut = null;
            _multipleScatteringLut = null;
            _skyViewLut = null;
            _aerialPerspective = null;
            _distantSkyLight = null;
            CoreUtils.Destroy(_fogMaterial);
            _fogMaterial = null;
            if (_cloudMap != null)
            {
                _cloudMap.Release();
                CoreUtils.Destroy(_cloudMap);
                _cloudMap = null;
            }

            _cloudMapSeed = int.MinValue;
            _skyLight?.Dispose();
            _stars?.Dispose();
            _bodies?.Dispose();
            _clouds?.Dispose();
            _volumetricFog?.Dispose();
            _volumetricFog = null;
            _localFogVolumes?.Dispose();
            _localFogVolumes = null;
            _lightShafts?.Dispose();
            _lightShafts = null;
            _state.AtmosphereVersion = -1;
            _pass = null;
            _skyLightPass = null;
            base.Dispose(disposing);
        }
        #endregion

        #region Lookup Textures
        private void AllocateLuts()
        {
            if (_transmittanceLut != null && _transmittanceLut.rt != null && _transmittanceLut.rt.IsCreated()) return;

            _transmittanceLut?.Release();
            _multipleScatteringLut?.Release();
            _skyViewLut?.Release();
            _transmittanceLut = AllocateLut(TransmittanceLutWidth, TransmittanceLutHeight, "Looga Atmosphere Transmittance");
            _multipleScatteringLut = AllocateLut(MultipleScatteringLutSize, MultipleScatteringLutSize,
                "Looga Atmosphere Multiple Scattering");
            _skyViewLut = AllocateLut(SkyViewLutWidth, SkyViewLutHeight, "Looga Atmosphere Sky View");
            _aerialPerspective?.Release();
            _aerialPerspective = RTHandles.Alloc(AerialPerspectiveSize, AerialPerspectiveSize,
                GraphicsFormat.R16G16B16A16_SFloat, slices: AerialPerspectiveSlices, filterMode: FilterMode.Bilinear,
                wrapMode: TextureWrapMode.Clamp, dimension: TextureDimension.Tex3D, enableRandomWrite: true,
                name: "Looga Atmosphere Aerial Perspective");
            _distantSkyLight?.Release();
            _distantSkyLight = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, sizeof(float) * 4)
            {
                name = "Looga Atmosphere Distant Sky Light"
            };
            Shader.SetGlobalTexture(LoogaAtmosphereFogGlobals.AerialPerspectiveId, _aerialPerspective.rt);
            Shader.SetGlobalBuffer(LoogaAtmosphereFogGlobals.DistantSkyLightId, _distantSkyLight);
            // New textures hold no data. The next pass builds every LUT.
            _state.AtmosphereVersion = -1;
        }

        private Material GetFogMaterial()
        {
            if (_fogMaterial != null) return _fogMaterial;

            Shader shader = Resources.Load<Shader>(FogShaderResource);
            if (shader == null) return null;

            _fogMaterial = CoreUtils.CreateEngineMaterial(shader);
            return _fogMaterial;
        }

        // World directions from the camera to the far plane corners: bottom left, bottom right, top left, top right.
        private readonly Vector4[] _frustumCorners = new Vector4[4];

        private Vector4[] GetFrustumCorners(Camera camera)
        {
            Matrix4x4 inverseProjection = camera.nonJitteredProjectionMatrix.inverse;
            Matrix4x4 cameraToWorld = camera.cameraToWorldMatrix;
            for (int corner = 0; corner < 4; corner++)
            {
                var ndc = new Vector3((corner & 1) == 0 ? -1f : 1f, (corner & 2) == 0 ? -1f : 1f, 1f);
                Vector3 direction = cameraToWorld.MultiplyVector(inverseProjection.MultiplyPoint(ndc));
                _frustumCorners[corner] = new Vector4(direction.x, direction.y, direction.z, 0f);
            }

            return _frustumCorners;
        }

        // The generated cloud map is built once for each seed, outside the render graph: it is a one-off.
        private Texture GetGeneratedCloudMap(int seed)
        {
            if (_cloudMap != null && _cloudMap.IsCreated() && _cloudMapSeed == seed) return _cloudMap;

            if (_cloudCompute == null)
            {
                _cloudCompute = Resources.Load<ComputeShader>(CloudComputeResource);
                if (_cloudCompute == null) return null;
            }

            if (_cloudMap == null || !_cloudMap.IsCreated())
            {
                if (_cloudMap != null) CoreUtils.Destroy(_cloudMap);
                _cloudMap = new RenderTexture(CloudMapSize, CloudMapSize, 0, GraphicsFormat.R16G16B16A16_SFloat)
                {
                    name = "Looga Cloud Layer Map",
                    enableRandomWrite = true,
                    useMipMap = true,
                    autoGenerateMips = false,
                    wrapMode = TextureWrapMode.Repeat,
                    filterMode = FilterMode.Trilinear,
                    hideFlags = HideFlags.HideAndDontSave
                };
                _cloudMap.Create();
            }

            int kernel = _cloudCompute.FindKernel("GenerateCloudMap");
            CommandBuffer cmd = CommandBufferPool.Get("Looga Cloud Layer Map");
            cmd.SetComputeTextureParam(_cloudCompute, kernel, LoogaAtmosphereShaderGlobals.CloudMapOutputId, _cloudMap);
            cmd.SetComputeVectorParam(_cloudCompute, LoogaAtmosphereShaderGlobals.CloudMapParamsId,
                new Vector4(CloudMapSize, (uint)seed, 0f, 0f));
            cmd.DispatchCompute(_cloudCompute, kernel, CloudMapSize / 8, CloudMapSize / 8, 1);
            cmd.GenerateMips(_cloudMap);
            Graphics.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
            _cloudMapSeed = seed;
            return _cloudMap;
        }

        private static RTHandle AllocateLut(int width, int height, string lutName)
        {
            return RTHandles.Alloc(width, height, GraphicsFormat.R16G16B16A16_SFloat, enableRandomWrite: true,
                filterMode: FilterMode.Bilinear, wrapMode: TextureWrapMode.Clamp, name: lutName);
        }
        #endregion

        private sealed class LutPass : ScriptableRenderPass
        {
            private ComputeShader _compute;
            private RTHandle _transmittanceLut;
            private RTHandle _multipleScatteringLut;
            private RTHandle _skyViewLut;
            private LutState _state;
            private bool _rebuildBaseLuts;
            private EntityId _atmosphereId;
            private int _atmosphereVersion;
            private float _viewHeight;
            private int _transmittanceKernel;
            private int _multipleScatteringKernel;
            private int _skyViewKernel;
            private int _aerialPerspectiveKernel;
            private int _distantSkyLightKernel;
            private RTHandle _aerialPerspective;
            private GraphicsBuffer _distantSkyLight;
            private readonly Vector4[] _frustumCorners = new Vector4[4];
            private Vector4 _volumeParams;
            private Vector4 _volumeParams2;
            private BaseRenderFunc<PassData, ComputeGraphContext> _renderFunc;

            private sealed class PassData
            {
                public ComputeShader compute;
                public TextureHandle transmittanceLut;
                public TextureHandle multipleScatteringLut;
                public TextureHandle skyViewLut;
                public TextureHandle aerialPerspective;
                public BufferHandle distantSkyLight;
                public readonly Vector4[] frustumCorners = new Vector4[4];
                public Vector4 volumeParams;
                public Vector4 volumeParams2;
                public bool rebuildBaseLuts;
                public float viewHeight;
                public int transmittanceKernel;
                public int multipleScatteringKernel;
                public int skyViewKernel;
                public int aerialPerspectiveKernel;
                public int distantSkyLightKernel;
            }

            public void Setup(ComputeShader compute, RTHandle transmittanceLut, RTHandle multipleScatteringLut,
                RTHandle skyViewLut, LutState state, bool rebuildBaseLuts, EntityId atmosphereId, int atmosphereVersion,
                float viewHeight)
            {
                if (_compute != compute)
                {
                    _transmittanceKernel = compute.FindKernel("TransmittanceLut");
                    _multipleScatteringKernel = compute.FindKernel("MultipleScatteringLut");
                    _skyViewKernel = compute.FindKernel("SkyViewLut");
                    _aerialPerspectiveKernel = compute.FindKernel("AerialPerspectiveLut");
                    _distantSkyLightKernel = compute.FindKernel("DistantSkyLight");
                }

                _compute = compute;
                _transmittanceLut = transmittanceLut;
                _multipleScatteringLut = multipleScatteringLut;
                _skyViewLut = skyViewLut;
                _state = state;
                _rebuildBaseLuts = rebuildBaseLuts;
                _atmosphereId = atmosphereId;
                _atmosphereVersion = atmosphereVersion;
                _viewHeight = viewHeight;
            }

            /// <summary>
            /// Sets the camera volume of this frame: far plane corner directions and the volume parameters.
            /// </summary>
            public void SetAerialPerspective(RTHandle aerialPerspective, GraphicsBuffer distantSkyLight,
                Vector4[] frustumCorners, Vector4 volumeParams, Vector4 volumeParams2)
            {
                _aerialPerspective = aerialPerspective;
                _distantSkyLight = distantSkyLight;
                frustumCorners.CopyTo(_frustumCorners, 0);
                _volumeParams = volumeParams;
                _volumeParams2 = volumeParams2;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                if (_compute == null) return;

                using IComputeRenderGraphBuilder builder =
                    renderGraph.AddComputePass("Looga Sky Atmosphere LUTs", out PassData passData);

                passData.compute = _compute;
                passData.transmittanceLut = renderGraph.ImportTexture(_transmittanceLut);
                passData.multipleScatteringLut = renderGraph.ImportTexture(_multipleScatteringLut);
                passData.skyViewLut = renderGraph.ImportTexture(_skyViewLut);
                LoogaSkyLutData luts = frameData.GetOrCreate<LoogaSkyLutData>();
                luts.Transmittance = passData.transmittanceLut;
                luts.SkyView = passData.skyViewLut;
                passData.rebuildBaseLuts = _rebuildBaseLuts;
                passData.viewHeight = _viewHeight;
                passData.transmittanceKernel = _transmittanceKernel;
                passData.multipleScatteringKernel = _multipleScatteringKernel;
                passData.skyViewKernel = _skyViewKernel;
                passData.aerialPerspective = renderGraph.ImportTexture(_aerialPerspective);
                passData.distantSkyLight = renderGraph.ImportBuffer(_distantSkyLight);
                _frustumCorners.CopyTo(passData.frustumCorners, 0);
                passData.volumeParams = _volumeParams;
                passData.volumeParams2 = _volumeParams2;
                passData.aerialPerspectiveKernel = _aerialPerspectiveKernel;
                passData.distantSkyLightKernel = _distantSkyLightKernel;

                builder.UseTexture(passData.transmittanceLut, AccessFlags.ReadWrite);
                builder.UseTexture(passData.multipleScatteringLut, AccessFlags.ReadWrite);
                builder.UseTexture(passData.skyViewLut, AccessFlags.Write);
                builder.UseTexture(passData.aerialPerspective, AccessFlags.Write);
                builder.UseBuffer(passData.distantSkyLight, AccessFlags.Write);
                // The skybox reads the LUTs as globals, so the graph cannot see the use. Keep the pass.
                builder.AllowPassCulling(false);
                builder.AllowGlobalStateModification(true);

                // The render function is cached. A new lambda for each frame allocates a delegate.
                builder.SetRenderFunc(_renderFunc ??= (PassData data, ComputeGraphContext context) =>
                {
                    ComputeCommandBuffer cmd = context.cmd;
                    LoogaAtmosphereShaderGlobals.SetComputeParameters(cmd, data.compute);
                    if (data.rebuildBaseLuts)
                    {
                        Dispatch(cmd, data.compute, data.transmittanceKernel, data, data.transmittanceLut,
                            TransmittanceLutWidth, TransmittanceLutHeight, false, false);
                        Dispatch(cmd, data.compute, data.multipleScatteringKernel, data, data.multipleScatteringLut,
                            MultipleScatteringLutSize, MultipleScatteringLutSize, true, false);
                    }

                    Dispatch(cmd, data.compute, data.skyViewKernel, data, data.skyViewLut, SkyViewLutWidth,
                        SkyViewLutHeight, true, true);
                    DispatchVolumes(cmd, data);
                });

                // The pass records the base LUTs once. Later frames reuse them until the settings change.
                if (_rebuildBaseLuts)
                {
                    _state.AtmosphereId = _atmosphereId;
                    _state.AtmosphereVersion = _atmosphereVersion;
                    _rebuildBaseLuts = false;
                }
            }

            // Aerial perspective volume and distant sky light: they read the transmittance and multiple scattering LUTs.
            private static void DispatchVolumes(ComputeCommandBuffer cmd, PassData data)
            {
                ComputeShader compute = data.compute;
                for (int corner = 0; corner < 4; corner++)
                {
                    cmd.SetComputeVectorParam(compute, LoogaAtmosphereFogGlobals.FrustumCornerIds[corner],
                        data.frustumCorners[corner]);
                }

                cmd.SetComputeVectorParam(compute, LoogaAtmosphereFogGlobals.VolumeParamsId, data.volumeParams);
                cmd.SetComputeVectorParam(compute, LoogaAtmosphereFogGlobals.VolumeParams2Id, data.volumeParams2);
                cmd.SetComputeVectorParam(compute, LoogaAtmosphereShaderGlobals.OutputParamsId,
                    new Vector4(AerialPerspectiveSize, AerialPerspectiveSize, data.viewHeight, 0f));

                int kernel = data.aerialPerspectiveKernel;
                cmd.SetComputeTextureParam(compute, kernel, LoogaAtmosphereShaderGlobals.TransmittanceLutId,
                    data.transmittanceLut);
                cmd.SetComputeTextureParam(compute, kernel, LoogaAtmosphereShaderGlobals.MultipleScatteringLutId,
                    data.multipleScatteringLut);
                cmd.SetComputeTextureParam(compute, kernel, LoogaAtmosphereFogGlobals.VolumeOutputId,
                    data.aerialPerspective);
                cmd.DispatchCompute(compute, kernel, AerialPerspectiveSize / 4, AerialPerspectiveSize / 4,
                    AerialPerspectiveSlices / 4);

                kernel = data.distantSkyLightKernel;
                cmd.SetComputeTextureParam(compute, kernel, LoogaAtmosphereShaderGlobals.TransmittanceLutId,
                    data.transmittanceLut);
                cmd.SetComputeTextureParam(compute, kernel, LoogaAtmosphereShaderGlobals.MultipleScatteringLutId,
                    data.multipleScatteringLut);
                cmd.SetComputeBufferParam(compute, kernel, LoogaAtmosphereFogGlobals.DistantSkyLightOutputId,
                    (GraphicsBuffer)data.distantSkyLight);
                cmd.DispatchCompute(compute, kernel, 1, 1, 1);
            }

            // A kernel binds only the LUTs that it reads, so no texture is an input and the output of one dispatch.
            private static void Dispatch(ComputeCommandBuffer cmd, ComputeShader compute, int kernel, PassData data,
                TextureHandle output, int width, int height, bool readTransmittance, bool readMultipleScattering)
            {
                if (readTransmittance)
                {
                    cmd.SetComputeTextureParam(compute, kernel, LoogaAtmosphereShaderGlobals.TransmittanceLutId,
                        data.transmittanceLut);
                }

                if (readMultipleScattering)
                {
                    cmd.SetComputeTextureParam(compute, kernel, LoogaAtmosphereShaderGlobals.MultipleScatteringLutId,
                        data.multipleScatteringLut);
                }

                cmd.SetComputeTextureParam(compute, kernel, LoogaAtmosphereShaderGlobals.OutputId, output);
                cmd.SetComputeVectorParam(compute, LoogaAtmosphereShaderGlobals.OutputParamsId,
                    new Vector4(width, height, data.viewHeight, 0f));
                cmd.DispatchCompute(compute, kernel, (width + 7) / 8, (height + 7) / 8, 1);
            }
        }

        /// <summary>
        /// Captures the sky light after the opaque scene. It reads the LUTs of this camera.
        /// </summary>
        private sealed class SkyLightPass : ScriptableRenderPass
        {
            private LoogaSkyLightCapture _capture;
            private LoogaSkyLight _light;
            private float _viewHeight;

            public void Setup(LoogaSkyLightCapture capture, LoogaSkyLight light, float viewHeight)
            {
                _capture = capture;
                _light = light;
                _viewHeight = viewHeight;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                if (_light != null) _capture.Record(renderGraph, _light, _viewHeight);
            }
        }

        /// <summary>
        /// Full-screen height fog and aerial perspective over the opaque scene and the sky (the Unreal fog pass).
        /// It blends color x transmittance + in-scattering and reads the camera depth texture.
        /// </summary>
        private sealed class FogPass : ScriptableRenderPass
        {
            private Material _material;
            private bool _lightShaftOcclusion;
            private MaterialPropertyBlock _clouds;
            private BaseRenderFunc<PassData, RasterGraphContext> _renderFunc;

            private sealed class PassData
            {
                public Material material;
                public MaterialPropertyBlock clouds;
            }

            /// <param name="clouds">The cloud picture of this camera, or null without volumetric clouds.</param>
            public void Setup(Material material, bool lightShaftOcclusion, MaterialPropertyBlock clouds)
            {
                _material = material;
                _lightShaftOcclusion = lightShaftOcclusion;
                _clouds = clouds;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                if (_material == null) return;

                UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                if (!resourceData.cameraDepthTexture.IsValid()) return;

                using IRasterRenderGraphBuilder builder =
                    renderGraph.AddRasterRenderPass("Looga Atmosphere Fog", out PassData passData);
                passData.material = _material;
                passData.clouds = _clouds;
                builder.SetRenderAttachment(resourceData.activeColorTexture, 0);
                builder.UseTexture(resourceData.cameraDepthTexture);
                // The light shaft occlusion pass sets its result as a global before this pass.
                if (_lightShaftOcclusion) builder.UseGlobalTexture(LoogaLightShaftsRenderer.OcclusionId);
                builder.SetRenderFunc(_renderFunc ??= (PassData data, RasterGraphContext context) =>
                {
                    context.cmd.DrawProcedural(Matrix4x4.identity, data.material, data.clouds != null ? 1 : 0,
                        MeshTopology.Triangles, 3, 1, data.clouds);
                });
            }
        }

        /// <summary>
        /// Binds the sky light reflection as URP's sky reflection fallback (_GlossyEnvironmentCubeMap), after URP's own
        /// per-camera setup and before any geometry pass.
        /// </summary>
        private sealed class ReflectionPass : ScriptableRenderPass
        {
            private static readonly int GlossyEnvironmentCubeMapId = Shader.PropertyToID("_GlossyEnvironmentCubeMap");
            private static readonly int GlossyEnvironmentCubeMapHdrId = Shader.PropertyToID("_GlossyEnvironmentCubeMap_HDR");

            private RenderTexture _reflection;
            private float _intensity;
            private BaseRenderFunc<PassData, UnsafeGraphContext> _renderFunc;

            private sealed class PassData
            {
                public RenderTexture reflection;
                public float intensity;
            }

            public void Setup(RenderTexture reflection, float intensity)
            {
                _reflection = reflection;
                _intensity = intensity;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                if (_reflection == null) return;

                using IUnsafeRenderGraphBuilder builder =
                    renderGraph.AddUnsafePass("Looga Sky Light Reflection", out PassData passData);
                passData.reflection = _reflection;
                passData.intensity = _intensity;
                builder.AllowPassCulling(false);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc(_renderFunc ??= (PassData data, UnsafeGraphContext context) =>
                {
                    // Linear HDR texture: the decode is a plain scale by the sky light intensity.
                    context.cmd.SetGlobalTexture(GlossyEnvironmentCubeMapId, data.reflection);
                    context.cmd.SetGlobalVector(GlossyEnvironmentCubeMapHdrId, new Vector4(data.intensity, 1f, 0f, 0f));
                });
            }
        }
    }
}
