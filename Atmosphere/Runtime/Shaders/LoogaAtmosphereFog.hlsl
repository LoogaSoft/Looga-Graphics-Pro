#ifndef LOOGA_ATMOSPHERE_FOG_INCLUDED
#define LOOGA_ATMOSPHERE_FOG_INCLUDED

// Height fog and aerial perspective for one view ray (the Unreal Exponential Height Fog and Sky Atmosphere
// aerial perspective). The full-screen fog pass and transparent shaders use the same functions.
// Result: rgb = in-scattered light in Unity light units, a = transmittance. Apply as color x a + rgb.
// It needs LoogaAtmosphereCommon.hlsl for PI, the sun direction and the texture macros.
// It samples with the shared sampler_LinearClamp only: shaders near the 16 sampler limit (Looga water) get no new
// sampler.

#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/GlobalSamplers.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Atmosphere/Runtime/Shaders/LoogaLocalFogVolumes.hlsl"

// x = layer 1 density at the camera height (per m, base 2), y = layer 1 falloff (per m), z = 1 when the fog is on,
// w = start distance in m.
float4 _LoogaHeightFogParams;
// x = layer 2 density at the camera height, y = layer 2 falloff, z = layer 2 density, w = layer 2 height in m.
float4 _LoogaHeightFogParams2;
// x = layer 1 density, y = layer 1 height in m, z = camera height in m, w = cutoff distance in m (0 = none).
float4 _LoogaHeightFogParams3;
// rgb = fog luminance added to the sky light (or the cubemap tint), a = minimum transmittance (1 - max opacity).
float4 _LoogaHeightFogColor;
// rgb = scale of the sky light in the fog.
float4 _LoogaHeightFogSkyScale;
// rgb = sun colour for the glow (Unity light units), a = glow exponent.
float4 _LoogaHeightFogDirectional;
// x = glow start distance in m, y = 1 when the glow is on.
float4 _LoogaHeightFogDirectionalStart;
// x = 1 when the fog colour comes from the inscattering cubemap, y = mip fade scale per m, z = mip fade bias,
// w = most blurred mip of the inscattering cubemap.
float4 _LoogaHeightFogCubemapParams;
// x = sky light capture strength (0 = off), y = sky light reflection mip, z = sin and w = cos of the cubemap angle.
float4 _LoogaHeightFogCubemapParams2;
// rgb = multiplier of the sky light reflection (the sky light intensity).
float4 _LoogaHeightFogSkyLightColor;
// x = 1 / distance in m at which the sky light capture gives the full sky colour, y = mip of the near colour.
float4 _LoogaHeightFogNearParams;
// x = slice count, y = slice length in km, z = start depth in km, w = 1 when the aerial perspective is on.
float4 _LoogaAtmosphereAerialPerspectiveParams;
// View-projection of the aerial perspective volume, without the GPU flip and without jitter.
float4x4 _LoogaAtmosphereViewProjection;
// World direction of the camera.
float4 _LoogaAtmosphereCameraForward;
// x = 1 when the volumetric fog is on, y = start distance in m, z = view depth of the last slice in m,
// w = 1 / slice count.
float4 _LoogaVolumetricFogParams;
// xyz = B, O, S of slice = log2(depth B + O) S.
float4 _LoogaVolumetricFogGridZ;
// xy = grid UV for each unit of screen UV.
float4 _LoogaVolumetricFogUv;
// Light of the local fog volumes: rgb = sun x pi x volumetric scattering intensity, a = 1 when the sun is on.
float4 _LoogaAtmosphereVolumetricSun;
// xyz = direction toward the sun.
float4 _LoogaAtmosphereVolumetricSunDirection;
// Order 1 sky light SH (Unity convention): xyz = L1, w = L0.
float4 _LoogaAtmosphereSkyR;
float4 _LoogaAtmosphereSkyG;
float4 _LoogaAtmosphereSkyB;

TEXTURE3D(_LoogaAtmosphereAerialPerspective);
// Integrated volumetric fog: rgb = in-scattered light up to the slice, a = transmittance.
TEXTURE3D(_LoogaVolumetricFog);
// The inscattering cubemap or the sky light reflection. The mip levels are whole: the shared sampler has no mip blend.
TEXTURECUBE(_LoogaHeightFogCubemap);
// The sky light reflection. Its blurred mips colour the fog near the camera.
TEXTURECUBE(_LoogaHeightFogNearCubemap);
// [0].rgb = mean sky luminance at the distant sky light altitude, in Unity light units.
StructuredBuffer<float4> _LoogaAtmosphereDistantSkyLight;

// Line integral of the exponential density along a ray, divided by the ray length (Unreal method).
float LoogaHeightFogLineIntegral(float falloff, float rayDirectionY, float rayOriginTerms)
{
    float exponent = max(-127.0, falloff * rayDirectionY);
    float lineIntegral = (1.0 - exp2(-exponent)) / exponent;
    float taylor = log(2.0) - 0.5 * log(2.0) * log(2.0) * exponent;
    return rayOriginTerms * (abs(exponent) > 1e-5 ? lineIntegral : taylor);
}

// Fog colour before the transmittance: the fog luminance or the cubemap, plus the sky light.
float3 GetLoogaHeightFogInscattering(float3 cameraToReceiver, float rayLength)
{
    float3 inscattering = _LoogaHeightFogColor.rgb;
    if (_LoogaHeightFogCubemapParams.x > 0.5)
    {
        // Blurred mip near the camera, sharp mip far away: far fog takes the sky colour in its direction.
        float fade = saturate(rayLength * _LoogaHeightFogCubemapParams.y + _LoogaHeightFogCubemapParams.z);
        float3 lookup = cameraToReceiver;
        lookup.xz = float2(dot(lookup.xz, _LoogaHeightFogCubemapParams2.wz * float2(1.0, -1.0)),
            dot(lookup.xz, _LoogaHeightFogCubemapParams2.zw));
        float3 directional = SAMPLE_TEXTURECUBE_LOD(_LoogaHeightFogCubemap,
            sampler_LinearClamp, lookup, 0).rgb;
        float3 nonDirectional = SAMPLE_TEXTURECUBE_LOD(_LoogaHeightFogCubemap,
            sampler_LinearClamp, lookup, _LoogaHeightFogCubemapParams.w).rgb;
        inscattering *= lerp(nonDirectional, directional, fade);
    }

    // The sky lights the fog (mean sky luminance), as the Unreal sky atmosphere contribution.
    return inscattering + _LoogaHeightFogSkyScale.rgb * _LoogaAtmosphereDistantSkyLight[0].rgb;
}

// Height fog along a ray from the camera. cameraToReceiver is in m.
float4 GetLoogaHeightFog(float3 cameraToReceiver)
{
    if (_LoogaHeightFogParams.z < 0.5) return float4(0.0, 0.0, 0.0, 1.0);

    float rayLength = length(cameraToReceiver);
    float3 rayDirection = cameraToReceiver / max(rayLength, 1e-4);
    float rayDirectionY = cameraToReceiver.y;
    float originTerms = _LoogaHeightFogParams.x;
    float originTermsSecond = _LoogaHeightFogParams2.x;
    float marchLength = rayLength;

    // The fog starts at the start distance: the integral begins at that point of the ray. The volumetric fog covers
    // the view depths up to its last slice, so the height fog starts there (Unreal).
    float startDistance = _LoogaHeightFogParams.w;
    if (_LoogaVolumetricFogParams.x > 0.5)
    {
        float cosAngle = dot(rayDirection, _LoogaAtmosphereCameraForward.xyz);
        float excludeDistance = cosAngle > 1e-5 ? _LoogaVolumetricFogParams.z / cosAngle : 0.0;
        startDistance = max(startDistance, excludeDistance);
    }
    if (startDistance > 0.0)
    {
        float startTime = saturate(startDistance / max(rayLength, 1e-4));
        float startHeight = _LoogaHeightFogParams3.z + startTime * cameraToReceiver.y;
        marchLength = (1.0 - startTime) * rayLength;
        rayDirectionY = (1.0 - startTime) * cameraToReceiver.y;
        originTerms = _LoogaHeightFogParams3.x *
            exp2(-max(-127.0, _LoogaHeightFogParams.y * (startHeight - _LoogaHeightFogParams3.y)));
        originTermsSecond = _LoogaHeightFogParams2.z *
            exp2(-max(-127.0, _LoogaHeightFogParams2.y * (startHeight - _LoogaHeightFogParams2.w)));
    }

    float sharedIntegral = LoogaHeightFogLineIntegral(_LoogaHeightFogParams.y, rayDirectionY, originTerms) +
        LoogaHeightFogLineIntegral(_LoogaHeightFogParams2.y, rayDirectionY, originTermsSecond);
    float fogIntegral = sharedIntegral * marchLength;
    float3 inscattering = GetLoogaHeightFogInscattering(cameraToReceiver, rayLength);

    // Glow toward the sun: a cosine lobe with the uniform phase, over the part of the ray past the start distance.
    // The inscattering cubemap turns the glow off.
    float3 directional = 0.0;
    if (_LoogaHeightFogDirectionalStart.y > 0.5 && _LoogaHeightFogCubemapParams.x < 0.5)
    {
        float lobe = pow(saturate(dot(rayDirection, _LoogaAtmosphereSunDirection.xyz)), _LoogaHeightFogDirectional.a);
        // Unity light units: luminance = pi x illuminance x phase, and the uniform phase is 1 / (4 pi).
        float3 glow = _LoogaHeightFogDirectional.rgb * lobe * 0.25;
        float directionalIntegral = sharedIntegral * max(rayLength - _LoogaHeightFogDirectionalStart.x, 0.0);
        directional = glow * (1.0 - saturate(exp2(-directionalIntegral)));
    }

    // The sky light capture colours the fog by view direction. It replaces the other colours by its strength.
    float skyLightStrength = _LoogaHeightFogCubemapParams2.x;
    if (skyLightStrength > 0.0)
    {
        float3 skyLight = SAMPLE_TEXTURECUBE_LOD(_LoogaHeightFogCubemap,
            sampler_LinearClamp, cameraToReceiver, _LoogaHeightFogCubemapParams2.y).rgb;
        // The horizon gets its colour from many km of air. The light of near fog comes from all sides. Without this, the
        // horizon shows in the fog in front of a wall.
        float far = saturate(rayLength * _LoogaHeightFogNearParams.x);
        if (far < 1.0)
        {
            float3 nearLight = SAMPLE_TEXTURECUBE_LOD(_LoogaHeightFogNearCubemap,
                sampler_LinearClamp, cameraToReceiver, _LoogaHeightFogNearParams.y).rgb;
            skyLight = lerp(nearLight, skyLight, far);
        }
        skyLight *= _LoogaHeightFogSkyLightColor.rgb;
        directional = lerp(directional, 0.0, skyLightStrength);
        inscattering = lerp(inscattering, skyLight, skyLightStrength);
    }

    float transmittance = max(saturate(exp2(-fogIntegral)), _LoogaHeightFogColor.a);
    if (_LoogaHeightFogParams3.w > 0.0 && rayLength > _LoogaHeightFogParams3.w)
    {
        transmittance = 1.0;
        directional = 0.0;
    }

    return float4(inscattering * (1.0 - transmittance) + directional, transmittance);
}

// Viewport position (origin at the bottom left) of a world position in the aerial perspective volume.
float2 GetLoogaAerialPerspectiveUv(float3 positionWS)
{
    float4 clip = mul(_LoogaAtmosphereViewProjection, float4(positionWS, 1.0));
    return saturate(clip.xy / max(clip.w, 1e-6) * 0.5 + 0.5);
}

// Aerial perspective for a volume position at a distance (Unreal camera volume: squared slice distribution).
float4 SampleLoogaAerialPerspective(float2 volumeUv, float distanceKm)
{
    if (_LoogaAtmosphereAerialPerspectiveParams.w < 0.5) return float4(0.0, 0.0, 0.0, 1.0);

    float sliceCount = _LoogaAtmosphereAerialPerspectiveParams.x;
    float depth = max(0.0, distanceKm - _LoogaAtmosphereAerialPerspectiveParams.z);
    float linearW = depth / (_LoogaAtmosphereAerialPerspectiveParams.y * sliceCount);
    float w = sqrt(saturate(linearW));
    float slice = w * sliceCount;

    // Fade to no contribution at depth 0 over the first half slice.
    float weight = slice < 0.70710678 ? saturate(slice * slice * 2.0) : 1.0;
    float4 aerialPerspective = SAMPLE_TEXTURE3D_LOD(_LoogaAtmosphereAerialPerspective,
        sampler_LinearClamp, float3(volumeUv, w), 0);
    aerialPerspective.rgb *= weight;
    aerialPerspective.a = 1.0 - weight * (1.0 - aerialPerspective.a);
    return aerialPerspective;
}

// Volumetric fog in front of a world position (Unreal CombineVolumetricFog). No fog before the start distance.
float4 SampleLoogaVolumetricFog(float3 positionWS)
{
    if (_LoogaVolumetricFogParams.x < 0.5) return float4(0.0, 0.0, 0.0, 1.0);

    float depth = dot(positionWS - _WorldSpaceCameraPos.xyz, _LoogaAtmosphereCameraForward.xyz);
    if (depth < _LoogaVolumetricFogParams.y) return float4(0.0, 0.0, 0.0, 1.0);

    float slice = log2(max(depth * _LoogaVolumetricFogGridZ.x + _LoogaVolumetricFogGridZ.y, 1e-6)) *
        _LoogaVolumetricFogGridZ.z;
    float2 gridUv = GetLoogaAerialPerspectiveUv(positionWS) * _LoogaVolumetricFogUv.xy;
    return SAMPLE_TEXTURE3D_LOD(_LoogaVolumetricFog, sampler_LinearClamp,
        float3(gridUv, saturate(slice * _LoogaVolumetricFogParams.w)), 0);
}

// Henyey-Greenstein phase. cosTheta = dot(view direction, direction toward the light).
float LoogaAtmospherePhase(float g, float cosTheta)
{
    float numerator = 1.0 - g * g;
    float denominator = 1.0 + g * g - 2.0 * g * cosTheta;
    return numerator / (4.0 * PI * denominator * sqrt(max(denominator, 1e-6)));
}

// Local fog volumes along a ray from the camera, beyond the volumetric fog range (Unreal GetLFVContribution).
// rgb = in-scattered light, a = transmittance.
float4 GetLoogaLocalFogVolumes(float3 cameraToReceiver)
{
    uint count = (uint)_LoogaLocalFogVolumeParams.x;
    if (count == 0u) return float4(0.0, 0.0, 0.0, 1.0);

    float rayLength = length(cameraToReceiver);
    float3 rayDirection = cameraToReceiver / max(rayLength, 1e-4);
    // The volumetric fog covers the view depths up to its last slice.
    float excludeDistance = 0.0;
    if (_LoogaVolumetricFogParams.x > 0.5)
    {
        float cosAngle = dot(rayDirection, _LoogaAtmosphereCameraForward.xyz);
        excludeDistance = cosAngle > 1e-4 ? _LoogaVolumetricFogParams.z / cosAngle : 0.0;
    }

    float3 light = 0.0;
    float transmittance = 1.0;
    for (uint index = 0u; index < count; index++)
    {
        LoogaLocalFogVolumeData volume = _LoogaLocalFogVolumes[index];
        float radius = volume.centerRadius.w;
        float3 rayStart = (_WorldSpaceCameraPos.xyz - volume.centerRadius.xyz) / radius;
        float b = dot(rayDirection, rayStart);
        float c = dot(rayStart, rayStart) - 1.0;
        float h = b * b - c;
        if (h < 0.0) continue;

        h = sqrt(h);
        float startDistance = max(max(_LoogaLocalFogVolumeParams.y, volume.upStart.w), excludeDistance) / radius;
        float t0 = min(max(-b - h, startDistance), rayLength / radius);
        float t1 = min(max(-b + h, startDistance), rayLength / radius);
        if (t1 - t0 <= 0.0) continue;

        float volumeTransmittance = LoogaLocalFogVolumeTransmittance(volume, rayStart + rayDirection * t0,
            rayDirection, t1 - t0);
        float coverage = 1.0 - volumeTransmittance;
        float g = volume.albedoPhase.a;
        float3 inscattering = 0.0;
        if (_LoogaAtmosphereVolumetricSun.a > 0.5)
        {
            inscattering += _LoogaAtmosphereVolumetricSun.rgb *
                LoogaAtmospherePhase(g, dot(rayDirection, _LoogaAtmosphereVolumetricSunDirection.xyz));
        }

        float4 skyNormal = float4(-g * rayDirection, 1.0);
        inscattering += max(float3(dot(_LoogaAtmosphereSkyR, skyNormal), dot(_LoogaAtmosphereSkyG, skyNormal),
            dot(_LoogaAtmosphereSkyB, skyNormal)), 0.0);
        // Albedo 1 x coverage is the exact integral for a grey medium (Unreal).
        inscattering = (inscattering * volume.albedoPhase.rgb + volume.emissive.rgb) * coverage;

        // Back to front: this volume is in front of the ones before it.
        light = light * volumeTransmittance + inscattering;
        transmittance *= volumeTransmittance;
    }

    return float4(light, transmittance);
}

// Height fog over the aerial perspective (the aerial perspective is usually optically thinner).
// positionWS is the world position of the receiver. The sky has no aerial perspective: the sky already holds it.
float4 GetLoogaAtmosphereFog(float3 positionWS, bool aerialPerspective)
{
    float3 cameraToReceiver = positionWS - _WorldSpaceCameraPos.xyz;
    float4 fog = GetLoogaHeightFog(cameraToReceiver);
    if (aerialPerspective)
    {
        float4 ap = SampleLoogaAerialPerspective(GetLoogaAerialPerspectiveUv(positionWS), length(cameraToReceiver) * 0.001);
        fog = float4(fog.rgb + ap.rgb * fog.a, fog.a * ap.a);
    }

    // Local fog volumes are in front of the height fog (Unreal fog pass order).
    float4 localFog = GetLoogaLocalFogVolumes(cameraToReceiver);
    fog = float4(localFog.rgb + fog.rgb * localFog.a, localFog.a * fog.a);

    // The volumetric fog is nearest to the camera: it goes over everything else.
    float4 volumetric = SampleLoogaVolumetricFog(positionWS);
    return float4(volumetric.rgb + fog.rgb * volumetric.a, volumetric.a * fog.a);
}

// Applies height fog and aerial perspective to a lit colour at a world position.
float3 ApplyLoogaAtmosphereFog(float3 color, float3 positionWS)
{
    float4 fog = GetLoogaAtmosphereFog(positionWS, true);
    return color * fog.a + fog.rgb;
}

#endif
