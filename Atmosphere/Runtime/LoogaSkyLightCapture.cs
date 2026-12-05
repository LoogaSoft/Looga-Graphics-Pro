using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// GPU work of the sky light: the sky capture cube, the SH projection with an async readback into
    /// RenderSettings.ambientProbe, and the GGX prefiltered reflection cube.
    /// </summary>
    internal sealed class LoogaSkyLightCapture : IDisposable
    {
        public const int CaptureSize = 128;
        private const string ComputeResource = "LoogaSkyLight";
        private const int MipCount = 8;
        // Unity samples reflection mips 0 to 6 by perceptual roughness (UNITY_SPECCUBE_LOD_STEPS).
        internal const float SpecularLodSteps = 6f;
        private const int ShGroups = CaptureSize / 8;
        private const int ShPartialCount = ShGroups * ShGroups * 6;

        // For each Unity SH coefficient: the cosine lobe convolution of its band divided by pi (1, 2/3, 1/4) times
        // the constant of its basis polynomial. Unity stores the coefficients with the constants already applied.
        private static readonly float[] UnityCoefficientScale =
        {
            0.282095f,
            2f / 3f * 0.488603f, 2f / 3f * 0.488603f, 2f / 3f * 0.488603f,
            0.25f * 1.092548f, 0.25f * 1.092548f, 0.25f * 0.315392f, 0.25f * 1.092548f, 0.25f * 0.546274f
        };

        private static readonly int ParamsId = Shader.PropertyToID("_LoogaSkyLightParams");
        private static readonly int GroundAlbedoId = Shader.PropertyToID("_LoogaSkyLightGroundAlbedo");
        private static readonly int PrefilterParamsId = Shader.PropertyToID("_LoogaSkyLightPrefilterParams");
        private static readonly int GroundOutputId = Shader.PropertyToID("_LoogaSkyLightGroundIrradianceOutput");
        private static readonly int GroundInputId = Shader.PropertyToID("_LoogaSkyLightGroundIrradiance");
        private static readonly int CubeOutputId = Shader.PropertyToID("_LoogaSkyLightCubeOutput");
        private static readonly int CaptureId = Shader.PropertyToID("_LoogaSkyLightCapture");
        private static readonly int ShPartialsId = Shader.PropertyToID("_LoogaSkyLightShPartials");
        private static readonly int ShPartialsInputId = Shader.PropertyToID("_LoogaSkyLightShPartialsInput");
        private static readonly int ShOutputId = Shader.PropertyToID("_LoogaSkyLightShOutput");
        private static readonly int ShPartialCountId = Shader.PropertyToID("_LoogaSkyLightShPartialCount");

        private ComputeShader _compute;
        private int _groundKernel;
        private int _captureKernel;
        private int _projectKernel;
        private int _reduceKernel;
        private int _prefilterKernel;
        // Compute kernels cannot write a cube texture. They write 6-slice arrays, and copies fill the cubes that the
        // shaders sample.
        private RenderTexture _captureFaces;
        private RenderTexture _capture;
        private RenderTexture _reflectionFaces;
        private RenderTexture _reflection;
        private GraphicsBuffer _groundIrradiance;
        private GraphicsBuffer _shPartials;
        private GraphicsBuffer _shOutput;
        private bool _hasReflection;
        // Time slicing (as the Unreal real-time capture): the sky and its SH in one frame, the GGX prefilter in the
        // next. A recapture request runs both parts at once.
        private bool _prefilterPending;
        private bool _immediate;
        private int _lastCaptureFrame = -1;
        private int _lastGameCameraFrame = -100;
        private Action<AsyncGPUReadbackRequest> _onReadback;
        private BaseRenderFunc<PassData, UnsafeGraphContext> _renderFunc;

        private sealed class PassData
        {
            public LoogaSkyLightCapture owner;
            public LoogaSkyLight light;
            public float viewHeight;
            public bool capture;
            public bool prefilter;
        }

        /// <summary>
        /// The prefiltered sky reflection, after the first capture.
        /// </summary>
        public RenderTexture Reflection => _hasReflection && _reflection != null && _reflection.IsCreated() ? _reflection : null;

        /// <summary>
        /// Returns true when this camera captures the sky in this frame: the first Game camera of the frame, or a
        /// Scene camera while no Game camera renders. A recapture request captures at once.
        /// </summary>
        public bool ShouldCapture(LoogaSkyLight light, CameraType cameraType)
        {
            int frame = Time.renderedFrameCount;
            if (cameraType == CameraType.Game) _lastGameCameraFrame = frame;
            if (!light.RealTimeCapture) return false;
            if (light.ConsumeRecaptureRequest())
            {
                _immediate = true;
                return true;
            }

            if (_lastCaptureFrame == frame) return false;
            if (cameraType == CameraType.SceneView && frame - _lastGameCameraFrame < 3) return false;
            // The second slice runs in the next frame, whatever the update interval is.
            if (_prefilterPending) return true;
            return _lastCaptureFrame < 0 || frame - _lastCaptureFrame >= light.UpdateInterval;
        }

        /// <summary>
        /// Records the capture after the sky view LUT of this camera.
        /// </summary>
        public void Record(RenderGraph renderGraph, LoogaSkyLight light, float viewHeight)
        {
            if (!EnsureResources()) return;

            _lastCaptureFrame = Time.renderedFrameCount;
            bool capture = _immediate || !_prefilterPending;
            bool prefilter = _immediate || _prefilterPending;
            _prefilterPending = capture && !prefilter;
            _immediate = false;

            using IUnsafeRenderGraphBuilder builder =
                renderGraph.AddUnsafePass("Looga Sky Light Capture", out PassData passData);
            passData.owner = this;
            passData.light = light;
            passData.viewHeight = viewHeight;
            passData.capture = capture;
            passData.prefilter = prefilter;
            builder.AllowPassCulling(false);
            builder.AllowGlobalStateModification(true);
            builder.SetRenderFunc(_renderFunc ??= (PassData data, UnsafeGraphContext context) =>
            {
                CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                if (data.capture) data.owner.Capture(cmd, data.light, data.viewHeight);
                if (data.prefilter) data.owner.Prefilter(cmd, data.light);
            });
        }

        public void Dispose()
        {
            ReleaseTexture(ref _captureFaces);
            ReleaseTexture(ref _capture);
            ReleaseTexture(ref _reflectionFaces);
            ReleaseTexture(ref _reflection);
            _prefilterPending = false;
            _groundIrradiance?.Dispose();
            _shPartials?.Dispose();
            _shOutput?.Dispose();
            _groundIrradiance = null;
            _shPartials = null;
            _shOutput = null;
            _hasReflection = false;
        }

        #region Execution
        private void Capture(CommandBuffer cmd, LoogaSkyLight light, float viewHeight)
        {
            Vector3 albedo = light.GroundAlbedo;
            bool litGround = light.LowerHemisphere == LoogaSkyLightLowerHemisphere.LitGround;
            LoogaAtmosphereShaderGlobals.SetComputeParameters(cmd, _compute);
            cmd.SetComputeVectorParam(_compute, ParamsId, new Vector4(CaptureSize, viewHeight, litGround ? 1f : 0f, 0f));
            cmd.SetComputeVectorParam(_compute, GroundAlbedoId, new Vector4(albedo.x, albedo.y, albedo.z, 0f));

            // The sky irradiance on the ground lights the lit lower hemisphere.
            LoogaAtmosphereShaderGlobals.BindSkyTextures(cmd, _compute, _groundKernel);
            cmd.SetComputeBufferParam(_compute, _groundKernel, GroundOutputId, _groundIrradiance);
            cmd.DispatchCompute(_compute, _groundKernel, 1, 1, 1);

            LoogaAtmosphereShaderGlobals.BindSkyTextures(cmd, _compute, _captureKernel);
            cmd.SetComputeBufferParam(_compute, _captureKernel, GroundInputId, _groundIrradiance);
            cmd.SetComputeTextureParam(_compute, _captureKernel, CubeOutputId, _captureFaces, 0);
            cmd.DispatchCompute(_compute, _captureKernel, CaptureSize / 8, CaptureSize / 8, 6);
            for (int face = 0; face < 6; face++)
            {
                cmd.CopyTexture(_captureFaces, face, 0, _capture, face, 0);
            }

            cmd.GenerateMips(_capture);

            // Diffuse: SH projection, then an async readback (no stall) into RenderSettings.ambientProbe.
            cmd.SetComputeTextureParam(_compute, _projectKernel, CaptureId, _capture);
            cmd.SetComputeBufferParam(_compute, _projectKernel, ShPartialsId, _shPartials);
            cmd.DispatchCompute(_compute, _projectKernel, ShGroups, ShGroups, 6);
            cmd.SetComputeBufferParam(_compute, _reduceKernel, ShPartialsInputId, _shPartials);
            cmd.SetComputeBufferParam(_compute, _reduceKernel, ShOutputId, _shOutput);
            cmd.SetComputeIntParam(_compute, ShPartialCountId, ShPartialCount);
            cmd.DispatchCompute(_compute, _reduceKernel, 1, 1, 1);
            _onReadback ??= OnShReadback;
            cmd.RequestAsyncReadback(_shOutput, _onReadback);
        }

        private void Prefilter(CommandBuffer cmd, LoogaSkyLight light)
        {
            // Specular: mip 0 is the capture, the other mips hold GGX prefilters by Unity's roughness mapping.
            for (int face = 0; face < 6; face++)
            {
                cmd.CopyTexture(_capture, face, 0, _reflection, face, 0);
            }

            cmd.SetComputeVectorParam(_compute, ParamsId, new Vector4(CaptureSize, 0f, 0f, 0f));
            cmd.SetComputeTextureParam(_compute, _prefilterKernel, CaptureId, _capture);
            for (int mip = 1; mip < MipCount; mip++)
            {
                int size = Mathf.Max(1, CaptureSize >> mip);
                float alpha = GetRoughnessOfMip(mip);
                // Narrow lobes need few samples with filtered importance sampling: the count grows with the mip.
                int samples = Mathf.Max(8, Mathf.RoundToInt(light.ReflectionSamples * Mathf.Min(mip, SpecularLodSteps) /
                    SpecularLodSteps));
                cmd.SetComputeVectorParam(_compute, PrefilterParamsId, new Vector4(size, alpha, samples, MipCount));
                cmd.SetComputeTextureParam(_compute, _prefilterKernel, CubeOutputId, _reflectionFaces, mip);
                cmd.DispatchCompute(_compute, _prefilterKernel, (size + 7) / 8, (size + 7) / 8, 6);
                for (int face = 0; face < 6; face++)
                {
                    cmd.CopyTexture(_reflectionFaces, face, mip, _reflection, face, mip);
                }
            }

            _hasReflection = true;
        }

        /// <summary>
        /// GGX roughness (alpha) that Unity reads at a reflection mip: the inverse of
        /// mip = perceptualRoughness x (1.7 - 0.7 x perceptualRoughness) x 6.
        /// </summary>
        internal static float GetRoughnessOfMip(int mip)
        {
            float level = Mathf.Min(mip / SpecularLodSteps, 1f);
            float perceptualRoughness = (1.7f - Mathf.Sqrt(Mathf.Max(0f, 2.89f - 2.8f * level))) / 1.4f;
            return perceptualRoughness * perceptualRoughness;
        }

        private void OnShReadback(AsyncGPUReadbackRequest request)
        {
            if (request.hasError) return;

            LoogaSkyLight light = LoogaSkyLight.Active;
            if (light == null) return;

            var data = request.GetData<Vector4>();
            if (data.Length < 9) return;

            light.ApplyProbe(ToUnityProbe(data));
        }

        /// <summary>
        /// Converts radiance SH coefficients (projection onto the real SH basis) to a Unity ambient probe.
        /// </summary>
        internal static SphericalHarmonicsL2 ToUnityProbe(Unity.Collections.NativeArray<Vector4> radiance)
        {
            var probe = new SphericalHarmonicsL2();
            for (int coefficient = 0; coefficient < 9; coefficient++)
            {
                Vector4 value = radiance[coefficient] * UnityCoefficientScale[coefficient];
                probe[0, coefficient] = value.x;
                probe[1, coefficient] = value.y;
                probe[2, coefficient] = value.z;
            }

            return probe;
        }
        #endregion

        #region Resources
        private bool EnsureResources()
        {
            if (_compute == null)
            {
                _compute = Resources.Load<ComputeShader>(ComputeResource);
                if (_compute == null) return false;

                _groundKernel = _compute.FindKernel("GroundIrradiance");
                _captureKernel = _compute.FindKernel("CaptureSky");
                _projectKernel = _compute.FindKernel("ProjectSH");
                _reduceKernel = _compute.FindKernel("ReduceSH");
                _prefilterKernel = _compute.FindKernel("PrefilterSpecular");
            }

            if (_capture == null || !_capture.IsCreated() || _captureFaces == null || !_captureFaces.IsCreated())
            {
                ReleaseTexture(ref _capture);
                ReleaseTexture(ref _captureFaces);
                _capture = CreateTexture("Looga Sky Light Capture", TextureDimension.Cube);
                _captureFaces = CreateTexture("Looga Sky Light Capture Faces", TextureDimension.Tex2DArray);
            }

            if (_reflection == null || !_reflection.IsCreated() || _reflectionFaces == null || !_reflectionFaces.IsCreated())
            {
                ReleaseTexture(ref _reflection);
                ReleaseTexture(ref _reflectionFaces);
                _reflection = CreateTexture("Looga Sky Light Reflection", TextureDimension.Cube);
                _reflectionFaces = CreateTexture("Looga Sky Light Reflection Faces", TextureDimension.Tex2DArray);
                _hasReflection = false;
            }

            _groundIrradiance ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 16);
            _shPartials ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, ShPartialCount * 9, 16);
            _shOutput ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, 9, 16);
            return true;
        }

        /// <summary>
        /// Creates a cube (sampled) or a 6-slice array (written by the kernels) with all mips.
        /// </summary>
        internal static RenderTexture CreateTexture(string textureName, TextureDimension dimension)
        {
            var descriptor = new RenderTextureDescriptor(CaptureSize, CaptureSize, GraphicsFormat.R16G16B16A16_SFloat, 0,
                MipCount)
            {
                dimension = dimension,
                volumeDepth = dimension == TextureDimension.Tex2DArray ? 6 : 1,
                enableRandomWrite = dimension == TextureDimension.Tex2DArray,
                useMipMap = true,
                autoGenerateMips = false
            };
            var texture = new RenderTexture(descriptor)
            {
                name = textureName,
                filterMode = FilterMode.Trilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            texture.Create();
            return texture;
        }

        private static void ReleaseTexture(ref RenderTexture texture)
        {
            if (texture == null) return;

            texture.Release();
            CoreUtils.Destroy(texture);
            texture = null;
        }
        #endregion
    }
}
