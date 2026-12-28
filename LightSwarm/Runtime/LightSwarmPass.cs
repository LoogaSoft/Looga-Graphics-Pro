using System;
using System.Collections.Generic;
using LoogaSoft.GlobalIllumination;
using LoogaSoft.Lighting;
using LoogaSoft.PostProcessing;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.LightSwarm
{
    /// <summary>
    /// The passes of LightSwarm before the deferred lighting: the grid of lights, the choice of the lights, the rays, the shading
    /// and the smoothing. The lighting pass adds the result (LoogaLightSwarm.hlsl).
    /// </summary>
    internal sealed class LightSwarmPass : ScriptableRenderPass, IDisposable
    {
        // The first values of LoogaLightSwarmScreen.hlsl and the group sizes of the compute shaders: keep them in sync.
        private const int TileSize = 64;
        private const int Slices = 32;
        private const int ScreenGroup = 8;
        // The lights of all grid cells together. The limit of the shader is 1,048,576.
        private const int CellLightCapacity = 1 << 19;
        // Unreal: r.MegaLights.MaxShadingWeight.
        private const float MaximumWeight = 20f;
        // Unreal: r.MegaLights.MaxShadingWeightForHiddenLight.
        private const float MaximumHiddenWeight = 5f;
        // A camera that did not render for this many frames loses its history.
        private const int UnusedFrames = 120;
        private const int GBufferCount = 3;
        // The chance of a light that was hidden in the last frame, with and without a history of the surface. Unreal:
        // r.MegaLights.GuideByHistory.LightHiddenWeight and LightHiddenWeightForHistoryMiss.
        private static readonly Vector4 HiddenChance = new(0.1f, 0.4f);

        private sealed class PassData
        {
            public LightSwarmPass Pass;
            public readonly TextureHandle[] GBuffer = new TextureHandle[GBufferCount];
            public TextureHandle Depth;
            public TextureHandle Samples;
            public TextureHandle Visibility;
            // The light of one frame.
            public TextureHandle Diffuse;
            public TextureHandle Specular;
            public TextureHandle Certainty;
            // The light after the pixel filter.
            public TextureHandle SmoothDiffuse;
            public TextureHandle SmoothSpecular;
            public TextureHandle Trust;
            public bool HasMoreLights;
            public TextureHandle Motion;
            public LightSwarmHistory History;
            public bool Smooths;
            public bool FiltersPixels;
            public bool AvoidsHidden;
            public bool UsesMotion;
            public Matrix4x4 WorldToView;
            public Matrix4x4 ViewToClip;
            public Vector3 CameraPosition;
            public Vector2Int Size;
            public bool OctahedralNormals;
        }

        private static class Ids
        {
            public static readonly int Enabled = Shader.PropertyToID("_LoogaLightSwarm");
            public static readonly int ResultDiffuse = Shader.PropertyToID("_LoogaLightSwarmDiffuse");
            public static readonly int ResultSpecular = Shader.PropertyToID("_LoogaLightSwarmSpecular");
            public static readonly int Lights = Shader.PropertyToID("_SwarmLights");
            public static readonly int Depth = Shader.PropertyToID("_SwarmDepth");
            public static readonly int[] GBuffer =
            {
                Shader.PropertyToID("_SwarmGBuffer0"), Shader.PropertyToID("_SwarmGBuffer1"),
                Shader.PropertyToID("_SwarmGBuffer2")
            };
            public static readonly int ClipToWorld = Shader.PropertyToID("_SwarmClipToWorld");
            public static readonly int ClipToView = Shader.PropertyToID("_SwarmClipToView");
            public static readonly int WorldToView = Shader.PropertyToID("_SwarmWorldToView");
            public static readonly int CameraPosition = Shader.PropertyToID("_SwarmCameraPosition");
            public static readonly int ScreenSize = Shader.PropertyToID("_SwarmScreenSize");
            public static readonly int LightCount = Shader.PropertyToID("_SwarmLightCount");
            public static readonly int SampleCount = Shader.PropertyToID("_SwarmSampleCount");
            public static readonly int Frame = Shader.PropertyToID("_SwarmFrame");
            public static readonly int Tiles = Shader.PropertyToID("_SwarmTiles");
            public static readonly int CellLightCapacity = Shader.PropertyToID("_SwarmCellLightCapacity");
            public static readonly int MaximumWeight = Shader.PropertyToID("_SwarmMaximumWeight");
            public static readonly int MaximumHiddenWeight = Shader.PropertyToID("_SwarmMaximumHiddenWeight");
            public static readonly int HiddenChance = Shader.PropertyToID("_SwarmHiddenChance");
            public static readonly int CertaintyOut = Shader.PropertyToID("_SwarmCertaintyOut");
            public static readonly int Certainty = Shader.PropertyToID("_SwarmCertainty");
            public static readonly int HasHistory = Shader.PropertyToID("_SwarmHasHistory");
            public static readonly int UsesMotion = Shader.PropertyToID("_SwarmUsesMotion");
            public static readonly int Motion = Shader.PropertyToID("_SwarmMotion");
            public static readonly int StillViewProjection = Shader.PropertyToID("_SwarmStillViewProjection");
            public static readonly int LastViewProjection = Shader.PropertyToID("_SwarmLastViewProjection");
            public static readonly int LastWorldToView = Shader.PropertyToID("_SwarmLastWorldToView");
            public static readonly int LastSurface = Shader.PropertyToID("_SwarmLastSurface");
            public static readonly int LastSeen = Shader.PropertyToID("_SwarmLastSeen");
            public static readonly int SeenTiles = Shader.PropertyToID("_SwarmSeenTiles");
            public static readonly int Seen = Shader.PropertyToID("_SwarmSeen");
            public static readonly int SeenOut = Shader.PropertyToID("_SwarmSeenOut");
            public static readonly int FiltersPixels = Shader.PropertyToID("_SwarmFiltersPixels");
            public static readonly int LongestHistory = Shader.PropertyToID("_SwarmLongestHistory");
            public static readonly int LastDiffuse = Shader.PropertyToID("_SwarmLastDiffuse");
            public static readonly int LastSpecular = Shader.PropertyToID("_SwarmLastSpecular");
            public static readonly int LastMoments = Shader.PropertyToID("_SwarmLastMoments");
            public static readonly int NewDiffuseOut = Shader.PropertyToID("_SwarmNewDiffuseOut");
            public static readonly int NewSpecularOut = Shader.PropertyToID("_SwarmNewSpecularOut");
            public static readonly int NewMomentsOut = Shader.PropertyToID("_SwarmNewMomentsOut");
            public static readonly int NewSurfaceOut = Shader.PropertyToID("_SwarmNewSurfaceOut");
            public static readonly int TrustOut = Shader.PropertyToID("_SwarmTrustOut");
            public static readonly int NewDiffuse = Shader.PropertyToID("_SwarmNewDiffuse");
            public static readonly int NewSpecular = Shader.PropertyToID("_SwarmNewSpecular");
            public static readonly int NewMoments = Shader.PropertyToID("_SwarmNewMoments");
            public static readonly int NewSurface = Shader.PropertyToID("_SwarmNewSurface");
            public static readonly int Trust = Shader.PropertyToID("_SwarmTrust");
            public static readonly int MinimumLight = Shader.PropertyToID("_SwarmMinimumLight");
            public static readonly int OctahedralNormals = Shader.PropertyToID("_SwarmOctahedralNormals");
            public static readonly int Exposure = Shader.PropertyToID("_SwarmExposure");
            public static readonly int CellsOut = Shader.PropertyToID("_SwarmCellsOut");
            public static readonly int CellLightsOut = Shader.PropertyToID("_SwarmCellLightsOut");
            public static readonly int WritesDark = Shader.PropertyToID("_SwarmWritesDark");
            public static readonly int CellLightCount = Shader.PropertyToID("_SwarmCellLightCount");
            public static readonly int Cells = Shader.PropertyToID("_SwarmCells");
            public static readonly int CellLights = Shader.PropertyToID("_SwarmCellLights");
            public static readonly int SamplesOut = Shader.PropertyToID("_SwarmSamplesOut");
            public static readonly int Samples = Shader.PropertyToID("_SwarmSamples");
            public static readonly int VisibilityOut = Shader.PropertyToID("_SwarmVisibilityOut");
            public static readonly int Visibility = Shader.PropertyToID("_SwarmVisibility");
            public static readonly int DiffuseOut = Shader.PropertyToID("_SwarmDiffuseOut");
            public static readonly int SpecularOut = Shader.PropertyToID("_SwarmSpecularOut");
            public static readonly int Diffuse = Shader.PropertyToID("_SwarmDiffuse");
            public static readonly int Specular = Shader.PropertyToID("_SwarmSpecular");
            public static readonly int DiffuseMean = Shader.PropertyToID("_SwarmDiffuseMean");
            public static readonly int SpecularMean = Shader.PropertyToID("_SwarmSpecularMean");
            public static readonly int AveragedFrames = Shader.PropertyToID("_SwarmAveragedFrames");
            public static readonly int ProxyError = Shader.PropertyToID("_GiProxyError");
        }

        private static readonly ProfilingSampler GridSampler = new("LightSwarm Grid");
        private static readonly ProfilingSampler PickSampler = new("LightSwarm Pick");
        private static readonly ProfilingSampler TraceSampler = new("LightSwarm Trace");
        private static readonly ProfilingSampler ShadeSampler = new("LightSwarm Shade");
        private static readonly ProfilingSampler SeenSampler = new("LightSwarm Seen");
        private static readonly ProfilingSampler AccumulateSampler = new("LightSwarm Accumulate");
        private static readonly ProfilingSampler FilterSampler = new("LightSwarm Filter");
        private static readonly ProfilingSampler AverageSampler = new("LightSwarm Average");

        private readonly ComputeShader _shader = Resources.Load<ComputeShader>("LoogaLightSwarm");
        private readonly ComputeShader _traceShader = Resources.Load<ComputeShader>("LoogaLightSwarmTrace");
        private readonly ComputeShader _smoothShader = Resources.Load<ComputeShader>("LoogaLightSwarmSmooth");
        private readonly int _grid;
        private readonly int _pick;
        private readonly int _shade;
        private readonly int _average;
        private readonly int _trace;
        private readonly int _markSeen;
        private readonly int _spreadSeen;
        private readonly int _accumulate;
        private readonly int _filter;
        private readonly LightSwarmLights _lights = new();
        private readonly Dictionary<Camera, LightSwarmHistory> _histories = new();
        private readonly List<Camera> _unused = new();
        private readonly uint[] _zero = new uint[1];
        private GraphicsBuffer _cells;
        private GraphicsBuffer _cellLights;
        private GraphicsBuffer _cellLightCount;
        private GraphicsBuffer _defaultExposure;
        private GraphicsBuffer _seen;
        private RenderTexture _diffuseMean;
        private RenderTexture _specularMean;
        private LoogaGiSystem _system;
        private LightSwarmHistory _history;
        private int _frame;

        public LightSwarmPass()
        {
            // After the global illumination, which builds the ray scene, and before the lighting.
            renderPassEvent = RenderPassEvent.BeforeRenderingDeferredLights - 1;
            profilingSampler = new ProfilingSampler("LightSwarm");
            _grid = KernelOf(_shader, "BuildGrid");
            _pick = KernelOf(_shader, "PickLights");
            _shade = KernelOf(_shader, "ShadeSamples");
            _average = KernelOf(_shader, "AverageFrames");
            _trace = KernelOf(_traceShader, "TraceSamples");
            _markSeen = KernelOf(_smoothShader, "MarkSeen");
            _spreadSeen = KernelOf(_smoothShader, "SpreadSeen");
            _accumulate = KernelOf(_smoothShader, "Accumulate");
            _filter = KernelOf(_smoothShader, "FilterPixels");
            IsSupported = _grid >= 0 && _pick >= 0 && _shade >= 0 && _average >= 0 && _trace >= 0 && _markSeen >= 0 &&
                _spreadSeen >= 0 && _accumulate >= 0 && _filter >= 0;
        }

        public bool IsSupported { get; }
        public int LightCount => _lights.Count;
        public int AveragedFrames { get; private set; }

        // The mean of many frames needs the light of each frame.
        private static bool Smooths => LoogaLightSwarm.SmoothOverTime && !LoogaLightSwarm.AverageFrames;
        private static bool FiltersNearPixels => Smooths && LoogaLightSwarm.SmoothOverPixels;

        /// <summary>Reads the lights of the camera.</summary>
        public void Setup(ScriptableRenderContext context, Camera camera, LoogaGiSystem system)
        {
            _system = system;
            _history = HistoryOf(camera);
            _history.Begin(camera);
            _lights.Update(context, camera, LoogaLightingFeature.Active, LoogaLightSwarm.ShadowsForAllLights,
                _history.Last.LightPowers, _history.Now.LightPowers);
            // URP then draws the motion vectors after the G-buffer, because the depth is ready there.
            ConfigureInput(Smooths
                ? ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Motion
                : ScriptableRenderPassInput.None);
        }

        public void ResetAverage()
        {
            AveragedFrames = 0;
        }

        public void Dispose()
        {
            _lights.Dispose();
            _cells?.Release();
            _cellLights?.Release();
            _cellLightCount?.Release();
            _defaultExposure?.Release();
            _seen?.Release();
            foreach (LightSwarmHistory history in _histories.Values)
            {
                history.Dispose();
            }
            _histories.Clear();
            Release(ref _diffuseMean);
            Release(ref _specularMean);
        }

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            var resources = frameData.Get<UniversalResourceData>();
            var cameraData = frameData.Get<UniversalCameraData>();
            var lightData = frameData.Get<UniversalLightData>();
            TextureHandle[] gBuffer = resources.gBuffer;
            TextureHandle depth = resources.activeDepthTexture;
            if (gBuffer == null || gBuffer.Length < GBufferCount || !depth.IsValid()) return;
            // Without a ray scene, the lighting pass has its loop over the lights.
            if (!_system.Scene.HasInstances) return;

            var size = new Vector2Int(cameraData.cameraTargetDescriptor.width, cameraData.cameraTargetDescriptor.height);
            _history.EnsureResources(size, Smooths, FiltersNearPixels);
            EnsureBuffers(size);
            EnsureMean(size);

            using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass("LightSwarm", out PassData data, profilingSampler);
            data.Pass = this;
            data.Depth = depth;
            data.Size = size;
            data.WorldToView = cameraData.GetViewMatrix();
            data.ViewToClip = GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(), true);
            data.CameraPosition = cameraData.worldSpaceCameraPos;
            data.OctahedralNormals = Shader.IsKeywordEnabled("_GBUFFER_NORMALS_OCT");
            data.History = _history;
            data.Smooths = Smooths;
            // The lighting pass finds its simple tiles with the light list of URP. That list can be shorter.
            data.HasMoreLights = _lights.Count > lightData.additionalLightsCount;
            data.FiltersPixels = FiltersNearPixels;
            // The choice of the lights needs the last surfaces.
            data.AvoidsHidden = data.Smooths && LoogaLightSwarm.AvoidHiddenLights;
            // The motion vectors of a Scene view contain the offset of the temporal antialiasing.
            data.UsesMotion = resources.motionVectorColor.IsValid() && cameraData.cameraType != CameraType.SceneView;
            var halfSize = new Vector2Int((size.x + 1) / 2, (size.y + 1) / 2);
            data.Samples = NewTexture(renderGraph, halfSize, GraphicsFormat.R32G32B32A32_UInt, "LightSwarm Samples");
            data.Visibility = NewTexture(renderGraph, halfSize, GraphicsFormat.R8_UInt, "LightSwarm Visibility");
            data.Diffuse = NewTexture(renderGraph, size, GraphicsFormat.B10G11R11_UFloatPack32, "LightSwarm Diffuse");
            data.Specular = NewTexture(renderGraph, size, GraphicsFormat.B10G11R11_UFloatPack32, "LightSwarm Specular");
            data.Certainty = NewTexture(renderGraph, size, GraphicsFormat.R8_UNorm, "LightSwarm Certainty");
            if (data.Smooths)
            {
                // Only the pixel filter reads the trust.
                data.Trust = NewTexture(renderGraph, data.FiltersPixels ? size : Vector2Int.one, GraphicsFormat.R8G8_UNorm,
                    "LightSwarm Trust");
                builder.UseTexture(data.Trust, AccessFlags.ReadWrite);
            }
            if (data.FiltersPixels)
            {
                data.SmoothDiffuse = NewTexture(renderGraph, size, GraphicsFormat.B10G11R11_UFloatPack32, "LightSwarm Smooth Diffuse");
                data.SmoothSpecular = NewTexture(renderGraph, size, GraphicsFormat.B10G11R11_UFloatPack32, "LightSwarm Smooth Specular");
                builder.UseTexture(data.SmoothDiffuse, AccessFlags.ReadWrite);
                builder.UseTexture(data.SmoothSpecular, AccessFlags.ReadWrite);
            }
            if (data.UsesMotion)
            {
                data.Motion = resources.motionVectorColor;
                builder.UseTexture(data.Motion, AccessFlags.Read);
            }

            builder.UseTexture(data.Depth, AccessFlags.Read);
            for (int index = 0; index < GBufferCount; index++)
            {
                data.GBuffer[index] = gBuffer[index];
                builder.UseTexture(data.GBuffer[index], AccessFlags.Read);
            }
            builder.UseTexture(data.Samples, AccessFlags.ReadWrite);
            builder.UseTexture(data.Visibility, AccessFlags.ReadWrite);
            builder.UseTexture(data.Diffuse, AccessFlags.ReadWrite);
            builder.UseTexture(data.Specular, AccessFlags.ReadWrite);
            builder.UseTexture(data.Certainty, AccessFlags.ReadWrite);
            builder.AllowPassCulling(false);
            builder.AllowGlobalStateModification(true);
            // The lighting pass reads all global textures of the graph, so the two results live until then. The history and the
            // mean do not belong to the graph. Their steps set them.
            if (data.FiltersPixels || !data.Smooths && !LoogaLightSwarm.AverageFrames)
            {
                builder.SetGlobalTextureAfterPass(data.FiltersPixels ? data.SmoothDiffuse : data.Diffuse, Ids.ResultDiffuse);
                builder.SetGlobalTextureAfterPass(data.FiltersPixels ? data.SmoothSpecular : data.Specular, Ids.ResultSpecular);
            }
            builder.SetRenderFunc(static (PassData data, UnsafeGraphContext context) =>
                data.Pass.Render(data, CommandBufferHelpers.GetNativeCommandBuffer(context.cmd)));
        }

        private void Render(PassData data, CommandBuffer commands)
        {
            _frame++;
            _lights.Upload(commands);
            SetScreen(commands, _shader, data);
            SetScreen(commands, _traceShader, data);
            SetScreen(commands, _smoothShader, data);

            using (new ProfilingScope(commands, GridSampler))
            {
                BuildGrid(commands, data);
            }
            using (new ProfilingScope(commands, PickSampler))
            {
                PickLights(commands, data);
            }
            using (new ProfilingScope(commands, TraceSampler))
            {
                TraceSamples(commands, data);
            }
            using (new ProfilingScope(commands, ShadeSampler))
            {
                ShadeSamples(commands, data);
            }
            if (data.AvoidsHidden)
            {
                using (new ProfilingScope(commands, SeenSampler))
                {
                    MarkSeen(commands, data);
                }
            }
            if (data.Smooths)
            {
                using (new ProfilingScope(commands, AccumulateSampler))
                {
                    Accumulate(commands, data);
                }
            }
            if (data.FiltersPixels)
            {
                using (new ProfilingScope(commands, FilterSampler))
                {
                    FilterPixels(commands, data);
                }
            }
            if (LoogaLightSwarm.AverageFrames)
            {
                using (new ProfilingScope(commands, AverageSampler))
                {
                    Average(commands, data);
                }
            }
            commands.SetGlobalInteger(Ids.Enabled, data.HasMoreLights ? 2 : 1);
            data.History.MarkRendered();
        }

        #region Steps
        private void SetScreen(CommandBuffer commands, ComputeShader shader, PassData data)
        {
            commands.SetComputeMatrixParam(shader, Ids.ClipToWorld, (data.ViewToClip * data.WorldToView).inverse);
            commands.SetComputeVectorParam(shader, Ids.CameraPosition, data.CameraPosition);
            commands.SetComputeIntParams(shader, Ids.ScreenSize, data.Size.x, data.Size.y);
            commands.SetComputeIntParam(shader, Ids.LightCount, _lights.Count);
            commands.SetComputeIntParam(shader, Ids.SampleCount, LoogaLightSwarm.Samples);
            commands.SetComputeIntParam(shader, Ids.Frame, _frame);
            commands.SetComputeMatrixParam(shader, Ids.WorldToView, data.WorldToView);
            commands.SetComputeIntParam(shader, Ids.OctahedralNormals, data.OctahedralNormals ? 1 : 0);
        }

        private void BuildGrid(CommandBuffer commands, PassData data)
        {
            Vector2Int tiles = TilesOf(data.Size);
            commands.SetBufferData(_cellLightCount, _zero);
            commands.SetComputeMatrixParam(_shader, Ids.ClipToView, data.ViewToClip.inverse);
            commands.SetComputeIntParams(_shader, Ids.Tiles, tiles.x, tiles.y);
            commands.SetComputeIntParam(_shader, Ids.CellLightCapacity, CellLightCapacity);
            commands.SetComputeTextureParam(_shader, _grid, Ids.Depth, data.Depth);
            commands.SetComputeBufferParam(_shader, _grid, Ids.Lights, _lights.Buffer);
            commands.SetComputeBufferParam(_shader, _grid, Ids.CellsOut, _cells);
            commands.SetComputeBufferParam(_shader, _grid, Ids.CellLightsOut, _cellLights);
            commands.SetComputeBufferParam(_shader, _grid, Ids.CellLightCount, _cellLightCount);
            commands.DispatchCompute(_shader, _grid, tiles.x, tiles.y, 1);
        }

        private void PickLights(CommandBuffer commands, PassData data)
        {
            commands.SetComputeVectorParam(_shader, Ids.HiddenChance, HiddenChance);
            SetSurface(commands, _pick, data);
            SetHistory(commands, _shader, _pick, data, data.AvoidsHidden);
            commands.SetComputeBufferParam(_shader, _pick, Ids.LastSeen, data.History.Last.Seen);
            commands.SetComputeBufferParam(_shader, _pick, Ids.Cells, _cells);
            commands.SetComputeBufferParam(_shader, _pick, Ids.CellLights, _cellLights);
            commands.SetComputeTextureParam(_shader, _pick, Ids.SamplesOut, data.Samples);
            DispatchHalf(commands, _shader, _pick, data.Size);
        }

        private void TraceSamples(CommandBuffer commands, PassData data)
        {
            commands.SetComputeFloatParam(_traceShader, Ids.ProxyError, _system.Settings.ProxyError);
            commands.SetComputeTextureParam(_traceShader, _trace, Ids.Depth, data.Depth);
            commands.SetComputeBufferParam(_traceShader, _trace, Ids.Lights, _lights.Buffer);
            commands.SetComputeTextureParam(_traceShader, _trace, Ids.Samples, data.Samples);
            commands.SetComputeTextureParam(_traceShader, _trace, Ids.VisibilityOut, data.Visibility);
            _system.Scene.Bind(commands, _traceShader, _trace);
            DispatchHalf(commands, _traceShader, _trace, data.Size);
        }

        private void ShadeSamples(CommandBuffer commands, PassData data)
        {
            commands.SetComputeFloatParam(_shader, Ids.MaximumWeight, MaximumWeight);
            commands.SetComputeFloatParam(_shader, Ids.MaximumHiddenWeight, MaximumHiddenWeight);
            commands.SetComputeIntParam(_shader, Ids.WritesDark, data.Smooths ? 0 : 1);
            SetSurface(commands, _shade, data);
            commands.SetComputeTextureParam(_shader, _shade, Ids.CertaintyOut, data.Certainty);
            commands.SetComputeTextureParam(_shader, _shade, Ids.Samples, data.Samples);
            commands.SetComputeTextureParam(_shader, _shade, Ids.Visibility, data.Visibility);
            commands.SetComputeTextureParam(_shader, _shade, Ids.DiffuseOut, data.Diffuse);
            commands.SetComputeTextureParam(_shader, _shade, Ids.SpecularOut, data.Specular);
            commands.DispatchCompute(_shader, _shade, Groups(data.Size.x), Groups(data.Size.y), 1);
        }

        // Notes which lights reached each part of the screen. The next frame picks its lights with it.
        private void MarkSeen(CommandBuffer commands, PassData data)
        {
            Vector2Int tiles = data.History.SeenTiles;
            commands.SetComputeIntParams(_smoothShader, Ids.SeenTiles, tiles.x, tiles.y);
            commands.SetComputeBufferParam(_smoothShader, _markSeen, Ids.Lights, _lights.Buffer);
            commands.SetComputeTextureParam(_smoothShader, _markSeen, Ids.Samples, data.Samples);
            commands.SetComputeTextureParam(_smoothShader, _markSeen, Ids.Visibility, data.Visibility);
            commands.SetComputeBufferParam(_smoothShader, _markSeen, Ids.SeenOut, _seen);
            commands.DispatchCompute(_smoothShader, _markSeen, Groups(tiles.x), Groups(tiles.y), 1);
            commands.SetComputeBufferParam(_smoothShader, _spreadSeen, Ids.Seen, _seen);
            commands.SetComputeBufferParam(_smoothShader, _spreadSeen, Ids.SeenOut, data.History.Now.Seen);
            commands.DispatchCompute(_smoothShader, _spreadSeen, Groups(tiles.x), Groups(tiles.y), 1);
        }

        private void Accumulate(CommandBuffer commands, PassData data)
        {
            LightSwarmHistory.Frame last = data.History.Last;
            LightSwarmHistory.Frame now = data.History.Now;
            commands.SetComputeFloatParam(_smoothShader, Ids.LongestHistory, LoogaLightSwarm.LongestHistory);
            commands.SetComputeIntParam(_smoothShader, Ids.FiltersPixels, data.FiltersPixels ? 1 : 0);
            SetHistory(commands, _smoothShader, _accumulate, data, true);
            SetSmoothInput(commands, _accumulate, data);
            commands.SetComputeTextureParam(_smoothShader, _accumulate, Ids.Diffuse, data.Diffuse);
            commands.SetComputeTextureParam(_smoothShader, _accumulate, Ids.Specular, data.Specular);
            commands.SetComputeTextureParam(_smoothShader, _accumulate, Ids.LastDiffuse, last.Diffuse);
            commands.SetComputeTextureParam(_smoothShader, _accumulate, Ids.LastSpecular, last.Specular);
            commands.SetComputeTextureParam(_smoothShader, _accumulate, Ids.LastMoments, last.Moments);
            commands.SetComputeTextureParam(_smoothShader, _accumulate, Ids.NewDiffuseOut, now.Diffuse);
            commands.SetComputeTextureParam(_smoothShader, _accumulate, Ids.NewSpecularOut, now.Specular);
            commands.SetComputeTextureParam(_smoothShader, _accumulate, Ids.NewMomentsOut, now.Moments);
            commands.SetComputeTextureParam(_smoothShader, _accumulate, Ids.NewSurfaceOut, now.Surface);
            commands.SetComputeTextureParam(_smoothShader, _accumulate, Ids.TrustOut, data.Trust);
            commands.DispatchCompute(_smoothShader, _accumulate, Groups(data.Size.x), Groups(data.Size.y), 1);
            if (data.FiltersPixels) return;

            commands.SetGlobalTexture(Ids.ResultDiffuse, now.Diffuse);
            commands.SetGlobalTexture(Ids.ResultSpecular, now.Specular);
        }

        private void FilterPixels(CommandBuffer commands, PassData data)
        {
            LightSwarmHistory.Frame now = data.History.Now;
            SetSmoothInput(commands, _filter, data);
            commands.SetComputeTextureParam(_smoothShader, _filter, Ids.NewDiffuse, now.Diffuse);
            commands.SetComputeTextureParam(_smoothShader, _filter, Ids.NewSpecular, now.Specular);
            commands.SetComputeTextureParam(_smoothShader, _filter, Ids.NewMoments, now.Moments);
            commands.SetComputeTextureParam(_smoothShader, _filter, Ids.NewSurface, now.Surface);
            commands.SetComputeTextureParam(_smoothShader, _filter, Ids.Trust, data.Trust);
            commands.SetComputeTextureParam(_smoothShader, _filter, Ids.DiffuseOut, data.SmoothDiffuse);
            commands.SetComputeTextureParam(_smoothShader, _filter, Ids.SpecularOut, data.SmoothSpecular);
            commands.DispatchCompute(_smoothShader, _filter, Groups(data.Size.x), Groups(data.Size.y), 1);
        }

        private void SetSmoothInput(CommandBuffer commands, int kernel, PassData data)
        {
            commands.SetComputeBufferParam(_smoothShader, kernel, Ids.Exposure, Exposure());
            commands.SetComputeTextureParam(_smoothShader, kernel, Ids.Depth, data.Depth);
            commands.SetComputeTextureParam(_smoothShader, kernel, Ids.GBuffer[2], data.GBuffer[2]);
            commands.SetComputeTextureParam(_smoothShader, kernel, Ids.Certainty, data.Certainty);
        }

        // The place of each surface in the last frame.
        private static void SetHistory(CommandBuffer commands, ComputeShader shader, int kernel, PassData data, bool used)
        {
            LightSwarmHistory history = data.History;
            Vector2Int tiles = history.SeenTiles;
            commands.SetComputeIntParam(shader, Ids.HasHistory, used && history.IsValid ? 1 : 0);
            commands.SetComputeIntParam(shader, Ids.UsesMotion, data.UsesMotion ? 1 : 0);
            commands.SetComputeIntParams(shader, Ids.SeenTiles, tiles.x, tiles.y);
            commands.SetComputeMatrixParam(shader, Ids.StillViewProjection, history.Now.ViewProjection);
            commands.SetComputeMatrixParam(shader, Ids.LastViewProjection, history.Last.ViewProjection);
            commands.SetComputeMatrixParam(shader, Ids.LastWorldToView, history.Last.WorldToView);
            if (data.UsesMotion) commands.SetComputeTextureParam(shader, kernel, Ids.Motion, data.Motion);
            else commands.SetComputeTextureParam(shader, kernel, Ids.Motion, Texture2D.blackTexture);
            if (history.Last.Surface) commands.SetComputeTextureParam(shader, kernel, Ids.LastSurface, history.Last.Surface);
            else commands.SetComputeTextureParam(shader, kernel, Ids.LastSurface, Texture2D.blackTexture);
        }

        private void Average(CommandBuffer commands, PassData data)
        {
            commands.SetComputeIntParam(_shader, Ids.AveragedFrames, AveragedFrames);
            commands.SetComputeTextureParam(_shader, _average, Ids.Diffuse, data.Diffuse);
            commands.SetComputeTextureParam(_shader, _average, Ids.Specular, data.Specular);
            commands.SetComputeTextureParam(_shader, _average, Ids.DiffuseMean, _diffuseMean);
            commands.SetComputeTextureParam(_shader, _average, Ids.SpecularMean, _specularMean);
            commands.DispatchCompute(_shader, _average, Groups(data.Size.x), Groups(data.Size.y), 1);
            commands.SetGlobalTexture(Ids.ResultDiffuse, _diffuseMean);
            commands.SetGlobalTexture(Ids.ResultSpecular, _specularMean);
            AveragedFrames++;
        }

        private void SetSurface(CommandBuffer commands, int kernel, PassData data)
        {
            commands.SetComputeFloatParam(_shader, Ids.MinimumLight, LoogaLightSwarm.MinimumLight);
            commands.SetComputeBufferParam(_shader, kernel, Ids.Exposure, Exposure());
            commands.SetComputeBufferParam(_shader, kernel, Ids.Lights, _lights.Buffer);
            commands.SetComputeTextureParam(_shader, kernel, Ids.Depth, data.Depth);
            for (int index = 0; index < GBufferCount; index++)
            {
                commands.SetComputeTextureParam(_shader, kernel, Ids.GBuffer[index], data.GBuffer[index]);
            }
        }
        #endregion

        #region Resources
        private GraphicsBuffer Exposure()
        {
            GraphicsBuffer exposure = LoogaExposurePass.Current;
            return exposure != null && exposure.IsValid() ? exposure : _defaultExposure;
        }

        private LightSwarmHistory HistoryOf(Camera camera)
        {
            foreach (KeyValuePair<Camera, LightSwarmHistory> pair in _histories)
            {
                if (!pair.Key || pair.Key != camera && Time.frameCount - pair.Value.RenderFrame > UnusedFrames)
                {
                    _unused.Add(pair.Key);
                }
            }
            foreach (Camera unused in _unused)
            {
                _histories[unused].Dispose();
                _histories.Remove(unused);
            }
            _unused.Clear();
            if (!_histories.TryGetValue(camera, out LightSwarmHistory history))
            {
                history = new LightSwarmHistory();
                _histories.Add(camera, history);
            }
            return history;
        }

        private void EnsureBuffers(Vector2Int size)
        {
            Vector2Int tiles = TilesOf(size);
            int cells = tiles.x * tiles.y * Slices;
            if (_cells == null || _cells.count < cells)
            {
                _cells?.Release();
                _cells = NewBuffer(cells, sizeof(uint), "LightSwarm Cells");
                _cells.SetData(new uint[cells]);
            }
            int seen = _history.SeenTiles.x * _history.SeenTiles.y;
            if (_seen == null || _seen.count < seen)
            {
                _seen?.Release();
                _seen = NewBuffer(seen, 4 * sizeof(uint), "LightSwarm New Seen Lights");
            }
            if (_cellLights != null) return;

            _cellLights = NewBuffer(CellLightCapacity, sizeof(uint), "LightSwarm Cell Lights");
            _cellLightCount = NewBuffer(1, sizeof(uint), "LightSwarm Cell Light Count");
            _defaultExposure = NewBuffer(1, 4 * sizeof(float), "LightSwarm Default Exposure");
            _defaultExposure.SetData(new[] { Vector4.one });
        }

        private void EnsureMean(Vector2Int size)
        {
            if (!LoogaLightSwarm.AverageFrames)
            {
                Release(ref _diffuseMean);
                Release(ref _specularMean);
                return;
            }
            if (_diffuseMean && _diffuseMean.width == size.x && _diffuseMean.height == size.y) return;

            Release(ref _diffuseMean);
            Release(ref _specularMean);
            _diffuseMean = NewMean(size, "LightSwarm Diffuse Mean");
            _specularMean = NewMean(size, "LightSwarm Specular Mean");
            ResetAverage();
        }

        private static int KernelOf(ComputeShader shader, string name)
        {
            if (!shader || !shader.HasKernel(name)) return -1;

            int kernel = shader.FindKernel(name);
            return shader.IsSupported(kernel) ? kernel : -1;
        }

        private static void DispatchHalf(CommandBuffer commands, ComputeShader shader, int kernel, Vector2Int size)
        {
            commands.DispatchCompute(shader, kernel, Groups((size.x + 1) / 2), Groups((size.y + 1) / 2), 1);
        }

        private static int Groups(int pixels)
        {
            return (pixels + ScreenGroup - 1) / ScreenGroup;
        }

        private static Vector2Int TilesOf(Vector2Int size)
        {
            return new Vector2Int((size.x + TileSize - 1) / TileSize, (size.y + TileSize - 1) / TileSize);
        }

        private static GraphicsBuffer NewBuffer(int count, int stride, string name)
        {
            return new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, stride) { name = name };
        }

        private static TextureHandle NewTexture(RenderGraph renderGraph, Vector2Int size, GraphicsFormat format, string name)
        {
            return renderGraph.CreateTexture(new TextureDesc(size.x, size.y)
            {
                name = name,
                format = format,
                enableRandomWrite = true
            });
        }

        private static RenderTexture NewMean(Vector2Int size, string name)
        {
            var texture = new RenderTexture(size.x, size.y, 0, GraphicsFormat.R32G32B32A32_SFloat)
            {
                name = name,
                enableRandomWrite = true,
                hideFlags = HideFlags.HideAndDontSave
            };
            texture.Create();
            return texture;
        }

        private static void Release(ref RenderTexture texture)
        {
            if (texture)
            {
                texture.Release();
                UnityEngine.Object.DestroyImmediate(texture);
            }
            texture = null;
        }
        #endregion
    }
}
