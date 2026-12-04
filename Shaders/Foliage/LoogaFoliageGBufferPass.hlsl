// Deferred G-buffer pass of the Looga foliage shaders. Include it with #include_with_pragmas inside the pass.
// Include the foliage input file first (see LoogaFoliageCommon.hlsl).
// No include guard: pragmas must stay outside preprocessor conditions.
#pragma target 4.5
#pragma multi_compile_instancing
#pragma multi_compile _ LOD_FADE_CROSSFADE
#pragma vertex LoogaFoliageVertex
#pragma fragment LoogaFoliageGBufferFragment
#pragma shader_feature_local_fragment _USE_BACKLIGHTING
#pragma shader_feature_local_fragment _MASKMAP
#pragma shader_feature_local_fragment _ _LOOGA_COVERING
#pragma dynamic_branch_local_fragment _ _RECEIVE_SHADOWS_OFF
#pragma dynamic_branch_local_fragment _ _SPECULARHIGHLIGHTS_OFF
#pragma dynamic_branch_local_fragment _ _ENVIRONMENTREFLECTIONS_OFF
#pragma multi_compile_fragment _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
#pragma multi_compile _ EVALUATE_SH_MIXED EVALUATE_SH_VERTEX
#pragma multi_compile_fragment _ _SCREEN_SPACE_IRRADIANCE
#pragma multi_compile _ LIGHTMAP_SHADOW_MIXING
#pragma multi_compile _ SHADOWS_SHADOWMASK
#pragma multi_compile _ DIRLIGHTMAP_COMBINED
#pragma multi_compile _ LIGHTMAP_ON
#pragma multi_compile_fragment _ LIGHTMAP_BICUBIC_SAMPLING
#pragma multi_compile _ DYNAMICLIGHTMAP_ON
#pragma multi_compile _ USE_LEGACY_LIGHTMAPS
#pragma multi_compile_fragment _ _RENDER_PASS_ENABLED
#pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
#pragma multi_compile_fragment _ _DBUFFER_MRT1 _DBUFFER_MRT2 _DBUFFER_MRT3
#include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/RenderingLayers.hlsl"
#include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/ProbeVolumeVariants.hlsl"
#pragma require cubearray
#define LOOGA_DISABLE_MODEL_REFLECTIONS 1
#define LOOGA_DYNAMIC_MATERIAL_OPTIONS 1
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLightingHelpers.hlsl"
#include "LoogaFoliageGBuffer.hlsl"

LoogaGBufferOutput LoogaFoliageGBufferFragment(FoliageVaryings input, bool isFrontFace : SV_IsFrontFace)
{
    UNITY_SETUP_INSTANCE_ID(input);
#if defined(LOD_FADE_CROSSFADE)
    LODFadeCrossFade(input.positionCS);
#endif
    return LoogaFoliageGBuffer(input, isFrontFace);
}
