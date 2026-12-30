using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.PostProcessing
{
    /// <summary>
    /// Temporal antialiasing with a long history at native resolution, in place of the TAA of URP. It runs for the cameras
    /// whose antialiasing is TAA: URP still gives the jitter and the motion vectors. In the editor it also runs for the Scene view when
    /// its anti-aliasing is TAA (LoogaSceneViewAntialiasing): URP gives the Scene view no TAA, so this class jitters the camera
    /// projection itself and the pass finds the motion of the camera from the depth. It runs before the exposure and the bloom, so both
    /// see the calm picture. <see cref="LoogaPostProcessingFeature"/> draws it.
    /// </summary>
    public static class LoogaTemporalAntialiasing
    {
        /// <summary>True: cameras with TAA use this pass. False: they use the TAA or STP of URP.</summary>
        public static bool Enabled => Override ?? FeatureSetting;

        /// <summary>Replaces the setting of the renderer feature while it is set (a graphics option). It is not saved.</summary>
        public static bool? Override { get; set; }

        /// <summary>The setting of the active <see cref="LoogaPostProcessingFeature"/>.</summary>
        public static bool FeatureSetting { get; internal set; }

        // The GPU time of the resolve (LoogaTemporalAntialiasingPass). A pass without a sampler gets a marker without GPU time; the
        // name differs from the pass name so that the GPU recorders find this marker.
        internal static readonly ProfilingSampler ResolveSampler = new("Looga TAA Resolve");

        /// <summary>The most frames in the history of a still pixel and of a moving pixel.</summary>
        public static float StillFrames { get; set; } = 32f;
        public static float MovingFrames { get; set; } = 5f;

        /// <summary>The frames that stay in the history after a full change of the light.</summary>
        public static float ChangedFrames { get; set; } = 3f;

        /// <summary>
        /// The clip of the history in deviations of the neighbors: x without a change of the local mean, y with one. z and w: the
        /// change of the local mean, in deviations of that mean, where the history starts to drop and where it is gone.
        /// </summary>
        public static Vector4 Clip { get; set; } = new(3f, 1f, 4f, 12f);

        /// <summary>
        /// The running difference of the local mean: x the share of a new frame, y and z the difference in its own deviations where
        /// the history starts to drop and where it is gone.
        /// </summary>
        public static Vector3 Trend { get; set; } = new(0.2f, 2f, 5f);

        /// <summary>The clip of a moving pixel in deviations, in place of the first value of <see cref="Clip"/>.</summary>
        public static float MovingClip { get; set; } = 0.85f;

        /// <summary>The sharpness of the cubic filter that reads the history between pixels. 0.5 = Catmull-Rom.</summary>
        public static float HistorySharpness { get; set; } = 0.5f;

        /// <summary>
        /// The weight of a pixel that has the material of a neighbor in this frame (virtual geometry shared shading). A shaded
        /// pixel has 1. A still pixel shades itself each second or fourth frame, so a small weight gives back the full detail.
        /// </summary>
        public static float SharedWeight { get; set; } = 0.1f;

        private static UniversalAdditionalCameraData s_Suspended;
        private static TemporalAA.Settings s_Settings;

        /// <summary>True when this pass replaces the temporal pass of URP for the camera, or resolves a Scene view.</summary>
        internal static bool Replaces(Camera camera, out UniversalAdditionalCameraData data)
        {
            data = null;
#if UNITY_EDITOR
            if (camera.cameraType == CameraType.SceneView)
            {
                return LoogaSceneViewAntialiasing.Mode == AntialiasingMode.TemporalAntiAliasing && SystemInfo.supportsComputeShaders;
            }
#endif
            return Enabled && camera.cameraType == CameraType.Game && SystemInfo.supportsComputeShaders &&
                camera.TryGetComponent(out data) && data.renderPostProcessing &&
                data.antialiasing == AntialiasingMode.TemporalAntiAliasing &&
                GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset && !LoogaUrpUpscaler.ReplacesTemporalAntialiasing;
        }

        // URP runs its TAA after this pass. For the time of the render its settings let the picture through unchanged: no history, no
        // filter, no sharpening. The settings of the camera come back when the render ends.
        internal static void BeginCamera(ScriptableRenderContext context, Camera camera)
        {
            Restore();
            LoogaSoft.Instancing.LoogaPreviousPicture.SetPostProcessed(null);
#if UNITY_EDITOR
            if (camera.cameraType == CameraType.SceneView)
            {
                BeginSceneCamera(camera);
                return;
            }
#endif
            if (!Replaces(camera, out UniversalAdditionalCameraData data))
            {
                StopSharpening(camera);
                return;
            }

            s_Suspended = data;
            s_Settings = data.taaSettings;
            TemporalAA.Settings settings = s_Settings;
            settings.quality = TemporalAAQuality.VeryLow;
            settings.baseBlendFactor = 0f;
            settings.contrastAdaptiveSharpening = 0f;
            data.taaSettings = settings;
        }

        // URP sharpens the picture of an upscaler without its own sharpening, for example DLSS. This makes the grid of the drawn pixels
        // visible on smooth surfaces. The picture of our upscalers is sharp without it.
        private static void StopSharpening(Camera camera)
        {
            if (camera.cameraType != CameraType.Game || LoogaUpscaling.Mode == LoogaUpscalingMode.Off ||
                !LoogaUrpUpscaler.ReplacesTemporalAntialiasing || !camera.TryGetComponent(out UniversalAdditionalCameraData data))
            {
                return;
            }

            s_Suspended = data;
            s_Settings = data.taaSettings;
            TemporalAA.Settings settings = s_Settings;
            settings.contrastAdaptiveSharpening = 0f;
            data.taaSettings = settings;
        }

        internal static void EndCamera(ScriptableRenderContext context, Camera camera)
        {
            Restore();
#if UNITY_EDITOR
            if (s_SceneProjections.ContainsKey(camera)) camera.ResetProjectionMatrix();
#endif
        }

#if UNITY_EDITOR
        // The Scene view cameras that the pass resolved in their last render, and the projection without the jitter of this render.
        private static readonly HashSet<Camera> s_SceneResolved = new();
        private static readonly Dictionary<Camera, Matrix4x4> s_SceneProjections = new();
        // The jitter repeats after this many frames (Halton 2, 3).
        private const int SceneJitterFrames = 8;

        /// <summary>The feature tells whether the pass resolves this Scene view camera: only then does the next render jitter.</summary>
        internal static void SetSceneResolved(Camera camera, bool resolved)
        {
            if (resolved) s_SceneResolved.Add(camera);
            else s_SceneResolved.Remove(camera);
        }

        /// <summary>The projection of a Scene view camera without the jitter: its own projection when it does not jitter.</summary>
        internal static Matrix4x4 GetSceneProjection(Camera camera)
        {
            return s_SceneProjections.TryGetValue(camera, out Matrix4x4 projection) ? projection : camera.projectionMatrix;
        }

        // A sub-pixel offset of the projection for each frame, as URP gives a Game camera with TAA. URP reads the projection of the
        // camera after this callback, so every pass of the Scene view sees the jitter. EndCamera resets the projection.
        private static void BeginSceneCamera(Camera camera)
        {
            s_SceneProjections.Remove(camera);
            camera.ResetProjectionMatrix();
            if (!Replaces(camera, out _) || !s_SceneResolved.Contains(camera) || camera.pixelWidth <= 0 || camera.pixelHeight <= 0) return;

            // The motion vectors of URP need its camera data on the camera (the Scene view camera is hidden and never saved).
            if (!camera.TryGetComponent(out UniversalAdditionalCameraData _))
            {
                camera.gameObject.AddComponent<UniversalAdditionalCameraData>().hideFlags = HideFlags.HideAndDontSave;
            }

            Matrix4x4 projection = camera.projectionMatrix;
            s_SceneProjections[camera] = projection;
            // The projection without the jitter first: passes that compare frames (the shadow page plan reads
            // nonJitteredProjectionMatrix) must not take the jitter for motion. EndCamera's ResetProjectionMatrix resets both.
            camera.nonJitteredProjectionMatrix = projection;
            int index = Time.renderedFrameCount % SceneJitterFrames + 1;
            float x = (Halton(index, 2) - 0.5f) * 2f / camera.pixelWidth;
            float y = (Halton(index, 3) - 0.5f) * 2f / camera.pixelHeight;
            if (camera.orthographic)
            {
                projection.m03 += x;
                projection.m13 += y;
            }
            else
            {
                projection.m02 += x;
                projection.m12 += y;
            }
            camera.projectionMatrix = projection;
        }

        private static float Halton(int index, int radix)
        {
            float result = 0f;
            float fraction = 1f / radix;
            for (int value = index; value > 0; value /= radix, fraction /= radix)
            {
                result += value % radix * fraction;
            }
            return result;
        }
#endif

        internal static void Restore()
        {
            if (s_Suspended != null) s_Suspended.taaSettings = s_Settings;
            s_Suspended = null;
        }
    }

    /// <summary>The render pass of <see cref="LoogaTemporalAntialiasing"/>.</summary>
    internal sealed class LoogaTemporalAntialiasingPass : ScriptableRenderPass
    {
        private static readonly int SourceId = Shader.PropertyToID("_Source");
        private static readonly int DepthId = Shader.PropertyToID("_Depth");
        private static readonly int MotionVectorsId = Shader.PropertyToID("_MotionVectors");
        private static readonly int HistoryId = Shader.PropertyToID("_History");
        private static readonly int OutputId = Shader.PropertyToID("_Output");
        private static readonly int NewHistoryId = Shader.PropertyToID("_NewHistory");
        private static readonly int ExposureId = Shader.PropertyToID("_Exposure");
        private static readonly int SizeId = Shader.PropertyToID("_Size");
        private static readonly int FramesId = Shader.PropertyToID("_Frames");
        private static readonly int ClipId = Shader.PropertyToID("_Clip");
        private static readonly int CubicId = Shader.PropertyToID("_Cubic");
        private static readonly int MovingClipId = Shader.PropertyToID("_MovingClip");
        private static readonly int TrendId = Shader.PropertyToID("_Trend");
        private static readonly int ChangeId = Shader.PropertyToID("_Change");
        private static readonly int NewChangeId = Shader.PropertyToID("_NewChange");
        // The pixels that have the material of a neighbor (VgCameraRenderer.PixelsPerShade). Null: none.
        private static readonly int SharedShadingId = Shader.PropertyToID("_LoogaSharedShading");
        private static readonly int SharedId = Shader.PropertyToID("_Shared");
        private static readonly int SharedWeightId = Shader.PropertyToID("_SharedWeight");
        private static readonly int MotionOutId = Shader.PropertyToID("_MotionOut");
        private static readonly int JitteredInverseViewProjectionId = Shader.PropertyToID("_JitteredInverseViewProjection");
        private static readonly int ViewProjectionId = Shader.PropertyToID("_ViewProjection");
        private static readonly int PreviousViewProjectionId = Shader.PropertyToID("_PreviousViewProjection");
        private static readonly int FlipYId = Shader.PropertyToID("_FlipY");
        private static readonly int UrpMotionId = Shader.PropertyToID("_UrpMotion");
        private static readonly int JitterDeltaId = Shader.PropertyToID("_JitterDelta");
        private const int GroupSize = 8;
        // A camera that did not render for this many frames releases its history.
        private const int UnusedFrames = 120;

        // The history of one camera: the last frame and the one that this frame writes.
        private sealed class CameraHistory
        {
            public readonly RTHandle[] Colors = new RTHandle[2];
            public readonly RTHandle[] Changes = new RTHandle[2];
            public int Current;
            public int Frame = -1;
            public bool Valid;
            // A Scene view: the view projection without the jitter of the last frame (SceneMotion), and the texture offset of the
            // jitter of the last frame (SceneMotionJitter).
            public Matrix4x4 PreviousViewProjection;
            public Vector2 PreviousJitter;
            public bool HasPrevious;

            public void Release()
            {
                foreach (RTHandle color in Colors) color?.Release();
                foreach (RTHandle change in Changes) change?.Release();
            }
        }

        private sealed class PassData
        {
            public ComputeShader Compute;
            public TextureHandle Source;
            public TextureHandle Depth;
            public TextureHandle Motion;
            public TextureHandle History;
            public TextureHandle NewHistory;
            public TextureHandle Change;
            public TextureHandle NewChange;
            public TextureHandle Output;
            public BufferHandle Exposure;
            public Vector4 Size;
            public Vector4 Frames;
            public Vector4 Clip;
            public float Cubic;
            public float MovingClip;
            public float SharedWeight;
            public TextureHandle Shared;
            public Vector4 Trend;
            public Vector2Int Groups;
            public Camera PictureCamera;
            public RTHandle PictureColor;
            public Matrix4x4 PictureViewProjection;
            public GraphicsBuffer PictureExposure;
            public int PictureFrame;
        }

        private sealed class MotionData
        {
            public ComputeShader Compute;
            public int Kernel;
            public TextureHandle Depth;
            public TextureHandle UrpMotion;
            public bool FromUrp;
            public Vector2 JitterDelta;
            public TextureHandle Motion;
            public Vector4 Size;
            public Matrix4x4 JitteredInverseViewProjection;
            public Matrix4x4 ViewProjection;
            public Matrix4x4 PreviousViewProjection;
            public float FlipY;
            public Vector2Int Groups;
        }

        private readonly Dictionary<Camera, CameraHistory> _histories = new();
        private readonly List<Camera> _released = new();
        private ComputeShader _compute;
        private GraphicsBuffer _exposure;
        private RTHandle _shared;
        private RenderTexture _noSharing;

        public LoogaTemporalAntialiasingPass()
        {
            // Before the exposure and the bloom.
            renderPassEvent = RenderPassEvent.BeforeRenderingPostProcessing - 1;
            requiresIntermediateTexture = true;
            ConfigureInput(ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Motion);
        }

        /// <summary>
        /// False without the compute shader. exposure: the exposure buffer of the camera. A Scene view needs the depth only: the pass
        /// finds its motion.
        /// </summary>
        public bool Setup(GraphicsBuffer exposure, Camera camera)
        {
            if (_compute == null) _compute = Resources.Load<ComputeShader>("LoogaTemporalAntialiasing");
            _exposure = exposure;
            ConfigureInput(ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Motion);
            return _compute != null && exposure != null;
        }

        public void Dispose()
        {
            foreach (CameraHistory history in _histories.Values) history.Release();
            _histories.Clear();
            _shared?.Release();
            _shared = null;
            CoreUtils.Destroy(_noSharing);
            _noSharing = null;
        }

        // The shared shading of the camera that records now. Without it a texture of one pixel, which the shader does not read.
        private RTHandle GetShared(int width, int height, out bool valid)
        {
            var texture = Shader.GetGlobalTexture(SharedShadingId) as RenderTexture;
            valid = texture != null && texture.width == width && texture.height == height;
            if (!valid)
            {
                if (_noSharing == null)
                {
                    _noSharing = new RenderTexture(1, 1, 0, GraphicsFormat.R16_UInt) { name = "Looga Temporal No Sharing" };
                    _noSharing.Create();
                }
                texture = _noSharing;
            }
            if (_shared == null || _shared.rt != texture)
            {
                _shared?.Release();
                _shared = RTHandles.Alloc(texture);
            }
            return _shared;
        }

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            var resources = frameData.Get<UniversalResourceData>();
            var cameraData = frameData.Get<UniversalCameraData>();
            bool scene = cameraData.camera.cameraType == CameraType.SceneView;
            if (resources.isActiveTargetBackBuffer || !scene && !resources.motionVectorColor.IsValid() ||
                !resources.cameraDepthTexture.IsValid())
            {
                return;
            }

            TextureHandle source = resources.activeColorTexture;
            TextureDesc description = renderGraph.GetTextureDesc(source);
            if (description.msaaSamples != MSAASamples.None) return;

            CameraHistory history = GetHistory(cameraData.camera, description.width, description.height);
            TextureHandle motion = scene
                ? RecordSceneMotion(renderGraph, cameraData.camera, resources.cameraDepthTexture, resources.motionVectorColor, history,
                    description.width, description.height)
                : resources.motionVectorColor;
            // A camera that renders again in the same frame reads the same history and writes the same target again.
            if (history.Frame != Time.frameCount)
            {
                history.Valid = history.Frame >= 0;
                history.Current = 1 - history.Current;
                history.Frame = Time.frameCount;
            }

            description.name = "Looga Temporal Antialiasing";
            description.format = GraphicsFormatUtility.GetLinearFormat(description.format);
            description.enableRandomWrite = true;
            description.clearBuffer = false;
            using IComputeRenderGraphBuilder builder = renderGraph.AddComputePass("Looga Temporal Antialiasing", out PassData data,
                LoogaTemporalAntialiasing.ResolveSampler);
            data.Compute = _compute;
            data.Source = source;
            data.Depth = resources.cameraDepthTexture;
            data.Motion = motion;
            data.History = renderGraph.ImportTexture(history.Colors[1 - history.Current]);
            data.NewHistory = renderGraph.ImportTexture(history.Colors[history.Current]);
            data.Change = renderGraph.ImportTexture(history.Changes[1 - history.Current]);
            data.NewChange = renderGraph.ImportTexture(history.Changes[history.Current]);
            data.Output = renderGraph.CreateTexture(description);
            data.Exposure = renderGraph.ImportBuffer(_exposure);
            data.Size = new Vector4(description.width, description.height, 1f / description.width, 1f / description.height);
            data.Frames = new Vector4(LoogaTemporalAntialiasing.StillFrames, LoogaTemporalAntialiasing.MovingFrames,
                LoogaTemporalAntialiasing.ChangedFrames, history.Valid ? 1f : 0f);
            data.Clip = LoogaTemporalAntialiasing.Clip;
            data.Cubic = LoogaTemporalAntialiasing.HistorySharpness;
            data.MovingClip = LoogaTemporalAntialiasing.MovingClip;
            data.Trend = LoogaTemporalAntialiasing.Trend;
            data.Shared = renderGraph.ImportTexture(GetShared(description.width, description.height, out bool shared));
            data.SharedWeight = shared ? LoogaTemporalAntialiasing.SharedWeight : 1f;
            data.Groups = new Vector2Int((description.width + GroupSize - 1) / GroupSize, (description.height + GroupSize - 1) / GroupSize);
            // The virtual geometry shared shading of the next render reads this picture for its contrast rule.
            data.PictureCamera = cameraData.camera;
            data.PictureColor = history.Colors[history.Current];
            data.PictureViewProjection = GL.GetGPUProjectionMatrix(cameraData.camera.nonJitteredProjectionMatrix, true) *
                cameraData.camera.worldToCameraMatrix;
            data.PictureExposure = _exposure;
            data.PictureFrame = Time.renderedFrameCount;
            builder.UseTexture(data.Source);
            builder.UseTexture(data.Depth);
            builder.UseTexture(data.Motion);
            builder.UseTexture(data.History);
            builder.UseTexture(data.NewHistory, AccessFlags.WriteAll);
            builder.UseTexture(data.Change);
            builder.UseTexture(data.NewChange, AccessFlags.WriteAll);
            builder.UseTexture(data.Output, AccessFlags.WriteAll);
            builder.UseTexture(data.Shared);
            builder.UseBuffer(data.Exposure);
            builder.SetRenderFunc(static (PassData pass, ComputeGraphContext context) =>
            {
                ComputeCommandBuffer cmd = context.cmd;
                cmd.SetComputeVectorParam(pass.Compute, SizeId, pass.Size);
                cmd.SetComputeVectorParam(pass.Compute, FramesId, pass.Frames);
                cmd.SetComputeVectorParam(pass.Compute, ClipId, pass.Clip);
                cmd.SetComputeFloatParam(pass.Compute, CubicId, pass.Cubic);
                cmd.SetComputeFloatParam(pass.Compute, MovingClipId, pass.MovingClip);
                cmd.SetComputeVectorParam(pass.Compute, TrendId, pass.Trend);
                cmd.SetComputeFloatParam(pass.Compute, SharedWeightId, pass.SharedWeight);
                cmd.SetComputeTextureParam(pass.Compute, 0, SharedId, pass.Shared);
                cmd.SetComputeTextureParam(pass.Compute, 0, SourceId, pass.Source);
                cmd.SetComputeTextureParam(pass.Compute, 0, DepthId, pass.Depth);
                cmd.SetComputeTextureParam(pass.Compute, 0, MotionVectorsId, pass.Motion);
                cmd.SetComputeTextureParam(pass.Compute, 0, HistoryId, pass.History);
                cmd.SetComputeTextureParam(pass.Compute, 0, NewHistoryId, pass.NewHistory);
                cmd.SetComputeTextureParam(pass.Compute, 0, ChangeId, pass.Change);
                cmd.SetComputeTextureParam(pass.Compute, 0, NewChangeId, pass.NewChange);
                cmd.SetComputeTextureParam(pass.Compute, 0, OutputId, pass.Output);
                cmd.SetComputeBufferParam(pass.Compute, 0, ExposureId, pass.Exposure);
                cmd.DispatchCompute(pass.Compute, 0, pass.Groups.x, pass.Groups.y, 1);
                // Registered when the pass runs: the passes of this render that ran before it still read the last picture.
                LoogaSoft.Instancing.LoogaPreviousPicture.Set(pass.PictureCamera, pass.PictureColor, pass.PictureViewProjection,
                    pass.PictureExposure, pass.PictureFrame);
            });
            resources.cameraColor = data.Output;
        }

        // The motion of a Scene view camera. With the motion vectors of URP (kernel SceneMotionJitter): those vectors less the change of
        // the jitter, so moving objects and wind keep their motion. Without them (kernel SceneMotion): the texture position of each
        // pixel's depth point this frame minus last frame, both without the jitter; only the camera moves.
        private TextureHandle RecordSceneMotion(RenderGraph renderGraph, Camera camera, TextureHandle depth, TextureHandle urpMotion,
            CameraHistory history, int width, int height)
        {
            Matrix4x4 view = camera.worldToCameraMatrix;
#if UNITY_EDITOR
            Matrix4x4 viewProjection = GL.GetGPUProjectionMatrix(LoogaTemporalAntialiasing.GetSceneProjection(camera), true) * view;
            Matrix4x4 jittered = GL.GetGPUProjectionMatrix(camera.projectionMatrix, true) * view;
#else
            Matrix4x4 viewProjection = Matrix4x4.identity;
            Matrix4x4 jittered = Matrix4x4.identity;
#endif
            var description = new TextureDesc(width, height)
            {
                name = "Looga Scene View Motion",
                format = GraphicsFormat.R16G16_SFloat,
                enableRandomWrite = true,
                clearBuffer = false
            };
            using IComputeRenderGraphBuilder builder = renderGraph.AddComputePass("Looga Scene View Motion", out MotionData data);
            Vector2 jitter = JitterOffset(GL.GetGPUProjectionMatrix(camera.projectionMatrix, true), viewProjection, view);
            data.Compute = _compute;
            data.FromUrp = urpMotion.IsValid() && camera.TryGetComponent(out UniversalAdditionalCameraData _);
            data.Kernel = _compute.FindKernel(data.FromUrp ? "SceneMotionJitter" : "SceneMotion");
            data.UrpMotion = urpMotion;
            data.JitterDelta = history.HasPrevious ? jitter - history.PreviousJitter : Vector2.zero;
            data.Depth = depth;
            data.Motion = renderGraph.CreateTexture(description);
            data.Size = new Vector4(width, height, 1f / width, 1f / height);
            data.JitteredInverseViewProjection = jittered.inverse;
            data.ViewProjection = viewProjection;
            // The first frame of a camera has no history: no motion.
            data.PreviousViewProjection = history.HasPrevious ? history.PreviousViewProjection : viewProjection;
            data.FlipY = SystemInfo.graphicsUVStartsAtTop ? 1f : 0f;
            data.Groups = new Vector2Int((width + GroupSize - 1) / GroupSize, (height + GroupSize - 1) / GroupSize);
            if (history.Frame != Time.frameCount)
            {
                history.PreviousViewProjection = viewProjection;
                history.PreviousJitter = jitter;
                history.HasPrevious = true;
            }
            builder.UseTexture(data.Depth);
            if (data.FromUrp) builder.UseTexture(data.UrpMotion);
            builder.UseTexture(data.Motion, AccessFlags.WriteAll);
            builder.SetRenderFunc(static (MotionData pass, ComputeGraphContext context) =>
            {
                ComputeCommandBuffer cmd = context.cmd;
                cmd.SetComputeVectorParam(pass.Compute, SizeId, pass.Size);
                cmd.SetComputeMatrixParam(pass.Compute, JitteredInverseViewProjectionId, pass.JitteredInverseViewProjection);
                cmd.SetComputeMatrixParam(pass.Compute, ViewProjectionId, pass.ViewProjection);
                cmd.SetComputeMatrixParam(pass.Compute, PreviousViewProjectionId, pass.PreviousViewProjection);
                cmd.SetComputeFloatParam(pass.Compute, FlipYId, pass.FlipY);
                cmd.SetComputeVectorParam(pass.Compute, JitterDeltaId, pass.JitterDelta);
                if (pass.FromUrp) cmd.SetComputeTextureParam(pass.Compute, pass.Kernel, UrpMotionId, pass.UrpMotion);
                else cmd.SetComputeTextureParam(pass.Compute, pass.Kernel, DepthId, pass.Depth);
                cmd.SetComputeTextureParam(pass.Compute, pass.Kernel, MotionOutId, pass.Motion);
                cmd.DispatchCompute(pass.Compute, pass.Kernel, pass.Groups.x, pass.Groups.y, 1);
            });
            return data.Motion;
        }

        // The texture offset of the jitter: a point in front of the camera with the jittered projection minus without it (the jitter of a
        // projection moves every depth by the same offset). Texture rows start at the top where the UVs do (the motion convention of URP).
        private static Vector2 JitterOffset(Matrix4x4 jitteredProjection, Matrix4x4 viewProjection, Matrix4x4 view)
        {
            Vector4 point = new(0f, 0f, -10f, 1f);
            Vector4 jittered = jitteredProjection * point;
            Vector4 plain = viewProjection * view.inverse * point;
            Vector2 offset = new Vector2(jittered.x / jittered.w - plain.x / plain.w, jittered.y / jittered.w - plain.y / plain.w) * 0.5f;
            if (SystemInfo.graphicsUVStartsAtTop) offset.y = -offset.y;
            return offset;
        }

        private CameraHistory GetHistory(Camera camera, int width, int height)
        {
            if (!_histories.TryGetValue(camera, out CameraHistory history))
            {
                history = new CameraHistory();
                _histories.Add(camera, history);
            }
            if (history.Colors[0]?.rt == null || history.Colors[0].rt.width != width || history.Colors[0].rt.height != height)
            {
                history.Release();
                for (int index = 0; index < 2; index++)
                {
                    history.Colors[index] = RTHandles.Alloc(width, height, GraphicsFormat.R16G16B16A16_SFloat, enableRandomWrite: true,
                        filterMode: FilterMode.Bilinear, wrapMode: TextureWrapMode.Clamp, name: "Looga Temporal History");
                    history.Changes[index] = RTHandles.Alloc(width, height, GraphicsFormat.R8G8_SNorm, enableRandomWrite: true,
                        filterMode: FilterMode.Point, wrapMode: TextureWrapMode.Clamp, name: "Looga Temporal Change");
                }
                history.Frame = -1;
            }
            ReleaseUnused(camera);
            return history;
        }

        private void ReleaseUnused(Camera current)
        {
            foreach (KeyValuePair<Camera, CameraHistory> pair in _histories)
            {
                if (pair.Key == null || pair.Key != current && pair.Value.Frame >= 0 && Time.frameCount - pair.Value.Frame > UnusedFrames)
                {
                    _released.Add(pair.Key);
                }
            }
            foreach (Camera camera in _released)
            {
                _histories[camera].Release();
                _histories.Remove(camera);
            }
            _released.Clear();
        }
    }
}
