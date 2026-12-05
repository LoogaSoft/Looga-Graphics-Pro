using UnityEngine;

namespace LoogaSoft.Atmosphere
{
    /// <summary>
    /// CPU version of the sky atmosphere model in LoogaAtmosphereCommon.hlsl.
    /// The directional light uses it for the sun transmittance. The tests use it as the reference for the LUTs.
    /// Distances are in km. The planet centre is the origin and +y is up.
    /// </summary>
    public static class LoogaAtmosphereMath
    {
        public const float PlanetRadiusOffset = 0.01f;
        public const float SampleOffset = 0.3f;
        public const int MaxSamples = 256;

        /// <summary>
        /// Converts an illuminance in lux to a Unity light intensity.
        /// A Unity value is then the luminance exposed at EV100 13, with the Unreal exposure formula 1 / (1.2 x 2^EV).
        /// </summary>
        public const float LuxToUnityIntensity = 1f / (Mathf.PI * 1.2f * 8192f);

        /// <summary>
        /// Converts a luminance in cd/m2 to a Unity colour value (the same EV100 13 exposure).
        /// </summary>
        public const float NitsToUnity = Mathf.PI * LuxToUnityIntensity;

        /// <summary>
        /// Converts an Unreal height fog density or falloff (x 1/1000 per cm) to per m.
        /// </summary>
        public const float UnrealFogUnitToPerMeter = 0.1f;

        #region Medium
        /// <summary>
        /// Returns the Rayleigh and Mie scattering and the total extinction at a height above the ground, per km.
        /// </summary>
        public static void SampleMedium(in LoogaAtmosphereParameters parameters, float height,
            out Vector3 scatteringRayleigh, out Vector3 scatteringMie, out Vector3 extinction)
        {
            height = Mathf.Max(height, 0f);
            float densityRayleigh = Mathf.Exp(parameters.RayleighDensityExpScale * height);
            float densityMie = Mathf.Exp(parameters.MieDensityExpScale * height);
            float densityOzone = Mathf.Clamp01(1f - Mathf.Abs(height - parameters.AbsorptionTipAltitude) /
                parameters.AbsorptionWidth);

            scatteringRayleigh = densityRayleigh * parameters.RayleighScattering;
            scatteringMie = densityMie * parameters.MieScattering;
            extinction = scatteringRayleigh + densityMie * parameters.MieExtinction +
                densityOzone * parameters.Absorption;
        }

        /// <summary>
        /// Returns the nearest non-negative hit distance of a ray with a sphere at the origin, or -1.
        /// </summary>
        public static float RaySphereNearest(Vector3 origin, Vector3 direction, float radius)
        {
            float b = Vector3.Dot(origin, direction);
            float c = Vector3.Dot(origin, origin) - radius * radius;
            float discriminant = b * b - c;
            if (discriminant < 0f) return -1f;

            float root = Mathf.Sqrt(discriminant);
            float t0 = -b - root;
            float t1 = -b + root;
            if (t0 < 0f && t1 < 0f) return -1f;
            if (t0 < 0f) return Mathf.Max(0f, t1);
            if (t1 < 0f) return Mathf.Max(0f, t0);
            return Mathf.Max(0f, Mathf.Min(t0, t1));
        }
        #endregion

        #region Height Fog
        /// <summary>
        /// Line integral of one exponential fog layer along a ray, divided by the ray length (Unreal method, base 2).
        /// </summary>
        public static float HeightFogLineIntegral(float falloff, float rayDirectionY, float rayOriginTerms)
        {
            float exponent = Mathf.Max(-127f, falloff * rayDirectionY);
            if (Mathf.Abs(exponent) > 1e-5f) return rayOriginTerms * (1f - Mathf.Pow(2f, -exponent)) / exponent;

            const float ln2 = 0.6931472f;
            return rayOriginTerms * (ln2 - 0.5f * ln2 * ln2 * exponent);
        }

        /// <summary>
        /// Transmittance of a two-layer height fog along a ray from the camera (no start distance, no limits).
        /// Densities and falloffs are per m. Heights are world heights in m.
        /// </summary>
        public static float GetHeightFogTransmittance(float density, float falloff, float fogHeight,
            float secondDensity, float secondFalloff, float secondFogHeight, float cameraHeight,
            Vector3 cameraToReceiver)
        {
            float origin = density * Mathf.Pow(2f, -Mathf.Clamp(falloff * (cameraHeight - fogHeight), -125f, 126f));
            float originSecond = secondDensity *
                Mathf.Pow(2f, -Mathf.Clamp(secondFalloff * (cameraHeight - secondFogHeight), -125f, 126f));
            float integral = (HeightFogLineIntegral(falloff, cameraToReceiver.y, origin) +
                HeightFogLineIntegral(secondFalloff, cameraToReceiver.y, originSecond)) * cameraToReceiver.magnitude;
            return Mathf.Clamp01(Mathf.Pow(2f, -integral));
        }
        #endregion

        #region Transmittance
        /// <summary>
        /// Returns the transmittance from a point to the top of the atmosphere. It is zero when the planet blocks
        /// the ray. The sample placement is the same as the transmittance LUT.
        /// </summary>
        public static Vector3 GetTransmittance(in LoogaAtmosphereParameters parameters, Vector3 origin,
            Vector3 direction, int sampleCount)
        {
            if (RaySphereNearest(origin, direction, parameters.BottomRadius) >= 0f) return Vector3.zero;

            Vector3 opticalDepth = GetOpticalDepth(parameters, origin, direction, sampleCount);
            return new Vector3(Mathf.Exp(-opticalDepth.x), Mathf.Exp(-opticalDepth.y), Mathf.Exp(-opticalDepth.z));
        }

        /// <summary>
        /// Returns the sun transmittance at ground level for a direction toward the sun.
        /// </summary>
        public static Vector3 GetTransmittanceAtGround(in LoogaAtmosphereParameters parameters,
            Vector3 directionToSun)
        {
            Vector3 origin = new Vector3(0f, parameters.BottomRadius + PlanetRadiusOffset, 0f);
            return GetTransmittance(parameters, origin, directionToSun.normalized, parameters.TransmittanceSamples);
        }

        /// <summary>
        /// Returns the optical depth from a point to the top of the atmosphere, with evenly spaced samples.
        /// </summary>
        public static Vector3 GetOpticalDepth(in LoogaAtmosphereParameters parameters, Vector3 origin,
            Vector3 direction, int sampleCount)
        {
            float tMax = RaySphereNearest(origin, direction, parameters.TopRadius);
            if (tMax <= 0f) return Vector3.zero;

            sampleCount = Mathf.Clamp(sampleCount, 1, MaxSamples);
            float dt = tMax / sampleCount;
            Vector3 opticalDepth = Vector3.zero;
            for (int sampleIndex = 0; sampleIndex < sampleCount; sampleIndex++)
            {
                float t = tMax * (sampleIndex + SampleOffset) / sampleCount;
                float height = (origin + t * direction).magnitude - parameters.BottomRadius;
                SampleMedium(parameters, height, out _, out _, out Vector3 extinction);
                opticalDepth += extinction * dt;
            }

            return opticalDepth;
        }
        #endregion
    }
}
