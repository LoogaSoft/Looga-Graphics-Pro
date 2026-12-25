#if UNITY_EDITOR
using Unity.Collections;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.GlobalIllumination
{
    /// <summary>
    /// A test switch for exact pictures: each pixel traces one ray to each local light in reach, so each light has a true, hard
    /// shadow. It is slow, and it is not a feature for players. It needs <see cref="LoogaGi"/> with hardware rays, because it
    /// uses that ray scene. Editor only.
    /// </summary>
    public static class LoogaExactLightShadows
    {
        // Keep in sync with LIGHTS_PER_SLICE in LoogaExactLightShadows.compute.
        internal const int LightsPerSlice = 32;
        private const string ShaderPath =
            "Packages/com.loogasoft.loogagraphicspro/GlobalIllumination/Runtime/Diagnostics/LoogaExactLightShadows.compute";
        // The lighting pass reads the shadows with this keyword (LoogaLightingPass.hlsl).
        internal const string Keyword = "_LOOGA_EXACT_LIGHT_SHADOWS";

        private static bool s_Enabled;
        private static ExactLightShadowPass s_Pass;

        /// <summary>True traces the shadows for the camera that has the global illumination. Off by default.</summary>
        public static bool Enabled
        {
            get => s_Enabled;
            set
            {
                if (s_Enabled == value) return;

                s_Enabled = value;
                if (!value)
                {
                    Release();
                }
            }
        }

        /// <summary>
        /// The distance from the visible surface to the ray scene along the view, for each pixel, in meters. 1000 = the ray scene
        /// has no surface there. Null when the switch is off.
        /// </summary>
        public static RenderTexture RaySceneError => s_Pass?.Error;

        // The keyword is global, so each camera starts without it.
        internal static void BeginCamera()
        {
            if (s_Enabled)
            {
                Shader.DisableKeyword(Keyword);
            }
        }

        internal static void Enqueue(ScriptableRenderer renderer, LoogaGiSystem system)
        {
            if (!s_Enabled || !system.Scene.IsHardware) return;

            if (s_Pass == null)
            {
                var shader = AssetDatabase.LoadAssetAtPath<ComputeShader>(ShaderPath);
                if (!shader || !ExactLightShadowPass.IsSupported(shader)) return;

                s_Pass = new ExactLightShadowPass(shader);
            }
            s_Pass.Setup(system);
            renderer.EnqueuePass(s_Pass);
        }

        internal static void Release()
        {
            Shader.DisableKeyword(Keyword);
            s_Pass?.Dispose();
            s_Pass = null;
        }
    }

    internal sealed class ExactLightShadowPass : ScriptableRenderPass
    {
        private const string TraceKernel = "TraceShadows";
        private const string MeasureKernel = "MeasureRayScene";
        private const int GroupSize = 8;

        private sealed class PassData
        {
            public ExactLightShadowPass Pass;
            public TextureHandle Depth;
            public Matrix4x4 ClipToWorld;
            public Vector3 CameraPosition;
        }

        private static readonly int DepthId = Shader.PropertyToID("_ScreenDepths");
        private static readonly int BitsId = Shader.PropertyToID("_ShadowBits");
        private static readonly int ErrorId = Shader.PropertyToID("_RaySceneError");
        private static readonly int LightsId = Shader.PropertyToID("_ExactLights");
        private static readonly int ClipToWorldId = Shader.PropertyToID("_ClipToWorldTransforms");
        private static readonly int CameraPositionId = Shader.PropertyToID("_CameraWorldPos");
        private static readonly int ScreenSizeId = Shader.PropertyToID("_ScreenSize");
        private static readonly int LightCountId = Shader.PropertyToID("_ExactLightCount");
        private static readonly int SliceId = Shader.PropertyToID("_ExactSlice");
        private static readonly int ProxyErrorId = Shader.PropertyToID("_GiProxyError");
        private static readonly int ResultId = Shader.PropertyToID("_LoogaExactLightShadows");

        private readonly ComputeShader _shader;
        private readonly int _trace;
        private readonly int _measure;
        private Vector4[] _lights = new Vector4[LoogaExactLightShadows.LightsPerSlice];
        private GraphicsBuffer _lightBuffer;
        private RenderTexture _bits;
        private LoogaGiSystem _system;
        private int _lightCount;

        public ExactLightShadowPass(ComputeShader shader)
        {
            _shader = shader;
            _trace = shader.FindKernel(TraceKernel);
            _measure = shader.FindKernel(MeasureKernel);
            // After the global illumination, which builds the ray scene, and before the lighting.
            renderPassEvent = RenderPassEvent.BeforeRenderingDeferredLights - 1;
            profilingSampler = new ProfilingSampler("Looga Exact Light Shadows");
        }

        public RenderTexture Error { get; private set; }

        public static bool IsSupported(ComputeShader shader)
        {
            return shader.HasKernel(TraceKernel) && shader.HasKernel(MeasureKernel) &&
                shader.IsSupported(shader.FindKernel(TraceKernel)) && shader.IsSupported(shader.FindKernel(MeasureKernel));
        }

        public void Setup(LoogaGiSystem system)
        {
            _system = system;
        }

        public void Dispose()
        {
            _lightBuffer?.Release();
            _lightBuffer = null;
            Release(_bits);
            Release(Error);
        }

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            var cameraData = frameData.Get<UniversalCameraData>();
            TextureHandle depth = frameData.Get<UniversalResourceData>().activeDepthTexture;
            if (!depth.IsValid() || !_system.Scene.HasInstances) return;

            ReadLights(frameData.Get<UniversalLightData>());
            EnsureTextures(cameraData.cameraTargetDescriptor.width, cameraData.cameraTargetDescriptor.height);

            using IUnsafeRenderGraphBuilder builder =
                renderGraph.AddUnsafePass("Looga Exact Light Shadows", out PassData data, profilingSampler);
            data.Pass = this;
            data.Depth = depth;
            data.ClipToWorld =
                (GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(), true) * cameraData.GetViewMatrix()).inverse;
            data.CameraPosition = cameraData.worldSpaceCameraPos;
            builder.UseTexture(data.Depth, AccessFlags.Read);
            builder.AllowPassCulling(false);
            builder.AllowGlobalStateModification(true);
            builder.SetRenderFunc(static (PassData data, UnsafeGraphContext context) =>
                data.Pass.Render(data, CommandBufferHelpers.GetNativeCommandBuffer(context.cmd)));
        }

        // The order of the additional lights of URP (ForwardLights.SetupAdditionalLightConstants): all without the main light.
        private void ReadLights(UniversalLightData lightData)
        {
            NativeArray<VisibleLight> visible = lightData.visibleLights;
            int limit = UniversalRenderPipeline.maxVisibleAdditionalLights;
            _lightCount = 0;
            for (int index = 0; index < visible.Length && _lightCount < limit; index++)
            {
                if (index == lightData.mainLightIndex) continue;

                if (_lightCount == _lights.Length)
                {
                    System.Array.Resize(ref _lights, _lights.Length * 2);
                }
                VisibleLight light = visible[index];
                Vector4 value = light.localToWorldMatrix.GetColumn(3);
                value.w = light.lightType == LightType.Directional ? 0f : light.range;
                _lights[_lightCount++] = value;
            }
        }

        private void EnsureTextures(int width, int height)
        {
            int slices = Mathf.Max(Mathf.CeilToInt(_lightCount / (float)LoogaExactLightShadows.LightsPerSlice), 1);
            if (!_bits || _bits.width != width || _bits.height != height || _bits.volumeDepth < slices)
            {
                Release(_bits);
                _bits = Create(width, height, GraphicsFormat.R32_UInt, TextureDimension.Tex2DArray, slices);
            }
            if (!Error || Error.width != width || Error.height != height)
            {
                Release(Error);
                Error = Create(width, height, GraphicsFormat.R32_SFloat, TextureDimension.Tex2D, 1);
            }
            if (_lightBuffer == null || _lightBuffer.count < _lights.Length)
            {
                _lightBuffer?.Release();
                _lightBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _lights.Length, 16);
            }
        }

        private void Render(PassData data, CommandBuffer commands)
        {
            int groupsX = (_bits.width + GroupSize - 1) / GroupSize;
            int groupsY = (_bits.height + GroupSize - 1) / GroupSize;
            commands.SetBufferData(_lightBuffer, _lights, 0, 0, _lightCount);
            commands.SetComputeMatrixParam(_shader, ClipToWorldId, data.ClipToWorld);
            commands.SetComputeVectorParam(_shader, CameraPositionId, data.CameraPosition);
            commands.SetComputeIntParams(_shader, ScreenSizeId, _bits.width, _bits.height);
            commands.SetComputeIntParam(_shader, LightCountId, _lightCount);
            commands.SetComputeFloatParam(_shader, ProxyErrorId, _system.Settings.ProxyError);

            commands.SetComputeTextureParam(_shader, _trace, DepthId, data.Depth);
            commands.SetComputeTextureParam(_shader, _trace, BitsId, _bits);
            commands.SetComputeBufferParam(_shader, _trace, LightsId, _lightBuffer);
            _system.Scene.Bind(commands, _shader, _trace);
            // One dispatch for each slice, so no dispatch is long.
            for (int slice = 0; slice < _bits.volumeDepth; slice++)
            {
                commands.SetComputeIntParam(_shader, SliceId, slice);
                commands.DispatchCompute(_shader, _trace, groupsX, groupsY, 1);
            }

            commands.SetComputeTextureParam(_shader, _measure, DepthId, data.Depth);
            commands.SetComputeTextureParam(_shader, _measure, ErrorId, Error);
            _system.Scene.Bind(commands, _shader, _measure);
            commands.DispatchCompute(_shader, _measure, groupsX, groupsY, 1);

            commands.SetGlobalTexture(ResultId, _bits);
            commands.EnableShaderKeyword(LoogaExactLightShadows.Keyword);
        }

        private static RenderTexture Create(int width, int height, GraphicsFormat format, TextureDimension dimension, int slices)
        {
            var texture = new RenderTexture(width, height, 0, format)
            {
                name = "Looga Exact Light Shadows",
                dimension = dimension,
                volumeDepth = slices,
                enableRandomWrite = true,
                hideFlags = HideFlags.HideAndDontSave
            };
            texture.Create();
            return texture;
        }

        private static void Release(RenderTexture texture)
        {
            if (!texture) return;

            texture.Release();
            Object.DestroyImmediate(texture);
        }
    }
}
#endif
