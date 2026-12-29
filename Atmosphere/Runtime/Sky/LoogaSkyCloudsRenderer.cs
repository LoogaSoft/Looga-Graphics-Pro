using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.Atmosphere
{
    /// <summary>How sharp the volumetric clouds are on the screen.</summary>
    public enum LoogaSkyCloudQuality
    {
        /// <summary>The full screen resolution.</summary>
        High = 1,

        /// <summary>Half the screen resolution.</summary>
        Medium = 2,

        /// <summary>A third of the screen resolution.</summary>
        Low = 3
    }

    /// <summary>
    /// Draws the volumetric clouds of the active <see cref="LoogaSky"/>. A quarter of the picture gets new rays in each
    /// frame, and the last frames fill the rest. The clouds also go into the sky light capture and throw a shadow on the
    /// world (<c>LoogaCloudShadow.hlsl</c>). Without clouds there is no pass and no memory.
    /// </summary>
    public sealed class LoogaSkyCloudsRenderer : IDisposable
    {
        private const string MarchResource = "LoogaVolumetricClouds";
        private const string NoiseResource = "LoogaVolumetricCloudNoise";
        private const string ShaderResource = "Looga Volumetric Clouds";
        private const int ShapeSize = 128;
        private const int DetailSize = 64;
        private const int WeatherSize = 512;
        // CLOUD_HIGH_SIZE in the shader.
        private const int HighSize = 1024;
        private const float ShapeTileKm = 5.5f;
        private const float DetailTileKm = 0.8f;
        private const float HighTileKm = 60f;
        private const float HighAltitudeKm = 11f;
        private const float ForwardPhase = 0.8f;
        private const float OctaveGain = 0.55f;
        private const float OctaveReach = 0.3f;
        // The wind offset starts again after this distance, so it keeps its precision.
        private const double WindWrapKm = 1000.0;
        private const int ScreenBlock = 2;
        private const float ScreenWeight = 0.1f;
        private const int CaptureSize = 64;
        private const float CaptureStepLength = 2f;
        // The step length of the screen rays with FastRays.
        private const float FastStepLength = 2f;
        // Part of a new capture in the mix. A face updates in each sixth frame, so the mix follows in about two seconds.
        private const float CaptureWeight = 0.06f;
        // A larger turn of the sun (cosine of about 2 degrees) starts the capture again.
        private const float CaptureSunTurn = 0.9994f;
        private const int ShadowSize = 512;
        private const int ShadowBlock = 4;
        private const float ShadowWidthKm = 16.384f;
        // A lower sun throws the shadow as from this sine of the sun height. CLOUD_LOWEST_SUN in the shader.
        private const float ShadowSunHeight = 0.08f;
        // At this sine of the sun height the cloud shadows are gone.
        private const float LowestSunHeight = 0.02f;
        private const int UnusedFrames = 120;
        private const float JumpDistance = 200f;

        private static readonly int LayerId = Shader.PropertyToID("_CloudLayer");
        private static readonly int BaseId = Shader.PropertyToID("_CloudBase");
        private static readonly int ShapeId = Shader.PropertyToID("_CloudShape");
        private static readonly int TowerId = Shader.PropertyToID("_CloudTower");
        private static readonly int WindId = Shader.PropertyToID("_CloudWind");
        private static readonly int CameraId = Shader.PropertyToID("_CloudCamera");
        private static readonly int LightId = Shader.PropertyToID("_CloudLight");
        private static readonly int HighId = Shader.PropertyToID("_CloudHigh");
        private static readonly int TraceId = Shader.PropertyToID("_CloudTrace");
        private static readonly int ShapeNoiseId = Shader.PropertyToID("_CloudShapeNoise");
        private static readonly int DetailNoiseId = Shader.PropertyToID("_CloudDetailNoise");
        private static readonly int WeatherMapId = Shader.PropertyToID("_CloudWeatherMap");
        private static readonly int HighMapId = Shader.PropertyToID("_CloudHighMap");
        private static readonly int OutputId = Shader.PropertyToID("_CloudOutput");
        private static readonly int DistanceOutputId = Shader.PropertyToID("_CloudDistanceOutput");
        private static readonly int ShadowOutputId = Shader.PropertyToID("_CloudShadowOutput");
        private static readonly int HistoryId = Shader.PropertyToID("_CloudHistory");
        private static readonly int NewId = Shader.PropertyToID("_CloudNew");
        private static readonly int NewDistanceId = Shader.PropertyToID("_CloudNewDistance");
        private static readonly int OutputSizeId = Shader.PropertyToID("_CloudOutputSize");
        private static readonly int UpdateId = Shader.PropertyToID("_CloudUpdate");
        private static readonly int CornersId = Shader.PropertyToID("_CloudCorners");
        private static readonly int LastViewProjectionId = Shader.PropertyToID("_CloudLastViewProjection");
        private static readonly int CameraPositionId = Shader.PropertyToID("_CloudCameraPosition");
        private static readonly int WindStepId = Shader.PropertyToID("_CloudWindStep");
        private static readonly int ShadowMapSizeId = Shader.PropertyToID("_CloudShadowMap");
        private static readonly int SunMapId = Shader.PropertyToID("_CloudSunMap");
        private static readonly int PictureId = Shader.PropertyToID("_CloudPicture");
        private static readonly int PictureSizeId = Shader.PropertyToID("_CloudPictureSize");
        private static readonly int CaptureFacesId = Shader.PropertyToID("_CloudCaptureFaces");
        private static readonly int PictureDistanceId = Shader.PropertyToID("_CloudPictureDistance");
        private static readonly int MeanDistanceOutputId = Shader.PropertyToID("_CloudMeanDistanceOutput");
        private static readonly int MeanDistanceHistoryId = Shader.PropertyToID("_CloudMeanDistanceHistory");
        private static readonly int ClearLineId = Shader.PropertyToID("_CloudClearLine");
        private static readonly int ClearSizeId = Shader.PropertyToID("_CloudClearSize");
        private static readonly int SceneDepthId = Shader.PropertyToID("_CloudSceneDepth");
        private static readonly int DepthParamsId = Shader.PropertyToID("_CloudDepthParams");
        private static readonly int OcclusionId = Shader.PropertyToID("_CloudOcclusion");
        private static readonly int OcclusionOutputId = Shader.PropertyToID("_CloudOcclusionOutput");
        private static readonly int ViewProjectionId = Shader.PropertyToID("_CloudViewProjection");
        private static readonly int NoiseParamsId = Shader.PropertyToID("_NoiseParams");
        private static readonly int VolumeOutputId = Shader.PropertyToID("_VolumeOutput");
        private static readonly int MapOutputId = Shader.PropertyToID("_MapOutput");
        private static readonly int ShadowMapId = Shader.PropertyToID("_LoogaCloudShadowMap");
        private static readonly int ShadowPlaneId = Shader.PropertyToID("_LoogaCloudShadowPlane");
        private static readonly int ShadowOffsetId = Shader.PropertyToID("_LoogaCloudShadowOffset");

        private readonly Dictionary<Camera, CameraState> _states = new Dictionary<Camera, CameraState>();
        private readonly List<Camera> _unused = new List<Camera>();
        private ComputeShader _march;
        private Material _material;
        private MaterialPropertyBlock _captureProperties;
        private int _marchKernel;
        private int _resolveKernel;
        private int _shadowKernel;
        private int _captureKernel;
        private int _distanceKernel;
        private int _occlusionKernel;
        private RenderTexture _shape;
        private RenderTexture _detail;
        private RenderTexture _weather;
        private RenderTexture _high;
        private int _weatherSeed;
        private CameraState _current;

        /// <summary>The sharpness of the clouds in this session.</summary>
        public static LoogaSkyCloudQuality Quality { get; set; } = LoogaSkyCloudQuality.Medium;

        /// <summary>
        /// Takes longer steps through the clouds, and updates the shadow map and the sky light capture in turns: one of them in each
        /// frame. The place and the shape of the clouds and their shadows stay the same. The default is off.
        /// </summary>
        public static bool FastRays { get; set; }

        /// <summary>
        /// Computes the clouds on the async compute queue while the GPU filters the shadows and lights the scene. The clouds
        /// start after the G-buffer, so this needs a deferred renderer. The Unity editor uses the same order, but it runs
        /// async compute on the graphics queue, where it has no gain.
        /// </summary>
        public static bool AsyncCompute { get; set; } = true;

        /// <summary>True when the clouds start after the G-buffer in a deferred renderer.</summary>
        internal static bool StartsEarly => AsyncCompute && SystemInfo.supportsAsyncCompute;

        // The shader values of one moment.
        private struct CloudParameters
        {
            public Vector4 Layer;
            public Vector4 Base;
            public Vector4 Shape;
            public Vector4 Tower;
            public Vector4 Light;
            public Vector4 High;
            public Vector4 ClearLine;
            public Vector4 ClearSize;
            public Vector2 WindDirection;
            public double WindKm;
            public float ViewHeight;
            public Vector3 SunDirection;
            public float ShadowStrength;
            public float PlaneHeight;
            public float NearestKm;
        }

        /// <summary>True when the sky light capture can draw the clouds.</summary>
        internal bool HasCapture => _current != null && _current.HasCapture;

        /// <summary>The cloud picture of the last camera with clouds, for <c>LoogaCloudPicture.hlsl</c>.</summary>
        internal MaterialPropertyBlock PictureProperties => _current?.Properties;

        /// <summary>The pass that starts the clouds after the G-buffer (<see cref="StartsEarly"/>), after Setup.</summary>
        internal ScriptableRenderPass EarlyPass => _current?.EarlyPass;

        /// <summary>
        /// Returns the pass that draws the clouds in this frame, or null when there are no clouds. It also computes them when
        /// the early pass did not.
        /// </summary>
        internal ScriptableRenderPass Setup(Camera camera, in LoogaAtmosphereParameters atmosphere)
        {
            LoogaSkyProfile profile = LoogaSky.Active != null ? LoogaSky.Active.Profile : null;
            LoogaSkyVolumetricCloudSettings settings = LoogaSkyState.Current.VolumetricClouds;
            if (profile == null || !settings.amount.IsSet || !EnsureResources(profile.CloudField))
            {
                ReleaseMemory();
                SetShadowOff();
                return null;
            }

            ReleaseUnused();
            if (!_states.TryGetValue(camera, out CameraState state))
            {
                state = new CameraState(this);
                _states.Add(camera, state);
            }

            _current = state;
            state.LastFrame = Time.renderedFrameCount;
            state.Prepare(GetParameters(settings, profile.CloudField, atmosphere, camera.transform.position));
            return state.Pass;
        }

        /// <summary>
        /// Turns the cloud shadow off for all shaders. Compute shaders that read it (the volumetric fog) need a texture also
        /// when there are no clouds.
        /// </summary>
        internal static void SetShadowOff()
        {
            Shader.SetGlobalTexture(ShadowMapId, Texture2D.whiteTexture);
            Shader.SetGlobalVector(ShadowOffsetId, Vector4.zero);
        }

        /// <summary>Draws the clouds over the faces of the sky light capture.</summary>
        internal void DrawCapture(CommandBuffer cmd, RenderTexture faces)
        {
            if (!HasCapture) return;

            _captureProperties ??= new MaterialPropertyBlock();
            for (int face = 0; face < 6; face++)
            {
                _captureProperties.SetTexture(CaptureFacesId, _current.CaptureFaces);
                _captureProperties.SetVector(PictureSizeId, new Vector4(faces.width, face, 0f, 0f));
                cmd.SetRenderTarget(new RenderTargetIdentifier(faces, 0, CubemapFace.Unknown, face));
                cmd.DrawProcedural(Matrix4x4.identity, _material, 1, MeshTopology.Triangles, 3, 1, _captureProperties);
            }
        }

        public void Dispose()
        {
            ReleaseMemory();
            CoreUtils.Destroy(_material);
            _material = null;
        }

        private static CloudParameters GetParameters(LoogaSkyVolumetricCloudSettings settings, LoogaSkyCloudField field,
            in LoogaAtmosphereParameters atmosphere, Vector3 cameraPosition)
        {
            float angle = field.windDirection * Mathf.Deg2Rad;
            float altitude = settings.baseAltitude.Or(2.3f);
            Vector3 sun = Vector3.up;
            if (LoogaDirectionalLight.ActiveSun != null)
            {
                sun = LoogaDirectionalLight.ActiveSun.DirectionToSun;
            }
            else if (RenderSettings.sun != null)
            {
                sun = -RenderSettings.sun.transform.forward;
            }

            float cameraAltitude = Mathf.Max((cameraPosition.y - atmosphere.GroundHeight) * 0.001f, 0f);
            return new CloudParameters
            {
                Layer = new Vector4(altitude, settings.height.Or(1.8f), settings.amount.Value, settings.densityPerKm.Or(35f)),
                Base = new Vector4(settings.baseUnevenness.Or(0.5f), 0f, 0f, 0f),
                Shape = new Vector4(1f / ShapeTileKm, 1f / DetailTileKm, settings.edgeDetail.Or(0.5f),
                    1f / Mathf.Max(field.patternSizeKm, 1f)),
                Tower = new Vector4(field.stormPositionKm.x, field.stormPositionKm.y, field.stormRadiusKm,
                    Mathf.Max(field.stormTopKm, altitude + 1f)),
                Light = new Vector4(ForwardPhase, settings.skyLight.Or(1f), OctaveGain, OctaveReach),
                High = new Vector4(HighAltitudeKm, settings.highStreaks.Or(0f), settings.highRipples.Or(0f), 1f / HighTileKm),
                ClearLine = new Vector4(field.clearViewFromKm.x, field.clearViewFromKm.y, field.clearViewToKm.x,
                    field.clearViewToKm.y),
                ClearSize = new Vector4(field.clearViewStrength, field.clearViewWidthKm * 0.5f, 0f, 0f),
                WindDirection = new Vector2(Mathf.Sin(angle), Mathf.Cos(angle)),
                WindKm = LoogaSky.MotionTime * field.windSpeed * 0.001,
                ViewHeight = atmosphere.BottomRadius + Mathf.Max((cameraPosition.y - atmosphere.GroundHeight) * 0.001f,
                    LoogaAtmosphereMath.PlanetRadiusOffset),
                SunDirection = sun,
                ShadowStrength = settings.shadowStrength.Or(0.8f) * Mathf.InverseLerp(LowestSunHeight, 0.1f, sun.y),
                PlaneHeight = atmosphere.GroundHeight + altitude * 1000f,
                NearestKm = Mathf.Max(altitude - cameraAltitude, 0f) * 0.9f
            };
        }

        // Frees the pictures of cameras that do not render any more.
        private void ReleaseUnused()
        {
            _unused.Clear();
            foreach (KeyValuePair<Camera, CameraState> pair in _states)
            {
                if (pair.Key == null || Time.renderedFrameCount - pair.Value.LastFrame > UnusedFrames)
                {
                    _unused.Add(pair.Key);
                }
            }

            for (int index = 0; index < _unused.Count; index++)
            {
                _states[_unused[index]].Release();
                _states.Remove(_unused[index]);
            }
        }

        private void ReleaseMemory()
        {
            foreach (CameraState state in _states.Values)
            {
                state.Release();
            }

            _states.Clear();
            _current = null;
            Free(ref _shape);
            Free(ref _detail);
            Free(ref _weather);
            Free(ref _high);
        }

        #region Resources
        private bool EnsureResources(LoogaSkyCloudField field)
        {
            if (_march == null)
            {
                _march = Resources.Load<ComputeShader>(MarchResource);
                if (_march == null) return false;

                _marchKernel = _march.FindKernel("March");
                _resolveKernel = _march.FindKernel("Resolve");
                _shadowKernel = _march.FindKernel("Shadow");
                _captureKernel = _march.FindKernel("Capture");
                _distanceKernel = _march.FindKernel("Distance");
                _occlusionKernel = _march.FindKernel("Occlusion");
            }

            if (_material == null)
            {
                Shader shader = Resources.Load<Shader>(ShaderResource);
                if (shader == null) return false;

                _material = CoreUtils.CreateEngineMaterial(shader);
            }

            bool built = _shape != null && _shape.IsCreated();
            if (built && _weatherSeed == field.seed) return true;

            ComputeShader noise = Resources.Load<ComputeShader>(NoiseResource);
            if (noise == null) return false;

            CommandBuffer cmd = CommandBufferPool.Get("Looga Volumetric Cloud Noise");
            if (!built)
            {
                Free(ref _shape);
                Free(ref _detail);
                Free(ref _weather);
                Free(ref _high);
                _shape = CreateNoise(ShapeSize, ShapeSize, GraphicsFormat.R8_UNorm);
                _detail = CreateNoise(DetailSize, DetailSize, GraphicsFormat.R8_UNorm);
                _weather = CreateNoise(WeatherSize, 1, GraphicsFormat.R8G8B8A8_UNorm);
                _high = CreateNoise(HighSize, 1, GraphicsFormat.R8G8_UNorm);
                BuildNoise(cmd, noise, "Shape", _shape, 1);
                BuildNoise(cmd, noise, "Detail", _detail, 1);
                BuildNoise(cmd, noise, "High", _high, 1);
            }

            BuildNoise(cmd, noise, "Weather", _weather, field.seed);
            _weatherSeed = field.seed;
            Graphics.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
            return true;
        }

        private static void BuildNoise(CommandBuffer cmd, ComputeShader noise, string kernelName, RenderTexture target, int seed)
        {
            int kernel = noise.FindKernel(kernelName);
            bool volume = target.dimension == TextureDimension.Tex3D;
            int groups = target.width / (volume ? 4 : 8);
            cmd.SetComputeVectorParam(noise, NoiseParamsId, new Vector4(target.width, (uint)seed % 1024u, 0f, 0f));
            cmd.SetComputeTextureParam(noise, kernel, volume ? VolumeOutputId : MapOutputId, target);
            cmd.DispatchCompute(noise, kernel, groups, groups, volume ? groups : 1);
            cmd.GenerateMips(target);
        }

        private static RenderTexture CreateNoise(int size, int depth, GraphicsFormat format)
        {
            var texture = new RenderTexture(size, size, 0, format)
            {
                name = "Looga Cloud Noise",
                dimension = depth > 1 ? TextureDimension.Tex3D : TextureDimension.Tex2D,
                volumeDepth = depth,
                enableRandomWrite = true,
                useMipMap = true,
                autoGenerateMips = false,
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Trilinear,
                hideFlags = HideFlags.HideAndDontSave
            };
            texture.Create();
            return texture;
        }

        private static RTHandle CreatePicture(int width, int height, GraphicsFormat format, int slices = 1)
        {
            var texture = new RenderTexture(width, height, 0, format)
            {
                name = "Looga Clouds",
                dimension = slices > 1 ? TextureDimension.Tex2DArray : TextureDimension.Tex2D,
                volumeDepth = slices,
                enableRandomWrite = true,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.HideAndDontSave
            };
            texture.Create();
            // The handle owns the texture. The render graph can import only handles.
            return RTHandles.Alloc(texture, true);
        }

        private static void Free(ref RTHandle picture)
        {
            picture?.Release();
            picture = null;
        }

        private static void Free(ref RenderTexture texture)
        {
            if (texture == null) return;

            texture.Release();
            CoreUtils.Destroy(texture);
            texture = null;
        }
        #endregion

        /// <summary>The pictures of one camera.</summary>
        private sealed class CameraState
        {
            // Each texel of a 4 x 4 block once, far from the texel before it.
            private static readonly int[] ShadowOrder = { 0, 10, 2, 8, 5, 15, 7, 13, 1, 11, 3, 9, 4, 14, 6, 12 };
            private static readonly Vector2Int[] ScreenOrder =
            {
                new Vector2Int(0, 0), new Vector2Int(1, 1), new Vector2Int(1, 0), new Vector2Int(0, 1)
            };

            public readonly EarlyCloudPass EarlyPass;
            public readonly CloudPass Pass;
            public int LastFrame;

            public readonly MaterialPropertyBlock Properties = new MaterialPropertyBlock();

            private readonly LoogaSkyCloudsRenderer _owner;
            private readonly Vector4[] _corners = new Vector4[4];
            private readonly BaseRenderFunc<PrepareData, UnsafeGraphContext> _prepareFunc;
            private readonly BaseRenderFunc<MarchData, ComputeGraphContext> _marchFunc;
            private RTHandle _picture;
            private RTHandle _history;
            private RTHandle _new;
            private RTHandle _newDistance;
            private RTHandle _meanDistance;
            private RTHandle _meanDistanceHistory;
            private RTHandle _occlusion;
            private RTHandle _shadow;
            private RTHandle _capture;
            private RTHandle _captureFace;
            private Vector3 _captureSun;
            private CloudParameters _parameters;
            private bool _hasHistory;
            private ScreenValues _screen;
            private bool _hasShadow;
            private int _shadowFirst;
            private int _shadowCount;
            private bool _updatesCapture;
            private int _frame;
            private Vector3 _position;
            private double _windKm;
            private Matrix4x4 _viewProjection;

            // The values of the screen picture in this frame.
            private struct ScreenValues
            {
                public Vector4 OutputSize;
                public Vector4 Update;
                public Vector4 CameraPosition;
                public Vector4 WindStep;
                public Vector4 Trace;
                public Matrix4x4 LastViewProjection;
                public int Width;
                public int Height;
                public int NewWidth;
                public int NewHeight;
            }

            private sealed class PrepareData
            {
                public CameraState state;
                public Camera camera;
                public TextureHandle depth;
            }

            private sealed class MarchData
            {
                public CameraState state;
                public TextureHandle transmittance;
                public TextureHandle skyView;
                public TextureHandle sunMap;
                public TextureHandle occlusion;
                public TextureHandle newRays;
                public TextureHandle newDistance;
                public TextureHandle history;
                public TextureHandle picture;
                public TextureHandle meanDistanceHistory;
                public TextureHandle meanDistance;
            }

            public CameraState(LoogaSkyCloudsRenderer owner)
            {
                _owner = owner;
                _prepareFunc = (data, context) => data.state.PrepareMarch(
                    CommandBufferHelpers.GetNativeCommandBuffer(context.cmd), data.camera, data.depth);
                _marchFunc = (data, context) => data.state.March(context.cmd, data);
                // After the virtual geometry resolve (AfterRenderingGbuffer), which writes depth.
                EarlyPass = new EarlyCloudPass(this) { renderPassEvent = RenderPassEvent.AfterRenderingGbuffer + 1 };
                // URP copies the opaque colour after this event, so refraction in water shows the clouds.
                Pass = new CloudPass(this) { renderPassEvent = RenderPassEvent.AfterRenderingSkybox };
            }

            public bool HasCapture { get; private set; }
            public RenderTexture CaptureFaces => _capture?.rt;

            /// <summary>The picture of this frame in the render graph. Not valid when no pass computes the clouds.</summary>
            public TextureHandle Picture { get; private set; }

            /// <summary>Takes the values of this frame and binds the shadow map before the lighting pass.</summary>
            public void Prepare(in CloudParameters parameters)
            {
                _parameters = parameters;
                Picture = TextureHandle.nullHandle;
                if (parameters.ShadowStrength <= 0f || !_hasShadow)
                {
                    SetShadowOff();
                    return;
                }

                Vector3 sun = parameters.SunDirection;
                float slope = 1f / Mathf.Max(sun.y, ShadowSunHeight);
                Vector2 offset = GetWindOffset(ShadowWidthKm) * 1000f;
                Shader.SetGlobalTexture(ShadowMapId, _shadow);
                Shader.SetGlobalVector(ShadowPlaneId, new Vector4(parameters.PlaneHeight,
                    ShadowSize / (ShadowWidthKm * 1000f), sun.x * slope, sun.z * slope));
                Shader.SetGlobalVector(ShadowOffsetId,
                    new Vector4(offset.x, offset.y, parameters.ShadowStrength, ShadowSize));
            }

            /// <summary>
            /// Records the passes that compute the clouds. Only the rays and their filter can go on the async compute queue:
            /// the first pass reads the scene depth, which later graphics passes can write.
            /// </summary>
            public void RecordMarch(RenderGraph renderGraph, ContextContainer frameData, bool early)
            {
                UniversalResourceData resources = frameData.Get<UniversalResourceData>();
                UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
                if (!resources.activeColorTexture.IsValid() || !resources.activeDepthTexture.IsValid()) return;

                LoogaSkyLutData luts = frameData.Get<LoogaSkyLutData>();
                BeginFrame(cameraData.camera, cameraData.cameraTargetDescriptor.width,
                    cameraData.cameraTargetDescriptor.height);
                TextureHandle occlusion = renderGraph.ImportTexture(_occlusion);
                TextureHandle sunMap = _hasShadow ? renderGraph.ImportTexture(_shadow) :
                    renderGraph.defaultResources.whiteTexture;

                using (IUnsafeRenderGraphBuilder builder =
                    renderGraph.AddUnsafePass("Looga Volumetric Clouds Prepare", out PrepareData data))
                {
                    data.state = this;
                    data.camera = cameraData.camera;
                    data.depth = resources.activeDepthTexture;
                    builder.UseTexture(data.depth, AccessFlags.Read);
                    builder.UseTexture(luts.Transmittance, AccessFlags.Read);
                    builder.UseTexture(luts.SkyView, AccessFlags.Read);
                    builder.UseTexture(occlusion, AccessFlags.Write);
                    if (_hasShadow) builder.UseTexture(sunMap, AccessFlags.ReadWrite);
                    builder.AllowPassCulling(false);
                    builder.SetRenderFunc(_prepareFunc);
                }

                using (IComputeRenderGraphBuilder builder =
                    renderGraph.AddComputePass("Looga Volumetric Clouds", out MarchData data))
                {
                    data.state = this;
                    data.transmittance = luts.Transmittance;
                    data.skyView = luts.SkyView;
                    data.sunMap = sunMap;
                    data.occlusion = occlusion;
                    data.newRays = renderGraph.ImportTexture(_new);
                    data.newDistance = renderGraph.ImportTexture(_newDistance);
                    data.history = renderGraph.ImportTexture(_history);
                    data.picture = renderGraph.ImportTexture(_picture);
                    data.meanDistanceHistory = renderGraph.ImportTexture(_meanDistanceHistory);
                    data.meanDistance = renderGraph.ImportTexture(_meanDistance);
                    builder.UseTexture(data.transmittance, AccessFlags.Read);
                    builder.UseTexture(data.skyView, AccessFlags.Read);
                    builder.UseTexture(data.sunMap, AccessFlags.Read);
                    builder.UseTexture(data.occlusion, AccessFlags.Read);
                    builder.UseTexture(data.newRays, AccessFlags.ReadWrite);
                    builder.UseTexture(data.newDistance, AccessFlags.ReadWrite);
                    builder.UseTexture(data.history, AccessFlags.Read);
                    builder.UseTexture(data.picture, AccessFlags.Write);
                    builder.UseTexture(data.meanDistanceHistory, AccessFlags.Read);
                    builder.UseTexture(data.meanDistance, AccessFlags.Write);
                    builder.EnableAsyncCompute(early && !Application.isEditor);
                    builder.AllowPassCulling(false);
                    builder.SetRenderFunc(_marchFunc);
                    // The draw pass reads it, so the graphics queue waits there for the whole pass.
                    Picture = data.picture;
                }

                Properties.SetTexture(PictureId, _picture);
                Properties.SetVector(PictureSizeId,
                    new Vector4(_screen.Width, _screen.Height, _parameters.NearestKm, 0f));
                Properties.SetTexture(PictureDistanceId, _meanDistance);
                Properties.SetMatrix(ViewProjectionId, _viewProjection);
            }

            public void Draw(RasterCommandBuffer cmd)
            {
                cmd.DrawProcedural(Matrix4x4.identity, _owner._material, 0, MeshTopology.Triangles, 3, 1, Properties);
            }

            public void Release()
            {
                ReleasePictures();
                Free(ref _shadow);
                Free(ref _capture);
                Free(ref _captureFace);
                _hasShadow = false;
                HasCapture = false;
            }

            private void ReleasePictures()
            {
                Free(ref _picture);
                Free(ref _history);
                Free(ref _new);
                Free(ref _newDistance);
                Free(ref _meanDistance);
                Free(ref _meanDistanceHistory);
                Free(ref _occlusion);
                _hasHistory = false;
            }

            // The clouds move to the wind direction, so the pattern is read against it.
            private Vector2 GetWindOffset(double wrapKm)
            {
                return new Vector2((float)(-_parameters.WindKm * _parameters.WindDirection.x % wrapKm),
                    (float)(-_parameters.WindKm * _parameters.WindDirection.y % wrapKm));
            }

            // Takes the values of the frame. The passes read them later, in the same frame.
            private void BeginFrame(Camera camera, int width, int height)
            {
                _frame++;
                (_picture, _history) = (_history, _picture);
                (_meanDistance, _meanDistanceHistory) = (_meanDistanceHistory, _meanDistance);

                Vector3 position = camera.transform.position;
                if ((position - _position).sqrMagnitude > JumpDistance * JumpDistance) _hasHistory = false;

                // The number of the update of the shadow map and of the capture. FastRays updates one of them in each frame.
                int update = FastRays ? _frame / 2 : _frame;
                BeginShadow(update, !FastRays || _frame % 2 == 0);
                _updatesCapture = !HasCapture || !FastRays || _frame % 2 != 0;
                BeginScreen(camera, position, width, height);
                _position = position;
                _windKm = _parameters.WindKm;
                _hasHistory = true;
            }

            private void SetParameters(ComputeCommandBuffer cmd)
            {
                ComputeShader march = _owner._march;
                Vector3 position = _position;
                Vector2 wind = GetWindOffset(WindWrapKm);
                LoogaAtmosphereShaderGlobals.SetComputeParameters(cmd, march);
                cmd.SetComputeVectorParam(march, LayerId, _parameters.Layer);
                cmd.SetComputeVectorParam(march, BaseId, _parameters.Base);
                cmd.SetComputeVectorParam(march, ShapeId, _parameters.Shape);
                cmd.SetComputeVectorParam(march, TowerId, _parameters.Tower);
                cmd.SetComputeVectorParam(march, LightId, _parameters.Light);
                cmd.SetComputeVectorParam(march, HighId, _parameters.High);
                cmd.SetComputeVectorParam(march, ClearLineId, _parameters.ClearLine);
                cmd.SetComputeVectorParam(march, ClearSizeId, _parameters.ClearSize);
                cmd.SetComputeVectorParam(march, WindId,
                    new Vector4(wind.x, wind.y, _parameters.WindDirection.x, _parameters.WindDirection.y));
                cmd.SetComputeVectorParam(march, CameraId,
                    new Vector4(position.x * 0.001f, position.z * 0.001f, _parameters.ViewHeight, _frame % 65536));
            }

            // Shadow map, sky light faces and the hidden rays: small work on the graphics queue.
            private void PrepareMarch(CommandBuffer cmd, Camera camera, RTHandle depth)
            {
                SetParameters(CommandBufferHelpers.GetComputeCommandBuffer(cmd));
                MarchShadow(cmd);
                MarchCapture(cmd);
                FindHiddenRays(cmd, camera, depth);
            }

            private void Bind(CommandBuffer cmd, int kernel)
            {
                ComputeShader march = _owner._march;
                LoogaAtmosphereShaderGlobals.BindSkyTextures(cmd, march, kernel);
                cmd.SetComputeTextureParam(march, kernel, ShapeNoiseId, _owner._shape);
                cmd.SetComputeTextureParam(march, kernel, DetailNoiseId, _owner._detail);
                cmd.SetComputeTextureParam(march, kernel, WeatherMapId, _owner._weather);
                cmd.SetComputeTextureParam(march, kernel, HighMapId, _owner._high);
                // The kernel that writes the map cannot read it.
                bool readsMap = _hasShadow && kernel != _owner._shadowKernel;
                if (readsMap) cmd.SetComputeTextureParam(march, kernel, SunMapId, _shadow);
                else cmd.SetComputeTextureParam(march, kernel, SunMapId, Texture2D.whiteTexture);
                cmd.SetComputeVectorParam(march, ShadowMapSizeId, GetShadowMapSize(readsMap));
            }

            private static Vector4 GetShadowMapSize(bool readsMap)
            {
                return new Vector4(ShadowWidthKm, ShadowWidthKm / ShadowSize, readsMap ? 1f : 0f, 0f);
            }

            // Selects the parts of the shadow map for this frame: all of them for a new map.
            private void BeginShadow(int update, bool updates)
            {
                // The glow around the sun needs the map too, also when the land shows no cloud shadows.
                if (_parameters.SunDirection.y <= LowestSunHeight)
                {
                    _hasShadow = false;
                    return;
                }

                if (_shadow == null)
                {
                    _shadow = CreatePicture(ShadowSize, ShadowSize, GraphicsFormat.R8_UNorm);
                    // It repeats in the space of the clouds.
                    _shadow.rt.wrapMode = TextureWrapMode.Repeat;
                }

                const int parts = ShadowBlock * ShadowBlock;
                _shadowFirst = _hasShadow ? update % parts : 0;
                _shadowCount = !_hasShadow ? parts : updates ? 1 : 0;
                _hasShadow = true;
            }

            private void MarchShadow(CommandBuffer cmd)
            {
                if (!_hasShadow || _shadowCount == 0) return;

                ComputeShader march = _owner._march;
                int kernel = _owner._shadowKernel;
                const int groups = ShadowSize / (ShadowBlock * 8);
                Bind(cmd, kernel);
                cmd.SetComputeTextureParam(march, kernel, ShadowOutputId, _shadow);
                cmd.SetComputeVectorParam(march, UpdateId, new Vector4(ShadowBlock, 1f, 0f, 0f));
                for (int part = _shadowFirst; part < _shadowFirst + _shadowCount; part++)
                {
                    int cell = ShadowOrder[part];
                    cmd.SetComputeVectorParam(march, OutputSizeId,
                        new Vector4(ShadowSize, ShadowSize, cell % ShadowBlock, cell / ShadowBlock));
                    cmd.DispatchCompute(march, kernel, groups, groups, 1);
                }
            }

            // One face in each frame. The ambient light does not need more.
            private void MarchCapture(CommandBuffer cmd)
            {
                if (_capture == null)
                {
                    _capture = CreatePicture(CaptureSize, CaptureSize, GraphicsFormat.R16G16B16A16_SFloat, 6);
                    _captureFace = CreatePicture(CaptureSize, CaptureSize, GraphicsFormat.R16G16B16A16_SFloat);
                }

                if (Vector3.Dot(_captureSun, _parameters.SunDirection) < CaptureSunTurn)
                {
                    HasCapture = false;
                    _captureSun = _parameters.SunDirection;
                }

                if (HasCapture && !_updatesCapture) return;

                ComputeShader march = _owner._march;
                int kernel = _owner._captureKernel;
                Bind(cmd, kernel);
                cmd.SetComputeTextureParam(march, kernel, OutputId, _captureFace);
                cmd.SetComputeTextureParam(march, kernel, CaptureFacesId, _capture);
                cmd.SetComputeVectorParam(march, TraceId,
                    new Vector4(0.5f * Mathf.PI / CaptureSize, CaptureStepLength, 0f, 0f));
                cmd.SetComputeVectorParam(march, OutputSizeId, new Vector4(CaptureSize, CaptureSize, 0f, 0f));
                int first = HasCapture ? (FastRays ? _frame / 2 : _frame) % 6 : 0;
                int count = HasCapture ? 1 : 6;
                for (int face = first; face < first + count; face++)
                {
                    cmd.SetComputeVectorParam(march, UpdateId, new Vector4(1f, CaptureWeight, HasCapture ? 1f : 0f, face));
                    cmd.DispatchCompute(march, kernel, CaptureSize / 8, CaptureSize / 8, 1);
                    cmd.CopyTexture(_captureFace, 0, 0, _capture, face, 0);
                }

                HasCapture = true;
            }

            private void BeginScreen(Camera camera, Vector3 position, int width, int height)
            {
                int divider = Mathf.Clamp((int)Quality, 1, 4);
                _screen.Width = (width + divider - 1) / divider;
                _screen.Height = (height + divider - 1) / divider;
                _screen.NewWidth = (_screen.Width + ScreenBlock - 1) / ScreenBlock;
                _screen.NewHeight = (_screen.Height + ScreenBlock - 1) / ScreenBlock;
                if (_picture == null || _picture.rt.width != _screen.Width || _picture.rt.height != _screen.Height)
                {
                    ReleasePictures();
                    int newWidth = _screen.NewWidth;
                    int newHeight = _screen.NewHeight;
                    _picture = CreatePicture(_screen.Width, _screen.Height, GraphicsFormat.R16G16B16A16_SFloat);
                    _history = CreatePicture(_screen.Width, _screen.Height, GraphicsFormat.R16G16B16A16_SFloat);
                    _new = CreatePicture(newWidth, newHeight, GraphicsFormat.R16G16B16A16_SFloat);
                    _newDistance = CreatePicture(newWidth, newHeight, GraphicsFormat.R16_SFloat);
                    _meanDistance = CreatePicture((newWidth + 1) / 2, (newHeight + 1) / 2, GraphicsFormat.R16G16_SFloat);
                    _meanDistanceHistory = CreatePicture((newWidth + 1) / 2, (newHeight + 1) / 2, GraphicsFormat.R16G16_SFloat);
                    _occlusion = CreatePicture(newWidth, newHeight, GraphicsFormat.R16_SFloat);
                }

                SetCorners(camera);
                Matrix4x4 viewProjection = camera.nonJitteredProjectionMatrix * camera.worldToCameraMatrix;
                Vector2Int offset = ScreenOrder[_frame % ScreenOrder.Length];
                float windStep = (float)(_parameters.WindKm - _windKm) * 1000f;
                _screen.OutputSize = new Vector4(_screen.Width, _screen.Height, offset.x, offset.y);
                _screen.Update = new Vector4(ScreenBlock, ScreenWeight, _hasHistory ? 1f : 0f, 0f);
                _screen.CameraPosition = position;
                _screen.WindStep = _parameters.WindDirection * windStep;
                _screen.LastViewProjection = _hasHistory ? _viewProjection : viewProjection;
                _screen.Trace = new Vector4(camera.fieldOfView * Mathf.Deg2Rad / _screen.Height, FastRays ? FastStepLength : 1f, 0f, 0f);
                _viewProjection = viewProjection;
            }

            // The farthest scene depth of each block. March skips the rays where the scene hides the clouds.
            private void FindHiddenRays(CommandBuffer cmd, Camera camera, RTHandle depth)
            {
                ComputeShader march = _owner._march;
                int kernel = _owner._occlusionKernel;
                cmd.SetComputeVectorParam(march, OutputSizeId, _screen.OutputSize);
                cmd.SetComputeVectorParam(march, UpdateId, _screen.Update);
                if (depth != null && depth.rt != null)
                {
                    cmd.SetComputeTextureParam(march, kernel, SceneDepthId, depth, 0, RenderTextureSubElement.Depth);
                    cmd.SetComputeVectorParam(march, DepthParamsId, GetDepthParameters(camera, depth.rt.width, depth.rt.height));
                }
                else
                {
                    // The far plane everywhere: no ray is skipped.
                    cmd.SetComputeTextureParam(march, kernel, SceneDepthId, Texture2D.blackTexture);
                    cmd.SetComputeVectorParam(march, DepthParamsId, new Vector4(0f, 0f, 1f, 1f));
                }

                cmd.SetComputeTextureParam(march, kernel, OcclusionOutputId, _occlusion);
                cmd.DispatchCompute(march, kernel, (_screen.NewWidth + 7) / 8, (_screen.NewHeight + 7) / 8, 1);
            }

            // It can run on the async compute queue, so it sets all values again: nothing comes from the graphics queue.
            private void March(ComputeCommandBuffer cmd, MarchData data)
            {
                ComputeShader march = _owner._march;
                SetParameters(cmd);
                cmd.SetComputeVectorArrayParam(march, CornersId, _corners);
                cmd.SetComputeVectorParam(march, OutputSizeId, _screen.OutputSize);
                cmd.SetComputeVectorParam(march, UpdateId, _screen.Update);
                cmd.SetComputeVectorParam(march, CameraPositionId, _screen.CameraPosition);
                cmd.SetComputeVectorParam(march, WindStepId, _screen.WindStep);
                cmd.SetComputeMatrixParam(march, LastViewProjectionId, _screen.LastViewProjection);
                cmd.SetComputeVectorParam(march, TraceId, _screen.Trace);
                cmd.SetComputeVectorParam(march, ShadowMapSizeId, GetShadowMapSize(_hasShadow));

                int kernel = _owner._marchKernel;
                // The noise does not change, and the command buffer of this pass takes only textures of the render graph.
                march.SetTexture(kernel, ShapeNoiseId, _owner._shape);
                march.SetTexture(kernel, DetailNoiseId, _owner._detail);
                march.SetTexture(kernel, WeatherMapId, _owner._weather);
                march.SetTexture(kernel, HighMapId, _owner._high);
                cmd.SetComputeTextureParam(march, kernel, LoogaAtmosphereShaderGlobals.TransmittanceLutId, data.transmittance);
                cmd.SetComputeTextureParam(march, kernel, LoogaAtmosphereShaderGlobals.SkyViewLutId, data.skyView);
                cmd.SetComputeTextureParam(march, kernel, SunMapId, data.sunMap);
                cmd.SetComputeTextureParam(march, kernel, OcclusionId, data.occlusion);
                cmd.SetComputeTextureParam(march, kernel, OutputId, data.newRays);
                cmd.SetComputeTextureParam(march, kernel, DistanceOutputId, data.newDistance);
                cmd.DispatchCompute(march, kernel, (_screen.NewWidth + 7) / 8, (_screen.NewHeight + 7) / 8, 1);

                kernel = _owner._resolveKernel;
                cmd.SetComputeTextureParam(march, kernel, NewId, data.newRays);
                cmd.SetComputeTextureParam(march, kernel, NewDistanceId, data.newDistance);
                cmd.SetComputeTextureParam(march, kernel, HistoryId, data.history);
                cmd.SetComputeTextureParam(march, kernel, OutputId, data.picture);
                cmd.DispatchCompute(march, kernel, (_screen.Width + 7) / 8, (_screen.Height + 7) / 8, 1);

                kernel = _owner._distanceKernel;
                int meanWidth = (_screen.NewWidth + 1) / 2;
                int meanHeight = (_screen.NewHeight + 1) / 2;
                cmd.SetComputeVectorParam(march, OutputSizeId,
                    new Vector4(meanWidth, meanHeight, _screen.NewWidth, _screen.NewHeight));
                cmd.SetComputeTextureParam(march, kernel, NewId, data.newRays);
                cmd.SetComputeTextureParam(march, kernel, NewDistanceId, data.newDistance);
                cmd.SetComputeTextureParam(march, kernel, MeanDistanceHistoryId, data.meanDistanceHistory);
                cmd.SetComputeTextureParam(march, kernel, MeanDistanceOutputId, data.meanDistance);
                cmd.DispatchCompute(march, kernel, (meanWidth + 7) / 8, (meanHeight + 7) / 8, 1);
            }

            // 1 / view depth in km = raw depth x X + Y (as Unity's _ZBufferParams z and w), Z W = texture size.
            private static Vector4 GetDepthParameters(Camera camera, int width, int height)
            {
                float near = camera.nearClipPlane * 0.001f;
                float far = camera.farClipPlane * 0.001f;
                float slope = (far - near) / (near * far);
                return SystemInfo.usesReversedZBuffer ?
                    new Vector4(slope, 1f / far, width, height) :
                    new Vector4(-slope, 1f / near, width, height);
            }

            private void SetCorners(Camera camera)
            {
                Matrix4x4 inverseProjection = camera.nonJitteredProjectionMatrix.inverse;
                Matrix4x4 cameraToWorld = camera.cameraToWorldMatrix;
                for (int corner = 0; corner < 4; corner++)
                {
                    var ndc = new Vector3((corner & 1) == 0 ? -1f : 1f, (corner & 2) == 0 ? -1f : 1f, 1f);
                    Vector3 view = inverseProjection.MultiplyPoint(ndc);
                    // The same view depth for all corners, so the direction is linear over the screen.
                    _corners[corner] = cameraToWorld.MultiplyVector(view / Mathf.Max(-view.z, 1e-6f));
                }
            }
        }

        /// <summary>
        /// Computes the clouds after the G-buffer. A forward renderer has no scene depth here: then <see cref="CloudPass"/>
        /// computes them.
        /// </summary>
        private sealed class EarlyCloudPass : ScriptableRenderPass
        {
            private readonly CameraState _state;

            public EarlyCloudPass(CameraState state)
            {
                _state = state;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                TextureHandle[] gBuffer = frameData.Get<UniversalResourceData>().gBuffer;
                if (gBuffer == null || gBuffer.Length == 0 || !gBuffer[0].IsValid()) return;

                _state.RecordMarch(renderGraph, frameData, true);
            }
        }

        private sealed class CloudPass : ScriptableRenderPass
        {
            private readonly CameraState _state;
            private readonly BaseRenderFunc<PassData, RasterGraphContext> _drawFunc;

            private sealed class PassData
            {
                public CameraState state;
            }

            public CloudPass(CameraState state)
            {
                _state = state;
                _drawFunc = (data, context) => data.state.Draw(context.cmd);
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                if (!_state.Picture.IsValid()) _state.RecordMarch(renderGraph, frameData, false);
                if (!_state.Picture.IsValid()) return;

                UniversalResourceData resources = frameData.Get<UniversalResourceData>();
                using IRasterRenderGraphBuilder builder =
                    renderGraph.AddRasterRenderPass("Looga Volumetric Clouds Draw", out PassData passData);
                passData.state = _state;
                builder.UseTexture(_state.Picture, AccessFlags.Read);
                builder.SetRenderAttachment(resources.activeColorTexture, 0);
                builder.SetRenderAttachmentDepth(resources.activeDepthTexture, AccessFlags.Read);
                builder.AllowPassCulling(false);
                builder.SetRenderFunc(_drawFunc);
            }
        }
    }
}
