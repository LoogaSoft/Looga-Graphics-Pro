using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// The light that the volumetric fog and the local fog volumes scatter, in Unity light units.
    /// </summary>
    public struct LoogaVolumetricLighting
    {
        /// <summary>rgb = sun colour x pi x volumetric scattering intensity, a = 1 when the sun is on.</summary>
        public Vector4 Sun;
        /// <summary>World direction toward the sun.</summary>
        public Vector3 SunDirection;
        /// <summary>Order 1 SH of the ambient probe x the sky volumetric scattering intensity: xyz = L1, w = L0.</summary>
        public Vector4 SkyR;
        public Vector4 SkyG;
        public Vector4 SkyB;
    }

    /// <summary>
    /// Shader property names of the height fog and the aerial perspective (LoogaAtmosphereFog.hlsl) and the code that
    /// sets them for one camera. The values are the Unreal fog parameters in m and Unity light units.
    /// </summary>
    public static class LoogaAtmosphereFogGlobals
    {
        public static readonly int HeightFogParamsId = Shader.PropertyToID("_LoogaHeightFogParams");
        public static readonly int HeightFogParams2Id = Shader.PropertyToID("_LoogaHeightFogParams2");
        public static readonly int HeightFogParams3Id = Shader.PropertyToID("_LoogaHeightFogParams3");
        public static readonly int HeightFogColorId = Shader.PropertyToID("_LoogaHeightFogColor");
        public static readonly int HeightFogSkyScaleId = Shader.PropertyToID("_LoogaHeightFogSkyScale");
        public static readonly int HeightFogDirectionalId = Shader.PropertyToID("_LoogaHeightFogDirectional");
        public static readonly int HeightFogDirectionalStartId = Shader.PropertyToID("_LoogaHeightFogDirectionalStart");
        public static readonly int HeightFogCubemapParamsId = Shader.PropertyToID("_LoogaHeightFogCubemapParams");
        public static readonly int HeightFogCubemapParams2Id = Shader.PropertyToID("_LoogaHeightFogCubemapParams2");
        public static readonly int HeightFogSkyLightColorId = Shader.PropertyToID("_LoogaHeightFogSkyLightColor");
        public static readonly int HeightFogCubemapId = Shader.PropertyToID("_LoogaHeightFogCubemap");
        public static readonly int HeightFogNearCubemapId = Shader.PropertyToID("_LoogaHeightFogNearCubemap");
        public static readonly int HeightFogNearParamsId = Shader.PropertyToID("_LoogaHeightFogNearParams");
        // A wide blur: no horizon line and no cloud shapes, but still brighter toward the sun.
        private const float NearMip = 5f;
        public static readonly int AerialPerspectiveParamsId = Shader.PropertyToID("_LoogaAtmosphereAerialPerspectiveParams");
        public static readonly int AerialPerspectiveId = Shader.PropertyToID("_LoogaAtmosphereAerialPerspective");
        public static readonly int ViewProjectionId = Shader.PropertyToID("_LoogaAtmosphereViewProjection");
        public static readonly int DistantSkyLightId = Shader.PropertyToID("_LoogaAtmosphereDistantSkyLight");
        public static readonly int DistantSkyLightOutputId = Shader.PropertyToID("_LoogaAtmosphereDistantSkyLightOutput");
        public static readonly int VolumeOutputId = Shader.PropertyToID("_LoogaAtmosphereVolumeOutput");
        public static readonly int VolumeParamsId = Shader.PropertyToID("_LoogaAtmosphereVolumeParams");
        public static readonly int VolumeParams2Id = Shader.PropertyToID("_LoogaAtmosphereVolumeParams2");
        public static readonly int VolumetricFogId = Shader.PropertyToID("_LoogaVolumetricFog");
        public static readonly int VolumetricFogParamsId = Shader.PropertyToID("_LoogaVolumetricFogParams");
        public static readonly int VolumetricFogGridZId = Shader.PropertyToID("_LoogaVolumetricFogGridZ");
        public static readonly int VolumetricFogUvId = Shader.PropertyToID("_LoogaVolumetricFogUv");
        public static readonly int CameraForwardId = Shader.PropertyToID("_LoogaAtmosphereCameraForward");
        public static readonly int VolumetricSunId = Shader.PropertyToID("_LoogaAtmosphereVolumetricSun");
        public static readonly int VolumetricSunDirectionId = Shader.PropertyToID("_LoogaAtmosphereVolumetricSunDirection");
        public static readonly int SkyRId = Shader.PropertyToID("_LoogaAtmosphereSkyR");
        public static readonly int SkyGId = Shader.PropertyToID("_LoogaAtmosphereSkyG");
        public static readonly int SkyBId = Shader.PropertyToID("_LoogaAtmosphereSkyB");

        public static readonly int[] FrustumCornerIds =
        {
            Shader.PropertyToID("_LoogaAtmosphereFrustumCorner0"),
            Shader.PropertyToID("_LoogaAtmosphereFrustumCorner1"),
            Shader.PropertyToID("_LoogaAtmosphereFrustumCorner2"),
            Shader.PropertyToID("_LoogaAtmosphereFrustumCorner3")
        };

        // Unreal limits the observer height to 65536 cm above the fog, for the precision of the fog equation. That
        // fixed limit suits steep falloffs only: with a gentle falloff a high camera gets far too much fog. The limit
        // here also grows to the height at which the layer density is 2^-64, so the precision guard stays.
        private const float MaxObserverHeightDifference = 655.36f;
        private const float MaxObserverExponent = 64f;

        /// <summary>
        /// Sets the height fog for one camera. A null fog turns the fog off.
        /// </summary>
        /// <param name="fog">The active height fog, or null.</param>
        /// <param name="heightFogContribution">How much the sky and the sun light the fog (atmosphere setting).</param>
        /// <param name="sun">The atmosphere sun, or null.</param>
        /// <param name="skyLight">The active sky light, or null.</param>
        /// <param name="skyLightReflection">The captured sky light reflection, or null.</param>
        /// <param name="haze">The fog colour without the shapes of volumetric clouds, or null without such clouds.</param>
        /// <param name="cameraHeight">World height of the camera, in m.</param>
        public static void SetHeightFog(LoogaHeightFog fog, float heightFogContribution, LoogaDirectionalLight sun,
            LoogaSkyLight skyLight, Texture skyLightReflection, Texture haze, float cameraHeight)
        {
            if (fog == null)
            {
                Shader.SetGlobalVector(HeightFogParamsId, Vector4.zero);
                Shader.SetGlobalTexture(HeightFogCubemapId, ReflectionProbe.defaultTexture);
                Shader.SetGlobalTexture(HeightFogNearCubemapId, ReflectionProbe.defaultTexture);
                return;
            }

            const float unit = LoogaAtmosphereMath.UnrealFogUnitToPerMeter;
            float density = fog.FogDensity * unit;
            float falloff = fog.FogHeightFalloff * unit;
            float secondDensity = fog.SecondFogDensity * unit;
            float secondFalloff = fog.SecondFogHeightFalloff * unit;

            float maxObserverHeight = float.MaxValue;
            if (density > 0f)
            {
                maxObserverHeight = Mathf.Min(maxObserverHeight, fog.FogHeight + GetMaxObserverHeightDifference(falloff));
            }

            if (secondDensity > 0f)
            {
                maxObserverHeight = Mathf.Min(maxObserverHeight,
                    fog.SecondFogHeight + GetMaxObserverHeightDifference(secondFalloff));
            }

            float observerHeight = Mathf.Min(cameraHeight, maxObserverHeight);
            float collapsed = density * Mathf.Pow(2f, Mathf.Clamp(-falloff * (observerHeight - fog.FogHeight), -125f, 126f));
            float collapsedSecond = secondDensity *
                Mathf.Pow(2f, Mathf.Clamp(-secondFalloff * (observerHeight - fog.SecondFogHeight), -125f, 126f));

            Shader.SetGlobalVector(HeightFogParamsId, new Vector4(collapsed, falloff, 1f, fog.StartDistance));
            Shader.SetGlobalVector(HeightFogParams2Id,
                new Vector4(collapsedSecond, secondFalloff, secondDensity, fog.SecondFogHeight));
            Shader.SetGlobalVector(HeightFogParams3Id,
                new Vector4(density, fog.FogHeight, observerHeight, fog.FogCutoffDistance));

            // The cubemap replaces the fog luminance with its tint (Unreal). The luminance is in cd/m2.
            Cubemap cubemap = fog.InscatteringColorCubemap;
            Color fogColor = cubemap != null ? fog.InscatteringTextureTint.linear :
                fog.FogInscatteringLuminance.linear * LoogaAtmosphereMath.NitsToUnity;
            Shader.SetGlobalVector(HeightFogColorId, new Vector4(fogColor.r, fogColor.g, fogColor.b,
                1f - fog.FogMaxOpacity));
            Shader.SetGlobalVector(HeightFogSkyScaleId,
                ToVector4(fog.SkyAtmosphereAmbientContributionColorScale.linear * heightFogContribution));

            // Sun glow colour: the glow luminance scaled by the sun luminance, plus the sun light on the ground.
            Vector3 glow = Vector3.zero;
            bool glowOn = sun != null && sun.Light != null && sun.isActiveAndEnabled;
            if (glowOn)
            {
                Vector3 top = sun.GetIlluminanceAtTop();
                float sunLuminance = 0.2126f * top.x + 0.7152f * top.y + 0.0722f * top.z;
                Color glowLuminance = fog.DirectionalInscatteringLuminance.linear;
                Color ground = GetLightColor(sun.Light) * heightFogContribution;
                glow = new Vector3(glowLuminance.r * sunLuminance + ground.r, glowLuminance.g * sunLuminance + ground.g,
                    glowLuminance.b * sunLuminance + ground.b);
            }

            Shader.SetGlobalVector(HeightFogDirectionalId,
                new Vector4(glow.x, glow.y, glow.z, Mathf.Clamp(fog.DirectionalInscatteringExponent, 1e-6f, 1000f)));
            Shader.SetGlobalVector(HeightFogDirectionalStartId,
                new Vector4(Mathf.Max(0f, fog.DirectionalInscatteringStartDistance), glowOn ? 1f : 0f, 0f, 0f));

            SetCubemap(fog, skyLight, skyLightReflection, haze);
        }

        /// <summary>
        /// Computes and sets the light that the volumetric fog and the local fog volumes scatter: the sun with its
        /// volumetric scattering intensity (Unity light units: in-scattered radiance = pi x light value x phase) and
        /// the order 1 SH of the ambient probe that the renderers use (Unity coefficient order: 1 = y, 2 = z, 3 = x).
        /// </summary>
        public static LoogaVolumetricLighting SetVolumetricLighting(LoogaDirectionalLight sun, LoogaSkyLight skyLight)
        {
            var lighting = new LoogaVolumetricLighting { SunDirection = Vector3.up };
            Light light = sun != null && sun.isActiveAndEnabled ? sun.Light : RenderSettings.sun;
            if (light != null && light.isActiveAndEnabled)
            {
                Color color = GetLightColor(light);
                float intensity = Mathf.PI * (sun != null ? sun.VolumetricScatteringIntensity : 1f);
                lighting.Sun = new Vector4(color.r * intensity, color.g * intensity, color.b * intensity, 1f);
                lighting.SunDirection = -light.transform.forward;
            }

            SphericalHarmonicsL2 probe = RenderSettings.ambientProbe;
            float skyIntensity = skyLight != null ? skyLight.VolumetricScatteringIntensity : 1f;
            lighting.SkyR = new Vector4(probe[0, 3], probe[0, 1], probe[0, 2], probe[0, 0]) * skyIntensity;
            lighting.SkyG = new Vector4(probe[1, 3], probe[1, 1], probe[1, 2], probe[1, 0]) * skyIntensity;
            lighting.SkyB = new Vector4(probe[2, 3], probe[2, 1], probe[2, 2], probe[2, 0]) * skyIntensity;

            Shader.SetGlobalVector(VolumetricSunId, lighting.Sun);
            Shader.SetGlobalVector(VolumetricSunDirectionId, lighting.SunDirection);
            Shader.SetGlobalVector(SkyRId, lighting.SkyR);
            Shader.SetGlobalVector(SkyGId, lighting.SkyG);
            Shader.SetGlobalVector(SkyBId, lighting.SkyB);
            return lighting;
        }

        /// <summary>
        /// Turns the height fog and the aerial perspective off for every shader that reads them.
        /// </summary>
        public static void SetOff()
        {
            Shader.SetGlobalVector(HeightFogParamsId, Vector4.zero);
            Shader.SetGlobalVector(AerialPerspectiveParamsId, Vector4.zero);
            SetVolumetricFogOff();
            Shader.SetGlobalVector(LoogaLocalFogVolumeRenderer.ParamsId, Vector4.zero);
        }

        /// <summary>
        /// Sets the integrated volumetric fog of one camera for the fog pass and transparent shaders.
        /// </summary>
        /// <param name="integrated">The integrated froxel volume: rgb = in-scattered light, a = transmittance.</param>
        /// <param name="startDistance">Distance in m before which no volumetric fog applies.</param>
        /// <param name="maxDistance">View depth in m of the last slice. The height fog starts there.</param>
        /// <param name="gridSize">Froxel grid size.</param>
        /// <param name="gridZParams">B, O, S of slice = log2(depth B + O) S.</param>
        /// <param name="gridUvScale">Grid UV of the screen edge.</param>
        /// <param name="cameraForward">World direction of the camera.</param>
        public static void SetVolumetricFog(RTHandle integrated, float startDistance, float maxDistance,
            Vector3Int gridSize, Vector4 gridZParams, Vector4 gridUvScale, Vector3 cameraForward)
        {
            Shader.SetGlobalTexture(VolumetricFogId, integrated.rt);
            Shader.SetGlobalVector(VolumetricFogParamsId, new Vector4(1f, startDistance, maxDistance, 1f / gridSize.z));
            Shader.SetGlobalVector(VolumetricFogGridZId, new Vector4(gridZParams.x, gridZParams.y, gridZParams.z, 0f));
            Shader.SetGlobalVector(VolumetricFogUvId, new Vector4(1f / gridUvScale.x, 1f / gridUvScale.y, 0f, 0f));
            Shader.SetGlobalVector(CameraForwardId, cameraForward);
        }

        /// <summary>
        /// Turns the volumetric fog off for every shader that reads it.
        /// </summary>
        public static void SetVolumetricFogOff()
        {
            Shader.SetGlobalVector(VolumetricFogParamsId, Vector4.zero);
        }

        /// <summary>
        /// Sets the aerial perspective volume parameters for the shaders that read the volume.
        /// </summary>
        public static void SetAerialPerspective(bool on, int sliceCount, float sliceLengthKm, float startDepthKm,
            Matrix4x4 viewProjection)
        {
            Shader.SetGlobalVector(AerialPerspectiveParamsId,
                new Vector4(sliceCount, sliceLengthKm, startDepthKm, on ? 1f : 0f));
            Shader.SetGlobalMatrix(ViewProjectionId, viewProjection);
        }

        /// <summary>
        /// The mip of the sky light capture that gives the fog colour.
        /// </summary>
        internal static float GetSkyLightMip(LoogaHeightFog fog)
        {
            float roughness = fog.SkyLightCaptureInscatteringRoughness;
            // The fog shader reads whole mips.
            return Mathf.Round(roughness * (1.7f - 0.7f * roughness) * LoogaSkyLightCapture.SpecularLodSteps);
        }

        // Unreal: the sky light capture mode replaces the authored cubemap. The sky light mip uses the Unity mapping of
        // the sky light reflection, the authored cubemap fades to its last mip near the camera.
        private static void SetCubemap(LoogaHeightFog fog, LoogaSkyLight skyLight, Texture skyLightReflection, Texture haze)
        {
            float skyLightStrength = skyLight != null && skyLightReflection != null ?
                fog.SkyLightCaptureInscatteringStrength : 0f;
            Cubemap cubemap = skyLightStrength > 0f ? null : fog.InscatteringColorCubemap;

            Texture texture = skyLightStrength > 0f ? haze != null ? haze : skyLightReflection :
                cubemap != null ? cubemap : ReflectionProbe.defaultTexture;
            Shader.SetGlobalTexture(HeightFogCubemapId, texture);
            Shader.SetGlobalTexture(HeightFogNearCubemapId,
                skyLightStrength > 0f ? skyLightReflection : ReflectionProbe.defaultTexture);
            Shader.SetGlobalVector(HeightFogNearParamsId,
                new Vector4(1f / Mathf.Max(fog.SkyLightCaptureFullDistance, 1e-3f), NearMip, 0f, 0f));

            float range = Mathf.Max(fog.FullyDirectionalInscatteringColorDistance -
                fog.NonDirectionalInscatteringColorDistance, 1e-5f);
            float fadeScale = 1f / range;
            float lastMip = cubemap != null ? cubemap.mipmapCount - 1 : 0f;
            Shader.SetGlobalVector(HeightFogCubemapParamsId, new Vector4(cubemap != null ? 1f : 0f, fadeScale,
                -fog.NonDirectionalInscatteringColorDistance * fadeScale, lastMip));

            // The haze cube already holds the right blur.
            float skyLightMip = haze != null ? 0f : GetSkyLightMip(fog);
            float angle = fog.InscatteringColorCubemapAngle * Mathf.Deg2Rad;
            Shader.SetGlobalVector(HeightFogCubemapParams2Id,
                new Vector4(skyLightStrength, skyLightMip, Mathf.Sin(angle), Mathf.Cos(angle)));

            float intensity = skyLight != null ? skyLight.Intensity : 0f;
            Shader.SetGlobalVector(HeightFogSkyLightColorId, new Vector4(intensity, intensity, intensity, 0f));
        }

        private static float GetMaxObserverHeightDifference(float falloffPerMeter)
        {
            return Mathf.Max(MaxObserverHeightDifference, MaxObserverExponent / Mathf.Max(falloffPerMeter, 1e-6f));
        }

        private static Color GetLightColor(Light light)
        {
            Color color = light.color.linear * light.intensity;
            if (light.useColorTemperature)
            {
                color *= Mathf.CorrelatedColorTemperatureToRGB(light.colorTemperature);
            }

            return color;
        }

        private static Vector4 ToVector4(Color color)
        {
            return new Vector4(color.r, color.g, color.b, 0f);
        }
    }
}
