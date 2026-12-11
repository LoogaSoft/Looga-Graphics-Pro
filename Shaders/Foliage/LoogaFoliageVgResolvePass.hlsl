// Virtual geometry resolve of the Looga foliage shaders: their "VgResolve" pass (contract: LoogaVgResolve.hlsl).
// Include it with #include_with_pragmas inside the pass, after #define LOOGA_FOLIAGE_VG_RESOLVE 1 and the foliage input
// file. No include guard: pragmas must stay outside preprocessor conditions.
// The material is LoogaFoliageVgShade (LoogaFoliageVgShade.hlsl).
#pragma target 4.5
#pragma vertex VgResolveVertex
#pragma fragment LoogaFoliageVgResolveFragment
#pragma shader_feature_local_fragment _USE_BACKLIGHTING
#pragma shader_feature_local_fragment _MASKMAP
#pragma shader_feature_local_fragment _ _LOOGA_COVERING
#pragma dynamic_branch_local_fragment _ _RECEIVE_SHADOWS_OFF
#pragma dynamic_branch_local_fragment _ _SPECULARHIGHLIGHTS_OFF
#pragma dynamic_branch_local_fragment _ _ENVIRONMENTREFLECTIONS_OFF
#pragma multi_compile_fragment _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
#pragma multi_compile_fragment _ EVALUATE_SH_MIXED EVALUATE_SH_VERTEX
#pragma multi_compile_fragment _ _SCREEN_SPACE_IRRADIANCE
#pragma multi_compile_fragment _ SHADOWS_SHADOWMASK
#pragma multi_compile_fragment _ _RENDER_PASS_ENABLED
#pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
#pragma multi_compile_fragment _ _DBUFFER_MRT1 _DBUFFER_MRT2 _DBUFFER_MRT3
#include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/RenderingLayers.hlsl"
#include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/ProbeVolumeVariants.hlsl"
#pragma require cubearray
#include "LoogaFoliageVgShade.hlsl"

#ifndef LOOGA_FOLIAGE_VG_RESOLVE_PASS_INCLUDED
#define LOOGA_FOLIAGE_VG_RESOLVE_PASS_INCLUDED

LoogaGBufferOutput LoogaFoliageVgResolveFragment(float4 pixel : SV_POSITION, out float depth : SV_Depth)
{
    VgResolvePixel p;
    if (!VgLoadResolvePixel(pixel.xy, p)) discard;

    depth = p.depth;
    return LoogaFoliageVgShade(p, pixel.xy);
}

#endif
