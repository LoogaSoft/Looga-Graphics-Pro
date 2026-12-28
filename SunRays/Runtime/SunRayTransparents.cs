using System;
using LoogaSoft.Shadows;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.SunRays
{
    /// <summary>
    /// The sun shadows of the transparent surfaces of a camera without shadow pages. A water surface has its own rays at half
    /// resolution. Mist and all other things read a grid of points around the camera.
    /// </summary>
    internal sealed class SunRayTransparents : IDisposable
    {
        // Keep in sync with LoogaSunRayTransparents.compute and LoogaTransparentShadowRays.hlsl.
        private const int AirWidth = 64;
        private const int AirHeight = 32;
        private const int AirGroup = 4;
        private const int SurfaceGroup = 8;
        // The editor counts frames in which this camera does not render, so the last render can be some frames old.
        private const int OldestHistory = 8;
        // The size of a cell of each level, in meters. The levels reach 64, 192 and 640 m from the camera.
        private static readonly float[] AirCells = { 2f, 6f, 20f };

        private static readonly ProfilingSampler AirSampler = new("Looga Sun Rays Air");
        private static readonly ProfilingSampler SurfaceSampler = new("Looga Sun Rays Water");

        private static class Ids
        {
            public static readonly int World = Shader.PropertyToID("_SunWorld");
            public static readonly int Moving = Shader.PropertyToID("_SunMoving");
            public static readonly int HasMoving = Shader.PropertyToID("_SunHasMoving");
            public static readonly int Direction = Shader.PropertyToID("_SunDirection");
            public static readonly int Rays = Shader.PropertyToID("_SunRays");
            public static readonly int Noise = Shader.PropertyToID("_SunNoise");
            public static readonly int AirOut = Shader.PropertyToID("_AirOut");
            public static readonly int Air = Shader.PropertyToID("_LoogaSunRayAir");
            public static readonly int AirLevels = Shader.PropertyToID("_LoogaSunRayAirLevels");
            public static readonly int Surface = Shader.PropertyToID("_LoogaSunRaySurface");
            public static readonly int SurfaceDepth = Shader.PropertyToID("_SurfaceDepth");
            public static readonly int SceneDepth = Shader.PropertyToID("_SceneDepth");
            public static readonly int SurfaceSize = Shader.PropertyToID("_SurfaceSize");
            public static readonly int ClipToWorld = Shader.PropertyToID("_SurfaceClipToWorld");
            public static readonly int LastViewProjection = Shader.PropertyToID("_SurfaceLastViewProjection");
            public static readonly int Eye = Shader.PropertyToID("_SurfaceEye");
            public static readonly int DepthTerms = Shader.PropertyToID("_SurfaceDepthTerms");
            public static readonly int Frame = Shader.PropertyToID("_SurfaceFrame");
            public static readonly int HasHistory = Shader.PropertyToID("_SurfaceHasHistory");
            public static readonly int HitsOut = Shader.PropertyToID("_SurfaceHitsOut");
            public static readonly int Hits = Shader.PropertyToID("_SurfaceHits");
            public static readonly int Last = Shader.PropertyToID("_SurfaceLast");
            public static readonly int Out = Shader.PropertyToID("_SurfaceOut");
        }

        private sealed class AirData
        {
            public SunRayTransparents Owner;
            public TextureHandle Air;
        }

        private sealed class SurfaceData
        {
            public SunRayTransparents Owner;
            public TextureHandle SurfaceDepth;
            public TextureHandle SceneDepth;
            public TextureHandle Hits;
            public TextureHandle Last;
            public TextureHandle Now;
            public BufferHandle Groups;
            public Vector2Int Size;
            public Vector2Int Half;
            public Matrix4x4 ClipToWorld;
            public Matrix4x4 LastViewProjection;
            public Vector3 Eye;
            public Vector4 DepthTerms;
            public bool HasHistory;
        }

        private readonly ComputeShader _shader = Resources.Load<ComputeShader>("LoogaSunRayTransparents");
        private readonly int _traceKernel;
        private readonly int _smoothKernel;
        private readonly int _airKernel;
        private readonly Vector4[] _airLevels = new Vector4[AirCells.Length];
        private readonly RTHandle[] _surfaces = new RTHandle[2];
        private RTHandle _air;
        private Texture _noise;
        private SunRayScene _scene;
        private Vector4 _direction;
        private Vector4 _rays;
        private int _current;
        private int _lastFrame = -1;
        private bool _hasLast;
        private bool _rendered;
        private Matrix4x4 _viewProjection;
        private Matrix4x4 _lastViewProjection;

        public SunRayTransparents()
        {
            if (!_shader) return;

            _traceKernel = _shader.FindKernel("TraceSurface");
            _smoothKernel = _shader.FindKernel("SmoothSurface");
            _airKernel = _shader.FindKernel("TraceAir");
        }

        /// <summary>False while the editor compiles the shader, and on a card that cannot run it.</summary>
        public bool IsSupported => _shader && _shader.IsSupported(_traceKernel) && _shader.IsSupported(_smoothKernel) &&
            _shader.IsSupported(_airKernel);

        /// <summary>The sun and the ray data of this frame.</summary>
        public void Begin(SunRayScene scene, Vector4 direction, Vector4 rays)
        {
            _scene = scene;
            _direction = direction;
            _rays = rays;
        }

        /// <summary>The next frame starts without a history.</summary>
        public void Forget()
        {
            _rendered = false;
        }

        /// <summary>Records the grid for the shadows in the air.</summary>
        public void RecordAir(RenderGraph renderGraph, Vector3 eye)
        {
            if (_air == null || !_air.rt) CreateAir();
            for (int level = 0; level < AirCells.Length; level++)
            {
                float cell = AirCells[level];
                // Whole cells, so that a cell keeps its place in the world.
                _airLevels[level] = new Vector4((Mathf.Floor(eye.x / cell) - AirWidth / 2) * cell,
                    (Mathf.Floor(eye.y / cell) - AirHeight / 2) * cell, (Mathf.Floor(eye.z / cell) - AirWidth / 2) * cell, cell);
            }
            using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass("Looga Sun Rays Air", out AirData data, AirSampler);
            data.Owner = this;
            data.Air = renderGraph.ImportTexture(_air);
            builder.UseTexture(data.Air, AccessFlags.Write);
            builder.SetGlobalTextureAfterPass(data.Air, Ids.Air);
            builder.AllowGlobalStateModification(true);
            builder.AllowPassCulling(false);
            builder.SetRenderFunc(static (AirData pass, UnsafeGraphContext context) => pass.Owner.TraceAir(context.cmd, pass));
        }

        /// <summary>
        /// Records the rays of a drawn water surface. groups: the arguments of a dispatch for 8 x 8 texels of half the camera size, or an
        /// invalid handle.
        /// </summary>
        public void RecordSurface(RenderGraph renderGraph, ContextContainer frameData, TextureHandle surfaceDepth, BufferHandle groups)
        {
            var camera = frameData.Get<UniversalCameraData>();
            TextureHandle sceneDepth = frameData.Get<UniversalResourceData>().cameraDepthTexture;
            var size = new Vector2Int(camera.cameraTargetDescriptor.width, camera.cameraTargetDescriptor.height);
            var half = new Vector2Int(Mathf.Max(1, size.x >> 1), Mathf.Max(1, size.y >> 1));
            BeginHistory(camera, half);
            Matrix4x4 projection = GL.GetGPUProjectionMatrix(camera.GetProjectionMatrix(), true);
            if (!_noise) _noise = GraphicsSettings.GetRenderPipelineSettings<UniversalRenderPipelineRuntimeTextures>().blueNoise64LTex;

            using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass("Looga Sun Rays Water", out SurfaceData data,
                SurfaceSampler);
            data.Owner = this;
            data.SurfaceDepth = surfaceDepth;
            data.SceneDepth = sceneDepth;
            data.Hits = renderGraph.CreateTexture(new TextureDesc(half.x, half.y)
            {
                name = "Looga Sun Rays Water Hits",
                format = GraphicsFormat.R32_SFloat,
                enableRandomWrite = true,
                clearBuffer = false
            });
            data.Last = renderGraph.ImportTexture(_surfaces[1 - _current]);
            data.Now = renderGraph.ImportTexture(_surfaces[_current]);
            data.Groups = groups;
            data.Size = size;
            data.Half = half;
            data.ClipToWorld = (projection * camera.GetViewMatrix()).inverse;
            data.LastViewProjection = _lastViewProjection;
            data.Eye = camera.worldSpaceCameraPos;
            // View depth = m23 / (depth + m22), as in the water reflection.
            data.DepthTerms = new Vector4(projection.m23, projection.m22, 0f, 0f);
            data.HasHistory = _hasLast;
            builder.UseTexture(data.SurfaceDepth);
            builder.UseTexture(data.SceneDepth);
            builder.UseTexture(data.Hits, AccessFlags.ReadWrite);
            builder.UseTexture(data.Last);
            builder.UseTexture(data.Now, AccessFlags.ReadWrite);
            if (groups.IsValid()) builder.UseBuffer(groups);
            builder.SetGlobalTextureAfterPass(data.Now, Ids.Surface);
            builder.AllowGlobalStateModification(true);
            builder.AllowPassCulling(false);
            builder.SetRenderFunc(static (SurfaceData pass, UnsafeGraphContext context) =>
                pass.Owner.TraceSurface(CommandBufferHelpers.GetNativeCommandBuffer(context.cmd), pass));
        }

        public void Dispose()
        {
            ReleaseSurfaces();
            _air?.Release();
            _air = null;
        }

        private void TraceAir(UnsafeCommandBuffer commands, AirData data)
        {
            CommandBuffer native = CommandBufferHelpers.GetNativeCommandBuffer(commands);
            SetScene(native, _airKernel);
            native.SetGlobalVectorArray(Ids.AirLevels, _airLevels);
            native.SetComputeVectorArrayParam(_shader, Ids.AirLevels, _airLevels);
            native.SetComputeTextureParam(_shader, _airKernel, Ids.AirOut, data.Air);
            native.DispatchCompute(_shader, _airKernel, AirWidth / AirGroup, AirHeight * AirCells.Length / AirGroup, AirWidth / AirGroup);
        }

        private void TraceSurface(CommandBuffer commands, SurfaceData data)
        {
            // Without visible water the dispatches do nothing. The next frame with water must not find old values.
            CoreUtils.SetRenderTarget(commands, data.Now, ClearFlag.Color, new Color(1f, 0f, 0f, 0f));
            SetScene(commands, _traceKernel);
            SetSurface(commands, data);
            _shader.SetTexture(_traceKernel, Ids.Noise, _noise);
            commands.SetComputeTextureParam(_shader, _traceKernel, Ids.SurfaceDepth, data.SurfaceDepth);
            commands.SetComputeTextureParam(_shader, _traceKernel, Ids.SceneDepth, data.SceneDepth);
            commands.SetComputeTextureParam(_shader, _traceKernel, Ids.HitsOut, data.Hits);
            Dispatch(commands, _traceKernel, data);
            commands.SetComputeTextureParam(_shader, _smoothKernel, Ids.Hits, data.Hits);
            commands.SetComputeTextureParam(_shader, _smoothKernel, Ids.Last, data.Last);
            commands.SetComputeTextureParam(_shader, _smoothKernel, Ids.Out, data.Now);
            Dispatch(commands, _smoothKernel, data);
        }

        private void SetScene(CommandBuffer commands, int kernel)
        {
            bool hasMoving = _scene.HasMoving;
            _shader.SetRayTracingAccelerationStructure(kernel, Ids.World, _scene.World);
            // Without moving things the shader does not read this one, but it needs a value.
            _shader.SetRayTracingAccelerationStructure(kernel, Ids.Moving, hasMoving ? _scene.Moving : _scene.World);
            commands.SetComputeIntParam(_shader, Ids.HasMoving, hasMoving ? 1 : 0);
            commands.SetComputeVectorParam(_shader, Ids.Direction, _direction);
            commands.SetComputeVectorParam(_shader, Ids.Rays, _rays);
        }

        private void SetSurface(CommandBuffer commands, SurfaceData data)
        {
            commands.SetComputeIntParams(_shader, Ids.SurfaceSize, data.Half.x, data.Half.y, data.Size.x, data.Size.y);
            commands.SetComputeMatrixParam(_shader, Ids.ClipToWorld, data.ClipToWorld);
            commands.SetComputeMatrixParam(_shader, Ids.LastViewProjection, data.LastViewProjection);
            commands.SetComputeVectorParam(_shader, Ids.Eye, data.Eye);
            commands.SetComputeVectorParam(_shader, Ids.DepthTerms, data.DepthTerms);
            commands.SetComputeIntParam(_shader, Ids.Frame, Time.renderedFrameCount);
            commands.SetComputeIntParam(_shader, Ids.HasHistory, data.HasHistory ? 1 : 0);
        }

        private void Dispatch(CommandBuffer commands, int kernel, SurfaceData data)
        {
            if (data.Groups.IsValid())
            {
                commands.DispatchCompute(_shader, kernel, (GraphicsBuffer)data.Groups, 0);
                return;
            }
            commands.DispatchCompute(_shader, kernel, (data.Half.x + SurfaceGroup - 1) / SurfaceGroup,
                (data.Half.y + SurfaceGroup - 1) / SurfaceGroup, 1);
        }

        // A second render in the same frame reads the same set and writes the other one again.
        private void BeginHistory(UniversalCameraData camera, Vector2Int half)
        {
            if (_lastFrame != Time.renderedFrameCount)
            {
                _hasLast = _rendered && Time.renderedFrameCount - _lastFrame <= OldestHistory;
                _lastFrame = Time.renderedFrameCount;
                _lastViewProjection = _viewProjection;
                _current = 1 - _current;
            }
            if (_surfaces[0] == null || !_surfaces[0].rt || _surfaces[0].rt.width != half.x || _surfaces[0].rt.height != half.y)
            {
                CreateSurfaces(half);
            }
            _viewProjection = GL.GetGPUProjectionMatrix(SunRayHistory.StillProjection(camera.camera), true) *
                camera.camera.worldToCameraMatrix;
            _rendered = true;
        }

        private void CreateSurfaces(Vector2Int half)
        {
            ReleaseSurfaces();
            _hasLast = false;
            for (int index = 0; index < _surfaces.Length; index++)
            {
                _surfaces[index] = NewTexture(new RenderTexture(half.x, half.y, 0, GraphicsFormat.R16G16_SFloat)
                {
                    name = "Looga Sun Rays Water"
                });
            }
        }

        private void CreateAir()
        {
            _air?.Release();
            _air = NewTexture(new RenderTexture(AirWidth, AirHeight * AirCells.Length, 0, GraphicsFormat.R8G8_UNorm)
            {
                name = "Looga Sun Rays Air",
                dimension = TextureDimension.Tex3D,
                volumeDepth = AirWidth
            });
        }

        // The handle owns the texture, so its release also destroys the texture.
        private static RTHandle NewTexture(RenderTexture texture)
        {
            texture.enableRandomWrite = true;
            texture.filterMode = FilterMode.Bilinear;
            texture.wrapMode = TextureWrapMode.Clamp;
            texture.hideFlags = HideFlags.HideAndDontSave;
            texture.Create();
            return RTHandles.Alloc(texture, true);
        }

        private void ReleaseSurfaces()
        {
            for (int index = 0; index < _surfaces.Length; index++)
            {
                _surfaces[index]?.Release();
                _surfaces[index] = null;
            }
        }
    }
}
