#ifndef LOOGA_LOCAL_FOG_VOLUMES_INCLUDED
#define LOOGA_LOCAL_FOG_VOLUMES_INCLUDED

// Local fog volumes (the Unreal Local Fog Volume method). LoogaLocalFogVolumeRenderer uploads the volumes of a
// camera back to front. A volume is a sphere: a radial extinction (1 - d^2 / r^2 inside the unit sphere) and a height
// extinction (exp(-falloff x height)), combined through their coverages. Extinctions are per m.

struct LoogaLocalFogVolumeData
{
    float4 centerRadius;    // xyz = world centre, w = radius in m
    float4 upStart;         // xyz = up axis of the height density, w = start distance in m
    float4 density;         // x = radial extinction, y = height extinction (per m), z = height falloff per radius,
                            // w = height offset in radii
    float4 albedoPhase;     // rgb = albedo, a = phase g
    float4 emissive;        // rgb = emissive for each unit of extinction
};

StructuredBuffer<LoogaLocalFogVolumeData> _LoogaLocalFogVolumes;
// x = volume count, y = global start distance in m, z = most extinction per m in the volumetric fog, w = unused.
float4 _LoogaLocalFogVolumeParams;

// Transmittance of one volume along a ray in unit sphere space (Unreal LocalFogVolumeEvaluateAnalyticalIntegral).
// rayStart and rayDirection are in unit space (rayDirection normalised), length in radii, radius in m.
float LoogaLocalFogVolumeTransmittance(LoogaLocalFogVolumeData volume, float3 rayStart, float3 rayDirection,
    float rayLength)
{
    float radialOpticalDepth = 0.0;
    if (volume.density.x > 0.0)
    {
        // Integral of Density x (1 - d^2) along the ray inside the unit sphere (iquilezles.org/articles/spheredensity).
        float b = dot(rayDirection, rayStart);
        float c = dot(rayStart, rayStart) - 1.0;
        float h = b * b - c;
        if (h >= 0.0)
        {
            h = sqrt(h);
            float length0 = max(-b - h, 0.0);
            float length1 = min(max(-b + h, 0.0), rayLength);
            float length0Squared = length0 * length0;
            float length1Squared = length1 * length1;
            float integral0 = -(c * length0 + b * length0Squared + length0Squared * length0 / 3.0);
            float integral1 = -(c * length1 + b * length1Squared + length1Squared * length1 / 3.0);
            radialOpticalDepth = max(0.0, volume.density.x * (integral1 - integral0) * 0.75);
        }
    }

    float heightOpticalDepth = 0.0;
    if (volume.density.y > 0.0)
    {
        // Integral of Density x exp(-falloff x height) along the ray (iquilezles.org/articles/fog).
        float3 up = volume.upStart.xyz;
        float startHeight = dot(rayStart, up) - volume.density.w;
        float directionHeight = dot(rayDirection, up);
        float safeDirection = abs(directionHeight) < 1e-4 ? (directionHeight >= 0.0 ? 1e-4 : -1e-4) : directionHeight;
        float factor0 = max(-80.0, startHeight * volume.density.z);
        float factor1 = safeDirection * rayLength * volume.density.z;
        heightOpticalDepth = (volume.density.y / (volume.density.z * safeDirection)) * (exp(-factor0) - exp(-(factor0 + factor1)));
    }

    // Coverages combine: soft edges where the height fog meets the sphere. The optical depth is in radii: x radius.
    float combined = 1.0 - (1.0 - exp(-radialOpticalDepth)) * (1.0 - exp(-heightOpticalDepth));
    float opticalDepth = -log(max(combined, 1e-6));
    return exp(-opticalDepth * volume.centerRadius.w);
}

#endif
