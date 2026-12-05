#ifndef LOOGA_ATMOSPHERE_COMMON_INCLUDED
#define LOOGA_ATMOSPHERE_COMMON_INCLUDED

// Sky atmosphere model (Hillaire 2020, "A Scalable and Production Ready Sky and Atmosphere Rendering Technique").
// Distances are in km. The planet centre is the origin of atmosphere space and +y is up.
// Luminance values are for a sun illuminance of 1 at the top of the atmosphere.
// The C# reference is LoogaAtmosphereMath.cs. Change both files together.

#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Common.hlsl"

// x = bottom radius, y = top radius, z = world height of the planet surface in m, w = unused.
float4 _LoogaAtmosphereRadii;
// rgb = Rayleigh scattering per km, a = Rayleigh density exponent scale (-1 / scale height).
float4 _LoogaAtmosphereRayleigh;
// rgb = Mie scattering per km, a = Mie density exponent scale (-1 / scale height).
float4 _LoogaAtmosphereMieScattering;
// rgb = Mie extinction per km, a = Mie phase anisotropy g.
float4 _LoogaAtmosphereMieExtinction;
// rgb = ozone absorption per km, a = altitude of the absorption tent tip in km.
float4 _LoogaAtmosphereAbsorption;
// x = absorption tent half width in km, y = multiple scattering factor, z = unused, w = unused.
float4 _LoogaAtmosphereAbsorptionTent;
// rgb = ground albedo for the multiple scattering lookup.
float4 _LoogaAtmosphereGroundAlbedo;
// xyz = direction toward the sun, w = cosine of the sun angular radius.
float4 _LoogaAtmosphereSunDirection;
// rgb = sun illuminance at the top of the atmosphere in Unity light units, w = sun disk luminance scale.
float4 _LoogaAtmosphereSunIlluminance;
// rgb = sky luminance factor, a = unused.
float4 _LoogaAtmosphereSkyLuminanceFactor;
// x = transmittance samples, y = multiple scattering samples, z = sky minimum samples, w = sky maximum samples.
float4 _LoogaAtmosphereSampling;
// x = 1 / distance in km at which the sky uses the maximum samples, yzw = unused.
float4 _LoogaAtmosphereSamplingDistance;
// xy = transmittance LUT size, zw = sky view LUT size.
float4 _LoogaAtmosphereLutSizes;

TEXTURE2D(_LoogaAtmosphereTransmittanceLut);
TEXTURE2D(_LoogaAtmosphereMultiScatteringLut);
TEXTURE2D(_LoogaAtmosphereSkyViewLut);
SAMPLER(sampler_LoogaAtmosphere_linear_clamp);

#define LOOGA_ATMOSPHERE_PLANET_RADIUS_OFFSET 0.01
#define LOOGA_ATMOSPHERE_SAMPLE_OFFSET 0.3
// A hard limit on every ray march loop. The C# side clamps the sample counts to the same limit.
#define LOOGA_ATMOSPHERE_MAX_SAMPLES 256.0

#define LOOGA_ATMOSPHERE_BOTTOM _LoogaAtmosphereRadii.x
#define LOOGA_ATMOSPHERE_TOP _LoogaAtmosphereRadii.y

struct LoogaAtmosphereMedium
{
    float3 scatteringRayleigh;
    float3 scatteringMie;
    float3 extinction;
};

LoogaAtmosphereMedium SampleLoogaAtmosphereMedium(float height)
{
    height = max(height, 0.0);
    float densityRayleigh = exp(_LoogaAtmosphereRayleigh.a * height);
    float densityMie = exp(_LoogaAtmosphereMieScattering.a * height);
    float densityOzone = saturate(1.0 - abs(height - _LoogaAtmosphereAbsorption.a) / _LoogaAtmosphereAbsorptionTent.x);

    LoogaAtmosphereMedium medium;
    medium.scatteringRayleigh = densityRayleigh * _LoogaAtmosphereRayleigh.rgb;
    medium.scatteringMie = densityMie * _LoogaAtmosphereMieScattering.rgb;
    medium.extinction = medium.scatteringRayleigh + densityMie * _LoogaAtmosphereMieExtinction.rgb +
        densityOzone * _LoogaAtmosphereAbsorption.rgb;
    return medium;
}

// Returns the nearest non-negative hit distance of a ray with a sphere at the origin, or -1.
float LoogaRaySphereNearest(float3 origin, float3 direction, float radius)
{
    float b = dot(origin, direction);
    float c = dot(origin, origin) - radius * radius;
    float discriminant = b * b - c;
    if (discriminant < 0.0) return -1.0;

    float root = sqrt(discriminant);
    float t0 = -b - root;
    float t1 = -b + root;
    if (t0 < 0.0 && t1 < 0.0) return -1.0;
    if (t0 < 0.0) return max(0.0, t1);
    if (t1 < 0.0) return max(0.0, t0);
    return max(0.0, min(t0, t1));
}

float PhaseLoogaRayleigh(float cosTheta)
{
    return 3.0 / (16.0 * PI) * (1.0 + cosTheta * cosTheta);
}

float PhaseLoogaHenyeyGreenstein(float cosTheta, float g)
{
    float k = 1.0 + g * g - 2.0 * g * cosTheta;
    return (1.0 - g * g) / (4.0 * PI * k * sqrt(k));
}

float LoogaFromUnitToSubUv(float u, float resolution)
{
    return (u + 0.5 / resolution) * (resolution / (resolution + 1.0));
}

float LoogaFromSubUvToUnit(float u, float resolution)
{
    return (u - 0.5 / resolution) * (resolution / (resolution - 1.0));
}

// Transmittance LUT: Bruneton 2017 mapping of (height, view zenith cosine).
float2 LoogaTransmittanceLutUv(float viewHeight, float viewZenithCos)
{
    float h = sqrt(max(0.0, LOOGA_ATMOSPHERE_TOP * LOOGA_ATMOSPHERE_TOP - LOOGA_ATMOSPHERE_BOTTOM * LOOGA_ATMOSPHERE_BOTTOM));
    float rho = sqrt(max(0.0, viewHeight * viewHeight - LOOGA_ATMOSPHERE_BOTTOM * LOOGA_ATMOSPHERE_BOTTOM));
    float discriminant = viewHeight * viewHeight * (viewZenithCos * viewZenithCos - 1.0) +
        LOOGA_ATMOSPHERE_TOP * LOOGA_ATMOSPHERE_TOP;
    float d = max(0.0, -viewHeight * viewZenithCos + sqrt(max(0.0, discriminant)));
    float dMin = LOOGA_ATMOSPHERE_TOP - viewHeight;
    float dMax = rho + h;
    return float2((d - dMin) / (dMax - dMin), rho / h);
}

void LoogaTransmittanceLutParams(float2 uv, out float viewHeight, out float viewZenithCos)
{
    float h = sqrt(max(0.0, LOOGA_ATMOSPHERE_TOP * LOOGA_ATMOSPHERE_TOP - LOOGA_ATMOSPHERE_BOTTOM * LOOGA_ATMOSPHERE_BOTTOM));
    float rho = h * uv.y;
    viewHeight = sqrt(rho * rho + LOOGA_ATMOSPHERE_BOTTOM * LOOGA_ATMOSPHERE_BOTTOM);
    float dMin = LOOGA_ATMOSPHERE_TOP - viewHeight;
    float dMax = rho + h;
    float d = dMin + uv.x * (dMax - dMin);
    viewZenithCos = d == 0.0 ? 1.0 : (h * h - rho * rho - d * d) / (2.0 * viewHeight * d);
    viewZenithCos = clamp(viewZenithCos, -1.0, 1.0);
}

float3 SampleLoogaAtmosphereTransmittance(float viewHeight, float viewZenithCos)
{
    float2 uv = LoogaTransmittanceLutUv(viewHeight, viewZenithCos);
    return SAMPLE_TEXTURE2D_LOD(_LoogaAtmosphereTransmittanceLut, sampler_LoogaAtmosphere_linear_clamp, uv, 0).rgb;
}

// Multiple scattering LUT: x = sun zenith cosine, y = height. No sub-UV mapping (as the reference method).
float3 SampleLoogaAtmosphereMultipleScattering(float viewHeight, float sunZenithCos)
{
    float2 uv = saturate(float2(
        sunZenithCos * 0.5 + 0.5,
        (viewHeight - LOOGA_ATMOSPHERE_BOTTOM) / (LOOGA_ATMOSPHERE_TOP - LOOGA_ATMOSPHERE_BOTTOM)));
    return SAMPLE_TEXTURE2D_LOD(_LoogaAtmosphereMultiScatteringLut, sampler_LoogaAtmosphere_linear_clamp, uv, 0).rgb;
}

// Sky view LUT: x = longitude around the up axis (0 to 2 pi from +x toward +z), y = view zenith angle with more
// rows near the horizon. The planet centre is straight below the camera.
float2 LoogaSkyViewLutUv(float viewHeight, float3 viewDirection)
{
    float horizonDistance = sqrt(max(0.0, viewHeight * viewHeight - LOOGA_ATMOSPHERE_BOTTOM * LOOGA_ATMOSPHERE_BOTTOM));
    float cosBeta = horizonDistance / viewHeight;
    float beta = acos(cosBeta);
    float zenithHorizonAngle = PI - beta;
    float viewZenithCos = clamp(viewDirection.y, -1.0, 1.0);
    bool intersectGround = viewZenithCos < -cosBeta;

    float2 uv;
    if (!intersectGround)
    {
        float coord = acos(viewZenithCos) / zenithHorizonAngle;
        coord = 1.0 - coord;
        coord = sqrt(saturate(coord));
        coord = 1.0 - coord;
        uv.y = coord * 0.5;
    }
    else
    {
        float coord = (acos(viewZenithCos) - zenithHorizonAngle) / beta;
        coord = sqrt(saturate(coord));
        uv.y = coord * 0.5 + 0.5;
    }

    // Straight up or down has no longitude. A tiny x keeps atan2 away from 0 / 0.
    bool vertical = abs(viewDirection.x) < 1e-7 && abs(viewDirection.z) < 1e-7;
    float longitude = atan2(viewDirection.z, vertical ? 1.0 : viewDirection.x);
    longitude = longitude < 0.0 ? longitude + 2.0 * PI : longitude;
    uv.x = longitude / (2.0 * PI);
    return float2(
        LoogaFromUnitToSubUv(uv.x, _LoogaAtmosphereLutSizes.z),
        LoogaFromUnitToSubUv(uv.y, _LoogaAtmosphereLutSizes.w));
}

float3 LoogaSkyViewLutDirection(float viewHeight, float2 uv)
{
    uv = float2(
        LoogaFromSubUvToUnit(uv.x, _LoogaAtmosphereLutSizes.z),
        LoogaFromSubUvToUnit(uv.y, _LoogaAtmosphereLutSizes.w));

    float horizonDistance = sqrt(max(0.0, viewHeight * viewHeight - LOOGA_ATMOSPHERE_BOTTOM * LOOGA_ATMOSPHERE_BOTTOM));
    float cosBeta = horizonDistance / viewHeight;
    float beta = acos(cosBeta);
    float zenithHorizonAngle = PI - beta;

    float viewZenithAngle;
    if (uv.y < 0.5)
    {
        float coord = 1.0 - 2.0 * uv.y;
        coord = 1.0 - coord * coord;
        viewZenithAngle = zenithHorizonAngle * coord;
    }
    else
    {
        float coord = uv.y * 2.0 - 1.0;
        viewZenithAngle = zenithHorizonAngle + beta * coord * coord;
    }

    float longitude = uv.x * 2.0 * PI;
    float sinZenith = sin(viewZenithAngle);
    return float3(sinZenith * cos(longitude), cos(viewZenithAngle), sinZenith * sin(longitude));
}

float3 SampleLoogaAtmosphereSkyView(float viewHeight, float3 viewDirection)
{
    float2 uv = LoogaSkyViewLutUv(viewHeight, viewDirection);
    return SAMPLE_TEXTURE2D_LOD(_LoogaAtmosphereSkyViewLut, sampler_LoogaAtmosphere_linear_clamp, uv, 0).rgb;
}

// Height of a world position above the planet centre, in km. The camera is never placed under the surface.
float GetLoogaAtmosphereViewHeight(float worldHeight)
{
    float height = (worldHeight - _LoogaAtmosphereRadii.z) * 0.001;
    return LOOGA_ATMOSPHERE_BOTTOM + max(height, LOOGA_ATMOSPHERE_PLANET_RADIUS_OFFSET);
}

struct LoogaAtmosphereRayResult
{
    float3 luminance;
    float3 multiScatteringAsOne;
    float3 transmittance;
};

// Ray march of in-scattered luminance for a sun illuminance of 1.
// fixedSampleCount > 0 uses that many evenly spaced samples. Otherwise the sky sample range and a t^2 spacing apply.
// realPhase = false uses the isotropic phase (multiple scattering LUT).
// maxDistance > 0 ends the ray at that distance in km (aerial perspective).
LoogaAtmosphereRayResult IntegrateLoogaAtmosphereRay(
    float3 origin, float3 direction, float3 sunDirection,
    float fixedSampleCount, bool ground, bool realPhase, bool multipleScattering, float maxDistance)
{
    LoogaAtmosphereRayResult result;
    result.luminance = 0.0;
    result.multiScatteringAsOne = 0.0;
    result.transmittance = 1.0;

    float tBottom = LoogaRaySphereNearest(origin, direction, LOOGA_ATMOSPHERE_BOTTOM);
    float tTop = LoogaRaySphereNearest(origin, direction, LOOGA_ATMOSPHERE_TOP);
    if (tTop < 0.0) return result;

    float tMax = tBottom >= 0.0 ? tBottom : tTop;
    bool hitsGround = tBottom >= 0.0;
    if (maxDistance > 0.0 && maxDistance < tMax)
    {
        tMax = maxDistance;
        hitsGround = false;
    }

    bool variable = fixedSampleCount <= 0.0;
    float sampleCount = fixedSampleCount;
    float sampleCountFloor = fixedSampleCount;
    float tMaxFloor = tMax;
    if (variable)
    {
        sampleCount = lerp(_LoogaAtmosphereSampling.z, _LoogaAtmosphereSampling.w,
            saturate(tMax * _LoogaAtmosphereSamplingDistance.x));
        sampleCountFloor = max(1.0, floor(sampleCount));
        tMaxFloor = tMax * sampleCountFloor / sampleCount;
    }
    sampleCount = min(sampleCount, LOOGA_ATMOSPHERE_MAX_SAMPLES);

    float cosTheta = dot(direction, sunDirection);
    float uniformPhase = 1.0 / (4.0 * PI);
    float phaseRayleigh = realPhase ? PhaseLoogaRayleigh(cosTheta) : uniformPhase;
    float phaseMie = realPhase ? PhaseLoogaHenyeyGreenstein(cosTheta, _LoogaAtmosphereMieExtinction.a) : uniformPhase;

    float3 throughput = 1.0;
    for (float sampleIndex = 0.0; sampleIndex < sampleCount; sampleIndex += 1.0)
    {
        float t;
        float dt;
        if (variable)
        {
            float t0 = sampleIndex / sampleCountFloor;
            float t1 = (sampleIndex + 1.0) / sampleCountFloor;
            t0 = tMaxFloor * t0 * t0;
            t1 = t1 > 1.0 ? tMax : tMaxFloor * t1 * t1;
            t = t0 + (t1 - t0) * LOOGA_ATMOSPHERE_SAMPLE_OFFSET;
            dt = t1 - t0;
        }
        else
        {
            dt = tMax / sampleCount;
            t = tMax * (sampleIndex + LOOGA_ATMOSPHERE_SAMPLE_OFFSET) / sampleCount;
        }

        float3 position = origin + t * direction;
        float radius = length(position);
        LoogaAtmosphereMedium medium = SampleLoogaAtmosphereMedium(radius - LOOGA_ATMOSPHERE_BOTTOM);
        float3 scattering = medium.scatteringRayleigh + medium.scatteringMie;
        float3 stepTransmittance = exp(-medium.extinction * dt);

        float3 up = position / radius;
        float sunZenithCos = dot(up, sunDirection);
        float3 sunTransmittance = SampleLoogaAtmosphereTransmittance(radius, sunZenithCos);
        float planetShadow = LoogaRaySphereNearest(position, sunDirection, LOOGA_ATMOSPHERE_BOTTOM) >= 0.0 ? 0.0 : 1.0;
        float3 multipleScatteringLuminance = multipleScattering ?
            SampleLoogaAtmosphereMultipleScattering(radius, sunZenithCos) : 0.0;

        float3 source = planetShadow * sunTransmittance *
            (medium.scatteringRayleigh * phaseRayleigh + medium.scatteringMie * phaseMie) +
            multipleScatteringLuminance * scattering;

        // Energy-conserving integration of the source over the step (Hillaire 2015).
        float3 safeExtinction = max(medium.extinction, 1e-9);
        result.multiScatteringAsOne += throughput * scattering * dt;
        result.luminance += throughput * (source - source * stepTransmittance) / safeExtinction;
        throughput *= stepTransmittance;
    }

    if (ground && hitsGround)
    {
        float3 position = origin + tBottom * direction;
        float radius = length(position);
        float3 up = position / radius;
        float sunZenithCos = dot(up, sunDirection);
        float3 sunTransmittance = SampleLoogaAtmosphereTransmittance(radius, sunZenithCos);
        result.luminance += sunTransmittance * throughput * saturate(sunZenithCos) *
            _LoogaAtmosphereGroundAlbedo.rgb / PI;
    }

    result.transmittance = throughput;
    return result;
}

// Optical depth from origin to the top of the atmosphere, evenly spaced samples (transmittance LUT and the light).
float3 GetLoogaAtmosphereOpticalDepth(float3 origin, float3 direction, float sampleCount)
{
    float tMax = LoogaRaySphereNearest(origin, direction, LOOGA_ATMOSPHERE_TOP);
    if (tMax <= 0.0) return 0.0;

    sampleCount = clamp(sampleCount, 1.0, LOOGA_ATMOSPHERE_MAX_SAMPLES);
    float dt = tMax / sampleCount;
    float3 opticalDepth = 0.0;
    for (float sampleIndex = 0.0; sampleIndex < sampleCount; sampleIndex += 1.0)
    {
        float t = tMax * (sampleIndex + LOOGA_ATMOSPHERE_SAMPLE_OFFSET) / sampleCount;
        float height = length(origin + t * direction) - LOOGA_ATMOSPHERE_BOTTOM;
        opticalDepth += SampleLoogaAtmosphereMedium(height).extinction * dt;
    }
    return opticalDepth;
}

#endif
