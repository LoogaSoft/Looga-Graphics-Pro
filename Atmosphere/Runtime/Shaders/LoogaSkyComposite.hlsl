#ifndef LOOGA_SKY_COMPOSITE_INCLUDED
#define LOOGA_SKY_COMPOSITE_INCLUDED

// The sky colour in one direction, in Unity light units: atmosphere, sun disk, cloud layer and, in the sky light
// capture only, the lit ground below the horizon. The skybox shader and the sky light capture both use it, so the
// visible sky and the captured sky stay the same.

#include "Packages/com.loogasoft.loogagraphicspro/Atmosphere/Runtime/Shaders/LoogaAtmosphereCommon.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Atmosphere/Runtime/Shaders/LoogaCloudLayer.hlsl"

// Half floats overflow at 65504. The sun disk is clamped below that value.
#define LOOGA_SKY_MAX_LUMINANCE 60000.0

// Limb darkening of the sun disk (Neckel and Labs fit, as used by Hillaire 2016), normalised so that
// the mean over the disk is 1.
float3 GetLoogaSunDiskLimbDarkening(float centerToEdge)
{
    const float3 alpha = float3(0.397, 0.503, 0.652);
    float mu = sqrt(saturate(1.0 - centerToEdge * centerToEdge));
    return pow(max(mu, 1e-4), alpha) * (alpha + 2.0) * 0.5;
}

float3 GetLoogaSunDisk(float3 direction, float viewHeight, float3 sunIntensity)
{
    float3 sunDirection = _LoogaAtmosphereSunDirection.xyz;
    float cosSunRadius = _LoogaAtmosphereSunDirection.w;
    float cosAngle = dot(direction, sunDirection);
    if (cosAngle <= cosSunRadius) return 0.0;

    float3 origin = float3(0.0, viewHeight, 0.0);
    if (LoogaRaySphereNearest(origin, direction, LOOGA_ATMOSPHERE_BOTTOM) >= 0.0) return 0.0;

    float3 transmittance = SampleLoogaAtmosphereTransmittance(viewHeight, direction.y);
    float sunRadius = acos(cosSunRadius);
    float centerToEdge = saturate(acos(saturate(cosAngle)) / max(sunRadius, 1e-6));
    float solidAngle = 2.0 * PI * (1.0 - cosSunRadius);
    return PI * sunIntensity / solidAngle * transmittance * GetLoogaSunDiskLimbDarkening(centerToEdge) *
        _LoogaAtmosphereSunIlluminance.w;
}

// Lit ground below the horizon (the HDRP Physically Based Sky ground), seen through the atmosphere.
// The sky view LUT already holds the in-scattered light up to the ground. This adds the ground itself:
// albedo x (sun at the ground x cosine + sky irradiance on the ground), in the Unity diffuse convention.
// groundSkyIrradiance is the Unity ambient value of an up-facing surface (sky only).
float3 GetLoogaLitGround(float3 direction, float viewHeight, float3 sunIntensity, float3 groundAlbedo,
    float3 groundSkyIrradiance)
{
    float3 origin = float3(0.0, viewHeight, 0.0);
    float tGround = LoogaRaySphereNearest(origin, direction, LOOGA_ATMOSPHERE_BOTTOM);
    if (tGround < 0.0) return 0.0;

    float3 ground = origin + tGround * direction;
    float groundRadius = length(ground);
    float3 up = ground / groundRadius;

    // Transmittance from the camera to the ground: the upward ray from the ground to the camera, divided by the
    // part above the camera (both rays leave the atmosphere without a ground hit).
    float3 groundToTop = SampleLoogaAtmosphereTransmittance(groundRadius, dot(up, -direction));
    float3 cameraToTop = SampleLoogaAtmosphereTransmittance(viewHeight, -direction.y);
    float3 viewTransmittance = saturate(groundToTop / max(cameraToTop, 1e-4));

    float3 sunDirection = _LoogaAtmosphereSunDirection.xyz;
    float sunCos = dot(up, sunDirection);
    float3 sunTransmittance = SampleLoogaAtmosphereTransmittance(groundRadius, sunCos);
    float3 irradiance = sunIntensity * sunTransmittance * saturate(sunCos) + groundSkyIrradiance;
    return viewTransmittance * groundAlbedo * irradiance;
}

// Sky colour in Unity light units.
// cloudLod: mip level of the cloud map. sunDisk: draw the sun disk (not in the sky light capture, the light
// itself is the sun). litGround: draw the lit ground below the horizon (sky light capture only).
float3 GetLoogaSkyColor(float3 direction, float viewHeight, float cloudLod, bool sunDisk, bool litGround,
    float3 groundAlbedo, float3 groundSkyIrradiance)
{
    float3 sunIntensity = _LoogaAtmosphereSunIlluminance.rgb;
    float3 sky = PI * sunIntensity * SampleLoogaAtmosphereSkyView(viewHeight, direction) *
        _LoogaAtmosphereSkyLuminanceFactor.rgb;
    float3 color = sky;

    if (sunDisk)
    {
        color += GetLoogaSunDisk(direction, viewHeight, sunIntensity);
    }

    if (IsLoogaCloudLayerEnabled())
    {
        ApplyLoogaCloudLayer(color, sky, direction, viewHeight, sunIntensity, cloudLod);
    }

    if (litGround)
    {
        color += GetLoogaLitGround(direction, viewHeight, sunIntensity, groundAlbedo, groundSkyIrradiance);
    }

    return min(color, LOOGA_SKY_MAX_LUMINANCE);
}

#endif
