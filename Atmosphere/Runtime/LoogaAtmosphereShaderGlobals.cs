using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// Shader property names of the sky atmosphere (LoogaAtmosphereCommon.hlsl) and the code that sets them.
    /// The same values go to the global shader state and to the LUT compute shader.
    /// </summary>
    public static class LoogaAtmosphereShaderGlobals
    {
        public static readonly int RadiiId = Shader.PropertyToID("_LoogaAtmosphereRadii");
        public static readonly int RayleighId = Shader.PropertyToID("_LoogaAtmosphereRayleigh");
        public static readonly int MieScatteringId = Shader.PropertyToID("_LoogaAtmosphereMieScattering");
        public static readonly int MieExtinctionId = Shader.PropertyToID("_LoogaAtmosphereMieExtinction");
        public static readonly int AbsorptionId = Shader.PropertyToID("_LoogaAtmosphereAbsorption");
        public static readonly int AbsorptionTentId = Shader.PropertyToID("_LoogaAtmosphereAbsorptionTent");
        public static readonly int GroundAlbedoId = Shader.PropertyToID("_LoogaAtmosphereGroundAlbedo");
        public static readonly int SunDirectionId = Shader.PropertyToID("_LoogaAtmosphereSunDirection");
        public static readonly int SunIlluminanceId = Shader.PropertyToID("_LoogaAtmosphereSunIlluminance");
        public static readonly int SkyLuminanceFactorId = Shader.PropertyToID("_LoogaAtmosphereSkyLuminanceFactor");
        public static readonly int SamplingId = Shader.PropertyToID("_LoogaAtmosphereSampling");
        public static readonly int SamplingDistanceId = Shader.PropertyToID("_LoogaAtmosphereSamplingDistance");
        public static readonly int LutSizesId = Shader.PropertyToID("_LoogaAtmosphereLutSizes");
        public static readonly int TransmittanceLutId = Shader.PropertyToID("_LoogaAtmosphereTransmittanceLut");
        public static readonly int MultipleScatteringLutId = Shader.PropertyToID("_LoogaAtmosphereMultiScatteringLut");
        public static readonly int SkyViewLutId = Shader.PropertyToID("_LoogaAtmosphereSkyViewLut");
        public static readonly int OutputId = Shader.PropertyToID("_LoogaAtmosphereOutput");
        public static readonly int OutputParamsId = Shader.PropertyToID("_LoogaAtmosphereOutputParams");
        public static readonly int CloudShapeId = Shader.PropertyToID("_LoogaCloudLayerShape");
        public static readonly int CloudDetailId = Shader.PropertyToID("_LoogaCloudLayerDetail");
        public static readonly int CloudLightingId = Shader.PropertyToID("_LoogaCloudLayerLighting");
        public static readonly int CloudLighting2Id = Shader.PropertyToID("_LoogaCloudLayerLighting2");
        public static readonly int CloudTintId = Shader.PropertyToID("_LoogaCloudLayerTint");
        public static readonly int CloudOffsetId = Shader.PropertyToID("_LoogaCloudLayerOffset");
        public static readonly int CloudMapId = Shader.PropertyToID("_LoogaCloudLayerMap");
        public static readonly int CloudMapOutputId = Shader.PropertyToID("_LoogaCloudMapOutput");
        public static readonly int CloudMapParamsId = Shader.PropertyToID("_LoogaCloudMapParams");

        private static readonly int[] VectorIds =
        {
            RadiiId, RayleighId, MieScatteringId, MieExtinctionId, AbsorptionId, AbsorptionTentId, GroundAlbedoId,
            SunDirectionId, SunIlluminanceId, SkyLuminanceFactorId, SamplingId, SamplingDistanceId, LutSizesId,
            CloudShapeId, CloudDetailId, CloudLightingId, CloudLighting2Id, CloudTintId, CloudOffsetId
        };

        // The last textures, for compute shaders that draw the sky (the sky light capture).
        private static Texture _transmittanceLut;
        private static Texture _multipleScatteringLut;
        private static Texture _skyViewLut;
        private static Texture _cloudMap;

        // The last values, in the order of VectorIds. The LUT compute shader gets the same values.
        private static readonly Vector4[] Values = new Vector4[VectorIds.Length];

        /// <summary>
        /// Sets the atmosphere coefficients and the quality settings.
        /// </summary>
        public static void Set(in LoogaAtmosphereParameters parameters, Vector3 skyLuminanceFactor)
        {
            Store(RadiiId, new Vector4(parameters.BottomRadius, parameters.TopRadius, parameters.GroundHeight, 0f));
            Store(RayleighId, ToVector4(parameters.RayleighScattering, parameters.RayleighDensityExpScale));
            Store(MieScatteringId, ToVector4(parameters.MieScattering, parameters.MieDensityExpScale));
            Store(MieExtinctionId, ToVector4(parameters.MieExtinction, parameters.MieAnisotropy));
            Store(AbsorptionId, ToVector4(parameters.Absorption, parameters.AbsorptionTipAltitude));
            Store(AbsorptionTentId, new Vector4(parameters.AbsorptionWidth, parameters.MultiScatteringFactor, 0f, 0f));
            Store(GroundAlbedoId, ToVector4(parameters.GroundAlbedo, 0f));
            Store(SkyLuminanceFactorId, ToVector4(skyLuminanceFactor, 0f));
            Store(SamplingId, new Vector4(parameters.TransmittanceSamples, parameters.MultipleScatteringSamples,
                parameters.SkySamplesMin, parameters.SkySamplesMax));
            Store(SamplingDistanceId, new Vector4(1f / parameters.SkyDistanceToMaxSamples, 0f, 0f, 0f));
            Store(LutSizesId, new Vector4(
                LoogaAtmosphereRendererFeature.TransmittanceLutWidth, LoogaAtmosphereRendererFeature.TransmittanceLutHeight,
                LoogaAtmosphereRendererFeature.SkyViewLutWidth, LoogaAtmosphereRendererFeature.SkyViewLutHeight));
        }

        /// <summary>
        /// Sets the sun direction, its illuminance at the top of the atmosphere and its disk.
        /// Without a Looga directional light, the Unity sun light is the sun and its intensity is the top value.
        /// </summary>
        public static void SetSun(LoogaDirectionalLight sun)
        {
            Vector3 direction = Vector3.up;
            Vector3 illuminance = Vector3.zero;
            float sourceAngle = 0.5357f;
            float diskScale = 1f;

            if (sun != null)
            {
                direction = sun.DirectionToSun;
                illuminance = sun.GetIlluminanceAtTop();
                sourceAngle = sun.SourceAngle;
                // The body in front covers a part of the disk. The rest of the disk stays as bright as before.
                diskScale = sun.SunDiskScale / Mathf.Max(LoogaSkyState.Current.SunVisibility, 1e-3f);
            }
            else if (RenderSettings.sun != null)
            {
                Light light = RenderSettings.sun;
                direction = -light.transform.forward;
                Color color = light.color.linear * light.intensity;
                if (light.useColorTemperature)
                {
                    color *= Mathf.CorrelatedColorTemperatureToRGB(light.colorTemperature);
                }

                illuminance = new Vector3(color.r, color.g, color.b);
            }

            SetSun(direction, illuminance, sourceAngle, diskScale);
        }

        /// <summary>
        /// Sets the sun from explicit values.
        /// </summary>
        /// <param name="directionToSun">World direction toward the sun.</param>
        /// <param name="illuminanceAtTop">Sun colour at the top of the atmosphere, in Unity light units.</param>
        /// <param name="sourceAngle">Angular diameter of the sun in degrees.</param>
        /// <param name="diskScale">Multiplier of the sun disk luminance.</param>
        public static void SetSun(Vector3 directionToSun, Vector3 illuminanceAtTop, float sourceAngle, float diskScale)
        {
            float cosRadius = Mathf.Cos(0.5f * sourceAngle * Mathf.Deg2Rad);
            Store(SunDirectionId, ToVector4(directionToSun.normalized, cosRadius));
            Store(SunIlluminanceId, ToVector4(illuminanceAtTop, diskScale));
        }

        /// <summary>
        /// Sets the cloud layer globals for one camera. A null layer or map turns the layer off.
        /// </summary>
        /// <param name="layer">The active cloud layer, or null.</param>
        /// <param name="map">The cloud map: the layer's own map or the generated map.</param>
        /// <param name="cameraPosition">World position of the camera, in m.</param>
        /// <param name="timeSeconds">Time for the wind offset, in s.</param>
        public static void SetCloudLayer(LoogaCloudLayer layer, Texture map, Vector3 cameraPosition, double timeSeconds)
        {
            if (layer == null || map == null)
            {
                Store(CloudLighting2Id, Vector4.zero);
                _cloudMap = null;
                return;
            }

            // Wrap the wind offset to one tile, so the offset keeps its precision. The map and the detail tile.
            float tile = layer.TileSize;
            Vector2 wind = layer.WindVelocity * (float)(timeSeconds % 86400.0);
            Vector2 offset = new Vector2(Mathf.Repeat(wind.x, tile), Mathf.Repeat(wind.y, tile));
            Vector2 camera = new Vector2(Mathf.Repeat(cameraPosition.x * 0.001f, tile),
                Mathf.Repeat(cameraPosition.z * 0.001f, tile));
            Color tint = layer.Tint.linear;

            _cloudMap = map;
            Shader.SetGlobalTexture(CloudMapId, map);
            Store(CloudShapeId, new Vector4(layer.Altitude, 1f / tile, layer.Coverage, layer.Softness));
            Store(CloudDetailId, new Vector4(layer.DetailStrength, layer.DetailScale, layer.Opacity, layer.HorizonFade));
            Store(CloudLightingId, new Vector4(layer.Thickness, layer.DensityPerKm, layer.LightingSteps, layer.Albedo));
            Store(CloudLighting2Id, new Vector4(layer.MultipleScattering, layer.ForwardScattering, 1f, map.width));
            Store(CloudTintId, new Vector4(tint.r, tint.g, tint.b, 0f));
            Store(CloudOffsetId, new Vector4(offset.x, offset.y, camera.x, camera.y));
        }

        /// <summary>
        /// Binds the LUTs as global textures for the sky shader and other readers.
        /// </summary>
        public static void SetLuts(RTHandle transmittance, RTHandle multipleScattering, RTHandle skyView)
        {
            _transmittanceLut = transmittance.rt;
            _multipleScatteringLut = multipleScattering.rt;
            _skyViewLut = skyView.rt;
            Shader.SetGlobalTexture(TransmittanceLutId, _transmittanceLut);
            Shader.SetGlobalTexture(MultipleScatteringLutId, _multipleScatteringLut);
            Shader.SetGlobalTexture(SkyViewLutId, _skyViewLut);
        }

        /// <summary>
        /// Binds the textures that the sky composite reads (LUTs and cloud map) to a compute kernel.
        /// </summary>
        public static void BindSkyTextures(CommandBuffer cmd, ComputeShader compute, int kernel)
        {
            cmd.SetComputeTextureParam(compute, kernel, TransmittanceLutId, _transmittanceLut != null ? _transmittanceLut : Texture2D.blackTexture);
            cmd.SetComputeTextureParam(compute, kernel, SkyViewLutId, _skyViewLut != null ? _skyViewLut : Texture2D.blackTexture);
            cmd.SetComputeTextureParam(compute, kernel, CloudMapId, _cloudMap != null ? _cloudMap : Texture2D.blackTexture);
        }

        /// <summary>
        /// Copies the last values to a compute shader.
        /// </summary>
        public static void SetComputeParameters(ComputeCommandBuffer cmd, ComputeShader compute)
        {
            for (int index = 0; index < VectorIds.Length; index++)
            {
                cmd.SetComputeVectorParam(compute, VectorIds[index], Values[index]);
            }
        }

        /// <summary>
        /// Copies the last values to a compute shader (tests and tools without a render graph).
        /// </summary>
        public static void SetComputeParameters(CommandBuffer cmd, ComputeShader compute)
        {
            for (int index = 0; index < VectorIds.Length; index++)
            {
                cmd.SetComputeVectorParam(compute, VectorIds[index], Values[index]);
            }
        }

        private static void Store(int id, Vector4 value)
        {
            int index = System.Array.IndexOf(VectorIds, id);
            Values[index] = value;
            Shader.SetGlobalVector(id, value);
        }

        private static Vector4 ToVector4(Vector3 value, float w)
        {
            return new Vector4(value.x, value.y, value.z, w);
        }
    }
}
