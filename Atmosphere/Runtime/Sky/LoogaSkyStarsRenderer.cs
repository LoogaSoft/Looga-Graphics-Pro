using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// Draws the stars and the star band of the active <see cref="LoogaSky"/> right after the skybox. The sky bodies draw
    /// after them and cover them. When nothing is visible, there is no pass and no memory.
    /// </summary>
    internal sealed class LoogaSkyStarsRenderer : IDisposable
    {
        private const string ShaderResource = "Looga Sky Stars";
        private const string ComputeResource = "LoogaSkyStarBand";
        private const int BandSize = 256;
        private const int StarPass = 0;
        private const int BandPass = 1;
        private const int BandCapturePass = 2;
        private const int VerticesPerStar = 6;
        // A star that adds less than this part of the sky brightness is not visible.
        private const float VisibleContrast = 0.02f;
        // LOOGA_STAR_DAY_SCALE in the shader.
        private const float DayScale = 5f;
        // Night stars with less light than this (Unity light units) are not visible at any exposure that we use.
        private const float VisibleLight = 2e-5f;
        // Above this sine of the sun height the sky hides the night stars and the band.
        private const float DaySunHeight = 0.1f;

        private static readonly int StarsId = Shader.PropertyToID("_LoogaSkyStars");
        private static readonly int RotationId = Shader.PropertyToID("_LoogaSkyStarRotation");
        private static readonly int ParamsId = Shader.PropertyToID("_LoogaSkyStarParams");
        private static readonly int Params2Id = Shader.PropertyToID("_LoogaSkyStarParams2");
        private static readonly int BandId = Shader.PropertyToID("_LoogaSkyStarBand");
        private static readonly int BandOutputId = Shader.PropertyToID("_LoogaSkyStarBandOutput");
        private static readonly int BandParamsId = Shader.PropertyToID("_LoogaSkyStarBandParams");
        private static readonly int BandPoleId = Shader.PropertyToID("_LoogaSkyStarBandPole");
        private static readonly int CaptureId = Shader.PropertyToID("_LoogaSkyBodyCapture");

        private Material _material;
        private MaterialPropertyBlock _properties;
        private GraphicsBuffer _stars;
        private RenderTexture _band;
        private int _starSeed;
        private int _bandSeed;
        private int _drawnStars;
        private bool _drawBand;
        private StarPassObject _pass;

        /// <summary>Returns the pass of this frame, or null when no star is visible.</summary>
        public ScriptableRenderPass Setup()
        {
            LoogaSkyProfile profile = LoogaSky.Active != null ? LoogaSky.Active.Profile : null;
            if (profile == null || !UpdateVisibility(profile) || !EnsureMaterial())
            {
                ReleaseMemory();
                return null;
            }

            EnsureStars(profile);
            EnsureBand(profile);
            SetProperties(profile);
            return _pass ??= new StarPassObject(this) { renderPassEvent = RenderPassEvent.AfterRenderingSkybox };
        }

        /// <summary>Adds the star band to the faces of the sky light capture. Single stars give almost no light.</summary>
        public void DrawCapture(CommandBuffer cmd, RenderTexture faces, float viewHeight)
        {
            if (!_drawBand || _material == null) return;

            for (int face = 0; face < 6; face++)
            {
                _properties.SetVector(CaptureId, new Vector4(face, faces.width, viewHeight, 0f));
                cmd.SetRenderTarget(new RenderTargetIdentifier(faces, 0, CubemapFace.Unknown, face));
                cmd.DrawProcedural(Matrix4x4.identity, _material, BandCapturePass, MeshTopology.Triangles, 3, 1, _properties);
            }
        }

        public void Dispose()
        {
            ReleaseMemory();
            CoreUtils.Destroy(_material);
            _material = null;
            _pass = null;
        }

        // Finds what is visible at this moment. Returns false when nothing is.
        private bool UpdateVisibility(LoogaSkyProfile profile)
        {
            LoogaSkyStarSettings settings = LoogaSkyState.Current.Stars;
            float night = settings.brightness.Or(0f);
            float day = settings.daylightVisibility.Or(0f);
            bool isDay = LoogaDirectionalLight.ActiveSun != null &&
                LoogaDirectionalLight.ActiveSun.DirectionToSun.y > DaySunHeight;
            // By day the shader uses the square root of the brightness.
            float dayLimit = day > 0f ? VisibleContrast / (DayScale * day) : 1f;
            int dayStars = LoogaSkyStarField.GetCount(dayLimit * dayLimit, profile.StarCount);
            int nightStars = !isDay && night > 0f ? LoogaSkyStarField.GetCount(VisibleLight / night, profile.StarCount) : 0;
            _drawnStars = Mathf.Max(dayStars, nightStars);
            _drawBand = !isDay && settings.bandBrightness.Or(0f) > 0f;
            return _drawnStars > 0 || _drawBand;
        }

        private bool EnsureMaterial()
        {
            if (_material != null) return true;

            Shader shader = Resources.Load<Shader>(ShaderResource);
            if (shader == null) return false;

            _material = CoreUtils.CreateEngineMaterial(shader);
            _properties ??= new MaterialPropertyBlock();
            return true;
        }

        private void EnsureStars(LoogaSkyProfile profile)
        {
            if (_drawnStars == 0) return;
            if (_stars != null && _stars.count == profile.StarCount && _starSeed == profile.StarSeed) return;

            _stars?.Dispose();
            _stars = new GraphicsBuffer(GraphicsBuffer.Target.Structured, profile.StarCount, Marshal.SizeOf<LoogaSkyStar>())
            {
                name = "Looga Sky Stars"
            };
            _stars.SetData(LoogaSkyStarField.Create(profile.StarCount, profile.StarSeed));
            _starSeed = profile.StarSeed;
        }

        // The generated band is built once for each seed, outside the render graph.
        private void EnsureBand(LoogaSkyProfile profile)
        {
            if (!_drawBand || profile.StarBandTexture != null) return;
            if (_band != null && _band.IsCreated() && _bandSeed == profile.StarSeed) return;

            ComputeShader compute = Resources.Load<ComputeShader>(ComputeResource);
            if (compute == null) return;

            ReleaseBand();
            RenderTexture faces = CreateBandTexture(TextureDimension.Tex2DArray);
            _band = CreateBandTexture(TextureDimension.Cube);
            CommandBuffer cmd = CommandBufferPool.Get("Looga Sky Star Band");
            cmd.SetComputeTextureParam(compute, 0, BandOutputId, faces);
            cmd.SetComputeVectorParam(compute, BandParamsId, new Vector4(BandSize, (uint)profile.StarSeed % 1024u, 0f, 0f));
            cmd.SetComputeVectorParam(compute, BandPoleId, new Vector4(LoogaSkyStarField.BandPole.x,
                LoogaSkyStarField.BandPole.y, LoogaSkyStarField.BandPole.z, 0f));
            cmd.DispatchCompute(compute, 0, BandSize / 8, BandSize / 8, 6);
            for (int face = 0; face < 6; face++)
            {
                cmd.CopyTexture(faces, face, 0, _band, face, 0);
            }

            Graphics.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
            faces.Release();
            CoreUtils.Destroy(faces);
            _bandSeed = profile.StarSeed;
        }

        private static RenderTexture CreateBandTexture(TextureDimension dimension)
        {
            var texture = new RenderTexture(new RenderTextureDescriptor(BandSize, BandSize, GraphicsFormat.B10G11R11_UFloatPack32, 0)
            {
                dimension = dimension,
                volumeDepth = dimension == TextureDimension.Tex2DArray ? 6 : 1,
                enableRandomWrite = dimension == TextureDimension.Tex2DArray
            })
            {
                name = "Looga Sky Star Band",
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.HideAndDontSave
            };
            texture.Create();
            return texture;
        }

        private void SetProperties(LoogaSkyProfile profile)
        {
            LoogaSkyStarSettings settings = LoogaSkyState.Current.Stars;
            // The twinkle uses the clock of the wind. The wrap keeps its precision.
            float time = (float)(LoogaSky.MotionTime % 3600.0);
            _properties.SetMatrix(RotationId, LoogaSkyState.Current.StarRotation);
            _properties.SetVector(ParamsId, new Vector4(settings.brightness.Or(0f), settings.daylightVisibility.Or(0f),
                profile.StarSize * Mathf.Deg2Rad, settings.twinkle.Or(0f)));
            _properties.SetVector(Params2Id, new Vector4(settings.colorAmount.Or(0f), settings.bandBrightness.Or(0f), time, 0f));
            if (_stars != null) _properties.SetBuffer(StarsId, _stars);
            Texture band = profile.StarBandTexture != null ? profile.StarBandTexture : _band;
            if (band != null) _properties.SetTexture(BandId, band);
        }

        private void ReleaseMemory()
        {
            _stars?.Dispose();
            _stars = null;
            _drawnStars = 0;
            _drawBand = false;
            ReleaseBand();
        }

        private void ReleaseBand()
        {
            if (_band == null) return;

            _band.Release();
            CoreUtils.Destroy(_band);
            _band = null;
        }

        private void Draw(RasterCommandBuffer cmd)
        {
            if (_drawBand)
            {
                cmd.DrawProcedural(Matrix4x4.identity, _material, BandPass, MeshTopology.Triangles, 3, 1, _properties);
            }

            if (_drawnStars > 0)
            {
                cmd.DrawProcedural(Matrix4x4.identity, _material, StarPass, MeshTopology.Triangles,
                    _drawnStars * VerticesPerStar, 1, _properties);
            }
        }

        private sealed class StarPassObject : ScriptableRenderPass
        {
            private readonly LoogaSkyStarsRenderer _owner;
            private readonly BaseRenderFunc<PassData, RasterGraphContext> _renderFunc;

            private sealed class PassData
            {
                public LoogaSkyStarsRenderer owner;
            }

            public StarPassObject(LoogaSkyStarsRenderer owner)
            {
                _owner = owner;
                _renderFunc = (data, context) => data.owner.Draw(context.cmd);
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                UniversalResourceData resources = frameData.Get<UniversalResourceData>();
                if (!resources.activeColorTexture.IsValid() || !resources.activeDepthTexture.IsValid()) return;

                using IRasterRenderGraphBuilder builder =
                    renderGraph.AddRasterRenderPass("Looga Sky Stars", out PassData passData);
                passData.owner = _owner;
                builder.SetRenderAttachment(resources.activeColorTexture, 0);
                builder.SetRenderAttachmentDepth(resources.activeDepthTexture, AccessFlags.Read);
                builder.SetRenderFunc(_renderFunc);
            }
        }
    }
}
