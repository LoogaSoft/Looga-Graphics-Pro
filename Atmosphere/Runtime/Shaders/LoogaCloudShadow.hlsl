#ifndef LOOGA_CLOUD_SHADOW_INCLUDED
#define LOOGA_CLOUD_SHADOW_INCLUDED

// Shadow of the volumetric clouds on the world (LoogaSkyCloudsRenderer). Multiply the sun light with it. Without clouds it
// is 1. It has no sampler, because transparent shaders are often near the limit of 16.

// Part of the sunlight below the clouds. It repeats in the space of the clouds.
Texture2D<float> _LoogaCloudShadowMap;
// x = height of the map plane in m, y = texels for each m, zw = way along the sun direction for each m of height.
float4 _LoogaCloudShadowPlane;
// xy = wind offset in m, z = strength (0 = off), w = texels on one side (a power of two).
float4 _LoogaCloudShadowOffset;

half LoadLoogaCloudShadow(int2 texel)
{
    return half(_LoogaCloudShadowMap.Load(int3(texel & ((int)_LoogaCloudShadowOffset.w - 1), 0)));
}

half GetLoogaCloudShadow(float3 positionWS)
{
    half shadow = half(1.0);
    [branch]
    if (_LoogaCloudShadowOffset.z > 0.0)
    {
        float2 plane = positionWS.xz + _LoogaCloudShadowPlane.zw * (_LoogaCloudShadowPlane.x - positionWS.y);
        float2 texel = (plane + _LoogaCloudShadowOffset.xy) * _LoogaCloudShadowPlane.y - 0.5;
        int2 low = int2(floor(texel));
        half2 weight = half2(texel - floor(texel));
        weight = weight * weight * (half(3.0) - half(2.0) * weight);
        half2 rows = half2(
            lerp(LoadLoogaCloudShadow(low), LoadLoogaCloudShadow(low + int2(1, 0)), weight.x),
            lerp(LoadLoogaCloudShadow(low + int2(0, 1)), LoadLoogaCloudShadow(low + int2(1, 1)), weight.x));
        // The map covers the land around the camera to half its width. The shadow fades out before that.
        float3 fromCamera = positionWS - _WorldSpaceCameraPos;
        float2 edge = abs(fromCamera.xz - _LoogaCloudShadowPlane.zw * fromCamera.y) * _LoogaCloudShadowPlane.y /
            _LoogaCloudShadowOffset.w;
        half fade = half(saturate((0.48 - max(edge.x, edge.y)) * 12.0));
        shadow = lerp(half(1.0), lerp(rows.x, rows.y, weight.y), half(_LoogaCloudShadowOffset.z) * fade);
    }
    return shadow;
}

#endif
