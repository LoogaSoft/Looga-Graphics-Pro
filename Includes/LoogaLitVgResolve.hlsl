#ifndef LOOGA_LIT_VG_RESOLVE_INCLUDED
#define LOOGA_LIT_VG_RESOLVE_INCLUDED

// Virtual geometry resolve of LoogaSoft/Lit: its "VgResolve" pass (contract: LoogaVgResolve.hlsl). For each pixel of a
// virtual geometry instance it rebuilds the values that Vert and the interpolation give a mesh pixel, with their pixel
// steps, and runs the G-buffer surface of the mesh pass (LoogaLitGBufferFragment, LoogaLitGBuffer.hlsl).
// Differences from the mesh path: the tangent frame comes from the triangle (VgResolveTriangleTangent; virtual geometry
// stores no tangents), probes sample per pixel, and there are no lightmaps. Impasto and SSSS do not run here: the shader
// tag VgUnsupportedKeywords keeps such materials on meshes.
//
// The pass includes Lighting.hlsl and LoogaLightingHelpers.hlsl before this file. This file includes the surface files
// itself, so that its switches are defined before them.

#define LOOGA_LIT_VG_RESOLVE 1
#define LOOGA_MOSS_POSITION_STEPS 1
// The object pivot for the region grade: the position of the instance matrix.
static float3 LoogaLitVgPivot;
#define LOOGA_LIT_GRADE_PIVOT LoogaLitVgPivot

#include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgResolve.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaMoss.hlsl"
#if defined(_LOOGA_REGION_GRADE)
    #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLitRegionGrade.hlsl"
#endif
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLitGBuffer.hlsl"

LoogaGBufferOutput LitVgResolveFragment(float4 pixel : SV_POSITION, out float depth : SV_Depth)
{
    VgResolvePixel p;
    if (!VgLoadResolvePixel(pixel.xy, p)) discard;

    depth = p.depth;
    VgAttribute uv = VgResolveAttribute(p, VG_CHANNEL_UV0);
    VgAttribute normal = VgResolveNormal(p);

    // The values that Vert and the interpolation give a mesh pixel.
    Varyings input = (Varyings)0;
    input.positionCS = float4(pixel.xy, depth, 1.0);
    input.positionWS = p.positionWS;
    input.uv = uv.value.xy * _BaseMap_ST.xy + _BaseMap_ST.zw;
    input.normalWS = normal.value.xyz;
    input.tangentWS = VgResolveTriangleTangent(p, VG_CHANNEL_UV0, input.normalWS);
    #if defined(_LOOGA_VERTEX_CAVITY)
        input.cavity = (half)VgResolveAttribute(p, VG_CHANNEL_COLOR).value.g;
    #endif
    OUTPUT_SH4(p.positionWS, input.normalWS, GetWorldSpaceNormalizeViewDir(p.positionWS), input.vertexSH,
        input.probeOcclusion);

    // The pixel steps that replace the screen derivatives of the mesh pass.
    LoogaLitUvDx = uv.dx.xy * _BaseMap_ST.xy;
    LoogaLitUvDy = uv.dy.xy * _BaseMap_ST.xy;
    #if defined(_LOOGA_MOSS)
        LoogaMossPositionDx = p.positionDx;
        LoogaMossPositionDy = p.positionDy;
    #endif
    // As LoogaSpecularAntiAliasRoughness: the change of the normalized vertex normal over one pixel step.
    float3 unitNormal = normalize(normal.value.xyz);
    float3 normalDx = normalize(normal.value.xyz + normal.dx.xyz) - unitNormal;
    float3 normalDy = normalize(normal.value.xyz + normal.dy.xyz) - unitNormal;
    LoogaLitNormalVariance = dot(normalDx, normalDx) + dot(normalDy, normalDy);
    LoogaLitVgPivot = float3(p.instance.objectToWorld._m03, p.instance.objectToWorld._m13,
        p.instance.objectToWorld._m23);

    return LoogaLitGBufferFragment(input, VgResolveFrontFace(p));
}

#endif
