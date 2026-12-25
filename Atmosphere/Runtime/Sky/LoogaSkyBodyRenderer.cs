using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// Draws the sky bodies of the active <see cref="LoogaSky"/>: in the camera view right after the skybox, and into the
    /// sky light capture. Without bodies there is no pass.
    /// </summary>
    internal sealed class LoogaSkyBodyRenderer : IDisposable
    {
        private const string ShaderResource = "Looga Sky Body";
        private const int LookCount = 3;
        private const int QuadVertices = 6;
        // 64 segments, as LOOGA_SKY_ARC_SEGMENTS in the shader.
        private const int ArcVertices = 64 * QuadVertices;
        // A quad of 85 degrees is already 11 times as wide as its distance.
        private const float MaxExtent = 85f * Mathf.Deg2Rad;

        private static readonly int CenterId = Shader.PropertyToID("_LoogaSkyBodyCenter");
        private static readonly int AxisId = Shader.PropertyToID("_LoogaSkyBodyAxis");
        private static readonly int MeridianId = Shader.PropertyToID("_LoogaSkyBodyMeridian");
        private static readonly int LightId = Shader.PropertyToID("_LoogaSkyBodyLight");
        private static readonly int TintId = Shader.PropertyToID("_LoogaSkyBodyTint");
        private static readonly int RimId = Shader.PropertyToID("_LoogaSkyBodyRim");
        private static readonly int GlowId = Shader.PropertyToID("_LoogaSkyBodyGlow");
        private static readonly int RingId = Shader.PropertyToID("_LoogaSkyBodyRing");
        private static readonly int RingColorId = Shader.PropertyToID("_LoogaSkyBodyRingColor");
        private static readonly int ArcId = Shader.PropertyToID("_LoogaSkyBodyArc");
        private static readonly int ExtentId = Shader.PropertyToID("_LoogaSkyBodyExtent");
        private static readonly int CaptureId = Shader.PropertyToID("_LoogaSkyBodyCapture");
        private static readonly int SurfaceId = Shader.PropertyToID("_LoogaSkyBodySurface");
        private static readonly int RingTextureId = Shader.PropertyToID("_LoogaSkyBodyRingTexture");

        // Unity does not allow to create it in a constructor of a serialized object, so it comes with the material.
        private MaterialPropertyBlock _properties;
        private Material _material;
        private BodyPass _pass;

        /// <summary>Returns the pass of this frame, or null when there is nothing to draw.</summary>
        public ScriptableRenderPass Setup()
        {
            if (LoogaSkyState.Current.Bodies.Count == 0 || !EnsureMaterial()) return null;

            // URP copies the opaque colour after this event, so refraction in water shows the bodies.
            return _pass ??= new BodyPass(this) { renderPassEvent = RenderPassEvent.AfterRenderingSkybox };
        }

        /// <summary>Draws the bodies over the faces of the sky light capture.</summary>
        public void DrawCapture(CommandBuffer cmd, RenderTexture faces, float viewHeight)
        {
            IReadOnlyList<LoogaSkyBodyView> views = LoogaSkyState.Current.Bodies;
            if (views.Count == 0 || !EnsureMaterial()) return;

            for (int index = 0; index < views.Count; index++)
            {
                LoogaSkyBodyView view = views[index];
                if (!view.Body.lightsScene) continue;

                SetProperties(view);
                for (int face = 0; face < 6; face++)
                {
                    _properties.SetVector(CaptureId, new Vector4(face, faces.width, viewHeight, 0f));
                    cmd.SetRenderTarget(new RenderTargetIdentifier(faces, 0, CubemapFace.Unknown, face));
                    cmd.DrawProcedural(Matrix4x4.identity, _material, GetPass(view.Body) + LookCount,
                        MeshTopology.Triangles, 3, 1, _properties);
                }
            }
        }

        public void Dispose()
        {
            CoreUtils.Destroy(_material);
            _material = null;
            _pass = null;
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

        private static int GetPass(LoogaSkyBody body)
        {
            return (int)body.look - (int)LoogaSkyBodyLook.Planet;
        }

        private void SetProperties(in LoogaSkyBodyView view)
        {
            LoogaSkyBody body = view.Body;
            bool arc = body.look == LoogaSkyBodyLook.Arc;
            _properties.SetVector(CenterId, ToVector4(view.Direction, view.AngularRadius));
            _properties.SetVector(AxisId, ToVector4(view.Axis, body.limbDarkening));
            _properties.SetVector(MeridianId, ToVector4(view.Meridian, body.nightLight));
            _properties.SetVector(LightId, ToVector4(view.LightDirection, view.LightDirection == Vector3.zero ? 0f : 1f));
            _properties.SetVector(TintId, body.tint);
            _properties.SetVector(RimId, body.rimColor.linear * body.rimStrength);
            _properties.SetVector(GlowId, body.glow);
            bool ring = body.look == LoogaSkyBodyLook.Planet && body.ringOuter > body.ringInner;
            _properties.SetVector(RingId, new Vector4(body.ringInner, ring ? body.ringOuter : 0f, body.ringTexture != null ? 1f : 0f, 0f));
            _properties.SetVector(RingColorId, body.ringColor.linear);
            float arcWidth = 0.5f * body.arcWidth * Mathf.Deg2Rad;
            _properties.SetVector(ArcId, new Vector4(0.5f * body.arcLength * Mathf.Deg2Rad, arcWidth, 0f, 0f));
            _properties.SetTexture(SurfaceId, body.surface != null ? body.surface : Texture2D.whiteTexture);
            _properties.SetTexture(RingTextureId, body.ringTexture != null ? body.ringTexture : Texture2D.whiteTexture);

            float extent = arc ? Mathf.Max(arcWidth * 1.5f, 0.004f) : GetExtent(view.AngularRadius, ring ? body.ringOuter : 1f);
            if (body.look == LoogaSkyBodyLook.Flat) extent = Mathf.Min(extent * Mathf.Sqrt(2f), MaxExtent);
            _properties.SetVector(ExtentId, new Vector4(extent, 0f, 0f, 0f));
        }

        // Half angle that holds the disc or the ring, with a margin for the antialiased edge.
        private static float GetExtent(float angularRadius, float outerRadius)
        {
            float extent = Mathf.Asin(Mathf.Min(Mathf.Sin(angularRadius) * outerRadius, 0.996f));
            return Mathf.Min(extent * 1.01f + 0.001f, MaxExtent);
        }

        private static Vector4 ToVector4(Vector3 value, float w)
        {
            return new Vector4(value.x, value.y, value.z, w);
        }

        private sealed class BodyPass : ScriptableRenderPass
        {
            private readonly LoogaSkyBodyRenderer _owner;
            private readonly BaseRenderFunc<PassData, RasterGraphContext> _renderFunc;

            private sealed class PassData
            {
                public LoogaSkyBodyRenderer owner;
            }

            public BodyPass(LoogaSkyBodyRenderer owner)
            {
                _owner = owner;
                _renderFunc = (data, context) => data.owner.Draw(context.cmd);
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                UniversalResourceData resources = frameData.Get<UniversalResourceData>();
                if (!resources.activeColorTexture.IsValid() || !resources.activeDepthTexture.IsValid()) return;

                using IRasterRenderGraphBuilder builder =
                    renderGraph.AddRasterRenderPass("Looga Sky Bodies", out PassData passData);
                passData.owner = _owner;
                builder.SetRenderAttachment(resources.activeColorTexture, 0);
                builder.SetRenderAttachmentDepth(resources.activeDepthTexture, AccessFlags.Read);
                builder.SetRenderFunc(_renderFunc);
            }
        }

        private void Draw(RasterCommandBuffer cmd)
        {
            IReadOnlyList<LoogaSkyBodyView> views = LoogaSkyState.Current.Bodies;
            for (int index = 0; index < views.Count; index++)
            {
                LoogaSkyBodyView view = views[index];
                SetProperties(view);
                int vertexCount = view.Body.look == LoogaSkyBodyLook.Arc ? ArcVertices : QuadVertices;
                cmd.DrawProcedural(Matrix4x4.identity, _material, GetPass(view.Body), MeshTopology.Triangles, vertexCount, 1,
                    _properties);
            }
        }
    }
}
