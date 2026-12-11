// Forward lit pass of the Looga foliage shaders. Include it with #include_with_pragmas inside the pass.
// The shader's HLSLINCLUDE block must include the foliage input file first (see LoogaFoliageCommon.hlsl).
// No include guard: pragmas must stay outside preprocessor conditions.
#pragma target 4.5
#pragma multi_compile_instancing
#pragma multi_compile _ LOD_FADE_CROSSFADE
#pragma vertex LoogaFoliageVertex
#pragma fragment LoogaFoliageForwardFragment
#pragma shader_feature_local_fragment _USE_BACKLIGHTING
#pragma shader_feature_local_fragment _MASKMAP
#pragma shader_feature_local_fragment _ _LOOGA_COVERING
#pragma dynamic_branch_local_fragment _ _RECEIVE_SHADOWS_OFF
#pragma dynamic_branch_local_fragment _ _SPECULARHIGHLIGHTS_OFF
#pragma dynamic_branch_local_fragment _ _ENVIRONMENTREFLECTIONS_OFF
#pragma multi_compile _ EVALUATE_SH_MIXED EVALUATE_SH_VERTEX
#pragma multi_compile_fragment _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
#pragma multi_compile_fragment _ _ADDITIONAL_LIGHTS
#pragma multi_compile_fragment _ _CLUSTER_LIGHT_LOOP
#pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
#pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
#pragma multi_compile_fragment _ _LIGHT_COOKIES
#pragma multi_compile_fragment _ _DBUFFER_MRT1 _DBUFFER_MRT2 _DBUFFER_MRT3
#pragma multi_compile_fragment _ _LIGHT_LAYERS
#pragma multi_compile _ LIGHTMAP_SHADOW_MIXING
#pragma multi_compile _ SHADOWS_SHADOWMASK
#pragma multi_compile _ _SHADOWS_SOFT
#pragma multi_compile_fragment _ _SCREEN_SPACE_IRRADIANCE
#pragma multi_compile _ DIRLIGHTMAP_COMBINED
#pragma multi_compile _ LIGHTMAP_ON
#pragma multi_compile_fragment _ LIGHTMAP_BICUBIC_SAMPLING
#pragma multi_compile _ DYNAMICLIGHTMAP_ON
#pragma multi_compile _ USE_LEGACY_LIGHTMAPS
#include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/ProbeVolumeVariants.hlsl"
#pragma require cubearray
#include_with_pragmas "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLightingModelKeywords.hlsl"
#define LOOGA_DYNAMIC_MATERIAL_OPTIONS 1
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLightingHelpers.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaMasterLighting.hlsl"

half4 LoogaFoliageForwardFragment(FoliageVaryings input, bool isFrontFace : SV_IsFrontFace) : SV_Target
{
    UNITY_SETUP_INSTANCE_ID(input);
#if defined(LOD_FADE_CROSSFADE)
    LODFadeCrossFade(input.positionCS);
#endif
    LoogaFoliageSurface surface = LoogaFoliageGetSurface(input);
    LoogaFoliageCover(surface, input, isFrontFace);
    LoogaFoliageCanopyShade(surface, input);
    half3 normalWS = LoogaFoliageNormalWS(input, surface.normalTS, isFrontFace);
    normalWS = LoogaFoliageCrownNormal(normalWS, input);
#if defined(LOOGA_FOLIAGE_RVT_GROUND)
    LoogaFoliageGround(input.positionWS, surface.albedo, normalWS, surface.smoothness, surface.metallic, surface.occlusion);
#endif
    ApplyLoogaDBuffer(input.positionCS, surface.albedo, normalWS, surface.metallic, surface.specularF0, surface.occlusion, surface.smoothness);
    half perceptualRoughness = LoogaSpecularAntiAliasRoughness(1.0 - surface.smoothness, input.normalWS);
#if defined(LOOGA_FOLIAGE_METALLIC_F0) && !defined(_SPECULAR_SETUP)
    half3 f0 = lerp(kDielectricSpec.rgb, surface.albedo, surface.metallic);
#else
    half3 f0 = surface.specularF0;
#endif
    half3 diffuseColor = GetLoogaDiffuseColor(surface.albedo, surface.metallic, f0);
    half3 directF0 = GetLoogaDirectSpecularF0(f0);

    float3 viewDirWS = SafeNormalize(GetCameraPositionWS() - input.positionWS);
    float NoV = saturate(dot(normalWS, viewDirWS));
    LoogaSetSpecularEnergyCompensation(f0, perceptualRoughness, NoV);
    half4 modelParameters = LOOGA_SAMPLE_MODEL_PARAMETERS(input.uv);
    half3 bakedGI;
    half4 shadowMask;
    LOOGA_SAMPLE_BAKED_LIGHTING(input, normalWS, perceptualRoughness, modelParameters, bakedGI, shadowMask);
    float2 screenUV = GetNormalizedScreenSpaceUV(input.positionCS);
    float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);

    Light mainLight = GetMainLight(shadowCoord, input.positionWS, shadowMask);
    ApplyLoogaReceiveShadowOption(mainLight);
    ApplyLoogaScreenSpaceDirectAO(mainLight, screenUV);
    uint meshRenderingLayers = GetMeshRenderingLayer();
    float3 color = EvaluateLoogaAdditionalLight(mainLight, meshRenderingLayers, diffuseColor, directF0, perceptualRoughness,
        normalWS, 1.0, viewDirWS, NoV, modelParameters, false, false, 0.0, 0.0);

#if defined(LOOGA_FOLIAGE_THIN_LEAF) && defined(_USE_BACKLIGHTING)
    half3 visibleLeafNormalWS = LoogaFoliageVisibleNormalWS(input, surface.normalTS, isFrontFace);
    half3 leafTransmittance = surface.albedo * surface.transmission;
    color += EvaluateLoogaLeafTransmissionLight(mainLight, meshRenderingLayers, leafTransmittance,
        visibleLeafNormalWS, viewDirWS, false);
    color += EvaluateLoogaAdditionalLeafTransmissions(input.positionWS, screenUV, shadowMask, leafTransmittance,
        visibleLeafNormalWS, viewDirWS, false);
    // Sky and bounce light that passes through the leaf from behind it.
    half3 backBakedGI;
    half4 backShadowMask;
    LOOGA_SAMPLE_BAKED_LIGHTING(input, -normalWS, perceptualRoughness, modelParameters, backBakedGI, backShadowMask);
    color += EvaluateLoogaLeafAmbientTransmission(leafTransmittance, backBakedGI, surface.occlusion);
#elif defined(_USE_BACKLIGHTING)
    half3 subsurfaceColor = LOOGA_FOLIAGE_SUBSURFACE_COLOR(input);
    color += EvaluateLoogaAdditionalBacklight(mainLight, meshRenderingLayers,
        subsurfaceColor, _ScatterWidth, _AmbientScatterStrength,
        _TransmissionShadowSoftness, _BacklightRimPower,
        _BacklightDistortion, normalWS, viewDirWS, surface.transmission, false);
    color += EvaluateLoogaAdditionalBacklights(input.positionWS, screenUV,
        shadowMask, subsurfaceColor, _ScatterWidth,
        _AmbientScatterStrength, _TransmissionShadowSoftness,
        _BacklightRimPower, _BacklightDistortion, normalWS, viewDirWS,
        surface.transmission, false);
#endif

    color += EvaluateLoogaAdditionalLights(diffuseColor, directF0, perceptualRoughness, normalWS, 1.0, viewDirWS, NoV,
        modelParameters, input.positionWS, screenUV, shadowMask, false, false, 0.0, 0.0);
    color += EvaluateLoogaBakedDiffuse(diffuseColor, bakedGI, surface.occlusion);
    color += LOOGA_FOLIAGE_EMISSION(surface, input, bakedGI);
    if (LoogaEnvironmentReflectionsEnabled())
    {
#if defined(LOOGA_FOLIAGE_METALLIC_F0)
        half indirectOcclusion = GetLoogaMetalIndirectOcclusion(surface.occlusion, surface.metallic);
#else
        half indirectOcclusion = surface.occlusion;
#endif
        color += EvaluateGlobalLoogaIndirect(f0, perceptualRoughness, indirectOcclusion, viewDirWS, normalWS, normalWS,
            NoV, input.positionWS, input.uv, modelParameters);
    }
    return half4(color, 1.0);
}
