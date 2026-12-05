using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// Screen-space light shafts of the atmosphere sun (the Unreal Light Shafts method). The occlusion pass runs before
    /// the fog pass, which darkens the fog in-scattering with it. The bloom pass runs before post-processing and adds
    /// the radially blurred far brightness to the camera colour. Both work at half size with three radial blurs.
    /// </summary>
    internal sealed class LoogaLightShaftsRenderer
    {
        private const string ShaderResource = "Looga Light Shafts";
        // Unreal r.LightShaftDownSampleFactor, r.LightShaftBlurPasses, r.LightShaftFirstPassDistance.
        private const int DownsampleFactor = 2;
        private const int BlurPasses = 3;
        private const float FirstPassDistance = 0.1f;
        private const int SampleCount = 12;

        private const int DownsampleOcclusionPass = 0;
        private const int DownsampleBloomPass = 1;
        private const int BlurPass = 2;
        private const int FinishOcclusionPass = 3;
        private const int ApplyBloomPass = 4;

        private static readonly int ParamsId = Shader.PropertyToID("_LoogaLightShaftParams");
        private static readonly int TintId = Shader.PropertyToID("_LoogaLightShaftTint");
        private static readonly int SunId = Shader.PropertyToID("_LoogaLightShaftSun");
        private static readonly int AspectId = Shader.PropertyToID("_LoogaLightShaftAspect");
        private static readonly int BlurId = Shader.PropertyToID("_LoogaLightShaftBlur");
        private static readonly int UvMinMaxId = Shader.PropertyToID("_LoogaLightShaftUvMinMax");
        private static readonly int HazeId = Shader.PropertyToID("_LoogaLightShaftHaze");
        public static readonly int OcclusionId = Shader.PropertyToID("_LoogaLightShaftOcclusion");
        public static readonly int OcclusionParamsId = Shader.PropertyToID("_LoogaLightShaftOcclusionParams");

        private Material _material;
        private readonly ShaftPass _occlusionPass = new ShaftPass(true);
        private readonly ShaftPass _bloomPass = new ShaftPass(false);

        public ScriptableRenderPass OcclusionPass => _occlusionPass;
        public ScriptableRenderPass BloomPass => _bloomPass;

        /// <summary>
        /// Prepares the light shafts of one camera. Returns which passes render. The fog pass reads the occlusion as a
        /// global; without occlusion, the global turns it off.
        /// </summary>
        public void Setup(LoogaDirectionalLight sun, Camera camera, out bool occlusion, out bool bloom)
        {
            occlusion = false;
            bloom = false;
            Shader.SetGlobalVector(OcclusionParamsId, Vector4.zero);
            if (sun == null || !sun.isActiveAndEnabled || (!sun.LightShaftOcclusion && !sun.LightShaftBloom)) return;

            // Unreal: no light shafts when the sun is behind the camera.
            Vector3 directionToSun = sun.DirectionToSun;
            if (Vector3.Dot(directionToSun, camera.transform.forward) <= 0f) return;

            if (_material == null)
            {
                Shader shader = Resources.Load<Shader>(ShaderResource);
                if (shader == null) return;
                _material = CoreUtils.CreateEngineMaterial(shader);
            }

            Color tint = sun.BloomTint.linear;
            var values = new ShaftValues
            {
                Params = new Vector4(1f / sun.OcclusionDepthRange, sun.BloomScale, 1f, sun.OcclusionMaskDarkness),
                Tint = new Vector4(tint.r, tint.g, tint.b, sun.BloomThreshold),
                Sun = new Vector4(directionToSun.x, directionToSun.y, directionToSun.z, sun.BloomMaxBrightness),
                Haze = new Vector4(sun.BloomFollowsHaze ? 1f : 0f, 0f, 0f, 0f)
            };

            occlusion = sun.LightShaftOcclusion;
            bloom = sun.LightShaftBloom;
            if (occlusion) Shader.SetGlobalVector(OcclusionParamsId, new Vector4(1f, 0f, 0f, 0f));
            _occlusionPass.Setup(_material, values);
            _bloomPass.Setup(_material, values);
        }

        public void Dispose()
        {
            CoreUtils.Destroy(_material);
            _material = null;
            Shader.SetGlobalVector(OcclusionParamsId, Vector4.zero);
        }

        private struct ShaftValues
        {
            public Vector4 Params;
            public Vector4 Tint;
            public Vector4 Sun;
            public Vector4 Haze;
        }

        /// <summary>
        /// One light shaft technique: a half-size downsample, three radial blurs and the finish (occlusion: the mask
        /// for the fog pass; bloom: an additive blit into the camera colour).
        /// </summary>
        private sealed class ShaftPass : ScriptableRenderPass
        {
            private readonly bool _occlusion;
            private Material _material;
            private ShaftValues _values;

            private sealed class PassData
            {
                public Material material;
                public TextureHandle source;
                public int pass;
                public ShaftValues values;
                public Vector4 aspect;
                public Vector4 uvMinMax;
                public Vector4 blur;
            }

            public ShaftPass(bool occlusion)
            {
                _occlusion = occlusion;
                // The occlusion feeds the fog pass, at the same event and before it; the bloom adds before
                // post-processing, so the camera bloom also spreads it.
                renderPassEvent = occlusion
                    ? LoogaAtmosphereRendererFeature.FogPassEvent
                    : RenderPassEvent.BeforeRenderingPostProcessing;
                if (occlusion) ConfigureInput(ScriptableRenderPassInput.Depth);
            }

            public void Setup(Material material, ShaftValues values)
            {
                _material = material;
                _values = values;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                if (_material == null) return;

                UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                if (resourceData.isActiveTargetBackBuffer || !resourceData.cameraDepthTexture.IsValid()) return;

                TextureDesc cameraDesc = renderGraph.GetTextureDesc(resourceData.activeColorTexture);
                int width = Mathf.Max(1, cameraDesc.width / DownsampleFactor);
                int height = Mathf.Max(1, cameraDesc.height / DownsampleFactor);
                var aspect = new Vector4(1f, (float)width / height, 1f, (float)height / width);
                var uvMinMax = new Vector4(0.5f / width, 0.5f / height, 1f - 0.5f / width, 1f - 0.5f / height);
                TextureHandle a = CreateTarget(renderGraph, width, height, _occlusion ? "Looga Light Shaft Occlusion A" : "Looga Light Shaft Bloom A");
                TextureHandle b = CreateTarget(renderGraph, width, height, _occlusion ? "Looga Light Shaft Occlusion B" : "Looga Light Shaft Bloom B");

                TextureHandle source = _occlusion ? resourceData.cameraDepthTexture : resourceData.activeColorTexture;
                Draw(renderGraph, resourceData, source, a, _occlusion ? DownsampleOcclusionPass : DownsampleBloomPass,
                    aspect, uvMinMax, 0, "Looga Light Shafts Downsample");
                TextureHandle current = a;
                TextureHandle other = b;
                for (int blurPass = 0; blurPass < BlurPasses; blurPass++)
                {
                    Draw(renderGraph, resourceData, current, other, BlurPass, aspect, uvMinMax, blurPass,
                        "Looga Light Shafts Blur");
                    (current, other) = (other, current);
                }

                if (_occlusion)
                {
                    Draw(renderGraph, resourceData, current, other, FinishOcclusionPass, aspect, uvMinMax, 0,
                        "Looga Light Shafts Finish Occlusion", OcclusionId);
                    return;
                }

                Draw(renderGraph, resourceData, current, resourceData.activeColorTexture, ApplyBloomPass, aspect,
                    uvMinMax, 0, "Looga Light Shafts Apply Bloom");
            }

            private void Draw(RenderGraph renderGraph, UniversalResourceData resourceData, TextureHandle source,
                TextureHandle destination, int pass, Vector4 aspect, Vector4 uvMinMax, int blurPass, string passName,
                int globalId = 0)
            {
                using IRasterRenderGraphBuilder builder = renderGraph.AddRasterRenderPass(passName, out PassData passData);
                passData.material = _material;
                passData.source = source;
                passData.pass = pass;
                passData.values = _values;
                passData.aspect = aspect;
                passData.uvMinMax = uvMinMax;
                passData.blur = new Vector4(SampleCount, FirstPassDistance, blurPass, 0f);
                builder.UseTexture(source, AccessFlags.Read);
                if (resourceData.cameraDepthTexture.IsValid() && !source.Equals(resourceData.cameraDepthTexture))
                {
                    builder.UseTexture(resourceData.cameraDepthTexture, AccessFlags.Read);
                }

                builder.SetRenderAttachment(destination, 0, pass == ApplyBloomPass ? AccessFlags.ReadWrite : AccessFlags.Write);
                if (globalId != 0)
                {
                    // The fog pass reads the occlusion as a global texture.
                    builder.SetGlobalTextureAfterPass(destination, globalId);
                }

                builder.AllowPassCulling(false);
                builder.SetRenderFunc(static (PassData data, RasterGraphContext context) =>
                {
                    data.material.SetVector(ParamsId, data.values.Params);
                    data.material.SetVector(TintId, data.values.Tint);
                    data.material.SetVector(SunId, data.values.Sun);
                    data.material.SetVector(AspectId, data.aspect);
                    data.material.SetVector(BlurId, data.blur);
                    data.material.SetVector(UvMinMaxId, data.uvMinMax);
                    data.material.SetVector(HazeId, data.values.Haze);
                    Blitter.BlitTexture(context.cmd, data.source, new Vector4(1f, 1f, 0f, 0f), data.material, data.pass);
                });
            }

            private static TextureHandle CreateTarget(RenderGraph renderGraph, int width, int height, string name)
            {
                return renderGraph.CreateTexture(new TextureDesc(width, height)
                {
                    name = name,
                    format = GraphicsFormat.R16G16B16A16_SFloat,
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp,
                    clearBuffer = false
                });
            }
        }
    }
}
