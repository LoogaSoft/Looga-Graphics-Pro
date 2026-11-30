// Deferred G-buffer pass of the Looga foliage shaders. Include it with #include_with_pragmas inside the pass.
// The shader's HLSLINCLUDE block must include the foliage input file first (see LoogaFoliageCommon.hlsl).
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

LoogaGBufferOutput LoogaFoliageGBufferFragment(FoliageVaryings input, bool isFrontFace : SV_IsFrontFace)
{
    UNITY_SETUP_INSTANCE_ID(input);
#if defined(LOD_FADE_CROSSFADE)
    LODFadeCrossFade(input.positionCS);
#endif
    LoogaFoliageSurface surface = LoogaFoliageGetSurface(input);
    LoogaFoliageCover(surface, input, isFrontFace);
    LoogaFoliageCanopyShade(surface, input);
    half3 normalWS = LoogaFoliageNormalWS(input, surface.normalTS, isFrontFace);
#if defined(LOOGA_FOLIAGE_THIN_LEAF) && defined(_USE_BACKLIGHTING)
    half3 visibleLeafNormalWS = LoogaFoliageVisibleNormalWS(input, surface.normalTS, isFrontFace);
#endif
    normalWS = LoogaFoliageCrownNormal(normalWS, input);
#if defined(LOOGA_FOLIAGE_RVT_GROUND)
    LoogaFoliageGround(input.positionWS, surface.albedo, normalWS, surface.smoothness, surface.metallic);
#endif
    ApplyLoogaDBuffer(input.positionCS, surface.albedo, normalWS, surface.metallic, surface.specularF0, surface.occlusion, surface.smoothness);
    surface.smoothness = 1.0 - LoogaSpecularAntiAliasRoughness(1.0 - surface.smoothness, input.normalWS);
    half3 diffuseColor = GetLoogaDiffuseColor(surface.albedo, surface.metallic, surface.specularF0);
    half perceptualRoughness = 1.0 - surface.smoothness;
    half4 modelParameters = LOOGA_SAMPLE_MODEL_PARAMETERS(input.uv);
    half3 bakedGI;
    half4 shadowMask;
    LOOGA_SAMPLE_BAKED_LIGHTING(input, normalWS, perceptualRoughness, modelParameters, bakedGI, shadowMask);
    half3 ambientDiffuse = EvaluateLoogaBakedDiffuse(diffuseColor, bakedGI, surface.occlusion) +
        LOOGA_FOLIAGE_EMISSION(surface, input, bakedGI);

    LoogaGBufferOutput output;
    output.GBuffer0 = half4(surface.albedo, PackLoogaMaterialFlags(GetLoogaCommonMaterialFlags()));
#if defined(LOOGA_FOLIAGE_THIN_LEAF) && defined(_USE_BACKLIGHTING)
    // Sky and bounce light that passes through the leaf from behind it.
    half3 backBakedGI;
    half4 backShadowMask;
    LOOGA_SAMPLE_BAKED_LIGHTING(input, -normalWS, perceptualRoughness, modelParameters, backBakedGI, backShadowMask);
    ambientDiffuse += EvaluateLoogaLeafAmbientTransmission(surface.albedo * surface.transmission, backBakedGI,
        surface.occlusion);
    // The deferred pass has no leaf normal, so the leaf geometry term of the main light goes into the alpha.
    output.GBuffer3 = half4(ambientDiffuse,
        surface.transmission * LoogaLeafTransmissionGeometry(visibleLeafNormalWS, _MainLightPosition.xyz));
#elif defined(_USE_BACKLIGHTING)
    output.GBuffer3 = half4(ambientDiffuse, surface.transmission);
#else
    output.GBuffer3 = half4(ambientDiffuse, 0);
#endif
    output.GBuffer1 = half4(PackLoogaGBufferSpecular(surface.metallic, surface.specularF0), surface.occlusion);
    output.GBuffer2 = half4(PackGBufferNormal(normalWS), surface.smoothness);
    FillLoogaGBufferExtraOutputs(output, input.positionCS.z, shadowMask);
    return output;
}
