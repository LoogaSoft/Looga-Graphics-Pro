#ifndef LOOGA_FOLIAGE_GBUFFER_INCLUDED
#define LOOGA_FOLIAGE_GBUFFER_INCLUDED
// The G-buffer values of the Looga foliage shaders: the body of the G-buffer pass (LoogaFoliageGBufferPass.hlsl), also
// used by the virtual geometry resolve (LoogaFoliageVgResolvePass.hlsl). Include the input file, Lighting.hlsl and
// LoogaLightingHelpers.hlsl first.
// With LOOGA_FOLIAGE_VG_RESOLVE: the specular anti-aliasing takes LoogaFoliageNormalVariance (no screen derivatives),
// and a thin leaf writes the GBuffer1 G mark without the leaf contact shadow (PackLoogaThinLeafStrength), because
// virtual geometry draws no SSSSProfile pass. The Looga lighting pass gives the mark the same leaf transmission as the
// profile marker.

LoogaGBufferOutput LoogaFoliageGBuffer(FoliageVaryings input, bool isFrontFace)
{
    LoogaFoliageSurface surface = LoogaFoliageGetSurface(input);
    LoogaFoliageCover(surface, input, isFrontFace);
    LoogaFoliageCanopyShade(surface, input);
    half3 normalWS = LoogaFoliageNormalWS(input, surface.normalTS, isFrontFace);
#if defined(LOOGA_FOLIAGE_THIN_LEAF) && defined(_USE_BACKLIGHTING)
    half3 visibleLeafNormalWS = LoogaFoliageVisibleNormalWS(input, surface.normalTS, isFrontFace);
#endif
    normalWS = LoogaFoliageCrownNormal(normalWS, input);
#if defined(LOOGA_FOLIAGE_RVT_GROUND)
    LoogaFoliageGround(input.positionWS, surface.albedo, normalWS, surface.smoothness, surface.metallic, surface.occlusion);
#endif
    ApplyLoogaDBuffer(input.positionCS, surface.albedo, normalWS, surface.metallic, surface.specularF0, surface.occlusion, surface.smoothness);
#if defined(LOOGA_FOLIAGE_VG_RESOLVE)
    surface.smoothness = 1.0 - LoogaFilterSpecularRoughness(1.0 - surface.smoothness, LoogaFoliageNormalVariance);
#else
    surface.smoothness = 1.0 - LoogaSpecularAntiAliasRoughness(1.0 - surface.smoothness, input.normalWS);
#endif
    half3 diffuseColor = GetLoogaDiffuseColor(surface.albedo, surface.metallic, surface.specularF0);
    half perceptualRoughness = 1.0 - surface.smoothness;
    half4 modelParameters = LOOGA_SAMPLE_MODEL_PARAMETERS(input.uv);
    half3 bakedGI;
    half4 shadowMask;
    LOOGA_SAMPLE_UNOCCLUDED_BAKED_LIGHTING(input, normalWS, perceptualRoughness, modelParameters, bakedGI, shadowMask);
    half3 ambientDiffuse = EvaluateLoogaBakedDiffuse(diffuseColor, bakedGI, surface.occlusion);
    half3 emission = LOOGA_FOLIAGE_EMISSION(surface, input, bakedGI);

    LoogaGBufferOutput output;
    output.GBuffer0 = half4(surface.albedo, PackLoogaMaterialFlags(GetLoogaCommonMaterialFlags()));
#if defined(LOOGA_FOLIAGE_THIN_LEAF) && defined(_USE_BACKLIGHTING)
    // Sky and bounce light that passes through the leaf from behind it.
    half3 backBakedGI;
    half4 backShadowMask;
    LOOGA_SAMPLE_UNOCCLUDED_BAKED_LIGHTING(input, -normalWS, perceptualRoughness, modelParameters, backBakedGI,
        backShadowMask);
    ambientDiffuse += EvaluateLoogaLeafAmbientTransmission(surface.albedo * surface.transmission, backBakedGI,
        surface.occlusion);
    // The deferred pass has no leaf normal, so the leaf geometry term of the main light goes into the alpha.
    half lightingAlpha = surface.transmission * LoogaLeafTransmissionGeometry(visibleLeafNormalWS, _MainLightPosition.xyz);
#elif defined(_USE_BACKLIGHTING)
    half lightingAlpha = surface.transmission;
#else
    half lightingAlpha = 0.0h;
#endif
    output.GBuffer3 = PackLoogaGBufferLighting(emission, ambientDiffuse, lightingAlpha, input.positionWS, normalWS);
    output.GBuffer1 = half4(PackLoogaGBufferSpecular(surface.metallic, surface.specularF0), surface.occlusion);
#if defined(LOOGA_FOLIAGE_VG_RESOLVE) && defined(LOOGA_FOLIAGE_THIN_LEAF) && defined(_USE_BACKLIGHTING)
    output.GBuffer1.g = PackLoogaThinLeafStrength(_TransmissionStrength, false);
#endif
    output.GBuffer2 = half4(PackGBufferNormal(normalWS), surface.smoothness);
    FillLoogaGBufferExtraOutputs(output, input.positionCS.z, shadowMask);
    return output;
}

#endif
