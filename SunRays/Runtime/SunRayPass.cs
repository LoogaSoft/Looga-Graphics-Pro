using System;
using LoogaSoft.Shadows;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.SunRays
{
    /// <summary>Records the rays of the sun and the steps that calm their noise, and writes the shadow of each pixel.</summary>
    internal sealed class SunRayPass : IDisposable
    {
        private const int NormalsIndex = 2;
        private const int LightingIndex = 3;
        private const int GroupSize = 8;
        // The offset of the arguments for the calm tiles, in bytes.
        private const int CalmArguments = 16;
        private const float RayLength = 1000f;
        // Unreal: r.MegaLights.Temporal.MaxFramesAccumulated.
        private const float LongestHistory = 12f;

        private static readonly ProfilingSampler PrepareSampler = new("Looga Sun Rays Prepare");
        private static readonly ProfilingSampler PassSampler = new("Looga Sun Rays");
        private static readonly ProfilingSampler TraceSampler = new("Looga Sun Rays Trace");
        private static readonly ProfilingSampler SmoothSampler = new("Looga Sun Rays Smooth");

        private static class Ids
        {
            // The inputs of the Looga LightSwarm shader library.
            public static readonly int ScreenSize = Shader.PropertyToID("_SwarmScreenSize");
            public static readonly int SeenTiles = Shader.PropertyToID("_SwarmSeenTiles");
            public static readonly int Frame = Shader.PropertyToID("_SwarmFrame");
            public static readonly int OctahedralNormals = Shader.PropertyToID("_SwarmOctahedralNormals");
            public static readonly int ClipToWorld = Shader.PropertyToID("_SwarmClipToWorld");
            public static readonly int WorldToView = Shader.PropertyToID("_SwarmWorldToView");
            public static readonly int CameraPosition = Shader.PropertyToID("_SwarmCameraPosition");
            public static readonly int HasHistory = Shader.PropertyToID("_SwarmHasHistory");
            public static readonly int UsesMotion = Shader.PropertyToID("_SwarmUsesMotion");
            public static readonly int StillViewProjection = Shader.PropertyToID("_SwarmStillViewProjection");
            public static readonly int LastViewProjection = Shader.PropertyToID("_SwarmLastViewProjection");
            public static readonly int LastWorldToView = Shader.PropertyToID("_SwarmLastWorldToView");
            public static readonly int Depth = Shader.PropertyToID("_SwarmDepth");
            public static readonly int Normals = Shader.PropertyToID("_SwarmGBuffer2");
            public static readonly int Motion = Shader.PropertyToID("_SwarmMotion");
            public static readonly int LastSurface = Shader.PropertyToID("_SwarmLastSurface");

            public static readonly int World = Shader.PropertyToID("_SunWorld");
            public static readonly int Moving = Shader.PropertyToID("_SunMoving");
            public static readonly int HasMoving = Shader.PropertyToID("_SunHasMoving");
            public static readonly int Direction = Shader.PropertyToID("_SunDirection");
            public static readonly int Rays = Shader.PropertyToID("_SunRays");
            public static readonly int WorldToClip = Shader.PropertyToID("_SunWorldToClip");
            public static readonly int Noise = Shader.PropertyToID("_SunNoise");
            public static readonly int VisibleOut = Shader.PropertyToID("_SunVisibleOut");
            public static readonly int Visible = Shader.PropertyToID("_SunVisible");
            public static readonly int TilesOut = Shader.PropertyToID("_SunTilesOut");
            public static readonly int Tiles = Shader.PropertyToID("_SunTiles");
            public static readonly int Smooth = Shader.PropertyToID("_SunSmooth");
            public static readonly int Light = Shader.PropertyToID("_SunLight");
            public static readonly int Lighting = Shader.PropertyToID("_SunGBuffer3");
            public static readonly int LightOut = Shader.PropertyToID("_SunLightOut");
            public static readonly int Last = Shader.PropertyToID("_SunLast");
            public static readonly int LastMoments = Shader.PropertyToID("_SunLastMoments");
            public static readonly int New = Shader.PropertyToID("_SunNew");
            public static readonly int NewMoments = Shader.PropertyToID("_SunNewMoments");
            public static readonly int NewSurface = Shader.PropertyToID("_SunNewSurface");
            public static readonly int NewOut = Shader.PropertyToID("_SunNewOut");
            public static readonly int MomentsOut = Shader.PropertyToID("_SunMomentsOut");
            public static readonly int SurfaceOut = Shader.PropertyToID("_SunSurfaceOut");
            public static readonly int Trust = Shader.PropertyToID("_SunTrust");
            public static readonly int TrustOut = Shader.PropertyToID("_SunTrustOut");
            public static readonly int Target = Shader.PropertyToID("_SunTarget");
            public static readonly int Edges = Shader.PropertyToID("_SunEdges");
            public static readonly int LastDoubts = Shader.PropertyToID("_SunLastDoubts");
            public static readonly int DoubtsOut = Shader.PropertyToID("_SunDoubtsOut");
            public static readonly int List = Shader.PropertyToID("_SunList");
            public static readonly int FullOut = Shader.PropertyToID("_SunFullOut");
            public static readonly int CalmOut = Shader.PropertyToID("_SunCalmOut");
            public static readonly int Counts = Shader.PropertyToID("_SunCounts");
            public static readonly int CountsOut = Shader.PropertyToID("_SunCountsOut");
            public static readonly int ArgumentsOut = Shader.PropertyToID("_SunArgumentsOut");
        }

        private sealed class PrepareData
        {
            public SunRayScene Scene;
        }

        // The history textures of one frame.
        private struct FrameTextures
        {
            public TextureHandle Light;
            public TextureHandle Moments;
            public TextureHandle Surface;
        }

        private sealed class PassData
        {
            public SunRayPass Pass;
            public SunRayScene Scene;
            public Camera Camera;
            public Vector2Int Size;
            public Matrix4x4 WorldToView;
            public Matrix4x4 WorldToClip;
            public Vector3 CameraPosition;
            public bool OctahedralNormals;
            public bool UsesMotion;
            // The way to the sun, and the radius of the sun as a slope.
            public Vector4 Direction;
            public Vector4 Rays;
            public Vector4 Smooth;
            public TextureHandle Depth;
            public TextureHandle Normals;
            public TextureHandle Lighting;
            public TextureHandle Motion;
            public TextureHandle Visible;
            public TextureHandle Light;
            public TextureHandle Trust;
            public TextureHandle Target;
            public FrameTextures Last;
            public FrameTextures Now;
            // The tiles that need all steps, and the ones where all light is the same and stays so.
            public BufferHandle FullTiles;
            public BufferHandle CalmTiles;
            public BufferHandle Counts;
            public BufferHandle Arguments;
        }

        private readonly ComputeShader _trace = Resources.Load<ComputeShader>("LoogaSunRayTrace");
        private readonly ComputeShader _smooth = Resources.Load<ComputeShader>("LoogaSunRaySmooth");
        private readonly SunRayHistory _history = new();
        private readonly int _traceKernel;
        private readonly int _markKernel;
        private readonly int _spreadKernel;
        private readonly int _resolveKernel;
        private readonly int _accumulateKernel;
        private readonly int _filterKernel;
        private readonly int _clearKernel;
        private readonly int _sortKernel;
        private readonly int _sizeKernel;
        private readonly int _calmKernel;
        private Texture _noise;

        public SunRayPass()
        {
            if (!_trace || !_smooth) return;

            _traceKernel = _trace.FindKernel("TraceHalf");
            _markKernel = _trace.FindKernel("MarkTiles");
            _spreadKernel = _trace.FindKernel("SpreadTiles");
            _resolveKernel = _smooth.FindKernel("Resolve");
            _accumulateKernel = _smooth.FindKernel("Accumulate");
            _filterKernel = _smooth.FindKernel("FilterPixels");
            _clearKernel = _smooth.FindKernel("ClearCounts");
            _sortKernel = _smooth.FindKernel("SortTiles");
            _sizeKernel = _smooth.FindKernel("SizeDispatches");
            _calmKernel = _smooth.FindKernel("KeepCalm");
        }

        /// <summary>False while the editor compiles the shaders, and on a card that cannot run them.</summary>
        public bool IsSupported => _trace && _smooth && _trace.IsSupported(_traceKernel) && _trace.IsSupported(_markKernel) &&
            _trace.IsSupported(_spreadKernel) && _smooth.IsSupported(_resolveKernel) && _smooth.IsSupported(_accumulateKernel) &&
            _smooth.IsSupported(_filterKernel) && _smooth.IsSupported(_clearKernel) && _smooth.IsSupported(_sortKernel) &&
            _smooth.IsSupported(_sizeKernel) && _smooth.IsSupported(_calmKernel);

        /// <summary>Makes the textures of the history for a camera target of this size.</summary>
        public void Reserve(Vector2Int size)
        {
            _history.Reserve(size);
        }

        /// <summary>The next frame starts without a history.</summary>
        public void Forget()
        {
            _history.Forget();
        }

        /// <summary>The way to the sun, and the radius of the sun as a slope.</summary>
        public Vector4 Direction { get; private set; }
        /// <summary>The rays of a pixel, their length, and the distance from which nothing has a shadow.</summary>
        public Vector4 Rays { get; private set; }

        /// <summary>Records the pass. False when the frame has no depth or normals.</summary>
        public bool Record(RenderGraph renderGraph, ContextContainer frameData, TextureHandle target, SunRayScene scene,
            in LoogaShadowResolvedSettings settings, Vector3 toSun, int rays)
        {
            var resources = frameData.Get<UniversalResourceData>();
            var cameraData = frameData.Get<UniversalCameraData>();
            TextureHandle[] gBuffer = resources.gBuffer;
            TextureHandle depth = resources.activeDepthTexture;
            if (gBuffer == null || gBuffer.Length <= LightingIndex || !gBuffer[NormalsIndex].IsValid() || !depth.IsValid()) return false;

            var size = new Vector2Int(cameraData.cameraTargetDescriptor.width, cameraData.cameraTargetDescriptor.height);
            _history.Begin(cameraData.camera, size);
            if (!_noise) _noise = GraphicsSettings.GetRenderPipelineSettings<UniversalRenderPipelineRuntimeTextures>().blueNoise64LTex;

            // The graphics queue writes the counts in this pass, so the render graph makes the async queue wait for the builds.
            BufferHandle counts = renderGraph.CreateBuffer(new BufferDesc(2, sizeof(uint)) { name = "Looga Sun Rays Tile Counts" });
            using (IUnsafeRenderGraphBuilder prepare = renderGraph.AddUnsafePass("Looga Sun Rays Prepare", out PrepareData prepareData,
                PrepareSampler))
            {
                prepareData.Scene = scene;
                prepare.UseBuffer(counts, AccessFlags.Write);
                prepare.AllowPassCulling(false);
                prepare.SetRenderFunc(static (PrepareData passData, UnsafeGraphContext context) =>
                    passData.Scene.Record(CommandBufferHelpers.GetNativeCommandBuffer(context.cmd)));
            }

            using IComputeRenderGraphBuilder builder = renderGraph.AddComputePass("Looga Sun Rays", out PassData data, PassSampler);
            Matrix4x4 worldToView = cameraData.GetViewMatrix();
            Matrix4x4 viewToClip = GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(), true);
            data.Pass = this;
            data.Scene = scene;
            data.Camera = cameraData.camera;
            data.Size = size;
            data.WorldToView = worldToView;
            data.WorldToClip = viewToClip * worldToView;
            data.CameraPosition = cameraData.worldSpaceCameraPos;
            data.OctahedralNormals = Shader.IsKeywordEnabled("_GBUFFER_NORMALS_OCT");
            // The Scene view has no motion vectors.
            data.UsesMotion = resources.motionVectorColor.IsValid() && cameraData.cameraType != CameraType.SceneView;
            // The softness of the shadow settings makes the sun larger, as for the shadow pages.
            float slope = Mathf.Tan(settings.SourceAngularDiameter * 0.5f * Mathf.Deg2Rad) * settings.Softness;
            data.Direction = new Vector4(toSun.x, toSun.y, toSun.z, slope);
            data.Rays = new Vector4(rays, RayLength, settings.ShadowDistance, 0f);
            Direction = data.Direction;
            Rays = data.Rays;
            data.Smooth = new Vector4(LongestHistory, settings.ShadowDistance * LoogaShadowResolvedSettings.FadeStart,
                settings.ShadowDistance, 0f);
            data.Depth = depth;
            data.Normals = gBuffer[NormalsIndex];
            data.Lighting = gBuffer[LightingIndex];
            data.Motion = data.UsesMotion ? resources.motionVectorColor : renderGraph.defaultResources.blackTexture;
            data.Target = target;
            data.Last = Import(renderGraph, builder, _history.Last, AccessFlags.Read);
            data.Now = Import(renderGraph, builder, _history.Now, AccessFlags.ReadWrite);
            data.Visible = CreateTexture(renderGraph, (size + Vector2Int.one) / 2, GraphicsFormat.R8_UInt, "Looga Sun Rays Visible");
            data.Light = CreateTexture(renderGraph, size, GraphicsFormat.R16_SFloat, "Looga Sun Rays Light");
            data.Trust = CreateTexture(renderGraph, size, GraphicsFormat.R8_UNorm, "Looga Sun Rays Trust");
            int tiles = _history.Tiles.x * _history.Tiles.y;
            data.FullTiles = renderGraph.CreateBuffer(new BufferDesc(tiles, sizeof(uint)) { name = "Looga Sun Rays Full Tiles" });
            data.CalmTiles = renderGraph.CreateBuffer(new BufferDesc(tiles, sizeof(uint)) { name = "Looga Sun Rays Calm Tiles" });
            data.Counts = counts;
            data.Arguments = renderGraph.CreateBuffer(new BufferDesc(CalmArguments * 2 / sizeof(uint), sizeof(uint),
                GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw) { name = "Looga Sun Rays Arguments" });
            builder.UseBuffer(data.FullTiles, AccessFlags.ReadWrite);
            builder.UseBuffer(data.CalmTiles, AccessFlags.ReadWrite);
            builder.UseBuffer(data.Counts, AccessFlags.ReadWrite);
            builder.UseBuffer(data.Arguments, AccessFlags.ReadWrite);
            builder.UseTexture(data.Depth);
            builder.UseTexture(data.Normals);
            builder.UseTexture(data.Lighting);
            builder.UseTexture(data.Motion);
            builder.UseTexture(data.Visible, AccessFlags.ReadWrite);
            builder.UseTexture(data.Light, AccessFlags.ReadWrite);
            builder.UseTexture(data.Trust, AccessFlags.ReadWrite);
            builder.UseTexture(data.Target, AccessFlags.Write);
            builder.EnableAsyncCompute(LoogaSunRays.StartsEarly && !Application.isEditor);
            builder.AllowPassCulling(false);
            builder.SetRenderFunc(static (PassData passData, ComputeGraphContext context) =>
                passData.Pass.Execute(context.cmd, passData));
            return true;
        }

        private static FrameTextures Import(RenderGraph renderGraph, IComputeRenderGraphBuilder builder, SunRayHistory.Frame frame,
            AccessFlags access)
        {
            var textures = new FrameTextures
            {
                Light = renderGraph.ImportTexture(frame.Light),
                Moments = renderGraph.ImportTexture(frame.Moments),
                Surface = renderGraph.ImportTexture(frame.Surface)
            };
            builder.UseTexture(textures.Light, access);
            builder.UseTexture(textures.Moments, access);
            builder.UseTexture(textures.Surface, access);
            return textures;
        }

        public void Dispose()
        {
            _history.Dispose();
        }

        private static TextureHandle CreateTexture(RenderGraph renderGraph, Vector2Int size, GraphicsFormat format, string name)
        {
            return renderGraph.CreateTexture(new TextureDesc(size.x, size.y)
            {
                name = name,
                format = format,
                enableRandomWrite = true,
                clearBuffer = false
            });
        }

        private void Execute(ComputeCommandBuffer commands, PassData data)
        {
            using (new ProfilingScope(commands, TraceSampler))
            {
                Trace(commands, data);
            }
            using (new ProfilingScope(commands, SmoothSampler))
            {
                FindEdges(commands, data);
                SortTiles(commands, data);
                KeepCalm(commands, data);
                Resolve(commands, data);
                Accumulate(commands, data);
                FilterPixels(commands, data);
            }
            _history.MarkRendered();
        }

        private void Trace(ComputeCommandBuffer commands, PassData data)
        {
            LoogaShadowReceiverOffsets.Bind(commands, _trace, _traceKernel, data.Camera);
            SetScreen(commands, _trace, _traceKernel, data);
            bool hasMoving = data.Scene.HasMoving;
            // Unity logs an error for the command that sets a structure on the async queue, so the shader gets them directly.
            _trace.SetRayTracingAccelerationStructure(_traceKernel, Ids.World, data.Scene.World);
            // Without moving things the shader does not read this one, but it needs a value.
            _trace.SetRayTracingAccelerationStructure(_traceKernel, Ids.Moving, hasMoving ? data.Scene.Moving : data.Scene.World);
            commands.SetComputeIntParam(_trace, Ids.HasMoving, hasMoving ? 1 : 0);
            commands.SetComputeVectorParam(_trace, Ids.Direction, data.Direction);
            commands.SetComputeVectorParam(_trace, Ids.Rays, data.Rays);
            commands.SetComputeMatrixParam(_trace, Ids.WorldToClip, data.WorldToClip);
            _trace.SetTexture(_traceKernel, Ids.Noise, _noise);
            commands.SetComputeTextureParam(_trace, _traceKernel, Ids.Lighting, data.Lighting);
            commands.SetComputeTextureParam(_trace, _traceKernel, Ids.VisibleOut, data.Visible);
            commands.SetComputeBufferParam(_trace, _traceKernel, Ids.Tiles, _history.Edges);
            Vector2Int half = (data.Size + Vector2Int.one) / 2;
            commands.DispatchCompute(_trace, _traceKernel, Groups(half.x), Groups(half.y), 1);
        }

        // Finds the tiles with light and shadow for the next frame.
        private void FindEdges(ComputeCommandBuffer commands, PassData data)
        {
            Vector2Int tiles = _history.Tiles;
            commands.SetComputeTextureParam(_trace, _markKernel, Ids.Visible, data.Visible);
            commands.SetComputeBufferParam(_trace, _markKernel, Ids.TilesOut, _history.NewEdges);
            commands.DispatchCompute(_trace, _markKernel, Groups(tiles.x), Groups(tiles.y), 1);
            commands.SetComputeBufferParam(_trace, _spreadKernel, Ids.Tiles, _history.NewEdges);
            commands.SetComputeBufferParam(_trace, _spreadKernel, Ids.TilesOut, _history.Edges);
            commands.DispatchCompute(_trace, _spreadKernel, Groups(tiles.x), Groups(tiles.y), 1);
        }

        // Splits the tiles: the ones that need all steps, and the calm ones.
        private void SortTiles(ComputeCommandBuffer commands, PassData data)
        {
            commands.SetComputeVectorParam(_smooth, Ids.Smooth, data.Smooth);
            commands.SetComputeBufferParam(_smooth, _clearKernel, Ids.CountsOut, data.Counts);
            commands.DispatchCompute(_smooth, _clearKernel, 1, 1, 1);
            SetScreen(commands, _smooth, _sortKernel, data);
            commands.SetComputeBufferParam(_smooth, _sortKernel, Ids.Edges, _history.NewEdges);
            commands.SetComputeBufferParam(_smooth, _sortKernel, Ids.LastDoubts, _history.Last.Doubts);
            commands.SetComputeBufferParam(_smooth, _sortKernel, Ids.DoubtsOut, _history.Now.Doubts);
            commands.SetComputeBufferParam(_smooth, _sortKernel, Ids.FullOut, data.FullTiles);
            commands.SetComputeBufferParam(_smooth, _sortKernel, Ids.CalmOut, data.CalmTiles);
            commands.SetComputeBufferParam(_smooth, _sortKernel, Ids.CountsOut, data.Counts);
            commands.DispatchCompute(_smooth, _sortKernel, Groups(_history.Tiles.x), Groups(_history.Tiles.y), 1);
            commands.SetComputeBufferParam(_smooth, _sizeKernel, Ids.Counts, data.Counts);
            commands.SetComputeBufferParam(_smooth, _sizeKernel, Ids.ArgumentsOut, data.Arguments);
            commands.DispatchCompute(_smooth, _sizeKernel, 1, 1, 1);
        }

        private void KeepCalm(ComputeCommandBuffer commands, PassData data)
        {
            FrameTextures now = data.Now;
            SetScreen(commands, _smooth, _calmKernel, data);
            commands.SetComputeTextureParam(_smooth, _calmKernel, Ids.LightOut, data.Light);
            commands.SetComputeTextureParam(_smooth, _calmKernel, Ids.NewOut, now.Light);
            commands.SetComputeTextureParam(_smooth, _calmKernel, Ids.MomentsOut, now.Moments);
            commands.SetComputeTextureParam(_smooth, _calmKernel, Ids.SurfaceOut, now.Surface);
            commands.SetComputeTextureParam(_smooth, _calmKernel, Ids.TrustOut, data.Trust);
            commands.SetComputeTextureParam(_smooth, _calmKernel, Ids.Target, data.Target);
            DispatchTiles(commands, data, _calmKernel, data.CalmTiles, CalmArguments);
        }

        private void DispatchTiles(ComputeCommandBuffer commands, PassData data, int kernel, BufferHandle tiles, int arguments)
        {
            commands.SetComputeBufferParam(_smooth, kernel, Ids.List, tiles);
            commands.SetComputeBufferParam(_smooth, kernel, Ids.Counts, data.Counts);
            commands.DispatchCompute(_smooth, kernel, data.Arguments, (uint)arguments);
        }

        private void Resolve(ComputeCommandBuffer commands, PassData data)
        {
            SetScreen(commands, _smooth, _resolveKernel, data);
            commands.SetComputeTextureParam(_smooth, _resolveKernel, Ids.Visible, data.Visible);
            commands.SetComputeTextureParam(_smooth, _resolveKernel, Ids.LightOut, data.Light);
            DispatchTiles(commands, data, _resolveKernel, data.FullTiles, 0);
        }

        private void Accumulate(ComputeCommandBuffer commands, PassData data)
        {
            FrameTextures last = data.Last;
            FrameTextures now = data.Now;
            SetScreen(commands, _smooth, _accumulateKernel, data);
            commands.SetComputeTextureParam(_smooth, _accumulateKernel, Ids.Light, data.Light);
            commands.SetComputeTextureParam(_smooth, _accumulateKernel, Ids.Last, last.Light);
            commands.SetComputeTextureParam(_smooth, _accumulateKernel, Ids.LastMoments, last.Moments);
            commands.SetComputeTextureParam(_smooth, _accumulateKernel, Ids.NewOut, now.Light);
            commands.SetComputeTextureParam(_smooth, _accumulateKernel, Ids.MomentsOut, now.Moments);
            commands.SetComputeTextureParam(_smooth, _accumulateKernel, Ids.SurfaceOut, now.Surface);
            commands.SetComputeTextureParam(_smooth, _accumulateKernel, Ids.TrustOut, data.Trust);
            commands.SetComputeBufferParam(_smooth, _accumulateKernel, Ids.DoubtsOut, _history.Now.Doubts);
            DispatchTiles(commands, data, _accumulateKernel, data.FullTiles, 0);
        }

        private void FilterPixels(ComputeCommandBuffer commands, PassData data)
        {
            FrameTextures now = data.Now;
            SetScreen(commands, _smooth, _filterKernel, data);
            commands.SetComputeTextureParam(_smooth, _filterKernel, Ids.Light, data.Light);
            commands.SetComputeTextureParam(_smooth, _filterKernel, Ids.New, now.Light);
            commands.SetComputeTextureParam(_smooth, _filterKernel, Ids.NewMoments, now.Moments);
            commands.SetComputeTextureParam(_smooth, _filterKernel, Ids.NewSurface, now.Surface);
            commands.SetComputeTextureParam(_smooth, _filterKernel, Ids.Trust, data.Trust);
            commands.SetComputeTextureParam(_smooth, _filterKernel, Ids.Target, data.Target);
            DispatchTiles(commands, data, _filterKernel, data.FullTiles, 0);
        }

        private void SetScreen(ComputeCommandBuffer commands, ComputeShader shader, int kernel, PassData data)
        {
            SunRayHistory.Frame last = _history.Last;
            commands.SetComputeIntParams(shader, Ids.ScreenSize, data.Size.x, data.Size.y);
            commands.SetComputeIntParams(shader, Ids.SeenTiles, _history.Tiles.x, _history.Tiles.y);
            commands.SetComputeIntParam(shader, Ids.Frame, Time.renderedFrameCount);
            commands.SetComputeIntParam(shader, Ids.OctahedralNormals, data.OctahedralNormals ? 1 : 0);
            commands.SetComputeMatrixParam(shader, Ids.ClipToWorld, data.WorldToClip.inverse);
            commands.SetComputeMatrixParam(shader, Ids.WorldToView, data.WorldToView);
            commands.SetComputeVectorParam(shader, Ids.CameraPosition, data.CameraPosition);
            commands.SetComputeIntParam(shader, Ids.HasHistory, _history.IsValid ? 1 : 0);
            commands.SetComputeIntParam(shader, Ids.UsesMotion, data.UsesMotion ? 1 : 0);
            commands.SetComputeMatrixParam(shader, Ids.StillViewProjection, _history.Now.ViewProjection);
            commands.SetComputeMatrixParam(shader, Ids.LastViewProjection, last.ViewProjection);
            commands.SetComputeMatrixParam(shader, Ids.LastWorldToView, last.WorldToView);
            commands.SetComputeTextureParam(shader, kernel, Ids.Depth, data.Depth, 0, RenderTextureSubElement.Depth);
            commands.SetComputeTextureParam(shader, kernel, Ids.Normals, data.Normals);
            commands.SetComputeTextureParam(shader, kernel, Ids.LastSurface, data.Last.Surface);
            commands.SetComputeTextureParam(shader, kernel, Ids.Motion, data.Motion);
        }

        private static int Groups(int count)
        {
            return (count + GroupSize - 1) / GroupSize;
        }
    }
}
