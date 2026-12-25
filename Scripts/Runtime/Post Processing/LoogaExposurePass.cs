using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.PostProcessing
{
    /// <summary>
    /// The exposure of one camera frame for the passes after <see cref="LoogaExposurePass"/>: a structured buffer of
    /// float4, where [0].x is the multiplier of the scene values (see LoogaExposure.compute).
    /// </summary>
    public sealed class LoogaExposureData : ContextItem
    {
        public BufferHandle exposure;
        // True once a pass multiplied the camera color by the exposure (the bloom composite, before URP
        // post-processing). The tonemapper applies it when no pass did.
        public bool applied;

        public override void Reset()
        {
            exposure = BufferHandle.nullHandle;
            applied = false;
        }
    }

    /// <summary>
    /// Computes the exposure of each camera before the Looga bloom. Manual mode writes the Pre Exposure multiplier.
    /// Auto Histogram is the Unreal histogram eye adaptation: a histogram of the camera colour, a trimmed average,
    /// and a smooth move toward the target. Each camera keeps its own exposure history, so the Scene view and the
    /// Game view adapt separately.
    /// </summary>
    internal sealed class LoogaExposurePass : ScriptableRenderPass
    {
        /// <summary>
        /// cd/m2 of a scene value of 1: the Looga lighting unit, the luminance that EV100 13 maps to 1 with Unreal's
        /// 1.2 factor (LoogaSoft.Atmosphere NitsToUnity). Brightness limits and the histogram range are in EV100 of it.
        /// </summary>
        public const float NitsPerSceneUnit = 1.2f * 8192f;

        private const int BucketCount = 64;
        private const int GroupSize = 16;
        private const float MiddleGrey = 0.18f;
        // Unreal r.EyeAdaptation.ExponentialTransitionDistance: the adaptation is linear until this many stops away.
        private const float ExponentialTransitionDistance = 1.5f;
        // Unreal r.EyeAdaptation.ExposureCompensationCurveLUT.MinX / MaxX.
        private const float CurveMinEV100 = -10f;
        private const float CurveMaxEV100 = 20f;
        // Unreal kFrameTimeEps: the frame time where the exponential slope matches the linear one.
        private const float SlopeFrameTime = 1f / 60f;

        private static readonly int SourceId = Shader.PropertyToID("_Source");
        private static readonly int HistogramBufferId = Shader.PropertyToID("_HistogramBuffer");
        private static readonly int ExposureBufferId = Shader.PropertyToID("_ExposureBuffer");
        private static readonly int SourceSizeId = Shader.PropertyToID("_SourceSize");
        private static readonly int Params0Id = Shader.PropertyToID("_Params0");
        private static readonly int Params1Id = Shader.PropertyToID("_Params1");
        private static readonly int Params2Id = Shader.PropertyToID("_Params2");
        private static readonly int Params3Id = Shader.PropertyToID("_Params3");
        private static readonly int Params4Id = Shader.PropertyToID("_Params4");
        private static readonly int CompensationCurveId = Shader.PropertyToID("_CompensationCurve");
        private static readonly int CurveRangeId = Shader.PropertyToID("_CurveRange");
        private static readonly int ExposureGlobalId = Shader.PropertyToID("_LoogaExposureGlobal");
        private static readonly int InteriorFillParamsId = Shader.PropertyToID("_LoogaInteriorFillParams");

        private sealed class CameraState
        {
            public GraphicsBuffer Histogram;
            public GraphicsBuffer Exposure;
            public double LastTime = -1.0;
            public float CpuManualValue = float.NaN;

            public void Release()
            {
                Histogram?.Release();
                Exposure?.Release();
            }
        }

        private sealed class PassData
        {
            public ComputeShader compute;
            public int histogramKernel;
            public int adaptKernel;
            public bool auto;
            public TextureHandle source;
            public BufferHandle histogram;
            public BufferHandle exposure;
            public Vector4 sourceSize;
            public Vector2Int groups;
            public Vector4 params0;
            public Vector4 params1;
            public Vector4 params2;
            public Vector4 params3;
            public Vector4 params4;
            public Vector4[] curve;
        }

        private readonly Dictionary<Camera, CameraState> _states = new Dictionary<Camera, CameraState>();
        private readonly List<Camera> _removed = new List<Camera>();
        private readonly Vector4[] _curve = new Vector4[BucketCount / 4];
        private readonly ProfilingSampler _sampler = new ProfilingSampler("Looga Exposure");
        private ComputeShader _compute;
        private int _histogramKernel;
        private int _adaptKernel;
        private LoogaPostProcessing _settings;
        private CameraState _state;
        private float _deltaTime;
        private bool _forceTarget;

        public LoogaExposurePass()
        {
            // Before the Looga bloom at the same event: the feature enqueues this pass first.
            renderPassEvent = RenderPassEvent.BeforeRenderingPostProcessing;
        }

        /// <summary>
        /// The exposure of the camera that renders now, from its last frame. [0].x = the multiplier. Null before the first camera.
        /// A buffer of a removed camera is not valid.
        /// </summary>
        internal static GraphicsBuffer Current { get; private set; }

        /// <summary>Prepares the pass for one camera.</summary>
        /// <param name="compute">Null when compute shaders are unavailable: the exposure is then the manual value.</param>
        public void Setup(ComputeShader compute, LoogaPostProcessing settings, Camera camera)
        {
            if (_compute != compute)
            {
                _compute = compute;
                _histogramKernel = compute != null ? compute.FindKernel("Histogram") : -1;
                _adaptKernel = compute != null ? compute.FindKernel("Adapt") : -1;
            }

            _settings = settings;
            ReleaseDestroyedCameras();
            if (!_states.TryGetValue(camera, out _state))
            {
                _state = new CameraState
                {
                    Histogram = new GraphicsBuffer(GraphicsBuffer.Target.Structured, BucketCount, sizeof(uint))
                    {
                        name = "Looga Exposure Histogram"
                    },
                    Exposure = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4 * sizeof(float))
                    {
                        name = "Looga Exposure"
                    }
                };
                _state.Histogram.SetData(new uint[BucketCount]);
                _state.Exposure.SetData(new[] { new Vector4(1f, 1f, 0f, 1f) });
                _states.Add(camera, _state);
            }

            // The lighting of this camera reads the exposure of its last frame (the interior fill).
            Shader.SetGlobalBuffer(ExposureGlobalId, _state.Exposure);
            Current = _state.Exposure;
            bool fill = settings.IsTonemapActive() && settings.exposureMode.value == LoogaExposureMode.AutoHistogram;
            Shader.SetGlobalVector(InteriorFillParamsId, new Vector4(fill ? settings.interiorFill.value : 0f,
                settings.interiorFillOffEV100.value, settings.interiorFillFullEV100.value, NitsPerSceneUnit));

            // Real time since this camera's last frame: the Scene view and the Game view render at their own rates.
            double now = Time.realtimeSinceStartupAsDouble;
            _forceTarget = _state.LastTime < 0.0;
            _deltaTime = _forceTarget ? 0f : (float)(now - _state.LastTime);
            _state.LastTime = now;
        }

        /// <summary>The exposure buffer of a camera, or null before its first frame.</summary>
        public GraphicsBuffer GetBuffer(Camera camera)
        {
            return camera != null && _states.TryGetValue(camera, out CameraState state) ? state.Exposure : null;
        }

        public void Dispose()
        {
            Shader.SetGlobalVector(InteriorFillParamsId, Vector4.zero);
            foreach (CameraState state in _states.Values) state.Release();
            _states.Clear();
            _state = null;
        }

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            if (_state == null || _settings == null) return;

            LoogaExposureData exposureData = frameData.Create<LoogaExposureData>();
            exposureData.exposure = renderGraph.ImportBuffer(_state.Exposure);
            bool tonemap = _settings.IsTonemapActive();
            float manual = _settings.PreExposureScale;
            if (_compute == null)
            {
                // No compute: the CPU writes the manual exposure when it changes.
                if (_state.CpuManualValue != manual)
                {
                    _state.Exposure.SetData(new[] { new Vector4(manual, manual, 0f, 1f) });
                    _state.CpuManualValue = manual;
                }
                return;
            }

            UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
            TextureHandle source = resourceData.activeColorTexture;
            bool auto = tonemap && _settings.exposureMode.value == LoogaExposureMode.AutoHistogram &&
                !resourceData.isActiveTargetBackBuffer;
            TextureDesc sourceDesc = renderGraph.GetTextureDesc(source);

            using IComputeRenderGraphBuilder builder =
                renderGraph.AddComputePass("Looga Exposure", out PassData passData, _sampler);
            passData.compute = _compute;
            passData.histogramKernel = _histogramKernel;
            passData.adaptKernel = _adaptKernel;
            passData.auto = auto;
            passData.histogram = renderGraph.ImportBuffer(_state.Histogram);
            passData.exposure = exposureData.exposure;
            passData.curve = _curve;
            builder.UseBuffer(passData.histogram, AccessFlags.ReadWrite);
            builder.UseBuffer(passData.exposure, AccessFlags.ReadWrite);
            if (auto)
            {
                passData.source = source;
                builder.UseTexture(source, AccessFlags.Read);
                Vector2Int samples = new Vector2Int(Mathf.Max(1, sourceDesc.width / 2), Mathf.Max(1, sourceDesc.height / 2));
                passData.sourceSize = new Vector4(sourceDesc.width, sourceDesc.height, samples.x, samples.y);
                passData.groups = new Vector2Int((samples.x + GroupSize - 1) / GroupSize, (samples.y + GroupSize - 1) / GroupSize);
            }

            SetParameters(passData, auto, manual);
            builder.AllowPassCulling(false);
            builder.SetRenderFunc(static (PassData data, ComputeGraphContext context) => Execute(data, context.cmd));
        }

        private void SetParameters(PassData data, bool auto, float manual)
        {
            LoogaPostProcessing settings = _settings;
            float histogramMin = settings.exposureHistogramMin.value;
            float histogramMax = Mathf.Max(settings.exposureHistogramMax.value, histogramMin + 1f);
            float scale = 1f / (histogramMax - histogramMin);
            data.params0 = new Vector4(NitsPerSceneUnit, scale, -histogramMin * scale, Mathf.Pow(2f, histogramMin));

            // Unreal clamps the percentages to 1..99 and keeps low below high.
            float high = Mathf.Clamp(settings.exposureHighPercent.value, 1f, 99f) * 0.01f;
            float low = Mathf.Min(Mathf.Clamp(settings.exposureLowPercent.value, 1f, 99f) * 0.01f, high);
            float minWhite = Mathf.Pow(2f, settings.exposureMinBrightness.value);
            float maxWhite = Mathf.Max(Mathf.Pow(2f, settings.exposureMaxBrightness.value), minWhite);
            data.params1 = new Vector4(low, high, minWhite * MiddleGrey, maxWhite * MiddleGrey);

            float speedUp = Mathf.Max(settings.exposureSpeedUp.value, 0.001f);
            float speedDown = Mathf.Max(settings.exposureSpeedDown.value, 0.001f);
            data.params2 = new Vector4(speedUp, speedDown, ExponentialSlope(speedUp), ExponentialSlope(speedDown));
            data.params3 = new Vector4(_deltaTime, _forceTarget ? 1f : 0f, ExponentialTransitionDistance,
                Mathf.Pow(2f, settings.exposureCompensation.value));

            bool curve = auto && FillCurve(settings.exposureCompensationCurve.value);
            data.params4 = new Vector4(auto ? 0f : 1f, manual, curve ? 1f : 0f, 0f);
        }

        /// <summary>
        /// Unreal ExponentialUpM / DownM: the slope factor that makes the exponential step at the transition distance
        /// equal to the linear step.
        /// </summary>
        public static float ExponentialSlope(float speed)
        {
            float startTime = ExponentialTransitionDistance / speed;
            return SlopeFrameTime / ((1f - Mathf.Pow(2f, -SlopeFrameTime * speed)) * startTime);
        }

        // Bakes the compensation curve (EV100 -> stops) to 64 multipliers. Returns false when the curve has no keys.
        private bool FillCurve(AnimationCurve curve)
        {
            if (curve == null || curve.length == 0) return false;

            for (int index = 0; index < BucketCount; index++)
            {
                float ev100 = Mathf.Lerp(CurveMinEV100, CurveMaxEV100, index / (BucketCount - 1f));
                _curve[index / 4][index % 4] = Mathf.Pow(2f, curve.Evaluate(ev100));
            }
            return true;
        }

        private static void Execute(PassData data, ComputeCommandBuffer cmd)
        {
            ComputeShader compute = data.compute;
            cmd.SetComputeVectorParam(compute, Params0Id, data.params0);
            cmd.SetComputeVectorParam(compute, Params1Id, data.params1);
            cmd.SetComputeVectorParam(compute, Params2Id, data.params2);
            cmd.SetComputeVectorParam(compute, Params3Id, data.params3);
            cmd.SetComputeVectorParam(compute, Params4Id, data.params4);
            cmd.SetComputeVectorArrayParam(compute, CompensationCurveId, data.curve);
            cmd.SetComputeVectorParam(compute, CurveRangeId, new Vector4(CurveMinEV100, CurveMaxEV100, 0f, 0f));

            if (data.auto)
            {
                cmd.SetComputeVectorParam(compute, SourceSizeId, data.sourceSize);
                cmd.SetComputeTextureParam(compute, data.histogramKernel, SourceId, data.source);
                cmd.SetComputeBufferParam(compute, data.histogramKernel, HistogramBufferId, data.histogram);
                cmd.DispatchCompute(compute, data.histogramKernel, data.groups.x, data.groups.y, 1);
            }

            cmd.SetComputeBufferParam(compute, data.adaptKernel, HistogramBufferId, data.histogram);
            cmd.SetComputeBufferParam(compute, data.adaptKernel, ExposureBufferId, data.exposure);
            cmd.DispatchCompute(compute, data.adaptKernel, 1, 1, 1);
        }

        private void ReleaseDestroyedCameras()
        {
            _removed.Clear();
            foreach (KeyValuePair<Camera, CameraState> entry in _states)
            {
                if (entry.Key == null) _removed.Add(entry.Key);
            }

            foreach (Camera camera in _removed)
            {
                _states[camera].Release();
                _states.Remove(camera);
            }
        }
    }
}
