#ifndef LOOGA_MOSS_INCLUDED
#define LOOGA_MOSS_INCLUDED

// Optional moss for Looga Lit (keyword _LOOGA_MOSS). The model follows the Looga Terrain rock face moss: moss grows on
// faces that look up and a world noise breaks it into patches. The edge follows the triplanar moss height and a world
// noise only, never the mesh UVs, so UV seams and atlas islands do not show in the moss. A triplanar moss texture set
// gives it its own color, normal and occlusion. The material constant buffer of the shader must hold the _Moss* values.

#if defined(_LOOGA_MOSS)

TEXTURE2D(_MossMap); SAMPLER(sampler_MossMap);
TEXTURE2D(_MossNormalMap);
TEXTURE2D(_MossMaskMap);

// A pass without screen derivatives (a virtual geometry resolve) defines LOOGA_MOSS_POSITION_STEPS and sets the world
// position steps of the pixel (one pixel to the right and down) before LoogaApplyMoss.
#if defined(LOOGA_MOSS_POSITION_STEPS)
    static float3 LoogaMossPositionDx;
    static float3 LoogaMossPositionDy;
    #define LOOGA_MOSS_SAMPLE(textureName, uv) SAMPLE_TEXTURE2D_GRAD(textureName, sampler_MossMap, uv, uv##Dx, uv##Dy)
#else
    #define LOOGA_MOSS_SAMPLE(textureName, uv) SAMPLE_TEXTURE2D(textureName, sampler_MossMap, uv)
#endif

float LoogaMossHash31(float3 p)
{
    p = frac(p * 0.1031);
    p += dot(p, p.yzx + 33.33);
    return frac((p.x + p.y) * p.z);
}

float LoogaMossValueNoise(float3 p)
{
    float3 i = floor(p);
    float3 f = frac(p);
    f = f * f * (3.0 - 2.0 * f);
    return lerp(lerp(lerp(LoogaMossHash31(i), LoogaMossHash31(i + float3(1, 0, 0)), f.x),
                     lerp(LoogaMossHash31(i + float3(0, 1, 0)), LoogaMossHash31(i + float3(1, 1, 0)), f.x), f.y),
                lerp(lerp(LoogaMossHash31(i + float3(0, 0, 1)), LoogaMossHash31(i + float3(1, 0, 1)), f.x),
                     lerp(LoogaMossHash31(i + float3(0, 1, 1)), LoogaMossHash31(i + 1.0), f.x), f.y), f.z);
}

// Whiteout blend of three tangent-space normals into one world normal.
half3 LoogaMossTriplanarNormal(half3 normal, half3 weights, half3 axisSign, half3 normalX, half3 normalY, half3 normalZ)
{
    normalX.x *= axisSign.x;
    normalY.x *= axisSign.y;
    normalZ.x *= -axisSign.z;
    normalX = half3(normalX.xy + normal.zy, abs(normalX.z) * normal.x);
    normalY = half3(normalY.xy + normal.xz, abs(normalY.z) * normal.y);
    normalZ = half3(normalZ.xy + normal.xy, abs(normalZ.z) * normal.z);
    return normalize(normalX.zyx * weights.x + normalY.xzy * weights.y + normalZ.xyz * weights.z);
}

// Applies moss to the surface values. geometryNormal sets where the moss grows and its projection. It must be smooth
// across the mesh: for meshes with hard edges at their UV seams, pass the normal-mapped normal.
void LoogaApplyMoss(float3 positionWS, half3 geometryNormal, inout half3 albedo, inout half3 normalWS,
    inout half smoothness, inout half occlusion)
{
    float patch = LoogaMossValueNoise(positionWS / max(_MossScale, 0.1) + 23.1) * 0.6 +
                  LoogaMossValueNoise(positionWS / max(_MossScale * 0.3, 0.05) + 3.3) * 0.4;
    // A wide band and a world noise on its start: with a narrow band, normal maps with flat facets switched the moss
    // on and off along straight facet lines.
    half start = (half)_MossStart + ((half)patch - 0.5h) * 0.3h;
    half up = smoothstep(start - 0.15h, start + 0.45h, geometryNormal.y);
    half sun = saturate(dot(geometryNormal, (half3)_MainLightPosition.xyz));
    up *= 1.0h - (half)_MossSunAvoid * sun;
    half amount = saturate(up * smoothstep(0.4h, 0.75h, (half)patch) * (half)_MossAmount * 2.0h);
    [branch]
    if (amount < 0.002h) return;

    half3 weights = pow(abs(geometryNormal), 4.0h);
    weights /= max(weights.x + weights.y + weights.z, 1e-4h);
    half3 axisSign = geometryNormal < 0 ? -1 : 1;
    float scale = 1.0 / max(_MossTiling, 0.05);
    float2 uvX = float2(positionWS.z * axisSign.x, positionWS.y) * scale + 0.31;
    float2 uvY = float2(positionWS.x * axisSign.y, positionWS.z) * scale;
    float2 uvZ = float2(-positionWS.x * axisSign.z, positionWS.y) * scale + 0.57;
    #if defined(LOOGA_MOSS_POSITION_STEPS)
        float3 stepX = LoogaMossPositionDx * scale;
        float3 stepY = LoogaMossPositionDy * scale;
        float2 uvXDx = float2(stepX.z * axisSign.x, stepX.y);
        float2 uvXDy = float2(stepY.z * axisSign.x, stepY.y);
        float2 uvYDx = float2(stepX.x * axisSign.y, stepX.z);
        float2 uvYDy = float2(stepY.x * axisSign.y, stepY.z);
        float2 uvZDx = float2(-stepX.x * axisSign.z, stepX.y);
        float2 uvZDy = float2(-stepY.x * axisSign.z, stepY.y);
    #endif
    half4 mossAlbedo = LOOGA_MOSS_SAMPLE(_MossMap, uvX) * weights.x +
                       LOOGA_MOSS_SAMPLE(_MossMap, uvY) * weights.y +
                       LOOGA_MOSS_SAMPLE(_MossMap, uvZ) * weights.z;
    half4 mossMask = LOOGA_MOSS_SAMPLE(_MossMaskMap, uvX) * weights.x +
                     LOOGA_MOSS_SAMPLE(_MossMaskMap, uvY) * weights.y +
                     LOOGA_MOSS_SAMPLE(_MossMaskMap, uvZ) * weights.z;
    half3 normalX = UnpackNormalScale(LOOGA_MOSS_SAMPLE(_MossNormalMap, uvX), _MossNormalStrength);
    half3 normalY = UnpackNormalScale(LOOGA_MOSS_SAMPLE(_MossNormalMap, uvY), _MossNormalStrength);
    half3 normalZ = UnpackNormalScale(LOOGA_MOSS_SAMPLE(_MossNormalMap, uvZ), _MossNormalStrength);
    half3 mossNormal = LoogaMossTriplanarNormal(geometryNormal, weights, axisSign, normalX, normalY, normalZ);

    // Small clumps break the edge between the heights of the moss and the surface.
    float clump = LoogaMossValueNoise(positionWS * 3.1 + 41.3);
    half value = amount + (half)_MossHeightBlend * ((half)mossMask.b - 0.5h) + ((half)clump - 0.5h) * 0.25h;
    // The patch edge fades over a wide range of the amount, so thin moss gathers in the moss height lows first.
    half moss = saturate((value - 0.5h) * (half)_MossEdge + 0.5h) * smoothstep(0.0h, 0.6h, amount);
    [branch]
    if (moss < 0.002h) return;

    half variation = (half)LoogaMossValueNoise(positionWS * 0.17 + 61.7);
    half3 color = mossAlbedo.rgb * (half3)_MossTint.rgb * lerp(0.8h, 1.15h, variation);
    // The moss lies over the surface: its own normal, with a little of the surface shape under it.
    half3 mossSurface = normalize(lerp(mossNormal, normalWS, 0.25h));
    albedo = lerp(albedo, color, moss);
    normalWS = normalize(lerp(normalWS, mossSurface, moss));
    smoothness = lerp(smoothness, min((half)mossMask.a, 0.35h) * 0.6h, moss);
    // Occlusion of the moss texture, and a dark rim where the cushion meets the surface.
    half rim = saturate(moss * (1.0h - moss) * 4.0h);
    occlusion *= lerp(1.0h, (half)mossMask.g, moss) * (1.0h - rim * 0.4h);
}

#endif
#endif
