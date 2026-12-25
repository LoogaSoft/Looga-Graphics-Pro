#ifndef LOOGA_SKY_VISIBILITY_INCLUDED
#define LOOGA_SKY_VISIBILITY_INCLUDED

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

// The sky visibility volume of LoogaSkyVisibility.cs: the part of the sky that open air sees, for example in a cave.
// rg = visibility x air weight, air weight. Texel i holds the value at origin + i x cell; solid cells have weight 0,
// so the trilinear filter reads only the air around a point.
TEXTURE3D(_LoogaSkyVisibilityVolume);
// xyz = world position of texel 0, w = cell size in meters.
float4 _LoogaSkyVisibilityOriginCell;
// xyz = texels along each axis, w = 1 when a volume is active.
float4 _LoogaSkyVisibilitySize;

// Canopy sky occlusion (CanopySkyOcclusion.cs in Looga Instancing): two terrain-following clipmap levels around the
// observer. x and z are world columns (toroidal), y is the height above the ground in 32 layers.
#define LOOGA_CANOPY_RESOLUTION 256.0
#define LOOGA_CANOPY_LAYERS 32.0
TEXTURE3D(_LoogaCanopyVisibility0);
TEXTURE3D(_LoogaCanopyVisibility1);
TEXTURE2D(_LoogaCanopyGround0);
TEXTURE2D(_LoogaCanopyGround1);
// x = column edge, y = layer height (meters), zw = world xz of the window center.
float4 _LoogaCanopyLevel0;
float4 _LoogaCanopyLevel1;
// x, y = half extent of the near and far regions, z, w = blend widths (meters).
float4 _LoogaCanopyWindow;
// x = 1 when the field is on, y = Min Occlusion, z = Occlusion Exponent (Unreal sky light settings).
float4 _LoogaCanopySettings;

// The area with realtime global illumination (LoogaGi.cs): xyz = its center, w = 1 when it is on.
float4 _LoogaGiVolume;
// x = the distance from the center where the light starts to fade, y = 1 / the fade length.
float4 _LoogaGiVolumeFade;

// The part of the ambient light that comes from the realtime global illumination, from 0 to 1. A surface with its own stored
// darkness (for example cave rock) must leave it out by this part, because the global illumination has the real light.
half GetLoogaGiCoverage(float3 positionWS)
{
    if (_LoogaGiVolume.w < 0.5)
        return 0.0h;

    // As in LoogaGiUpsample.compute.
    return (half)saturate(1.0 - (distance(positionWS, _LoogaGiVolume.xyz) - _LoogaGiVolumeFade.x) * _LoogaGiVolumeFade.y);
}

// Sky visibility of the cave volume, from 0 to 1. The point moves half a cell along the normal, so a surface reads the
// air in front of it. 1 outside the volume and without a volume.
half GetLoogaCaveVisibility(float3 positionWS, half3 normalWS)
{
    if (_LoogaSkyVisibilitySize.w < 0.5)
        return 1.0h;

    float cell = _LoogaSkyVisibilityOriginCell.w;
    float3 grid = (positionWS + (float3)normalWS * (cell * 0.5) - _LoogaSkyVisibilityOriginCell.xyz) / cell;
    float3 uvw = (grid + 0.5) / _LoogaSkyVisibilitySize.xyz;
    if (any(uvw < 0.0) || any(uvw > 1.0))
        return 1.0h;

    // The canopy field uses the same sampler: lit shaders are near the limit of 16 samplers on D3D11. A position
    // clamped to the edge texel centers gives the result of clamp addressing.
    float3 halfTexel = 0.5 / _LoogaSkyVisibilitySize.xyz;
    uvw = clamp(uvw, halfTexel, 1.0 - halfTexel);
    half2 value = (half2)SAMPLE_TEXTURE3D_LOD(_LoogaSkyVisibilityVolume, sampler_LinearRepeat, uvw, 0).rg;
    return value.g > 0.004h ? saturate(value.r / value.g) : 1.0h;
}

// Height of a point above the ground of one canopy level, in layers.
float GetLoogaCanopyLayer(TEXTURE2D_PARAM(ground, groundSampler), float4 level, float3 positionWS)
{
    float2 column = positionWS.xz / level.x;
    float groundHeight = SAMPLE_TEXTURE2D_LOD(ground, groundSampler, column / LOOGA_CANOPY_RESOLUTION, 0).r;
    return (positionWS.y - groundHeight) / level.y;
}

// Visibility of one canopy level at a point, at a height in layers from GetLoogaCanopyLayer.
half SampleLoogaCanopyLevel(TEXTURE3D_PARAM(visibility, visibilitySampler), float4 level, float3 positionWS,
    float layer)
{
    float2 column = positionWS.xz / level.x;
    float v = clamp(layer / LOOGA_CANOPY_LAYERS, 0.5 / LOOGA_CANOPY_LAYERS, 1.0 - 0.5 / LOOGA_CANOPY_LAYERS);
    float3 uvw = float3(column.x / LOOGA_CANOPY_RESOLUTION, v, column.y / LOOGA_CANOPY_RESOLUTION);
    return (half)SAMPLE_TEXTURE3D_LOD(visibility, visibilitySampler, uvw, 0).r;
}

// Canopy sky visibility, from 0 to 1: the share of sky light that the tree crowns let through to the point. The
// near level fades into the far level at its edge, and the far level fades to 1 at its own edge.
half GetLoogaCanopyVisibility(float3 positionWS, half3 normalWS)
{
    if (_LoogaCanopySettings.x < 0.5)
        return 1.0h;

    float3 position = positionWS + (float3)normalWS * (0.5 * _LoogaCanopyLevel0.y);
    float2 farOffset = abs(position.xz - _LoogaCanopyLevel1.zw);
    float farWeight = saturate((_LoogaCanopyWindow.y - max(farOffset.x, farOffset.y)) / _LoogaCanopyWindow.w);
    if (farWeight <= 0.0)
        return 1.0h;

    float2 nearOffset = abs(position.xz - _LoogaCanopyLevel0.zw);
    float nearWeight = saturate((_LoogaCanopyWindow.x - max(nearOffset.x, nearOffset.y)) / _LoogaCanopyWindow.z);
    float nearLayer = 0.0;
    if (nearWeight > 0.0)
    {
        nearLayer = GetLoogaCanopyLayer(TEXTURE2D_ARGS(_LoogaCanopyGround0, sampler_LinearRepeat), _LoogaCanopyLevel0,
            position);
        // Above the near layers the far level holds the crowns.
        nearWeight *= saturate(LOOGA_CANOPY_LAYERS - 1.0 - nearLayer);
    }

    // The far level is read only where the near level does not fully cover the point.
    half visibility = 1.0h;
    if (nearWeight < 1.0)
    {
        float farLayer = GetLoogaCanopyLayer(TEXTURE2D_ARGS(_LoogaCanopyGround1, sampler_LinearRepeat),
            _LoogaCanopyLevel1, position);
        half farVisibility = SampleLoogaCanopyLevel(TEXTURE3D_ARGS(_LoogaCanopyVisibility1, sampler_LinearRepeat),
            _LoogaCanopyLevel1, position, farLayer);
        visibility = lerp(1.0h, farVisibility, (half)farWeight);
    }
    if (nearWeight > 0.0)
    {
        half nearVisibility = SampleLoogaCanopyLevel(TEXTURE3D_ARGS(_LoogaCanopyVisibility0, sampler_LinearRepeat),
            _LoogaCanopyLevel0, position, nearLayer);
        visibility = lerp(visibility, nearVisibility, (half)nearWeight);
    }

    visibility = PositivePow(visibility, (half)_LoogaCanopySettings.z);
    return lerp(visibility, 1.0h, (half)_LoogaCanopySettings.y);
}

// Sky visibility of a surface point, from 0 to 1: the cave volume and the canopy field, combined by min.
half GetLoogaSkyVisibility(float3 positionWS, half3 normalWS)
{
    return min(GetLoogaCaveVisibility(positionWS, normalWS), GetLoogaCanopyVisibility(positionWS, normalWS));
}

// Sky visibility of the current pixel, from the first call. The lighting uses it for the sky diffuse and for the sky
// reflection; one value for each pixel is also what Unreal distance field AO gives. Negative = not read yet.
static half s_LoogaPixelSkyVisibility = -1.0h;

half GetLoogaPixelSkyVisibility(float3 positionWS, half3 normalWS)
{
    if (s_LoogaPixelSkyVisibility < 0.0h)
        s_LoogaPixelSkyVisibility = GetLoogaSkyVisibility(positionWS, normalWS);
    return s_LoogaPixelSkyVisibility;
}

// Interior fill (LoogaPostProcessing Interior Fill, set per camera by LoogaExposurePass): a readability light for
// regions without sky (the sky visibility volume) while the viewer's eye is adapted to brighter light. It fades out as
// the eye adapts to the dark, so the view from inside does not change. Not physical: it keeps players inside a dark
// interior visible from daylight. [0] of the exposure buffer: x = exposure multiplier, w = compensation.
#if SHADER_TARGET >= 45
StructuredBuffer<float4> _LoogaExposureGlobal;
#endif
// x = fill (display brightness of a white surface, 0 = off), y = adapted EV100 at or below which there is no fill,
// z = adapted EV100 at or above which the fill is full, w = cd/m2 per scene value.
float4 _LoogaInteriorFillParams;

// The fill light in scene values (multiply by the diffuse albedo). The exposure of the last frame converts the
// display brightness to scene values.
half3 GetLoogaInteriorFill(float3 positionWS, half3 normalWS)
{
#if SHADER_TARGET < 45
    // The exposure is a structured buffer.
    return 0.0h;
#else
    if (_LoogaInteriorFillParams.x <= 0.0 || _LoogaSkyVisibilitySize.w < 0.5)
        return 0.0h;

    // Only the cave term: forest shade is not an interior.
    half visibility = GetLoogaCaveVisibility(positionWS, normalWS);
    float4 exposure = _LoogaExposureGlobal[0];
    float multiplier = max(exposure.x, 1e-6);
    float adaptedEV100 = log2(_LoogaInteriorFillParams.w * max(exposure.w, 1e-6) / multiplier);
    float fade = saturate((adaptedEV100 - _LoogaInteriorFillParams.y) /
        max(_LoogaInteriorFillParams.z - _LoogaInteriorFillParams.y, 1e-3));
    return (half3)(_LoogaInteriorFillParams.x * fade * (1.0 - visibility) / multiplier).xxx;
#endif
}

#endif
