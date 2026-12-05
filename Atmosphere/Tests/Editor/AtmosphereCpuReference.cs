using UnityEngine;

namespace LoogaSoft.Atmosphere.Tests
{
    /// <summary>
    /// CPU port of the LUT kernels in LoogaAtmosphereLuts.compute, for the LUT tests only.
    /// It integrates the transmittance and the multiple scattering directly instead of reading LUTs.
    /// </summary>
    internal static class AtmosphereCpuReference
    {
        #region Mappings
        public static void TransmittanceLutParams(in LoogaAtmosphereParameters parameters, Vector2 uv,
            out float viewHeight, out float viewZenithCos)
        {
            float bottom = parameters.BottomRadius;
            float top = parameters.TopRadius;
            float h = Mathf.Sqrt(Mathf.Max(0f, top * top - bottom * bottom));
            float rho = h * uv.y;
            viewHeight = Mathf.Sqrt(rho * rho + bottom * bottom);
            float dMin = top - viewHeight;
            float dMax = rho + h;
            float d = dMin + uv.x * (dMax - dMin);
            viewZenithCos = d == 0f ? 1f : (h * h - rho * rho - d * d) / (2f * viewHeight * d);
            viewZenithCos = Mathf.Clamp(viewZenithCos, -1f, 1f);
        }

        public static Vector3 SkyViewDirection(in LoogaAtmosphereParameters parameters, float viewHeight, Vector2 uv)
        {
            uv = new Vector2(
                FromSubUvToUnit(uv.x, LoogaAtmosphereRendererFeature.SkyViewLutWidth),
                FromSubUvToUnit(uv.y, LoogaAtmosphereRendererFeature.SkyViewLutHeight));
            GetHorizon(parameters, viewHeight, out float beta, out float zenithHorizonAngle);

            float viewZenithAngle;
            if (uv.y < 0.5f)
            {
                float coord = 1f - 2f * uv.y;
                coord = 1f - coord * coord;
                viewZenithAngle = zenithHorizonAngle * coord;
            }
            else
            {
                float coord = uv.y * 2f - 1f;
                viewZenithAngle = zenithHorizonAngle + beta * coord * coord;
            }

            float longitude = uv.x * 2f * Mathf.PI;
            float sinZenith = Mathf.Sin(viewZenithAngle);
            return new Vector3(sinZenith * Mathf.Cos(longitude), Mathf.Cos(viewZenithAngle),
                sinZenith * Mathf.Sin(longitude));
        }

        public static Vector2 SkyViewUv(in LoogaAtmosphereParameters parameters, float viewHeight, Vector3 direction)
        {
            GetHorizon(parameters, viewHeight, out float beta, out float zenithHorizonAngle);
            float cosBeta = Mathf.Cos(beta);
            float viewZenithCos = Mathf.Clamp(direction.y, -1f, 1f);
            Vector2 uv;
            if (viewZenithCos >= -cosBeta)
            {
                float coord = 1f - Mathf.Acos(viewZenithCos) / zenithHorizonAngle;
                coord = 1f - Mathf.Sqrt(Mathf.Clamp01(coord));
                uv.y = coord * 0.5f;
            }
            else
            {
                float coord = (Mathf.Acos(viewZenithCos) - zenithHorizonAngle) / beta;
                uv.y = Mathf.Sqrt(Mathf.Clamp01(coord)) * 0.5f + 0.5f;
            }

            float longitude = Mathf.Atan2(direction.z, direction.x);
            longitude = longitude < 0f ? longitude + 2f * Mathf.PI : longitude;
            uv.x = longitude / (2f * Mathf.PI);
            return new Vector2(
                FromUnitToSubUv(uv.x, LoogaAtmosphereRendererFeature.SkyViewLutWidth),
                FromUnitToSubUv(uv.y, LoogaAtmosphereRendererFeature.SkyViewLutHeight));
        }

        private static void GetHorizon(in LoogaAtmosphereParameters parameters, float viewHeight, out float beta,
            out float zenithHorizonAngle)
        {
            float bottom = parameters.BottomRadius;
            float horizonDistance = Mathf.Sqrt(Mathf.Max(0f, viewHeight * viewHeight - bottom * bottom));
            beta = Mathf.Acos(horizonDistance / viewHeight);
            zenithHorizonAngle = Mathf.PI - beta;
        }

        private static float FromUnitToSubUv(float u, float resolution)
        {
            return (u + 0.5f / resolution) * (resolution / (resolution + 1f));
        }

        private static float FromSubUvToUnit(float u, float resolution)
        {
            return (u - 0.5f / resolution) * (resolution / (resolution - 1f));
        }
        #endregion

        #region Integration
        /// <summary>
        /// Second order isotropic scattering from two rays with a 5-term power series (MultipleScatteringLut kernel).
        /// </summary>
        public static Vector3 MultipleScattering(in LoogaAtmosphereParameters parameters, float viewHeight,
            float sunZenithCos)
        {
            Vector3 sun = new Vector3(Mathf.Sqrt(Mathf.Clamp01(1f - sunZenithCos * sunZenithCos)), sunZenithCos, 0f);
            Vector3 origin = new Vector3(0f, viewHeight, 0f);
            Vector3 up = Integrate(parameters, null, origin, Vector3.up, sun, parameters.MultipleScatteringSamples,
                true, false, 0f, out Vector3 upMulti, out _);
            Vector3 down = Integrate(parameters, null, origin, Vector3.down, sun, parameters.MultipleScatteringSamples,
                true, false, 0f, out Vector3 downMulti, out _);

            Vector3 inScattered = 0.5f * (up + down);
            Vector3 multi = 0.5f * (upMulti + downMulti);
            Vector3 m2 = Vector3.Scale(multi, multi);
            Vector3 series = Vector3.one + multi + m2 + Vector3.Scale(multi, m2) + Vector3.Scale(m2, m2);
            return Vector3.Scale(inScattered, series) * parameters.MultiScatteringFactor;
        }

        /// <summary>
        /// Sky luminance along a view ray (SkyViewLut kernel).
        /// </summary>
        public static Vector3 SkyLuminance(in LoogaAtmosphereParameters parameters, MultipleScatteringTable table,
            Vector3 origin, Vector3 direction, Vector3 sun)
        {
            return Integrate(parameters, table, origin, direction, sun, 0, false, true, 0f, out _, out _);
        }

        /// <summary>
        /// Aerial perspective luminance and transmittance along a view ray of limited length (AerialPerspectiveLut
        /// kernel, without the pi x sun illuminance scale).
        /// </summary>
        public static Vector3 AerialPerspective(in LoogaAtmosphereParameters parameters, MultipleScatteringTable table,
            Vector3 origin, Vector3 direction, Vector3 sun, int samples, float maxDistance, out Vector3 transmittance)
        {
            return Integrate(parameters, table, origin, direction, sun, samples, false, true, maxDistance, out _,
                out transmittance);
        }

        /// <summary>
        /// Sky luminance along a view ray with fixed samples and the isotropic phase (DistantSkyLight kernel).
        /// </summary>
        public static Vector3 IsotropicSkyLuminance(in LoogaAtmosphereParameters parameters,
            MultipleScatteringTable table, Vector3 origin, Vector3 direction, Vector3 sun, int samples)
        {
            return Integrate(parameters, table, origin, direction, sun, samples, false, false, 0f, out _, out _);
        }

        private static Vector3 Integrate(in LoogaAtmosphereParameters parameters, MultipleScatteringTable table,
            Vector3 origin, Vector3 direction, Vector3 sun, int fixedSamples, bool ground, bool realPhase,
            float maxDistance, out Vector3 multiScatteringAsOne, out Vector3 transmittance)
        {
            multiScatteringAsOne = Vector3.zero;
            transmittance = Vector3.one;
            float bottom = parameters.BottomRadius;
            float tBottom = LoogaAtmosphereMath.RaySphereNearest(origin, direction, bottom);
            float tTop = LoogaAtmosphereMath.RaySphereNearest(origin, direction, parameters.TopRadius);
            if (tTop < 0f) return Vector3.zero;

            float tMax = tBottom >= 0f ? tBottom : tTop;
            bool hitsGround = tBottom >= 0f;
            if (maxDistance > 0f && maxDistance < tMax)
            {
                tMax = maxDistance;
                hitsGround = false;
            }

            bool variable = fixedSamples <= 0;
            float sampleCount = fixedSamples;
            float sampleCountFloor = fixedSamples;
            float tMaxFloor = tMax;
            if (variable)
            {
                sampleCount = Mathf.Lerp(parameters.SkySamplesMin, parameters.SkySamplesMax,
                    Mathf.Clamp01(tMax / parameters.SkyDistanceToMaxSamples));
                sampleCountFloor = Mathf.Max(1f, Mathf.Floor(sampleCount));
                tMaxFloor = tMax * sampleCountFloor / sampleCount;
            }

            float cosTheta = Vector3.Dot(direction, sun);
            float uniformPhase = 1f / (4f * Mathf.PI);
            float phaseRayleigh = realPhase ? 3f / (16f * Mathf.PI) * (1f + cosTheta * cosTheta) : uniformPhase;
            float g = parameters.MieAnisotropy;
            float k = 1f + g * g - 2f * g * cosTheta;
            float phaseMie = realPhase ? (1f - g * g) / (4f * Mathf.PI * k * Mathf.Sqrt(k)) : uniformPhase;

            Vector3 luminance = Vector3.zero;
            Vector3 throughput = Vector3.one;
            for (float sampleIndex = 0f; sampleIndex < sampleCount; sampleIndex += 1f)
            {
                float t;
                float dt;
                if (variable)
                {
                    float t0 = sampleIndex / sampleCountFloor;
                    float t1 = (sampleIndex + 1f) / sampleCountFloor;
                    t0 = tMaxFloor * t0 * t0;
                    t1 = t1 > 1f ? tMax : tMaxFloor * t1 * t1;
                    t = t0 + (t1 - t0) * LoogaAtmosphereMath.SampleOffset;
                    dt = t1 - t0;
                }
                else
                {
                    dt = tMax / sampleCount;
                    t = tMax * (sampleIndex + LoogaAtmosphereMath.SampleOffset) / sampleCount;
                }

                Vector3 position = origin + t * direction;
                float radius = position.magnitude;
                LoogaAtmosphereMath.SampleMedium(parameters, radius - bottom, out Vector3 scatteringRayleigh,
                    out Vector3 scatteringMie, out Vector3 extinction);
                Vector3 scattering = scatteringRayleigh + scatteringMie;
                Vector3 stepTransmittance = Exp(-extinction * dt);
                Vector3 sunTransmittance = LoogaAtmosphereMath.GetTransmittance(parameters, position, sun,
                    parameters.TransmittanceSamples);
                Vector3 multiple = table != null ? table.Sample(radius, Vector3.Dot(position / radius, sun)) : Vector3.zero;

                Vector3 source = Vector3.Scale(sunTransmittance,
                    scatteringRayleigh * phaseRayleigh + scatteringMie * phaseMie) + Vector3.Scale(multiple, scattering);
                multiScatteringAsOne += Vector3.Scale(throughput, scattering) * dt;
                luminance += Vector3.Scale(throughput, Divide(source - Vector3.Scale(source, stepTransmittance),
                    extinction));
                throughput = Vector3.Scale(throughput, stepTransmittance);
            }

            transmittance = throughput;
            if (ground && hitsGround)
            {
                Vector3 position = origin + tBottom * direction;
                Vector3 up = position.normalized;
                Vector3 lifted = position + up * LoogaAtmosphereMath.PlanetRadiusOffset;
                Vector3 sunTransmittance = LoogaAtmosphereMath.GetTransmittance(parameters, lifted, sun,
                    parameters.TransmittanceSamples);
                float nDotL = Mathf.Clamp01(Vector3.Dot(up, sun));
                luminance += Vector3.Scale(Vector3.Scale(sunTransmittance, throughput), parameters.GroundAlbedo) *
                    (nDotL / Mathf.PI);
            }

            return luminance;
        }

        private static Vector3 Exp(Vector3 value)
        {
            return new Vector3(Mathf.Exp(value.x), Mathf.Exp(value.y), Mathf.Exp(value.z));
        }

        private static Vector3 Divide(Vector3 value, Vector3 divisor)
        {
            return new Vector3(value.x / Mathf.Max(divisor.x, 1e-9f), value.y / Mathf.Max(divisor.y, 1e-9f),
                value.z / Mathf.Max(divisor.z, 1e-9f));
        }
        #endregion

        /// <summary>
        /// The multiple scattering LUT on the CPU (32 x 32, bilinear, no sub-UV mapping).
        /// </summary>
        internal sealed class MultipleScatteringTable
        {
            private readonly int _size;
            private readonly float _bottom;
            private readonly float _top;
            private readonly Vector3[] _values;

            public MultipleScatteringTable(in LoogaAtmosphereParameters parameters)
            {
                _size = LoogaAtmosphereRendererFeature.MultipleScatteringLutSize;
                _bottom = parameters.BottomRadius;
                _top = parameters.TopRadius;
                _values = new Vector3[_size * _size];
                for (int y = 0; y < _size; y++)
                {
                    float radius = _bottom + (y + 0.5f) / _size * (_top - _bottom);
                    for (int x = 0; x < _size; x++)
                    {
                        float sunZenithCos = (x + 0.5f) / _size * 2f - 1f;
                        _values[y * _size + x] = MultipleScattering(parameters, radius, sunZenithCos);
                    }
                }
            }

            public Vector3 Sample(float radius, float sunZenithCos)
            {
                float u = Mathf.Clamp01(sunZenithCos * 0.5f + 0.5f) * _size - 0.5f;
                float v = Mathf.Clamp01((radius - _bottom) / (_top - _bottom)) * _size - 0.5f;
                u = Mathf.Clamp(u, 0f, _size - 1f);
                v = Mathf.Clamp(v, 0f, _size - 1f);
                int x0 = Mathf.Min((int)u, _size - 2);
                int y0 = Mathf.Min((int)v, _size - 2);
                float fx = u - x0;
                float fy = v - y0;
                Vector3 bottom = Vector3.Lerp(_values[y0 * _size + x0], _values[y0 * _size + x0 + 1], fx);
                Vector3 top = Vector3.Lerp(_values[(y0 + 1) * _size + x0], _values[(y0 + 1) * _size + x0 + 1], fx);
                return Vector3.Lerp(bottom, top, fy);
            }
        }
    }
}
