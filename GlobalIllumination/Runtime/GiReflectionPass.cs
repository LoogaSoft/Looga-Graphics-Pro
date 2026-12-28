using System;
using LoogaSoft.Instancing;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.GlobalIllumination
{
    /// <summary>
    /// Records the rays of the reflections of solid surfaces and the steps that calm their noise. The lighting pass reads the result
    /// (_LoogaReflectionTexture).
    /// </summary>
    internal sealed class GiReflectionPass : ScriptableRenderPass, IDisposable
    {
        private const int ColorsIndex = 0;
        private const int SpecularIndex = 1;
        private const int NormalsIndex = 2;
        // The side of a tile and of the groups, in pixels. Keep in sync with REFLECTION_TILE.
        private const int TileSize = 8;
        // One group of the classification covers 2 x 2 tiles.
        private const int BlockSize = 16;
        // The number of groups in a row. Keep in sync with REFLECTION_ROW.
        private const int TilesInRow = 256;
        // The place of the arguments of the ray tiles, in bytes.
        private const int RayArguments = 16;
        // Unreal: r.Lumen.Reflections.RoughnessFadeLength.
        private const float RoughnessFade = 0.1f;
        // The reflections fade out in the last part of the ray scene, because a ray from there misses what is behind its end.
        private const float FadeStart = 0.75f;

        private static readonly ProfilingSampler TilesSampler = new("Looga Reflections Tiles");
        private static readonly ProfilingSampler PyramidSampler = new("Looga Reflections Pyramid");
        private static readonly ProfilingSampler TraceSampler = new("Looga Reflections Trace");
        private static readonly ProfilingSampler SmoothSampler = new("Looga Reflections Smooth");
        private static readonly Vector4[] NoExposure = { Vector4.one };

        private static class Ids
        {
            // The inputs of the Looga LightSwarm shader library.
            public static readonly int ScreenSize = Shader.PropertyToID("_SwarmScreenSize");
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

            public static readonly int Colors = Shader.PropertyToID("_ReflectionGBuffer0");
            public static readonly int Specular = Shader.PropertyToID("_ReflectionGBuffer1");
            public static readonly int Roughness = Shader.PropertyToID("_ReflectionRoughness");
            public static readonly int Fade = Shader.PropertyToID("_ReflectionFade");
            public static readonly int Scale = Shader.PropertyToID("_ReflectionScale");
            public static readonly int Exposure = Shader.PropertyToID("_ReflectionExposure");
            public static readonly int Tiles = Shader.PropertyToID("_ReflectionTiles");
            public static readonly int ReduceSource = Shader.PropertyToID("_ReduceSource");
            public static readonly int ReduceOut = Shader.PropertyToID("_ReduceOut");
            public static readonly int ReduceSize = Shader.PropertyToID("_ReduceSize");
            public static readonly int ReduceMip = Shader.PropertyToID("_ReduceMip");
            public static readonly int ArgumentsOut = Shader.PropertyToID("_ArgumentsOut");
            public static readonly int RequestCountOut = Shader.PropertyToID("_RequestCountOut");
            public static readonly int TilesOut = Shader.PropertyToID("_TilesOut");
            public static readonly int RayTilesOut = Shader.PropertyToID("_RayTilesOut");
            public static readonly int TileMap = Shader.PropertyToID("_ReflectionTileMap");
            public static readonly int TileMapOut = Shader.PropertyToID("_ReflectionTileMapOut");
            public static readonly int LastTileMap = Shader.PropertyToID("_ReflectionLastTileMap");
            public static readonly int Pyramid = Shader.PropertyToID("_ReflectionPyramid");
            public static readonly int Levels = Shader.PropertyToID("_ReflectionLevels");
            public static readonly int WorldToClip = Shader.PropertyToID("_ReflectionWorldToClip");
            public static readonly int Picture = Shader.PropertyToID("_ReflectionPicture");
            public static readonly int PictureViewProjection = Shader.PropertyToID("_ReflectionPictureViewProjection");
            public static readonly int HasPicture = Shader.PropertyToID("_ReflectionHasPicture");
            public static readonly int Noise = Shader.PropertyToID("_ReflectionNoise");
            public static readonly int Sky = Shader.PropertyToID("_ReflectionSky");
            public static readonly int SkyDecode = Shader.PropertyToID("_ReflectionSkyDecode");
            public static readonly int Rays = Shader.PropertyToID("_ReflectionRays");
            public static readonly int RaysOut = Shader.PropertyToID("_ReflectionRaysOut");
            public static readonly int Directions = Shader.PropertyToID("_ReflectionDirections");
            public static readonly int DirectionsOut = Shader.PropertyToID("_ReflectionDirectionsOut");
            public static readonly int Light = Shader.PropertyToID("_ReflectionLight");
            public static readonly int LightOut = Shader.PropertyToID("_ReflectionLightOut");
            public static readonly int LastLight = Shader.PropertyToID("_ReflectionLast");
            public static readonly int LastMoments = Shader.PropertyToID("_ReflectionLastMoments");
            public static readonly int New = Shader.PropertyToID("_ReflectionNew");
            public static readonly int NewMoments = Shader.PropertyToID("_ReflectionNewMoments");
            public static readonly int NewSurface = Shader.PropertyToID("_ReflectionNewSurface");
            public static readonly int NewOut = Shader.PropertyToID("_ReflectionNewOut");
            public static readonly int MomentsOut = Shader.PropertyToID("_ReflectionMomentsOut");
            public static readonly int SurfaceOut = Shader.PropertyToID("_ReflectionSurfaceOut");
            public static readonly int Out = Shader.PropertyToID("_ReflectionOut");

            public static readonly int Enabled = Shader.PropertyToID("_LoogaReflectionsEnabled");
            public static readonly int Result = Shader.PropertyToID("_LoogaReflectionTexture");
            public static readonly int ResultTileMap = Shader.PropertyToID("_LoogaReflectionTileMap");
            public static readonly int GiResult = Shader.PropertyToID("_LoogaGiTexture");
            public static readonly int SkySource = Shader.PropertyToID("_GlossyEnvironmentCubeMap");
            public static readonly int SkySourceDecode = Shader.PropertyToID("_GlossyEnvironmentCubeMap_HDR");
        }

        // The history textures of one frame.
        private struct FrameTextures
        {
            public TextureHandle Light;
            public TextureHandle Moments;
            public TextureHandle Surface;
            public TextureHandle TileMap;
        }

        private sealed class PassData
        {
            public GiReflectionPass Pass;
            public Vector2Int Size;
            public Vector2Int RaySize;
            public int Scale;
            public int Levels;
            public Matrix4x4 WorldToView;
            public Matrix4x4 WorldToClip;
            public Matrix4x4 PictureViewProjection;
            public Vector3 CameraPosition;
            public Vector4 Roughness;
            public Vector4 Fade;
            public bool OctahedralNormals;
            public bool UsesMotion;
            public bool HasPicture;
            public GraphicsBuffer Exposure;
            public TextureHandle Depth;
            public TextureHandle Colors;
            public TextureHandle Specular;
            public TextureHandle Normals;
            public TextureHandle Motion;
            public TextureHandle Picture;
            public TextureHandle Sky;
            public TextureHandle Pyramid;
            public TextureHandle Rays;
            public TextureHandle Directions;
            public TextureHandle Light;
            public TextureHandle Result;
            public FrameTextures Last;
            public FrameTextures Now;
            public BufferHandle Tiles;
            public BufferHandle RayTiles;
            public BufferHandle Arguments;
        }

        private readonly ComputeShader _tiles = Resources.Load<ComputeShader>("LoogaReflectionTiles");
        private readonly ComputeShader _trace = Resources.Load<ComputeShader>("LoogaReflectionTrace");
        private readonly ComputeShader _smooth = Resources.Load<ComputeShader>("LoogaReflectionSmooth");
        private readonly GiReflectionHistory _history = new();
        private readonly int _reduceKernel;
        private readonly int _clearKernel;
        private readonly int _classifyKernel;
        private readonly int _fillKernel;
        private readonly int _traceKernel;
        private readonly int _resolveKernel;
        private readonly int _accumulateKernel;
        private readonly int _filterKernel;
        private GraphicsBuffer _noExposure;
        private Texture _noise;

        public GiReflectionPass()
        {
            // After the global illumination, which builds the ray scene, and before the lighting.
            profilingSampler = new ProfilingSampler("Looga Reflections");
            if (!_tiles || !_trace || !_smooth) return;

            _reduceKernel = _tiles.FindKernel("Reduce");
            _clearKernel = _tiles.FindKernel("ClearArguments");
            _classifyKernel = _tiles.FindKernel("Classify");
            _fillKernel = _tiles.FindKernel("FillRows");
            _traceKernel = _trace.FindKernel("TraceRays");
            _resolveKernel = _smooth.FindKernel("Resolve");
            _accumulateKernel = _smooth.FindKernel("Accumulate");
            _filterKernel = _smooth.FindKernel("FilterPixels");
        }

        /// <summary>False while the editor compiles the shaders, and on a card that cannot run them.</summary>
        public bool IsSupported => _tiles && _trace && _smooth && _tiles.IsSupported(_reduceKernel) && _tiles.IsSupported(_clearKernel) &&
            _tiles.IsSupported(_classifyKernel) && _tiles.IsSupported(_fillKernel) && _trace.IsSupported(_traceKernel) &&
            _smooth.IsSupported(_resolveKernel) && _smooth.IsSupported(_accumulateKernel) && _smooth.IsSupported(_filterKernel);

        public void Setup()
        {
            // On the async queue, right after the global illumination, which has the same step then.
            renderPassEvent = LoogaReflections.RunsAsync ? RenderPassEvent.AfterRenderingGbuffer + 2
                : RenderPassEvent.BeforeRenderingDeferredLights - 1;
        }

        /// <summary>The number of tiles on each axis.</summary>
        public static Vector2Int GetTiles(Vector2Int size)
        {
            return new Vector2Int(Groups(size.x, TileSize), Groups(size.y, TileSize));
        }

        public void Dispose()
        {
            _history.Dispose();
            _noExposure?.Release();
            _noExposure = null;
        }

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            var resources = frameData.Get<UniversalResourceData>();
            var cameraData = frameData.Get<UniversalCameraData>();
            TextureHandle[] gBuffer = resources.gBuffer;
            TextureHandle depth = resources.activeDepthTexture;
            Camera camera = cameraData.camera;
            if (gBuffer == null || gBuffer.Length <= NormalsIndex || !gBuffer[NormalsIndex].IsValid() || !depth.IsValid()) return;
            if (!LoogaGiReflections.IsReady(camera)) return;

            var size = new Vector2Int(cameraData.cameraTargetDescriptor.width, cameraData.cameraTargetDescriptor.height);
            if (size.x < BlockSize || size.y < BlockSize) return;

            _history.Begin(camera, size);
            if (!_noise) _noise = GraphicsSettings.GetRenderPipelineSettings<UniversalRenderPipelineRuntimeTextures>().blueNoise64LTex;

            using IComputeRenderGraphBuilder builder = renderGraph.AddComputePass("Looga Reflections", out PassData data, profilingSampler);
            LoogaGiSystem system = LoogaGi.ActiveSystem;
            Matrix4x4 worldToView = cameraData.GetViewMatrix();
            data.Pass = this;
            data.Size = size;
            data.Scale = LoogaReflections.Mode == LoogaReflectionMode.Full ? 1 : 2;
            data.RaySize = (size + Vector2Int.one * (data.Scale - 1)) / data.Scale;
            data.WorldToView = worldToView;
            data.WorldToClip = GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(), true) * worldToView;
            data.CameraPosition = cameraData.worldSpaceCameraPos;
            data.OctahedralNormals = Shader.IsKeywordEnabled("_GBUFFER_NORMALS_OCT");
            // The motion vectors of a Scene view contain the offset of the temporal antialiasing.
            data.UsesMotion = resources.motionVectorColor.IsValid() && cameraData.cameraType != CameraType.SceneView;
            data.Roughness = new Vector4(LoogaReflections.MaximumRoughness, LoogaReflections.MaximumLeafRoughness, 1f / RoughnessFade, 0f);
            float range = system.Settings.ObjectRange;
            data.Fade = new Vector4(range * FadeStart, range, 0f, 0f);
            data.Depth = depth;
            data.Colors = gBuffer[ColorsIndex];
            data.Specular = gBuffer[SpecularIndex];
            data.Normals = gBuffer[NormalsIndex];
            data.Motion = data.UsesMotion ? resources.motionVectorColor : renderGraph.defaultResources.blackTexture;
            data.Last = Import(renderGraph, builder, _history.Last, AccessFlags.Read);
            data.Now = Import(renderGraph, builder, _history.Now, AccessFlags.ReadWrite);
            data.Sky = renderGraph.ImportTexture(system.GetSky(Shader.GetGlobalTexture(Ids.SkySource)));
            SetPicture(renderGraph, data, camera);
            CreateTargets(renderGraph, data);

            builder.UseTexture(data.Depth);
            builder.UseTexture(data.Colors);
            builder.UseTexture(data.Specular);
            builder.UseTexture(data.Normals);
            builder.UseTexture(data.Motion);
            // The async queue can compute the global illumination, and this pass must wait for it.
            builder.UseGlobalTexture(Ids.GiResult);
            builder.UseTexture(data.Picture);
            builder.UseTexture(data.Sky);
            builder.UseTexture(data.Pyramid, AccessFlags.ReadWrite);
            builder.UseTexture(data.Rays, AccessFlags.ReadWrite);
            builder.UseTexture(data.Directions, AccessFlags.ReadWrite);
            builder.UseTexture(data.Light, AccessFlags.ReadWrite);
            builder.UseTexture(data.Result, AccessFlags.ReadWrite);
            builder.UseBuffer(data.Tiles, AccessFlags.ReadWrite);
            builder.UseBuffer(data.RayTiles, AccessFlags.ReadWrite);
            builder.UseBuffer(data.Arguments, AccessFlags.ReadWrite);
            builder.EnableAsyncCompute(LoogaReflections.RunsAsync);
            builder.AllowPassCulling(false);
            builder.AllowGlobalStateModification(true);
            builder.SetGlobalTextureAfterPass(data.Result, Ids.Result);
            builder.SetGlobalTextureAfterPass(data.Now.TileMap, Ids.ResultTileMap);
            builder.SetRenderFunc(static (PassData passData, ComputeGraphContext context) => passData.Pass.Execute(context.cmd, passData));
        }

        private static FrameTextures Import(RenderGraph renderGraph, IComputeRenderGraphBuilder builder, GiReflectionHistory.Frame frame,
            AccessFlags access)
        {
            var textures = new FrameTextures
            {
                Light = renderGraph.ImportTexture(frame.Light),
                Moments = renderGraph.ImportTexture(frame.Moments),
                Surface = renderGraph.ImportTexture(frame.Surface),
                TileMap = renderGraph.ImportTexture(frame.TileMap)
            };
            builder.UseTexture(textures.Light, access);
            builder.UseTexture(textures.Moments, access);
            builder.UseTexture(textures.Surface, access);
            builder.UseTexture(textures.TileMap, access);
            return textures;
        }

        // The temporal antialiasing of the last frame writes the picture. Without it, all light comes from the ray scene. A Scene view does
        // not render in each frame, but its last picture has its own view projection, so its age does not matter.
        private void SetPicture(RenderGraph renderGraph, PassData data, Camera camera)
        {
            data.HasPicture = LoogaPreviousPicture.TryGet(camera, out RTHandle color, out Matrix4x4 viewProjection,
                out GraphicsBuffer exposure, out int _);
            if (data.HasPicture)
            {
                data.Picture = renderGraph.ImportTexture(color);
                data.PictureViewProjection = viewProjection;
                data.Exposure = exposure;
                return;
            }

            // The kernels need all their inputs.
            if (_noExposure == null)
            {
                _noExposure = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 16) { name = "Looga Reflections No Exposure" };
                _noExposure.SetData(NoExposure);
            }
            data.Picture = renderGraph.defaultResources.blackTexture;
            data.PictureViewProjection = Matrix4x4.identity;
            data.Exposure = _noExposure;
        }

        private static void CreateTargets(RenderGraph renderGraph, PassData data)
        {
            Vector2Int half = Vector2Int.Max(data.Size / 2, Vector2Int.one);
            data.Levels = Mathf.FloorToInt(Mathf.Log(Mathf.Min(half.x, half.y), 2f)) + 1;
            data.Pyramid = renderGraph.CreateTexture(new TextureDesc(half.x, half.y)
            {
                name = "Looga Reflections Closest Depth",
                format = GraphicsFormat.R32_SFloat,
                enableRandomWrite = true,
                useMipMap = true,
                autoGenerateMips = false,
                filterMode = FilterMode.Point
            });
            const GraphicsFormat Format = GraphicsFormat.R16G16B16A16_SFloat;
            data.Rays = CreateTexture(renderGraph, data.RaySize, Format, "Looga Reflections Rays");
            data.Directions = CreateTexture(renderGraph, data.RaySize, Format, "Looga Reflections Directions");
            data.Light = CreateTexture(renderGraph, data.Size, Format, "Looga Reflections Light");
            data.Result = CreateTexture(renderGraph, data.Size, Format, "Looga Reflections");

            Vector2Int side = GetTiles(data.Size);
            // The lists are full to the end of their last row.
            int tiles = Groups(side.x * side.y, TilesInRow) * TilesInRow;
            data.Tiles = renderGraph.CreateBuffer(new BufferDesc(tiles, sizeof(uint)) { name = "Looga Reflections Tiles" });
            data.RayTiles = renderGraph.CreateBuffer(new BufferDesc(tiles, sizeof(uint)) { name = "Looga Reflections Ray Tiles" });
            data.Arguments = renderGraph.CreateBuffer(new BufferDesc(RayArguments * 2 / sizeof(uint), sizeof(uint),
                GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw) { name = "Looga Reflections Arguments" });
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
            using (new ProfilingScope(commands, TilesSampler))
            {
                Classify(commands, data);
            }
            using (new ProfilingScope(commands, PyramidSampler))
            {
                BuildPyramid(commands, data);
            }
            using (new ProfilingScope(commands, TraceSampler))
            {
                Trace(commands, data);
            }
            using (new ProfilingScope(commands, SmoothSampler))
            {
                Resolve(commands, data);
                Accumulate(commands, data);
                FilterPixels(commands, data);
            }
            _history.MarkRendered();
            commands.SetGlobalInteger(Ids.Enabled, 1);
        }

        private void BuildPyramid(ComputeCommandBuffer commands, PassData data)
        {
            Vector2Int source = data.Size;
            for (int level = 0; level < data.Levels; level++)
            {
                Vector2Int target = Vector2Int.Max(source / 2, Vector2Int.one);
                if (level == 0)
                    commands.SetComputeTextureParam(_tiles, _reduceKernel, Ids.ReduceSource, data.Depth, 0, RenderTextureSubElement.Depth);
                else
                    commands.SetComputeTextureParam(_tiles, _reduceKernel, Ids.ReduceSource, data.Pyramid);
                commands.SetComputeIntParam(_tiles, Ids.ReduceMip, Mathf.Max(level - 1, 0));
                commands.SetComputeIntParams(_tiles, Ids.ReduceSize, source.x, source.y, target.x, target.y);
                commands.SetComputeTextureParam(_tiles, _reduceKernel, Ids.ReduceOut, data.Pyramid, level);
                commands.DispatchCompute(_tiles, _reduceKernel, Groups(target.x, TileSize), Groups(target.y, TileSize), 1);
                source = target;
            }
        }

        private void Classify(ComputeCommandBuffer commands, PassData data)
        {
            commands.SetComputeBufferParam(_tiles, _clearKernel, Ids.ArgumentsOut, data.Arguments);
            commands.SetComputeBufferParam(_tiles, _clearKernel, Ids.RequestCountOut, LoogaGi.ActiveSystem.RequestCount);
            commands.DispatchCompute(_tiles, _clearKernel, 1, 1, 1);
            SetScreen(commands, _tiles, _classifyKernel, data);
            commands.SetComputeBufferParam(_tiles, _classifyKernel, Ids.ArgumentsOut, data.Arguments);
            commands.SetComputeBufferParam(_tiles, _classifyKernel, Ids.TilesOut, data.Tiles);
            commands.SetComputeBufferParam(_tiles, _classifyKernel, Ids.RayTilesOut, data.RayTiles);
            commands.SetComputeTextureParam(_tiles, _classifyKernel, Ids.TileMapOut, data.Now.TileMap);
            commands.DispatchCompute(_tiles, _classifyKernel, Groups(data.Size.x, BlockSize), Groups(data.Size.y, BlockSize), 1);
            commands.SetComputeBufferParam(_tiles, _fillKernel, Ids.ArgumentsOut, data.Arguments);
            commands.SetComputeBufferParam(_tiles, _fillKernel, Ids.TilesOut, data.Tiles);
            commands.SetComputeBufferParam(_tiles, _fillKernel, Ids.RayTilesOut, data.RayTiles);
            commands.DispatchCompute(_tiles, _fillKernel, 1, 1, 1);
        }

        private void Trace(ComputeCommandBuffer commands, PassData data)
        {
            LoogaGiReflections.BindHits(commands, _trace, _traceKernel, data.CameraPosition);
            SetScreen(commands, _trace, _traceKernel, data);
            commands.SetComputeBufferParam(_trace, _traceKernel, Ids.Tiles, data.RayTiles);
            commands.SetComputeBufferParam(_trace, _traceKernel, Ids.Exposure, data.Exposure);
            commands.SetComputeTextureParam(_trace, _traceKernel, Ids.Pyramid, data.Pyramid);
            commands.SetComputeIntParam(_trace, Ids.Levels, data.Levels);
            commands.SetComputeMatrixParam(_trace, Ids.WorldToClip, data.WorldToClip);
            commands.SetComputeTextureParam(_trace, _traceKernel, Ids.Picture, data.Picture);
            commands.SetComputeMatrixParam(_trace, Ids.PictureViewProjection, data.PictureViewProjection);
            commands.SetComputeIntParam(_trace, Ids.HasPicture, data.HasPicture ? 1 : 0);
            _trace.SetTexture(_traceKernel, Ids.Noise, _noise);
            commands.SetComputeTextureParam(_trace, _traceKernel, Ids.Sky, data.Sky);
            commands.SetComputeVectorParam(_trace, Ids.SkyDecode, Shader.GetGlobalVector(Ids.SkySourceDecode));
            commands.SetComputeTextureParam(_trace, _traceKernel, Ids.RaysOut, data.Rays);
            commands.SetComputeTextureParam(_trace, _traceKernel, Ids.DirectionsOut, data.Directions);
            commands.DispatchCompute(_trace, _traceKernel, data.Arguments, RayArguments);
            LoogaGiPass.AllocateFromRays(commands, LoogaGi.ActiveSystem, data.CameraPosition);
        }

        private void Resolve(ComputeCommandBuffer commands, PassData data)
        {
            SetScreen(commands, _smooth, _resolveKernel, data);
            commands.SetComputeBufferParam(_smooth, _resolveKernel, Ids.Tiles, data.Tiles);
            commands.SetComputeBufferParam(_smooth, _resolveKernel, Ids.Exposure, data.Exposure);
            commands.SetComputeTextureParam(_smooth, _resolveKernel, Ids.TileMap, data.Now.TileMap);
            commands.SetComputeTextureParam(_smooth, _resolveKernel, Ids.Rays, data.Rays);
            commands.SetComputeTextureParam(_smooth, _resolveKernel, Ids.Directions, data.Directions);
            commands.SetComputeTextureParam(_smooth, _resolveKernel, Ids.LightOut, data.Light);
            commands.DispatchCompute(_smooth, _resolveKernel, data.Arguments, 0);
        }

        private void Accumulate(ComputeCommandBuffer commands, PassData data)
        {
            FrameTextures last = data.Last;
            FrameTextures now = data.Now;
            SetScreen(commands, _smooth, _accumulateKernel, data);
            commands.SetComputeBufferParam(_smooth, _accumulateKernel, Ids.Tiles, data.Tiles);
            commands.SetComputeTextureParam(_smooth, _accumulateKernel, Ids.TileMap, now.TileMap);
            commands.SetComputeTextureParam(_smooth, _accumulateKernel, Ids.Light, data.Light);
            commands.SetComputeTextureParam(_smooth, _accumulateKernel, Ids.LastLight, last.Light);
            commands.SetComputeTextureParam(_smooth, _accumulateKernel, Ids.LastMoments, last.Moments);
            commands.SetComputeTextureParam(_smooth, _accumulateKernel, Ids.NewOut, now.Light);
            commands.SetComputeTextureParam(_smooth, _accumulateKernel, Ids.MomentsOut, now.Moments);
            commands.SetComputeTextureParam(_smooth, _accumulateKernel, Ids.SurfaceOut, now.Surface);
            commands.DispatchCompute(_smooth, _accumulateKernel, data.Arguments, 0);
        }

        private void FilterPixels(ComputeCommandBuffer commands, PassData data)
        {
            FrameTextures now = data.Now;
            SetScreen(commands, _smooth, _filterKernel, data);
            commands.SetComputeBufferParam(_smooth, _filterKernel, Ids.Tiles, data.Tiles);
            commands.SetComputeBufferParam(_smooth, _filterKernel, Ids.Exposure, data.Exposure);
            commands.SetComputeTextureParam(_smooth, _filterKernel, Ids.TileMap, now.TileMap);
            commands.SetComputeTextureParam(_smooth, _filterKernel, Ids.New, now.Light);
            commands.SetComputeTextureParam(_smooth, _filterKernel, Ids.NewMoments, now.Moments);
            commands.SetComputeTextureParam(_smooth, _filterKernel, Ids.NewSurface, now.Surface);
            commands.SetComputeTextureParam(_smooth, _filterKernel, Ids.Out, data.Result);
            commands.DispatchCompute(_smooth, _filterKernel, data.Arguments, 0);
        }

        private void SetScreen(ComputeCommandBuffer commands, ComputeShader shader, int kernel, PassData data)
        {
            GiReflectionHistory.Frame last = _history.Last;
            commands.SetComputeIntParams(shader, Ids.ScreenSize, data.Size.x, data.Size.y);
            commands.SetComputeIntParam(shader, Ids.Frame, Time.renderedFrameCount);
            commands.SetComputeIntParam(shader, Ids.Scale, data.Scale);
            commands.SetComputeIntParam(shader, Ids.OctahedralNormals, data.OctahedralNormals ? 1 : 0);
            commands.SetComputeVectorParam(shader, Ids.Roughness, data.Roughness);
            commands.SetComputeVectorParam(shader, Ids.Fade, data.Fade);
            commands.SetComputeMatrixParam(shader, Ids.ClipToWorld, data.WorldToClip.inverse);
            commands.SetComputeMatrixParam(shader, Ids.WorldToView, data.WorldToView);
            commands.SetComputeVectorParam(shader, Ids.CameraPosition, data.CameraPosition);
            commands.SetComputeIntParam(shader, Ids.HasHistory, _history.IsValid ? 1 : 0);
            commands.SetComputeIntParam(shader, Ids.UsesMotion, data.UsesMotion ? 1 : 0);
            commands.SetComputeMatrixParam(shader, Ids.StillViewProjection, _history.Now.ViewProjection);
            commands.SetComputeMatrixParam(shader, Ids.LastViewProjection, last.ViewProjection);
            commands.SetComputeMatrixParam(shader, Ids.LastWorldToView, last.WorldToView);
            commands.SetComputeTextureParam(shader, kernel, Ids.Depth, data.Depth, 0, RenderTextureSubElement.Depth);
            commands.SetComputeTextureParam(shader, kernel, Ids.Colors, data.Colors);
            commands.SetComputeTextureParam(shader, kernel, Ids.Specular, data.Specular);
            commands.SetComputeTextureParam(shader, kernel, Ids.Normals, data.Normals);
            commands.SetComputeTextureParam(shader, kernel, Ids.LastSurface, data.Last.Surface);
            commands.SetComputeTextureParam(shader, kernel, Ids.LastTileMap, data.Last.TileMap);
            commands.SetComputeTextureParam(shader, kernel, Ids.Motion, data.Motion);
        }

        private static int Groups(int count, int size)
        {
            return (count + size - 1) / size;
        }
    }
}
