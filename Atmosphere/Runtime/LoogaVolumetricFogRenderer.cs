using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// Froxel volumetric fog for each camera (the Unreal Volumetric Fog method): the froxel targets with their history,
    /// the compute pass after the opaques and the globals that the fog pass and transparent shaders read.
    /// </summary>
    internal sealed class LoogaVolumetricFogRenderer
    {
        private const string ComputeResource = "LoogaVolumetricFog";
        // Unreal r.VolumetricFog.DepthDistributionScale and HistoryWeight.
        private const float DepthDistributionScale = 32f;
        private const float HistoryWeight = 0.9f;
        // Unreal CalculateGridZParams: the first slice starts 9.5 cm after the near plane.
        private const float NearOffset = 0.095f;
        private const int SuperSampleCount = 4;

        private static readonly int Corner0Id = Shader.PropertyToID("_LoogaVfCorner0");
        private static readonly int Corner1Id = Shader.PropertyToID("_LoogaVfCorner1");
        private static readonly int Corner2Id = Shader.PropertyToID("_LoogaVfCorner2");
        private static readonly int Corner3Id = Shader.PropertyToID("_LoogaVfCorner3");
        private static readonly int CameraId = Shader.PropertyToID("_LoogaVfCamera");
        private static readonly int PrevViewProjectionId = Shader.PropertyToID("_LoogaVfPrevViewProjection");
        private static readonly int GridSizeId = Shader.PropertyToID("_LoogaVfGridSize");
        private static readonly int GridUvScaleId = Shader.PropertyToID("_LoogaVfGridUvScale");
        private static readonly int GridZParamsId = Shader.PropertyToID("_LoogaVfGridZParams");
        private static readonly int JitterId = Shader.PropertyToID("_LoogaVfJitter");
        private static readonly int SuperJitterId = Shader.PropertyToID("_LoogaVfSuperJitter");
        private static readonly int HeightFogId = Shader.PropertyToID("_LoogaVfHeightFog");
        private static readonly int HeightFog2Id = Shader.PropertyToID("_LoogaVfHeightFog2");
        private static readonly int AlbedoId = Shader.PropertyToID("_LoogaVfAlbedo");
        private static readonly int EmissiveId = Shader.PropertyToID("_LoogaVfEmissive");
        private static readonly int SunId = Shader.PropertyToID("_LoogaVfSun");
        private static readonly int SunDirectionId = Shader.PropertyToID("_LoogaVfSunDirection");
        private static readonly int SkyRId = Shader.PropertyToID("_LoogaVfSkyR");
        private static readonly int SkyGId = Shader.PropertyToID("_LoogaVfSkyG");
        private static readonly int SkyBId = Shader.PropertyToID("_LoogaVfSkyB");
        private static readonly int HistoryId = Shader.PropertyToID("_LoogaVfHistory");
        private static readonly int LightScatteringOutputId = Shader.PropertyToID("_LoogaVfLightScatteringOutput");
        private static readonly int LightScatteringId = Shader.PropertyToID("_LoogaVfLightScattering");
        private static readonly int IntegratedOutputId = Shader.PropertyToID("_LoogaVfIntegratedOutput");

        private readonly Dictionary<Camera, CameraState> _states = new Dictionary<Camera, CameraState>();
        private readonly List<Camera> _removed = new List<Camera>();
        private readonly VolumetricFogPass _pass = new VolumetricFogPass();
        private ComputeShader _compute;

        // Froxel targets and the previous frame of one camera.
        private sealed class CameraState
        {
            public RTHandle[] Scattering = new RTHandle[2];
            public RTHandle Integrated;
            public Vector3Int GridSize;
            public int Current;
            public bool HasHistory;
            public Matrix4x4 PrevViewProjection;
            public uint Frame;

            public void Release()
            {
                Scattering[0]?.Release();
                Scattering[1]?.Release();
                Integrated?.Release();
                Scattering[0] = null;
                Scattering[1] = null;
                Integrated = null;
                HasHistory = false;
            }
        }

        public VolumetricFogPass Pass => _pass;

        /// <summary>
        /// Prepares the volumetric fog of one camera and sets the globals that apply it. Returns false (and turns the
        /// volumetric fog off for the shaders) when it does not render.
        /// </summary>
        public bool Setup(Camera camera, int width, int height, int gridPixelSize, int gridSizeZ, LoogaHeightFog fog,
            in LoogaVolumetricLighting lighting, LoogaLocalFogVolumeRenderer localFogVolumes, Matrix4x4 viewProjection,
            Vector4[] frustumCorners)
        {
            ReleaseDestroyedCameras();
            if (fog == null || !fog.VolumetricFog || !SystemInfo.supportsComputeShaders)
            {
                LoogaAtmosphereFogGlobals.SetVolumetricFogOff();
                return false;
            }

            if (_compute == null)
            {
                _compute = Resources.Load<ComputeShader>(ComputeResource);
                if (_compute == null)
                {
                    LoogaAtmosphereFogGlobals.SetVolumetricFogOff();
                    return false;
                }
            }

            gridPixelSize = Mathf.Max(1, gridPixelSize);
            var gridSize = new Vector3Int(Mathf.CeilToInt(width / (float)gridPixelSize),
                Mathf.CeilToInt(height / (float)gridPixelSize), Mathf.Max(1, gridSizeZ));
            if (!_states.TryGetValue(camera, out CameraState state))
            {
                state = new CameraState();
                _states.Add(camera, state);
            }

            if (state.Integrated == null || state.GridSize != gridSize) Allocate(state, gridSize);

            float far = Mathf.Max(fog.VolumetricFogDistance,
                Mathf.Max(camera.nearClipPlane, fog.VolumetricFogStartDistance) + NearOffset + 1f);
            Vector3 zParams = GetGridZParams(camera.nearClipPlane, fog.VolumetricFogStartDistance, far, gridSize.z);
            float fadeInverse = fog.VolumetricFogNearFadeInDistance > 0f ? 1f / fog.VolumetricFogNearFadeInDistance : 1e8f;
            var gridZParams = new Vector4(zParams.x, zParams.y, zParams.z, fadeInverse);
            var uvScale = new Vector4(gridSize.x * gridPixelSize / (float)width, gridSize.y * gridPixelSize / (float)height,
                0f, 0f);

            state.Frame++;
            int previous = state.Current;
            state.Current = 1 - state.Current;

            const float unit = LoogaAtmosphereMath.UnrealFogUnitToPerMeter;
            // Unreal: the height fog density means 2x the volumetric extinction (MatchHeightFogFactor 0.5).
            float extinctionFactor = 0.5f * fog.VolumetricFogExtinctionScale;
            Color albedo = fog.VolumetricFogAlbedo.linear;
            Color emissive = fog.VolumetricFogEmissive.linear;
            float g = Mathf.Clamp(fog.VolumetricFogScatteringDistribution, -0.99f, 0.99f);

            PassSettings settings = _pass.Settings;
            settings.Compute = _compute;
            settings.History = state.Scattering[previous];
            settings.Scattering = state.Scattering[state.Current];
            settings.Integrated = state.Integrated;
            settings.GridSize = gridSize;
            for (int corner = 0; corner < 4; corner++) settings.Corners[corner] = frustumCorners[corner];
            settings.Camera = new Vector4(camera.transform.position.x, camera.transform.position.y,
                camera.transform.position.z, camera.farClipPlane);
            settings.PrevViewProjection = state.HasHistory ? state.PrevViewProjection : viewProjection;
            settings.GridUvScale = uvScale;
            settings.GridZParams = gridZParams;
            Vector3 jitter = Halton(state.Frame);
            settings.Jitter = new Vector4(jitter.x, jitter.y, jitter.z, state.HasHistory ? HistoryWeight : 0f);
            for (int sample = 0; sample < SuperSampleCount; sample++)
            {
                Vector3 superJitter = Halton(state.Frame - (uint)sample);
                settings.SuperJitter[sample] = new Vector4(superJitter.x, superJitter.y, superJitter.z, 0f);
            }

            settings.HeightFog = new Vector4(fog.FogDensity * unit, fog.FogHeightFalloff * unit, fog.FogHeight,
                extinctionFactor);
            settings.HeightFog2 = new Vector4(fog.SecondFogDensity * unit, fog.SecondFogHeightFalloff * unit,
                fog.SecondFogHeight, 0f);
            settings.Albedo = new Vector4(albedo.r, albedo.g, albedo.b, g);
            settings.Emissive = new Vector4(emissive.r, emissive.g, emissive.b, 0f);
            settings.Sun = lighting.Sun;
            settings.SunDirection = lighting.SunDirection;
            settings.SkyR = lighting.SkyR;
            settings.SkyG = lighting.SkyG;
            settings.SkyB = lighting.SkyB;
            settings.LocalFogVolumes = localFogVolumes.Buffer;
            settings.LocalFogVolumeParams = localFogVolumes.Params;

            state.PrevViewProjection = viewProjection;
            state.HasHistory = true;

            LoogaAtmosphereFogGlobals.SetVolumetricFog(state.Integrated, fog.VolumetricFogStartDistance, far, gridSize,
                gridZParams, uvScale, camera.transform.forward);
            return true;
        }

        public void Dispose()
        {
            foreach (CameraState state in _states.Values) state.Release();
            _states.Clear();
            LoogaAtmosphereFogGlobals.SetVolumetricFogOff();
        }

        /// <summary>
        /// Unreal CalculateGridZParams: B, O, S of slice = log2(depth B + O) S. Slice 0 is 9.5 cm after the near plane
        /// (or the start distance), the last slice is at the far distance.
        /// </summary>
        internal static Vector3 GetGridZParams(float nearPlane, float startDistance, float far, int gridSizeZ)
        {
            double near = System.Math.Max(nearPlane, startDistance) + NearOffset;
            double o = (far - near * System.Math.Pow(2.0, gridSizeZ / (double)DepthDistributionScale)) / (far - near);
            double b = (1.0 - o) / near;
            return new Vector3((float)b, (float)o, DepthDistributionScale);
        }

        /// <summary>
        /// Unreal VolumetricFogTemporalRandom: Halton (2, 3, 5) of the frame number.
        /// </summary>
        internal static Vector3 Halton(uint frame)
        {
            int index = (int)(frame & 1023u);
            return new Vector3(Halton(index, 2), Halton(index, 3), Halton(index, 5));
        }

        private static float Halton(int index, int radix)
        {
            float result = 0f;
            float inverse = 1f / radix;
            float fraction = inverse;
            while (index > 0)
            {
                result += index % radix * fraction;
                index /= radix;
                fraction *= inverse;
            }

            return result;
        }

        private static void Allocate(CameraState state, Vector3Int gridSize)
        {
            state.Release();
            state.GridSize = gridSize;
            state.Scattering[0] = AllocateVolume(gridSize, "Looga Volumetric Fog Scattering A");
            state.Scattering[1] = AllocateVolume(gridSize, "Looga Volumetric Fog Scattering B");
            state.Integrated = AllocateVolume(gridSize, "Looga Volumetric Fog Integrated");
        }

        private static RTHandle AllocateVolume(Vector3Int size, string volumeName)
        {
            return RTHandles.Alloc(size.x, size.y, GraphicsFormat.R16G16B16A16_SFloat, slices: size.z,
                filterMode: FilterMode.Bilinear, wrapMode: TextureWrapMode.Clamp, dimension: TextureDimension.Tex3D,
                enableRandomWrite: true, name: volumeName);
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

        /// <summary>
        /// The values of one camera's dispatch.
        /// </summary>
        internal sealed class PassSettings
        {
            public ComputeShader Compute;
            public RTHandle History;
            public RTHandle Scattering;
            public RTHandle Integrated;
            public Vector3Int GridSize;
            public readonly Vector4[] Corners = new Vector4[4];
            public Vector4 Camera;
            public Matrix4x4 PrevViewProjection;
            public Vector4 GridUvScale;
            public Vector4 GridZParams;
            public Vector4 Jitter;
            public readonly Vector4[] SuperJitter = new Vector4[SuperSampleCount];
            public Vector4 HeightFog;
            public Vector4 HeightFog2;
            public Vector4 Albedo;
            public Vector4 Emissive;
            public Vector4 Sun;
            public Vector3 SunDirection;
            public Vector4 SkyR;
            public Vector4 SkyG;
            public Vector4 SkyB;
            public GraphicsBuffer LocalFogVolumes;
            public Vector4 LocalFogVolumeParams;
        }

        /// <summary>
        /// Light scattering and final integration of one camera, just before the fog pass that reads the result. The
        /// main light shadow keywords then have their transparent state, so the 3D shadow lookups use the cascades or
        /// the Looga Shadows pages.
        /// </summary>
        internal sealed class VolumetricFogPass : ScriptableRenderPass
        {
            public readonly PassSettings Settings = new PassSettings();
            private BaseRenderFunc<PassData, ComputeGraphContext> _renderFunc;

            private sealed class PassData
            {
                public PassSettings settings;
                public TextureHandle history;
                public TextureHandle scattering;
                public TextureHandle integrated;
                public int lightScatteringKernel;
                public int finalIntegrationKernel;
            }

            public VolumetricFogPass()
            {
                renderPassEvent = LoogaAtmosphereRendererFeature.FogPassEvent;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                ComputeShader compute = Settings.Compute;
                if (compute == null || Settings.Integrated == null) return;

                using IComputeRenderGraphBuilder builder =
                    renderGraph.AddComputePass("Looga Volumetric Fog", out PassData passData);
                passData.settings = Settings;
                passData.history = renderGraph.ImportTexture(Settings.History);
                passData.scattering = renderGraph.ImportTexture(Settings.Scattering);
                passData.integrated = renderGraph.ImportTexture(Settings.Integrated);
                passData.lightScatteringKernel = compute.FindKernel("LightScattering");
                passData.finalIntegrationKernel = compute.FindKernel("FinalIntegration");
                builder.UseTexture(passData.history, AccessFlags.Read);
                builder.UseTexture(passData.scattering, AccessFlags.ReadWrite);
                builder.UseTexture(passData.integrated, AccessFlags.Write);
                // The sun shadow reads the shadow maps and the Looga Shadows pages as globals.
                builder.UseAllGlobalTextures(true);
                // The fog pass and transparent shaders read the result as a global: keep the pass.
                builder.AllowPassCulling(false);
                builder.SetRenderFunc(_renderFunc ??= (PassData data, ComputeGraphContext context) => Execute(data, context.cmd));
            }

            private static void Execute(PassData data, ComputeCommandBuffer cmd)
            {
                PassSettings settings = data.settings;
                ComputeShader compute = settings.Compute;
                cmd.SetComputeVectorParam(compute, Corner0Id, settings.Corners[0]);
                cmd.SetComputeVectorParam(compute, Corner1Id, settings.Corners[1]);
                cmd.SetComputeVectorParam(compute, Corner2Id, settings.Corners[2]);
                cmd.SetComputeVectorParam(compute, Corner3Id, settings.Corners[3]);
                cmd.SetComputeVectorParam(compute, CameraId, settings.Camera);
                cmd.SetComputeMatrixParam(compute, PrevViewProjectionId, settings.PrevViewProjection);
                Vector3Int size = settings.GridSize;
                cmd.SetComputeVectorParam(compute, GridSizeId, new Vector4(size.x, size.y, size.z, 1f / size.z));
                cmd.SetComputeVectorParam(compute, GridUvScaleId, settings.GridUvScale);
                cmd.SetComputeVectorParam(compute, GridZParamsId, settings.GridZParams);
                cmd.SetComputeVectorParam(compute, JitterId, settings.Jitter);
                cmd.SetComputeVectorArrayParam(compute, SuperJitterId, settings.SuperJitter);
                cmd.SetComputeVectorParam(compute, HeightFogId, settings.HeightFog);
                cmd.SetComputeVectorParam(compute, HeightFog2Id, settings.HeightFog2);
                cmd.SetComputeVectorParam(compute, AlbedoId, settings.Albedo);
                cmd.SetComputeVectorParam(compute, EmissiveId, settings.Emissive);
                cmd.SetComputeVectorParam(compute, SunId, settings.Sun);
                cmd.SetComputeVectorParam(compute, SunDirectionId, settings.SunDirection);
                cmd.SetComputeVectorParam(compute, SkyRId, settings.SkyR);
                cmd.SetComputeVectorParam(compute, SkyGId, settings.SkyG);
                cmd.SetComputeVectorParam(compute, SkyBId, settings.SkyB);

                int kernel = data.lightScatteringKernel;
                cmd.SetComputeVectorParam(compute, LoogaLocalFogVolumeRenderer.ParamsId, settings.LocalFogVolumeParams);
                cmd.SetComputeBufferParam(compute, kernel, LoogaLocalFogVolumeRenderer.VolumesId, settings.LocalFogVolumes);
                cmd.SetComputeTextureParam(compute, kernel, HistoryId, data.history);
                cmd.SetComputeTextureParam(compute, kernel, LightScatteringOutputId, data.scattering);
                cmd.DispatchCompute(compute, kernel, (size.x + 3) / 4, (size.y + 3) / 4, (size.z + 3) / 4);

                kernel = data.finalIntegrationKernel;
                cmd.SetComputeTextureParam(compute, kernel, LightScatteringId, data.scattering);
                cmd.SetComputeTextureParam(compute, kernel, IntegratedOutputId, data.integrated);
                cmd.DispatchCompute(compute, kernel, (size.x + 7) / 8, (size.y + 7) / 8, 1);
            }
        }
    }
}
