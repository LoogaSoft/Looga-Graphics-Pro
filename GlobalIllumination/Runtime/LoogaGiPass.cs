using LoogaSoft.Atmosphere;
using LoogaSoft.Lighting;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Profiling.LowLevel;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.UnifiedRayTracing;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.GlobalIllumination
{
    /// <summary>
    /// Updates the patch cache and writes the light of each pixel, before the deferred lighting. The steps and their order
    /// are the steps of the Surface Cache Global Illumination of Unity. In a player with hardware rays, the steps run on the async
    /// compute queue while the GPU draws the sun shadows (<see cref="LoogaGi.AsyncCompute"/>).
    /// </summary>
    internal sealed class LoogaGiPass : ScriptableRenderPass
    {
        // The colors and material flags, the specular colors with the thin leaf mark, and the world normals of the URP G-buffer.
        private const int ColorsIndex = 0;
        private const int SpecularIndex = 1;
        private const int NormalsIndex = 2;
        // Keep in sync with UNIFIED_RT_GROUP_SIZE_X in LoogaGiEstimate.compute.
        private const int EstimateGroup = 32;
        private const int FilterGroup = 64;
        private const int PatchGroup = 256;
        private const int ScreenGroup = 8;
        private const int ScrollGroup = 8;
        // The part of the volume with full light. The ambient light comes back after it.
        private const float FadeStart = 0.8f;
        private const float FadeEnd = 0.95f;
        // The mip of the sky for a ray. A few rays cannot read a sharp sky without noise.
        private const float SkyMip = 3f;
        private const float SpatialRadius = 1f;
        private const float TemporalSmoothing = 0.8f;

        private sealed class PrepareData
        {
            public LoogaGiSystem System;
            public Vector3 CameraPosition;
        }

        private sealed class PassData
        {
            public readonly TextureHandle[] Light = new TextureHandle[4];
            public readonly TextureHandle[] Scratch = new TextureHandle[4];
            public LoogaGiSystem System;
            public TextureHandle LowDepth;
            public TextureHandle Sky;
            public TextureHandle Depth;
            public TextureHandle Colors;
            public TextureHandle Specular;
            public TextureHandle Normals;
            public TextureHandle FlatNormals;
            public TextureHandle Result;
            public TextureHandle Occlusion;
            public float OcclusionStrength;
            public TextureHandle NearLight;
            public bool HasNearLight;
            public Matrix4x4 WorldToClip;
            public Vector3 CameraPosition;
            public int Width;
            public int Height;
            public int LowWidth;
            public int LowHeight;
        }

        private static readonly ProfilingSampler BuildSampler = new("Looga GI Ray Scene Build");
        private static readonly ProfilerMarker CacheMarker = NewMarker("Looga GI Cache Update");
        private static readonly ProfilerMarker AllocationMarker = NewMarker("Looga GI Screen Patches");
        private static readonly ProfilerMarker RayMarker = NewMarker("Looga GI Rays");
        private static readonly ProfilerMarker FilterMarker = NewMarker("Looga GI Patch Filter");
        private static readonly ProfilerMarker ScreenMarker = NewMarker("Looga GI Screen Light");

        private readonly BaseRenderFunc<PrepareData, UnsafeGraphContext> _prepareFunc = Prepare;
        private readonly BaseRenderFunc<PassData, ComputeGraphContext> _hardwareFunc = ExecuteHardware;
        private readonly BaseRenderFunc<PassData, UnsafeGraphContext> _softwareFunc = ExecuteSoftware;
        private readonly int3[] _previousOffsets = new int3[LoogaGiSystem.MaximumCascades];
        private readonly int3[] _currentOffsets = new int3[LoogaGiSystem.MaximumCascades];
        private readonly int[] _previousOffsetValues = new int[LoogaGiSystem.MaximumCascades * 4];
        private readonly uint[] _zero = new uint[1];
        private LoogaGiSystem _system;
        private bool _scrolls;

        // The render function is static, and the arrays belong to the one pass object.
        private static LoogaGiPass s_Instance;

        public LoogaGiPass()
        {
            s_Instance = this;
            profilingSampler = new ProfilingSampler("Looga GI");
        }

        public void Setup(LoogaGiSystem system)
        {
            _system = system;
            // After the virtual geometry resolve (AfterRenderingGbuffer), which writes the G-buffer, and after Looga GTAO, one step later.
            // The async queue starts before the shadow passes, which have the same step.
            renderPassEvent = RunsAsync ? RenderPassEvent.AfterRenderingGbuffer + 2 : RenderPassEvent.BeforeRenderingDeferredLights - 2;
        }

        // The editor runs async compute on the graphics queue, where it has no gain. The software rays of Unity need a CommandBuffer,
        // which an async pass does not give.
        private bool RunsAsync => LoogaGi.AsyncCompute && !Application.isEditor && SystemInfo.supportsAsyncCompute &&
            _system.Scene.IsHardware;

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            var resources = frameData.Get<UniversalResourceData>();
            var cameraData = frameData.Get<UniversalCameraData>();
            TextureHandle[] gBuffer = resources.gBuffer;
            TextureHandle depth = resources.activeDepthTexture;
            if (gBuffer == null || gBuffer.Length <= NormalsIndex || !gBuffer[NormalsIndex].IsValid() || !depth.IsValid())
            {
                Shader.SetGlobalInteger(Ids.Enabled, 0);
                return;
            }

            int width = cameraData.cameraTargetDescriptor.width;
            int height = cameraData.cameraTargetDescriptor.height;
            _system.EnsureScreen(width, height);

            ComputeShader upsample = _system.Shaders.Upsample.Shader;
            upsample.SetKeyword(_system.Shaders.OctahedralNormals, Shader.IsKeywordEnabled("_GBUFFER_NORMALS_OCT"));

            // The graphics queue writes the count in the prepare pass, so the render graph makes the async queue wait for all its uploads.
            BufferHandle requestCount = renderGraph.ImportBuffer(_system.RequestCount);
            using (IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass("Looga GI Prepare", out PrepareData data, BuildSampler))
            {
                data.System = _system;
                data.CameraPosition = cameraData.worldSpaceCameraPos;
                builder.UseBuffer(requestCount, AccessFlags.Write);
                builder.AllowPassCulling(false);
                builder.SetRenderFunc(_prepareFunc);
            }

            if (_system.Scene.IsHardware)
            {
                using IComputeRenderGraphBuilder builder = renderGraph.AddComputePass("Looga GI", out PassData data, profilingSampler);
                Declare(renderGraph, builder, data, cameraData, depth, gBuffer, requestCount, width, height);
                DeclareOcclusion(renderGraph, builder, data, frameData);
                builder.EnableAsyncCompute(RunsAsync);
                builder.SetRenderFunc(_hardwareFunc);
            }
            else
            {
                using IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass("Looga GI", out PassData data, profilingSampler);
                Declare(renderGraph, builder, data, cameraData, depth, gBuffer, requestCount, width, height);
                DeclareOcclusion(renderGraph, builder, data, frameData);
                builder.SetRenderFunc(_softwareFunc);
            }
        }

        private void Declare(RenderGraph renderGraph, IBaseRenderGraphBuilder builder, PassData data, UniversalCameraData cameraData,
            TextureHandle depth, TextureHandle[] gBuffer, BufferHandle requestCount, int width, int height)
        {
            data.System = _system;
            data.Depth = depth;
            data.Colors = gBuffer[ColorsIndex];
            data.Specular = gBuffer[SpecularIndex];
            data.Normals = gBuffer[NormalsIndex];
            data.FlatNormals = renderGraph.CreateTexture(new TextureDesc(width, height)
            {
                name = "Looga GI Flat Normals",
                format = GraphicsFormat.R8G8B8A8_SNorm,
                enableRandomWrite = true
            });
            data.Result = renderGraph.CreateTexture(new TextureDesc(width, height)
            {
                name = "Looga GI Light",
                format = GraphicsFormat.R16G16B16A16_SFloat,
                enableRandomWrite = true
            });
            data.WorldToClip = GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(), true) * cameraData.GetViewMatrix();
            data.CameraPosition = cameraData.worldSpaceCameraPos;
            data.Width = width;
            data.Height = height;
            data.LowWidth = _system.LowDepth.rt.width;
            data.LowHeight = _system.LowDepth.rt.height;
            data.LowDepth = renderGraph.ImportTexture(_system.LowDepth);
            data.Sky = renderGraph.ImportTexture(_system.GetSky(Shader.GetGlobalTexture(Ids.Sky)));
            for (int index = 0; index < data.Light.Length; index++)
            {
                data.Light[index] = renderGraph.ImportTexture(_system.Light.Coefficients[index]);
                data.Scratch[index] = renderGraph.ImportTexture(_system.Scratch.Coefficients[index]);
                builder.UseTexture(data.Light[index], AccessFlags.ReadWrite);
                builder.UseTexture(data.Scratch[index], AccessFlags.ReadWrite);
            }

            builder.UseTexture(data.LowDepth, AccessFlags.ReadWrite);
            builder.UseTexture(data.Sky, AccessFlags.Read);
            builder.UseTexture(data.Depth, AccessFlags.Read);
            builder.UseTexture(data.Colors, AccessFlags.Read);
            builder.UseTexture(data.Specular, AccessFlags.Read);
            builder.UseTexture(data.Normals, AccessFlags.Read);
            builder.UseTexture(data.FlatNormals, AccessFlags.ReadWrite);
            builder.UseTexture(data.Result, AccessFlags.Write);
            builder.UseBuffer(requestCount, AccessFlags.ReadWrite);
            builder.AllowPassCulling(false);
            builder.AllowGlobalStateModification(true);
            builder.SetGlobalTextureAfterPass(data.Result, Ids.Texture);
        }

        // The occlusion that turns and narrows the light. The kernel needs a texture also without it.
        private static void DeclareOcclusion(RenderGraph renderGraph, IBaseRenderGraphBuilder builder, PassData data,
            ContextContainer frameData)
        {
            data.Occlusion = renderGraph.defaultResources.whiteTexture;
            data.OcclusionStrength = 0f;
            data.NearLight = renderGraph.defaultResources.blackTexture;
            data.HasNearLight = false;
            if (LoogaGi.DirectionalOcclusion && frameData.Contains<LoogaOcclusionData>())
            {
                var occlusion = frameData.Get<LoogaOcclusionData>();
                if (occlusion.Texture.IsValid())
                {
                    data.Occlusion = occlusion.Texture;
                    data.OcclusionStrength = occlusion.IndirectStrength;
                    data.HasNearLight = occlusion.NearLight.IsValid();
                    if (data.HasNearLight)
                    {
                        data.NearLight = occlusion.NearLight;
                        // The light of the nearby surfaces is known, so all of the occlusion counts.
                        data.OcclusionStrength = 1f;
                    }
                }
            }
            builder.UseTexture(data.Occlusion, AccessFlags.Read);
            builder.UseTexture(data.NearLight, AccessFlags.Read);
            Shader.SetGlobalInteger(LoogaGi.NearLightId, data.HasNearLight ? 1 : 0);
        }

        // The work of the graphics queue: the ray scene and the uploads.
        private static void Prepare(PrepareData data, UnsafeGraphContext context)
        {
            CommandBuffer commands = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
            LoogaGiSystem system = data.System;
            LoogaGiPass pass = s_Instance;
            system.Frame++;
            system.Scene.Build(commands);
            commands.SetBufferData(system.RequestCount, pass._zero);
            bool moved = system.MoveCascades(data.CameraPosition, pass._previousOffsets, pass._currentOffsets);
            if (moved)
            {
                commands.SetBufferData(system.CascadeOffsets, pass._currentOffsets, 0, 0, system.Cascades);
            }
            // The first offsets have no cells to remove.
            pass._scrolls = moved && system.Frame > 1;
        }

        private static void ExecuteHardware(PassData data, ComputeGraphContext context)
        {
            s_Instance.Render(data, context.cmd, null);
        }

        private static void ExecuteSoftware(PassData data, UnsafeGraphContext context)
        {
            s_Instance.Render(data, context.cmd, CommandBufferHelpers.GetNativeCommandBuffer(context.cmd));
        }

        // The software rays need the native command buffer. It is null with hardware rays.
        private void Render(PassData data, IComputeCommandBuffer commands, CommandBuffer native)
        {
            LoogaGiSystem system = data.System;
            Matrix4x4 clipToWorld = data.WorldToClip.inverse;

            commands.BeginSample(CacheMarker);
            Scroll(commands, system);
            Evict(commands, system);
            CollectFreePatches(commands, system);
            commands.EndSample(CacheMarker);

            commands.BeginSample(AllocationMarker);
            ResolveFlatNormals(commands, data, clipToWorld);
            AllocateFromScreen(commands, data, clipToWorld);
            commands.EndSample(AllocationMarker);

            commands.BeginSample(RayMarker);
            Estimate(commands, native, data);
            commands.EndSample(RayMarker);

            commands.BeginSample(FilterMarker);
            FilterPatches(commands, system, data.CameraPosition);
            AllocateFromRays(commands, system, data.CameraPosition);
            commands.EndSample(FilterMarker);

            commands.BeginSample(ScreenMarker);
            Lookup(commands, data, clipToWorld);
            Denoise(commands, data, clipToWorld);
            Upsample(commands, data, clipToWorld);
            commands.EndSample(ScreenMarker);
            system.PreviousWorldToClip = data.WorldToClip;
        }

        private static ProfilerMarker NewMarker(string name)
        {
            return new ProfilerMarker(ProfilerCategory.Render, name, MarkerFlags.SampleGPU);
        }

        #region Cache
        private void Scroll(IComputeCommandBuffer commands, LoogaGiSystem system)
        {
            if (!_scrolls) return;

            for (int cascade = 0; cascade < system.Cascades; cascade++)
            {
                _previousOffsetValues[cascade * 4] = _previousOffsets[cascade].x;
                _previousOffsetValues[cascade * 4 + 1] = _previousOffsets[cascade].y;
                _previousOffsetValues[cascade * 4 + 2] = _previousOffsets[cascade].z;
            }
            GiShaders.Kernel kernel = system.Shaders.Scroll;
            Set(commands, kernel, Ids.CellMarks, system.CellMarks);
            Set(commands, kernel, Ids.CellPatches, system.CellPatches);
            Set(commands, kernel, Ids.PatchCells, system.PatchCells);
            Set(commands, kernel, Ids.NewCascadeOffsets, system.CascadeOffsets);
            commands.SetComputeIntParams(kernel.Shader, Ids.OldCascadeOffsets, _previousOffsetValues);
            commands.SetComputeIntParam(kernel.Shader, Ids.Resolution, system.Resolution);
            commands.SetComputeIntParam(kernel.Shader, Ids.CascadeCount, system.Cascades);
            int side = Groups(system.Resolution, ScrollGroup);
            commands.DispatchCompute(kernel.Shader, kernel.Index, side, side,
                Groups(system.Resolution * system.Cascades, ScrollGroup));
        }

        private static void Evict(IComputeCommandBuffer commands, LoogaGiSystem system)
        {
            GiShaders.Kernel kernel = system.Shaders.Evict;
            Set(commands, kernel, Ids.FreeCounts, system.FreeCounts);
            Set(commands, kernel, Ids.Statistics, system.Statistics);
            Set(commands, kernel, Ids.CellMarks, system.CellMarks);
            Set(commands, kernel, Ids.CellPatches, system.CellPatches);
            Set(commands, kernel, Ids.PatchCells, system.PatchCells);
            commands.SetComputeIntParam(kernel.Shader, Ids.Frame, system.Frame);
            commands.SetComputeIntParam(kernel.Shader, Ids.BouncePatches, 1);
            commands.DispatchCompute(kernel.Shader, kernel.Index, Groups(LoogaGiSystem.PatchCapacity, PatchGroup), 1, 1);
        }

        // The list of all patches that are free in this frame.
        private static void CollectFreePatches(IComputeCommandBuffer commands, LoogaGiSystem system)
        {
            GiShaders.Kernel clear = system.Shaders.ClearFreeList;
            Set(commands, clear, Ids.FreeCounts, system.FreeCounts);
            commands.DispatchCompute(clear.Shader, clear.Index, 1, 1, 1);

            GiShaders.Kernel collect = system.Shaders.CollectFreePatches;
            Set(commands, collect, Ids.FreeCounts, system.FreeCounts);
            Set(commands, collect, Ids.FreeOutput, system.FreePatches);
            Set(commands, collect, Ids.PatchCells, system.PatchCells);
            commands.DispatchCompute(collect.Shader, collect.Index, Groups(LoogaGiSystem.PatchCapacity, PatchGroup), 1, 1);
        }

        private static void Estimate(IComputeCommandBuffer commands, CommandBuffer native, PassData data)
        {
            LoogaGiSystem system = data.System;
            if (!system.Scene.HasInstances) return;

            GiShaders.Kernel kernel = system.Shaders.Estimate;
            // These values are uniforms of the shader. The software path below sets only its own buffers and dispatches.
            ComputeShader shader = kernel.Shader;
            SetHitLight(commands, shader, system, data.CameraPosition);
            commands.SetComputeVectorParam(shader, Ids.SkyDecode, Shader.GetGlobalVector(Ids.SkyDecode));
            commands.SetComputeFloatParam(shader, Ids.SkyMip, SkyMip);
            commands.SetComputeFloatParam(shader, Ids.ProxyError, system.Settings.ProxyError);
            commands.SetComputeIntParam(shader, Ids.RaySteps, system.Settings.SoftwareRaySteps);
            commands.SetComputeFloatParam(shader, Ids.ShortHysteresis, system.Settings.ShortHysteresis);
            commands.SetComputeFloatParam(shader, Ids.LongHysteresis, system.Settings.LongHysteresis);
            commands.SetComputeIntParam(shader, Ids.SampleCount, system.Settings.Samples);
            commands.SetComputeIntParam(shader, Ids.WarmUp, system.Settings.WarmUp);

            if (system.Scene.IsHardware)
            {
                BindHitLight(commands, shader, kernel.Index, system, system.Irradiances[0]);
                Set(commands, kernel, Ids.PatchCells, system.PatchCells);
                Set(commands, kernel, Ids.Geometries, system.Geometries);
                commands.SetComputeTextureParam(shader, kernel.Index, Ids.Sky, data.Sky);
                commands.DispatchCompute(shader, kernel.Index, Groups(LoogaGiSystem.PatchCapacity, EstimateGroup), 1, 1);
                return;
            }

            IRayTracingShader rays = system.Shaders.SoftwareEstimate;
            rays.SetBufferParam(native, Ids.Irradiances, system.Irradiances[0]);
            rays.SetBufferParam(native, Ids.Statistics, system.Statistics);
            rays.SetBufferParam(native, Ids.PatchRequests, system.Requests);
            rays.SetBufferParam(native, Ids.PatchRequestCount, system.RequestCount);
            rays.SetBufferParam(native, Ids.PatchCells, system.PatchCells);
            rays.SetBufferParam(native, Ids.Geometries, system.Geometries);
            rays.SetBufferParam(native, Ids.CellPatches, system.CellPatches);
            rays.SetBufferParam(native, Ids.CascadeOffsets, system.CascadeOffsets);
            rays.SetBufferParam(native, Ids.Lights, system.LightBuffer);
            rays.SetTextureParam(native, Ids.Sky, data.Sky);
            system.Scene.Bind(native, rays);
            rays.Dispatch(native, system.Scene.TraceScratch(rays, LoogaGiSystem.PatchCapacity), LoogaGiSystem.PatchCapacity,
                1, 1);
        }

        private static void FilterPatches(IComputeCommandBuffer commands, LoogaGiSystem system, Vector3 target)
        {
            GiShaders.Kernel spatial = system.Shaders.SpatialFilter;
            Set(commands, spatial, Ids.PatchCells, system.PatchCells);
            Set(commands, spatial, Ids.InputIrradiances, system.Irradiances[0]);
            Set(commands, spatial, Ids.OutputIrradiances, system.Irradiances[1]);
            Set(commands, spatial, Ids.Geometries, system.Geometries);
            Set(commands, spatial, Ids.CellPatches, system.CellPatches);
            Set(commands, spatial, Ids.CascadeOffsets, system.CascadeOffsets);
            commands.SetComputeIntParam(spatial.Shader, Ids.Frame, system.Frame);
            commands.SetComputeIntParam(spatial.Shader, Ids.SampleCount, system.Settings.SpatialSamples);
            commands.SetComputeFloatParam(spatial.Shader, Ids.Radius, SpatialRadius);
            SetVolume(commands, spatial.Shader, system, target);
            commands.DispatchCompute(spatial.Shader, spatial.Index, Groups(LoogaGiSystem.PatchCapacity, FilterGroup), 1, 1);

            GiShaders.Kernel temporal = system.Shaders.TemporalFilter;
            Set(commands, temporal, Ids.PatchCells, system.PatchCells);
            Set(commands, temporal, Ids.Statistics, system.Statistics);
            Set(commands, temporal, Ids.InputIrradiances, system.Irradiances[1]);
            Set(commands, temporal, Ids.InputOutputIrradiances, system.Irradiances[2]);
            commands.SetComputeFloatParam(temporal.Shader, Ids.TemporalSmoothing, TemporalSmoothing);
            commands.DispatchCompute(temporal.Shader, temporal.Index, Groups(LoogaGiSystem.PatchCapacity, FilterGroup), 1, 1);
        }

        // New patches at the points that the rays hit, so light goes around more than one corner.
        internal static void AllocateFromRays(IComputeCommandBuffer commands, LoogaGiSystem system, Vector3 target)
        {
            GiShaders.Kernel kernel = system.Shaders.BounceAllocation;
            Set(commands, kernel, Ids.Requests, system.Requests);
            Set(commands, kernel, Ids.RequestCount, system.RequestCount);
            SetAllocation(commands, kernel, system);
            commands.SetComputeIntParam(kernel.Shader, Ids.FrameIndex, system.Frame);
            SetVolume(commands, kernel.Shader, system, target);
            commands.DispatchCompute(kernel.Shader, kernel.Index, Groups(LoogaGiSystem.RequestCapacity, PatchGroup), 1, 1);
        }
        #endregion

        #region Screen
        private static void ResolveFlatNormals(IComputeCommandBuffer commands, PassData data, Matrix4x4 clipToWorld)
        {
            GiShaders.Kernel kernel = data.System.Shaders.FlatNormals;
            Set(commands, kernel, Ids.ScreenDepths, data.Depth);
            Set(commands, kernel, Ids.ScreenFlatNormals, data.FlatNormals);
            Set(commands, kernel, Ids.Colors, data.Colors);
            Set(commands, kernel, Ids.Specular, data.Specular);
            commands.SetComputeMatrixParam(kernel.Shader, Ids.ClipToWorld, clipToWorld);
            commands.DispatchCompute(kernel.Shader, kernel.Index, Groups(data.Width, ScreenGroup),
                Groups(data.Height, ScreenGroup), 1);
        }

        private static void AllocateFromScreen(IComputeCommandBuffer commands, PassData data, Matrix4x4 clipToWorld)
        {
            LoogaGiSystem system = data.System;
            GiShaders.Kernel kernel = system.Shaders.ScreenAllocation;
            Set(commands, kernel, Ids.CurrentDepths, data.Depth);
            Set(commands, kernel, Ids.CurrentFlatNormals, data.FlatNormals);
            for (int index = 0; index < 4; index++)
            {
                Set(commands, kernel, Ids.PreviousLight[index], data.Light[index]);
            }
            Set(commands, kernel, Ids.PreviousDepths, data.LowDepth);
            SetAllocation(commands, kernel, system);
            commands.SetComputeMatrixParam(kernel.Shader, Ids.CurrentClipToWorld, clipToWorld);
            commands.SetComputeMatrixParam(kernel.Shader, Ids.PreviousClipToWorld, system.PreviousWorldToClip.inverse);
            commands.SetComputeMatrixParam(kernel.Shader, Ids.PreviousWorldToClip, system.PreviousWorldToClip);
            commands.SetComputeIntParam(kernel.Shader, Ids.Frame, system.Frame);
            // Each frame checks one pixel of each 4 x 4 block.
            int pixel = system.Frame * 7 % 16;
            commands.SetComputeIntParams(kernel.Shader, Ids.PixelOffset, pixel / 4, pixel % 4);
            commands.SetComputeIntParams(kernel.Shader, Ids.LowSize, data.LowWidth, data.LowHeight);
            SetVolume(commands, kernel.Shader, system, data.CameraPosition);
            commands.DispatchCompute(kernel.Shader, kernel.Index, Groups(data.LowWidth, ScreenGroup),
                Groups(data.LowHeight, ScreenGroup), 1);
        }

        private static void Lookup(IComputeCommandBuffer commands, PassData data, Matrix4x4 clipToWorld)
        {
            LoogaGiSystem system = data.System;
            GiShaders.Kernel kernel = system.Shaders.Lookup;
            for (int index = 0; index < 4; index++)
            {
                Set(commands, kernel, Ids.ResultLight[index], data.Light[index]);
            }
            Set(commands, kernel, Ids.ResultDepths, data.LowDepth);
            Set(commands, kernel, Ids.ScreenDepths, data.Depth);
            Set(commands, kernel, Ids.ScreenFlatNormals, data.FlatNormals);
            Set(commands, kernel, Ids.CellPatches, system.CellPatches);
            Set(commands, kernel, Ids.Irradiances, system.Irradiances[2]);
            Set(commands, kernel, Ids.Statistics, system.Statistics);
            Set(commands, kernel, Ids.CascadeOffsets, system.CascadeOffsets);
            commands.SetComputeIntParam(kernel.Shader, Ids.SampleCount, system.Settings.LookupSamples);
            commands.SetComputeMatrixParam(kernel.Shader, Ids.ClipToWorld, clipToWorld);
            SetVolume(commands, kernel.Shader, system, data.CameraPosition);
            commands.DispatchCompute(kernel.Shader, kernel.Index, Groups(data.LowWidth, ScreenGroup),
                Groups(data.LowHeight, ScreenGroup), 1);
        }

        // An even number of passes ends in the light textures, so the count is 2 or 4.
        private static void Denoise(IComputeCommandBuffer commands, PassData data, Matrix4x4 clipToWorld)
        {
            LoogaGiSystem system = data.System;
            GiShaders.Kernel kernel = system.Shaders.Denoise;
            Set(commands, kernel, Ids.LowDepths, data.LowDepth);
            Set(commands, kernel, Ids.ScreenFlatNormals, data.FlatNormals);
            commands.SetComputeMatrixParam(kernel.Shader, Ids.ClipToWorld, clipToWorld);
            commands.SetComputeVectorParam(kernel.Shader, Ids.CameraPosition, data.CameraPosition);
            int passes = system.Settings.DenoisePasses > 2 ? 4 : system.Settings.DenoisePasses > 0 ? 2 : 0;
            for (int pass = 0; pass < passes; pass++)
            {
                TextureHandle[] input = pass % 2 == 0 ? data.Light : data.Scratch;
                TextureHandle[] output = pass % 2 == 0 ? data.Scratch : data.Light;
                for (int index = 0; index < 4; index++)
                {
                    Set(commands, kernel, Ids.InputLight[index], input[index]);
                    Set(commands, kernel, Ids.ResultLight[index], output[index]);
                }
                commands.SetComputeIntParam(kernel.Shader, Ids.PassIndex, pass);
                commands.DispatchCompute(kernel.Shader, kernel.Index, Groups(data.LowWidth, ScreenGroup),
                    Groups(data.LowHeight, ScreenGroup), 1);
            }
        }

        /// <summary>
        /// The end of the light around the camera: x = the distance in meters where it starts to fade, y = 1 / the fade length.
        /// </summary>
        internal static Vector4 GetFade(LoogaGiSettings settings)
        {
            float reach = settings.VolumeSize * 0.5f;
            return new Vector4(reach * FadeStart, 1f / (reach * (FadeEnd - FadeStart)), 0f, 0f);
        }

        private static void Upsample(IComputeCommandBuffer commands, PassData data, Matrix4x4 clipToWorld)
        {
            LoogaGiSystem system = data.System;
            GiShaders.Kernel kernel = system.Shaders.Upsample;
            Set(commands, kernel, Ids.FullDepths, data.Depth);
            Set(commands, kernel, Ids.FullFlatNormals, data.FlatNormals);
            Set(commands, kernel, Ids.FullShadedNormals, data.Normals);
            Set(commands, kernel, Ids.FullLight, data.Result);
            Set(commands, kernel, Ids.ResultDepths, data.LowDepth);
            Set(commands, kernel, Ids.Occlusion, data.Occlusion);
            Set(commands, kernel, Ids.NearLight, data.NearLight);
            commands.SetComputeIntParam(kernel.Shader, Ids.HasNearLight, data.HasNearLight ? 1 : 0);
            commands.SetComputeFloatParam(kernel.Shader, Ids.OcclusionStrength, data.OcclusionStrength);
            for (int index = 0; index < 4; index++)
            {
                Set(commands, kernel, Ids.LowLight[index], data.Light[index]);
            }
            commands.SetComputeFloatParam(kernel.Shader, Ids.Intensity, 1f / Mathf.PI);
            commands.SetComputeMatrixParam(kernel.Shader, Ids.ClipToWorld, clipToWorld);
            commands.SetComputeVectorParam(kernel.Shader, Ids.CameraPosition, data.CameraPosition);
            commands.SetComputeVectorParam(kernel.Shader, Ids.VolumePosition, data.CameraPosition);
            commands.SetComputeVectorParam(kernel.Shader, Ids.Fade, GetFade(system.Settings));
            commands.DispatchCompute(kernel.Shader, kernel.Index, Groups(data.Width, ScreenGroup),
                Groups(data.Height, ScreenGroup), 1);
        }
        #endregion

        #region Parameters
        /// <summary>Sets the values of LoogaGiHitLight.hlsl.</summary>
        internal static void SetHitLight(IComputeCommandBuffer commands, ComputeShader shader, LoogaGiSystem system, Vector3 cameraPosition)
        {
            Light sun = LoogaDirectionalLight.ActiveSun ? LoogaDirectionalLight.ActiveSun.Light : RenderSettings.sun;
            Vector3 sunDirection = Vector3.up;
            Vector3 sunLight = Vector3.zero;
            if (sun && sun.isActiveAndEnabled)
            {
                // Unity leaves pi out of the diffuse term, so its light values are the irradiance over pi.
                Color color = sun.color.linear * (sun.intensity * sun.bounceIntensity * Mathf.PI);
                if (sun.useColorTemperature)
                {
                    color *= Mathf.CorrelatedColorTemperatureToRGB(sun.colorTemperature);
                }
                sunLight = new Vector3(color.r, color.g, color.b);
                sunDirection = -sun.transform.forward;
            }

            SphericalHarmonicsL2 ambient = RenderSettings.ambientProbe;
            commands.SetComputeVectorParam(shader, Ids.AmbientR, AmbientRow(ambient, 0));
            commands.SetComputeVectorParam(shader, Ids.AmbientG, AmbientRow(ambient, 1));
            commands.SetComputeVectorParam(shader, Ids.AmbientB, AmbientRow(ambient, 2));
            commands.SetComputeVectorParam(shader, Ids.SunDirection, sunDirection);
            commands.SetComputeVectorParam(shader, Ids.SunIrradiance, sunLight);
            commands.SetComputeFloatParam(shader, Ids.RayLength, system.Settings.RayLength);
            commands.SetComputeFloatParam(shader, Ids.EmissionScale, system.Settings.EmissionScale);
            commands.SetComputeIntParam(shader, Ids.LightCount, system.LightCount);
            commands.SetComputeIntParam(shader, Ids.Frame, system.Frame);
            SetVolume(commands, shader, system, cameraPosition);
        }

        /// <summary>Sets the buffers of LoogaGiHitLight.hlsl for hardware rays.</summary>
        internal static void BindHitLight(IComputeCommandBuffer commands, ComputeShader shader, int kernel, LoogaGiSystem system,
            GraphicsBuffer irradiances)
        {
            commands.SetComputeBufferParam(shader, kernel, Ids.Irradiances, irradiances);
            commands.SetComputeBufferParam(shader, kernel, Ids.Statistics, system.Statistics);
            commands.SetComputeBufferParam(shader, kernel, Ids.PatchRequests, system.Requests);
            commands.SetComputeBufferParam(shader, kernel, Ids.PatchRequestCount, system.RequestCount);
            commands.SetComputeBufferParam(shader, kernel, Ids.CellPatches, system.CellPatches);
            commands.SetComputeBufferParam(shader, kernel, Ids.CascadeOffsets, system.CascadeOffsets);
            commands.SetComputeBufferParam(shader, kernel, Ids.Lights, system.LightBuffer);
            system.Scene.Bind(commands, shader, kernel);
        }

        private static void SetAllocation(IComputeCommandBuffer commands, GiShaders.Kernel kernel, LoogaGiSystem system)
        {
            Set(commands, kernel, Ids.FreeCounts, system.FreeCounts);
            Set(commands, kernel, Ids.FreePatches, system.FreePatches);
            Set(commands, kernel, Ids.Geometries, system.Geometries);
            Set(commands, kernel, Ids.Statistics, system.Statistics);
            Set(commands, kernel, Ids.Irradiances0, system.Irradiances[0]);
            Set(commands, kernel, Ids.Irradiances1, system.Irradiances[2]);
            Set(commands, kernel, Ids.CellMarks, system.CellMarks);
            Set(commands, kernel, Ids.CellPatches, system.CellPatches);
            Set(commands, kernel, Ids.PatchCells, system.PatchCells);
            Set(commands, kernel, Ids.CascadeOffsets, system.CascadeOffsets);
        }

        private static void SetVolume(IComputeCommandBuffer commands, ComputeShader shader, LoogaGiSystem system, Vector3 target)
        {
            commands.SetComputeIntParam(shader, Ids.Resolution, system.Resolution);
            commands.SetComputeIntParam(shader, Ids.CascadeCount, system.Cascades);
            commands.SetComputeFloatParam(shader, Ids.VoxelSize, system.VoxelSize);
            commands.SetComputeVectorParam(shader, Ids.VolumePosition, target);
            commands.SetComputeIntParam(shader, Ids.PatchWarping, 1);
        }

        // The constant and the linear part of the ambient light: dot(row, float4(normal, 1)).
        private static Vector4 AmbientRow(in SphericalHarmonicsL2 probe, int channel)
        {
            return new Vector4(probe[channel, 3], probe[channel, 1], probe[channel, 2], probe[channel, 0] - probe[channel, 6]);
        }

        private static void Set(IComputeCommandBuffer commands, in GiShaders.Kernel kernel, int id, GraphicsBuffer buffer)
        {
            commands.SetComputeBufferParam(kernel.Shader, kernel.Index, id, buffer);
        }

        private static void Set(IComputeCommandBuffer commands, in GiShaders.Kernel kernel, int id, TextureHandle texture)
        {
            commands.SetComputeTextureParam(kernel.Shader, kernel.Index, id, texture);
        }

        private static int Groups(int count, int size)
        {
            return (count + size - 1) / size;
        }

        private static class Ids
        {
            public static readonly int Enabled = Shader.PropertyToID("_LoogaGiEnabled");
            public static readonly int RaySteps = Shader.PropertyToID("_GiRaySteps");
            public static readonly int Texture = Shader.PropertyToID("_LoogaGiTexture");
            public static readonly int FreeCounts = Shader.PropertyToID("_FreeListCounts");
            public static readonly int FreePatches = Shader.PropertyToID("_FreeList");
            public static readonly int FreeOutput = Shader.PropertyToID("_FreeListOutput");
            public static readonly int Irradiances = Shader.PropertyToID("_PatchIrradiances");
            public static readonly int Irradiances0 = Shader.PropertyToID("_PatchIrradiances0");
            public static readonly int Irradiances1 = Shader.PropertyToID("_PatchIrradiances1");
            public static readonly int InputIrradiances = Shader.PropertyToID("_InputPatchIrradiances");
            public static readonly int OutputIrradiances = Shader.PropertyToID("_OutputPatchIrradiances");
            public static readonly int InputOutputIrradiances = Shader.PropertyToID("_InputOutputPatchIrradiances");
            public static readonly int Geometries = Shader.PropertyToID("_PatchGeometries");
            public static readonly int Statistics = Shader.PropertyToID("_PatchStatistics");
            public static readonly int PatchCells = Shader.PropertyToID("_PatchCellIndices");
            public static readonly int CellPatches = Shader.PropertyToID("_CellPatchIndices");
            public static readonly int CellMarks = Shader.PropertyToID("_CellAllocationMarks");
            public static readonly int CascadeOffsets = Shader.PropertyToID("_VolumeCascadeOffsets");
            public static readonly int NewCascadeOffsets = Shader.PropertyToID("_NewVolumeCascadeOffsets");
            public static readonly int OldCascadeOffsets = Shader.PropertyToID("_OldVolumeCascadeOffsets");
            public static readonly int Resolution = Shader.PropertyToID("_VolumeSpatialResolution");
            public static readonly int CascadeCount = Shader.PropertyToID("_VolumeCascadeCount");
            public static readonly int VoxelSize = Shader.PropertyToID("_VolumeVoxelMinSize");
            public static readonly int VolumePosition = Shader.PropertyToID("_VolumeTargetPos");
            public static readonly int PatchWarping = Shader.PropertyToID("_PatchWarping");
            public static readonly int Frame = Shader.PropertyToID("_FrameIdx");
            public static readonly int FrameIndex = Shader.PropertyToID("_FrameIndex");
            public static readonly int BouncePatches = Shader.PropertyToID("_BouncePatchAllocation");
            public static readonly int SampleCount = Shader.PropertyToID("_SampleCount");
            public static readonly int WarmUp = Shader.PropertyToID("_WarmUpSampleMultiplier");
            public static readonly int ShortHysteresis = Shader.PropertyToID("_ShortHysteresis");
            public static readonly int LongHysteresis = Shader.PropertyToID("_LongHysteresis");
            public static readonly int Radius = Shader.PropertyToID("_Radius");
            public static readonly int TemporalSmoothing = Shader.PropertyToID("_TemporalSmoothing");
            public static readonly int PatchRequests = Shader.PropertyToID("_PatchAllocationRequests");
            public static readonly int PatchRequestCount = Shader.PropertyToID("_PatchAllocationRequestCount");
            public static readonly int Requests = Shader.PropertyToID("_Requests");
            public static readonly int RequestCount = Shader.PropertyToID("_RequestCount");
            public static readonly int Lights = Shader.PropertyToID("_GiLights");
            public static readonly int LightCount = Shader.PropertyToID("_GiLightCount");
            public static readonly int RayLength = Shader.PropertyToID("_GiRayLength");
            public static readonly int ProxyError = Shader.PropertyToID("_GiProxyError");
            public static readonly int EmissionScale = Shader.PropertyToID("_GiEmissionScale");
            public static readonly int SkyMip = Shader.PropertyToID("_GiSkyMip");
            public static readonly int SunDirection = Shader.PropertyToID("_GiSunDirection");
            public static readonly int SunIrradiance = Shader.PropertyToID("_GiSunIrradiance");
            public static readonly int AmbientR = Shader.PropertyToID("_GiAmbientR");
            public static readonly int AmbientG = Shader.PropertyToID("_GiAmbientG");
            public static readonly int AmbientB = Shader.PropertyToID("_GiAmbientB");
            public static readonly int Sky = Shader.PropertyToID("_GlossyEnvironmentCubeMap");
            public static readonly int SkyDecode = Shader.PropertyToID("_GlossyEnvironmentCubeMap_HDR");
            public static readonly int ClipToWorld = Shader.PropertyToID("_ClipToWorldTransforms");
            public static readonly int CurrentClipToWorld = Shader.PropertyToID("_CurrentClipToWorldTransforms");
            public static readonly int PreviousClipToWorld = Shader.PropertyToID("_PreviousClipToWorldTransforms");
            public static readonly int PreviousWorldToClip = Shader.PropertyToID("_PreviousWorldToClipTransforms");
            public static readonly int PixelOffset = Shader.PropertyToID("_FullResPixelOffset");
            public static readonly int LowSize = Shader.PropertyToID("_LowResScreenSize");
            public static readonly int CameraPosition = Shader.PropertyToID("_CameraWorldPos");
            public static readonly int PassIndex = Shader.PropertyToID("_PassIndex");
            public static readonly int Intensity = Shader.PropertyToID("_Intensity");
            public static readonly int Fade = Shader.PropertyToID("_GiFade");
            public static readonly int Occlusion = Shader.PropertyToID("_GiOcclusion");
            public static readonly int OcclusionStrength = Shader.PropertyToID("_GiOcclusionStrength");
            public static readonly int NearLight = Shader.PropertyToID("_GiNearLight");
            public static readonly int HasNearLight = Shader.PropertyToID("_GiHasNearLight");
            public static readonly int Colors = Shader.PropertyToID("_GiGBuffer0");
            public static readonly int Specular = Shader.PropertyToID("_GiGBuffer1");
            public static readonly int ScreenDepths = Shader.PropertyToID("_ScreenDepths");
            public static readonly int ScreenFlatNormals = Shader.PropertyToID("_ScreenFlatNormals");
            public static readonly int CurrentDepths = Shader.PropertyToID("_CurrentFullResScreenDepths");
            public static readonly int CurrentFlatNormals = Shader.PropertyToID("_CurrentFullResScreenFlatNormals");
            public static readonly int PreviousDepths = Shader.PropertyToID("_PreviousLowResScreenNdcDepths");
            public static readonly int ResultDepths = Shader.PropertyToID("_ResultNdcDepths");
            public static readonly int LowDepths = Shader.PropertyToID("_LowResNdcDepths");
            public static readonly int FullDepths = Shader.PropertyToID("_FullResDepths");
            public static readonly int FullFlatNormals = Shader.PropertyToID("_FullResFlatNormals");
            public static readonly int FullShadedNormals = Shader.PropertyToID("_FullResShadedNormals");
            public static readonly int FullLight = Shader.PropertyToID("_FullResIrradiances");
            public static readonly int[] PreviousLight = Coefficients("_PreviousLowResScreenIrradiances");
            public static readonly int[] ResultLight = Coefficients("_Result");
            public static readonly int[] InputLight = Coefficients("_Input");
            public static readonly int[] LowLight = Coefficients("_LowResIrradiances");

            private static int[] Coefficients(string prefix)
            {
                return new[]
                {
                    Shader.PropertyToID(prefix + "L0"), Shader.PropertyToID(prefix + "L10"),
                    Shader.PropertyToID(prefix + "L11"), Shader.PropertyToID(prefix + "L12")
                };
            }
        }
        #endregion
    }
}
