#ifndef LOOGA_LIGHTING_HELPERS_INCLUDED
#define LOOGA_LIGHTING_HELPERS_INCLUDED

#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaScatteringPacking.hlsl"

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/BRDF.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/GlobalIllumination.hlsl"
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/CommonLighting.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaIndirectLighting.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLeafTransmission.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaSkyVisibility.hlsl"
#if defined(LOOGA_DEFERRED_GBUFFER_INPUT)
    #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/GBufferInput.hlsl"
#else
    #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/GBufferCommon.hlsl"
#endif

#if defined(_DBUFFER)
    #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DBuffer.hlsl"
#endif
TEXTURE2D_X(_GTBNTexture);

float _GTBNDirectLightStrength;
float _GTBNIndirectLightStrength;
int _LoogaGTBNEnabled;
int _LoogaBentNormalsEnabled;
int _LoogaGTBNDebugMode;
int _LoogaAdvancedMaterialDataEnabled;
int _LoogaHasSSSSProfileTexture;
int _LoogaSubsurfaceScatteringEnabled;

#ifndef LOOGA_SHADOW_GLOBALS_DECLARED
#define LOOGA_SHADOW_GLOBALS_DECLARED
float _LoogaShadowsEnabled;
#endif

half GetLoogaMainLightDirectOcclusion(half occlusion)
{
    // Looga Shadows owns directional visibility. Broad GTBN accessibility is
    // indirect data and must not replace the main light's shadow visibility.
    return _LoogaShadowsEnabled >= 0.5 ? 1.0h : saturate(occlusion);
}

half GetLoogaGTBNDirectOcclusion(half occlusion)
{
    half enabledStrength = saturate(_GTBNDirectLightStrength) * saturate((half)_LoogaGTBNEnabled);
    return lerp(1.0h, saturate(occlusion), enabledStrength);
}

static const uint LOOGA_MATERIAL_FLAG_ENVIRONMENT_REFLECTIONS_OFF = 16u;
static const uint LOOGA_MATERIAL_FLAG_DUAL_LOBE = 32u;
static const uint LOOGA_MATERIAL_FLAG_ADVANCED_DATA = 64u;
static const uint LOOGA_MATERIAL_FLAG_MARKER = 128u;

uint GetLoogaCommonMaterialFlags()
{
    uint flags = 0u;

    #if defined(LOOGA_DYNAMIC_MATERIAL_OPTIONS)
        if (_SPECULARHIGHLIGHTS_OFF)
            flags |= kMaterialFlagSpecularHighlightsOff;
    #elif defined(_SPECULARHIGHLIGHTS_OFF)
        flags |= kMaterialFlagSpecularHighlightsOff;
    #endif

    #if defined(LOOGA_DYNAMIC_MATERIAL_OPTIONS)
        if (_ENVIRONMENTREFLECTIONS_OFF)
            flags |= LOOGA_MATERIAL_FLAG_ENVIRONMENT_REFLECTIONS_OFF;
    #elif defined(_ENVIRONMENTREFLECTIONS_OFF)
        flags |= LOOGA_MATERIAL_FLAG_ENVIRONMENT_REFLECTIONS_OFF;
    #endif

    #if defined(_SPECULAR_SETUP)
        flags |= kMaterialFlagSpecularSetup;
    #endif

    #if !defined(LOOGA_LITE_MATERIAL)
        flags |= LOOGA_MATERIAL_FLAG_ADVANCED_DATA;
    #endif

    #if defined(LOOGA_DYNAMIC_MATERIAL_OPTIONS)
        if (_RECEIVE_SHADOWS_OFF)
            flags |= kMaterialFlagReceiveShadowsOff;
    #elif defined(_RECEIVE_SHADOWS_OFF)
        flags |= kMaterialFlagReceiveShadowsOff;
    #endif

    #if defined(LIGHTMAP_ON) && defined(_MIXED_LIGHTING_SUBTRACTIVE)
        flags |= kMaterialFlagSubtractiveMixedLighting;
    #endif

    return flags;
}

half PackLoogaMaterialFlags(uint flags)
{
    return PackGBufferMaterialFlags(flags | LOOGA_MATERIAL_FLAG_MARKER);
}

half GetLoogaMetallicReflectivity(half metallic)
{
    return half(1.0) - OneMinusReflectivityMetallic(metallic);
}

half3 GetLoogaDiffuseColor(half3 albedo, half metallic, half3 specularF0)
{
    #if defined(_SPECULAR_SETUP)
        return albedo * (half(1.0) - ReflectivitySpecular(specularF0));
    #else
        return albedo * OneMinusReflectivityMetallic(metallic);
    #endif
}

half3 PackLoogaGBufferSpecular(half metallic, half3 specularF0)
{
    #if defined(_SPECULAR_SETUP)
        return specularF0;
    #else
        return half3(GetLoogaMetallicReflectivity(metallic), 0.0h, 0.0h);
    #endif
}

// Returns the GBuffer1 G value that marks a thin leaf. Metallic workflow materials do not use GBuffer1 G and B.
// A Looga material can write this value instead of drawing the SSSSProfile marker pass. The Looga lighting pass then
// lights the pixel with the leaf transmission. GBuffer3 alpha must hold the strength times the leaf geometry term.
// The 8 bits: bit 7 turns on the leaf contact shadow (_LoogaLeafContactShadows), bits 0 to 6 hold the strength in 127
// steps of LOOGA_THIN_LEAF_STRENGTH_RANGE (UnpackLoogaThinLeaf). A strength below one step writes 0: no thin leaf.
// The Looga foliage virtual geometry resolve writes no contact shadow, as the SSSSProfile marker of its meshes.
half PackLoogaThinLeafStrength(half transmissionStrength, bool contactShadow)
{
    uint level = (uint)round(saturate(transmissionStrength / LOOGA_THIN_LEAF_STRENGTH_RANGE) * 127.0);
    return level == 0u ? 0.0h : (half)((level + (contactShadow ? 128u : 0u)) / 255.0);
}

// The thin leaf mark with the leaf contact shadow (the Looga Terrain procedural grass).
half PackLoogaThinLeafStrength(half transmissionStrength)
{
    return PackLoogaThinLeafStrength(transmissionStrength, true);
}

// Reads a GBuffer1 G value of PackLoogaThinLeafStrength: the strength (0 for no thin leaf) and the contact shadow bit.
half UnpackLoogaThinLeaf(half packed, out bool contactShadow)
{
    uint code = (uint)round(saturate(packed) * 255.0h);
    contactShadow = code >= 128u;
    return (half)(code & 127u) * (half)(LOOGA_THIN_LEAF_STRENGTH_RANGE / 127.0);
}

// Returns the GBuffer1 B value that holds the main light occlusion of a canopy above the pixel, for example the grass
// above a point low in a meadow. The Looga lighting pass multiplies the main light shadow by 1 - B for metallic workflow
// Looga materials. Other materials write 0 there, which keeps the full main light.
half PackLoogaCanopyShadow(half sunVisibility)
{
    return saturate(1.0h - sunVisibility);
}

#define LOOGA_DECL_SV_TARGET(idx) SV_Target##idx
#define LOOGA_DECL_OPT_GBUFFER_TARGET(type, name, idx) type name : LOOGA_DECL_SV_TARGET(GBUFFER_IDX_AFTER(idx))

struct LoogaGBufferOutput
{
    half4 GBuffer0 : SV_Target0;
    half4 GBuffer1 : SV_Target1;
    half4 GBuffer2 : SV_Target2;
    half4 GBuffer3 : SV_Target3;

    #if defined(GBUFFER_FEATURE_DEPTH)
    LOOGA_DECL_OPT_GBUFFER_TARGET(float, depth, GBUFFER_IDX_R_DEPTH);
    #endif

    #if defined(GBUFFER_FEATURE_SHADOWMASK)
    LOOGA_DECL_OPT_GBUFFER_TARGET(half4, shadowMask, GBUFFER_IDX_RGBA_SHADOWMASK);
    #endif

    #if defined(GBUFFER_FEATURE_RENDERING_LAYERS)
    LOOGA_DECL_OPT_GBUFFER_TARGET(uint, meshRenderingLayers, GBUFFER_IDX_R_RENDERING_LAYERS);
    #endif
};

#undef LOOGA_DECL_SV_TARGET
#undef LOOGA_DECL_OPT_GBUFFER_TARGET

void FillLoogaGBufferExtraOutputs(inout LoogaGBufferOutput output, float positionCSZ, half4 shadowMask)
{
    #if defined(GBUFFER_FEATURE_DEPTH)
        output.depth = positionCSZ;
    #endif

    #if defined(GBUFFER_FEATURE_SHADOWMASK)
        output.shadowMask = shadowMask;
    #endif

    #if defined(GBUFFER_FEATURE_RENDERING_LAYERS)
        output.meshRenderingLayers = EncodeMeshRenderingLayer();
    #endif
}

void ApplyLoogaReceiveShadowOption(inout Light light)
{
    #if defined(LOOGA_DYNAMIC_MATERIAL_OPTIONS)
        if (_RECEIVE_SHADOWS_OFF)
            light.shadowAttenuation = 1.0;
    #elif defined(_RECEIVE_SHADOWS_OFF)
        light.shadowAttenuation = 1.0;
    #endif
}

void ApplyLoogaScreenSpaceDirectAO(inout Light light, float2 normalizedScreenSpaceUV)
{
    #if defined(_SCREEN_SPACE_OCCLUSION) && !defined(_SURFACE_TYPE_TRANSPARENT)
        light.color *= GetScreenSpaceAmbientOcclusion(normalizedScreenSpaceUV).directAmbientOcclusion;
    #endif
}

bool LoogaLightMatchesRenderingLayer(Light light, uint meshRenderingLayers)
{
    #if defined(_LIGHT_LAYERS)
        return IsMatchingLightLayer(light.layerMask, meshRenderingLayers);
    #else
        return true;
    #endif
}

void ApplyLoogaDBuffer(float4 positionCS, inout half3 albedo, inout half3 normalWS, inout half metallic, inout half3 specularF0, inout half occlusion, inout half smoothness)
{
    #if defined(_DBUFFER)
        SurfaceData surfaceData = (SurfaceData)0;
        surfaceData.albedo = albedo;
        surfaceData.normalTS = half3(0.0h, 0.0h, 1.0h);
        surfaceData.metallic = metallic;
        surfaceData.specular = specularF0;
        surfaceData.occlusion = occlusion;
        surfaceData.smoothness = smoothness;
        surfaceData.alpha = 1.0h;

        InputData inputData = (InputData)0;
        inputData.normalWS = normalWS;
        ApplyDecalToSurfaceData(positionCS, surfaceData, inputData);

        albedo = surfaceData.albedo;
        normalWS = inputData.normalWS;
        metallic = surfaceData.metallic;
        specularF0 = surfaceData.specular;
        occlusion = surfaceData.occlusion;
        smoothness = surfaceData.smoothness;
    #endif
}

half3 GetLoogaDirectSpecularF0(half3 f0)
{
    #if defined(LOOGA_DYNAMIC_MATERIAL_OPTIONS)
        return _SPECULARHIGHLIGHTS_OFF ? half3(0.0h, 0.0h, 0.0h) : f0;
    #elif defined(_SPECULARHIGHLIGHTS_OFF)
        return half3(0.0h, 0.0h, 0.0h);
    #else
        return f0;
    #endif
}

bool LoogaEnvironmentReflectionsEnabled()
{
    #if defined(LOOGA_DYNAMIC_MATERIAL_OPTIONS)
        return !_ENVIRONMENTREFLECTIONS_OFF;
    #elif defined(_ENVIRONMENTREFLECTIONS_OFF)
        return false;
    #else
        return true;
    #endif
}

float SchlickFresnel(float input)
{
    float v = saturate(1.0 - input);
    return v * v * v * v * v;
}

float3 FresnelSchlick(float3 f0, float cosTheta)
{
    float specularEnabled = step(1e-5, max(f0.r, max(f0.g, f0.b)));
    return (f0 + (1.0 - f0) * SchlickFresnel(cosTheta)) * specularEnabled;
}

float3 FresnelSchlickRoughness(float3 f0, float cosTheta, float perceptualRoughness)
{
    return f0 + (max(1.0 - perceptualRoughness, f0) - f0) * SchlickFresnel(cosTheta);
}

float3 Fresnel(float3 f0, float cosTheta, float perceptualRoughness)
{
    return FresnelSchlickRoughness(f0, cosTheta, perceptualRoughness);
}

float NDF(float roughness, float NoH)
{
    roughness = max(roughness, 0.002);
    float a2 = roughness * roughness;
    float NoH2 = NoH * NoH;
    float c = (NoH2 * (a2 - 1.0)) + 1.0;
    return a2 / max(PI * c * c, 1e-7);
}

float GSF(float NoL, float NoV, float roughness)
{
    roughness = max(roughness, 0.002);
    float k = ((roughness * 1.0) * (roughness * 1.0)) / 8.0;
    float l = NoL / (NoL * (1.0 - k) + k);
    float v = NoV / (NoV * (1.0 - k) + k);
    return max(l * v, 1e-7);
}

// Single-scattering directional albedo of GGX with height-correlated Smith masking for f0 = 1, by NoV (u) and perceptual roughness
// (v). Built by LoogaSpecularEnergyLut.
TEXTURE2D(_LoogaSpecularEnergyLut);
int _LoogaSpecularEnergyCompensation;
#define LOOGA_SPECULAR_ENERGY_LUT_SIZE 32.0

// A single-scattering microfacet BRDF loses the light that bounces between microfacets more than once, so rough
// surfaces, rough metals most of all, come out too dark. Scaling specular by 1 + f0 (1 / E - 1), where E is the
// single-scattering albedo, returns it (Kulla and Conty 2017; Fdez-Aguera 2019). One when compensation is off.
float3 GetLoogaSpecularEnergyCompensation(float3 f0, float perceptualRoughness, float NoV)
{
    if (_LoogaSpecularEnergyCompensation == 0)
        return 1.0;

    float2 uv = (float2(saturate(NoV), saturate(perceptualRoughness)) * (LOOGA_SPECULAR_ENERGY_LUT_SIZE - 1.0) + 0.5) /
        LOOGA_SPECULAR_ENERGY_LUT_SIZE;
    float albedo = max(SAMPLE_TEXTURE2D_LOD(_LoogaSpecularEnergyLut, sampler_LinearClamp, uv, 0).r, 0.05);
    return 1.0 + f0 * (1.0 / albedo - 1.0);
}

// The compensation for the pixel being shaded. LoogaSetSpecularEnergyCompensation computes it once and the specular
// functions apply it to every light and to reflections. One until a pass sets it.
static float3 s_LoogaSpecularEnergyCompensation = 1.0;

void LoogaSetSpecularEnergyCompensation(float3 f0, float perceptualRoughness, float NoV)
{
    s_LoogaSpecularEnergyCompensation = GetLoogaSpecularEnergyCompensation(f0, perceptualRoughness, NoV);
}

// x: screen-space variance scale, y: largest roughness squared the filter may add, z: enabled.
float4 _LoogaSpecularAAParams;

// Geometric specular anti-aliasing (Kaplanyan et al. 2016; Tokuyoshi and Kaplanyan 2019). Where the surface curves
// quickly across a pixel, the highlight widens to cover it instead of flickering.
float LoogaFilterSpecularRoughness(float perceptualRoughness, float normalVariance)
{
    if (_LoogaSpecularAAParams.z < 0.5)
        return perceptualRoughness;

    float roughness = PerceptualRoughnessToRoughness(perceptualRoughness);
    float kernel = min(2.0 * _LoogaSpecularAAParams.x * normalVariance, _LoogaSpecularAAParams.y);
    return RoughnessToPerceptualRoughness(sqrt(saturate(roughness * roughness + kernel)));
}

// Measures the curvature on the interpolated vertex normal, which stays stable as the camera moves by fractions of
// a pixel; the normal-mapped normal does not, and filtering by it adds flicker. Uses screen-space derivatives, so
// call it outside dynamic branches.
float LoogaSpecularAntiAliasRoughness(float perceptualRoughness, float3 vertexNormalWS)
{
    float3 normalWS = normalize(vertexNormalWS);
    float3 alongX = ddx(normalWS);
    float3 alongY = ddy(normalWS);
    return LoogaFilterSpecularRoughness(perceptualRoughness, dot(alongX, alongX) + dot(alongY, alongY));
}

float3 EvaluateLoogaDirectGGXSpecular(float3 f0, float roughness, float NoL, float NoV, float NoH, float VoH)
{
    float3 ndf = NDF(roughness, NoH);
    float3 fresnel = FresnelSchlick(f0, VoH);
    float gsf = GSF(NoL, NoV, roughness);
    return (fresnel * ndf * gsf) / max((4.0 * NoL * NoV), 1e-7) * s_LoogaSpecularEnergyCompensation;
}

float LoogaBurleySmithGGX(float NoX, float alphaG)
{
    float alphaG2 = alphaG * alphaG;
    return 1.0 / max(NoX + sqrt(alphaG2 + NoX * NoX - alphaG2 * NoX * NoX), 1e-7);
}

float GetLoogaBurleyAlphaG(float perceptualRoughness)
{
    float alphaG = 0.5 + saturate(perceptualRoughness) * 0.5;
    return alphaG * alphaG;
}

float3 EvaluateLoogaBurleyMatchedGGXSpecular(float3 f0, float perceptualRoughness, float NoL, float NoV, float NoH, float VoH)
{
    float alpha = perceptualRoughness * perceptualRoughness;
    float alphaG = GetLoogaBurleyAlphaG(perceptualRoughness);
    float3 fresnel = FresnelSchlick(f0, VoH);
    float distribution = NDF(alpha, NoH);
    float geometry = LoogaBurleySmithGGX(NoL, alphaG) * LoogaBurleySmithGGX(NoV, alphaG);
    return fresnel * distribution * geometry * s_LoogaSpecularEnergyCompensation;
}

float3 EvaluateLoogaDirectBeckmannSpecular(float3 f0, float roughness, float NoL, float NoV, float NoH, float VoH)
{
    float alpha = max(roughness, 0.045);
    float alpha2 = alpha * alpha;
    float NoH2 = max(NoH * NoH, 1e-5);
    float distribution = exp((NoH2 - 1.0) / max(alpha2 * NoH2, 1e-5)) / max(PI * alpha2 * NoH2 * NoH2, 1e-5);
    float3 fresnel = FresnelSchlick(f0, VoH);
    float perceptualRoughness = sqrt(saturate(roughness));
    float alphaG = GetLoogaBurleyAlphaG(perceptualRoughness);
    float geometry = LoogaBurleySmithGGX(NoL, alphaG) * LoogaBurleySmithGGX(NoV, alphaG);
    // The GGX compensation approximates Beckmann's, whose lobe loses energy similarly.
    return fresnel * distribution * geometry * s_LoogaSpecularEnergyCompensation;
}

float LoogaPerceptualRoughnessFromPhongExponent(float exponent)
{
    float alpha = sqrt(2.0 / max(exponent + 2.0, 3.0));
    return sqrt(saturate(alpha));
}

float3 EvaluateLoogaGGXIndirect(float3 f0, float samplePerceptualRoughness, float occlusion, float3 viewDirWS, float3 bentNormalWS, float NoV, float3 posWS, float2 uv, float fresnelPower, float specularOcclusion)
{
    float3 result = 0.0;
    if (_LoogaModelReflectionsEnabled > 0.5)
    {
        result = EvaluateLoogaModelAwareReflection(LOOGA_REFLECTION_FAMILY_GGX, f0, samplePerceptualRoughness, occlusion, viewDirWS, bentNormalWS, NoV, posWS, uv) * saturate(specularOcclusion);
    }
    else
    {
        samplePerceptualRoughness = saturate(samplePerceptualRoughness);
        half3 reflectVector = reflect(-viewDirWS, bentNormalWS);
        half3 environmentRadiance = GlossyEnvironmentReflection(reflectVector, posWS, samplePerceptualRoughness, 1.0, uv);
        float roughness = samplePerceptualRoughness * samplePerceptualRoughness;
        float surfaceReduction = 1.0 / (roughness * roughness + 1.0);
        float reflectivity = max(max(f0.r, f0.g), f0.b);
        float grazingTerm = saturate(1.0 - samplePerceptualRoughness + reflectivity);
        float fresnel = pow(saturate(1.0 - NoV), fresnelPower);
        float3 environmentFresnel = lerp(f0, grazingTerm.xxx, fresnel);
        result = environmentRadiance * environmentFresnel * surfaceReduction * saturate(occlusion * specularOcclusion);
    }
    return result;
}

float3 EvaluateLoogaPhongIndirect(float3 f0, float exponent, float occlusion, float3 viewDirWS, float3 bentNormalWS, float NoV, float3 posWS, float2 uv, float strength)
{
    float3 result = 0.0;
    if (_LoogaModelReflectionsEnabled > 0.5)
    {
        float customEnvRoughness = LoogaPerceptualRoughnessFromPhongExponent(exponent);
        result = EvaluateLoogaModelAwareReflection(LOOGA_REFLECTION_FAMILY_PHONG, f0, customEnvRoughness, occlusion, viewDirWS, bentNormalWS, NoV, posWS, uv) * max(strength, 0.0);
    }
    else
    {
        half3 reflectVector = reflect(-viewDirWS, bentNormalWS);
        float envRoughness = LoogaPerceptualRoughnessFromPhongExponent(exponent);
        half3 environmentRadiance = GlossyEnvironmentReflection(reflectVector, posWS, envRoughness, 1.0, uv);
        float3 fresnel = FresnelSchlick(f0, NoV);
        result = environmentRadiance * fresnel * saturate(occlusion) * max(strength, 0.0);
    }
    return result;
}

float3 EvaluateLoogaBeckmannIndirect(float3 f0, float perceptualRoughness, float occlusion, float3 viewDirWS, float3 bentNormalWS, float NoV, float3 posWS, float2 uv)
{
    float3 result = 0.0;
    if (_LoogaModelReflectionsEnabled > 0.5)
    {
        result = EvaluateLoogaModelAwareReflection(LOOGA_REFLECTION_FAMILY_BECKMANN, f0, perceptualRoughness, occlusion, viewDirWS, bentNormalWS, NoV, posWS, uv);
    }
    else
    {
        // URP reflection probes are GGX-prefiltered. A modest remap best matches the
        // narrower Beckmann tail without requiring a second probe convolution set.
        float beckmannProbeRoughness = saturate(perceptualRoughness * 0.88 + 0.015);
        result = EvaluateLoogaGGXIndirect(f0, beckmannProbeRoughness, occlusion, viewDirWS, bentNormalWS, NoV, posWS, uv, 5.0, 1.0);
    }
    return result;
}

float3 EvaluateLoogaSelectableIndirect(int model, float3 f0, float perceptualRoughness, float occlusion, float3 viewDirWS, float3 bentNormalWS, float NoV, float3 posWS, float2 uv)
{
    float3 result = 0.0;
    if (model == 1)
    {
        result = EvaluateLoogaBeckmannIndirect(f0, perceptualRoughness, occlusion, viewDirWS, bentNormalWS, NoV, posWS, uv);
    }
    else if (model == 2)
    {
        float exponent = exp2(lerp(11.0, 1.0, saturate(perceptualRoughness)));
        result = EvaluateLoogaPhongIndirect(f0, exponent, occlusion, viewDirWS, bentNormalWS, NoV, posWS, uv, 1.0);
    }
    else
    {
        result = EvaluateLoogaGGXIndirect(f0, perceptualRoughness, occlusion, viewDirWS, bentNormalWS, NoV, posWS, uv, 5.0, 1.0);
    }
    return result;
}

float3 EvaluateSecondaryGGXLobe(float3 f0, float secondaryRoughness, float3 normalWS, float3 lightDir, float3 viewDir, float NoV, float3 radiance, float lobeMix)
{
    float NoL = saturate(dot(normalWS, lightDir));
    if (NoL <= 0.0) return 0.0;

    float3 H = SafeNormalize(lightDir + viewDir);
    float NoH = saturate(dot(normalWS, H));
    float VoH = saturate(dot(viewDir, H));

    secondaryRoughness = max(saturate(secondaryRoughness), 0.08);
    float roughness2 = secondaryRoughness * secondaryRoughness;
    float3 specular = EvaluateLoogaDirectGGXSpecular(f0, roughness2, NoL, NoV, NoH, VoH);
    return specular * radiance * NoL * PI * lobeMix;
}

float3 EvaluateLoogaAmbientProbe(float3 normalWS)
{
    #if defined(EVALUATE_SH_VERTEX) || defined(EVALUATE_SH_MIXED)
        half3 ambient = EvaluateAmbientProbeSRGB(normalWS);
    #else
        half3 ambient = SampleSHPixel(half3(0.0, 0.0, 0.0), normalWS);
    #endif

    return ambient;
}

float3 EvaluateLoogaAmbientDiffuse(float3 diffuseColor, float3 normalWS, float occlusion)
{
    half3 ambient = EvaluateLoogaAmbientProbe(normalWS);
    return diffuseColor * ambient * occlusion;
}

// The baked light of a point in open air: without the sky visibility (GetLoogaSkyVisibility).
float3 FinalizeLoogaUnoccludedBakedGI(float3 bakedGI, float3 positionWS, half3 normalWS, half4 shadowMask)
{
    Light mainLight = GetMainLight(TransformWorldToShadowCoord(positionWS), positionWS, shadowMask);
    MixRealtimeAndBakedGI(mainLight, normalWS, bakedGI, shadowMask);
    return bakedGI;
}

// LOOGA_SAMPLE_UNOCCLUDED_BAKED_LIGHTING: the baked light (lightmaps, probes, the sky light SH) without the sky
// visibility. G-buffer passes write it with PackLoogaGBufferLighting, so the Looga lighting pass applies the visibility
// once per pixel.
#if defined(_SCREEN_SPACE_IRRADIANCE)
    #define LOOGA_SAMPLE_UNOCCLUDED_BAKED_LIGHTING(input, normalWS, perceptualRoughness, modelParameters, bakedGI, shadowMask) { \
        shadowMask = half4(1.0h, 1.0h, 1.0h, 1.0h); \
        bakedGI = SAMPLE_GI(_ScreenSpaceIrradiance, input.positionCS.xy); \
        bakedGI = FinalizeLoogaUnoccludedBakedGI(bakedGI, input.positionWS, normalWS, shadowMask); \
    }
#elif defined(DYNAMICLIGHTMAP_ON)
    #define LOOGA_SAMPLE_UNOCCLUDED_BAKED_LIGHTING(input, normalWS, perceptualRoughness, modelParameters, bakedGI, shadowMask) { \
        shadowMask = SAMPLE_SHADOWMASK(input.staticLightmapUV); \
        bakedGI = SAMPLE_GI(input.staticLightmapUV, input.dynamicLightmapUV, input.vertexSH, normalWS); \
        bakedGI += SampleLoogaAuxiliaryLightmaps(input.staticLightmapUV, normalWS, GetWorldSpaceNormalizeViewDir(input.positionWS), perceptualRoughness, modelParameters); \
        bakedGI = FinalizeLoogaUnoccludedBakedGI(bakedGI, input.positionWS, normalWS, shadowMask); \
    }
#elif defined(LIGHTMAP_ON) && defined(DIRLIGHTMAP_COMBINED)
    #define LOOGA_SAMPLE_UNOCCLUDED_BAKED_LIGHTING(input, normalWS, perceptualRoughness, modelParameters, bakedGI, shadowMask) { \
        shadowMask = SAMPLE_SHADOWMASK(input.staticLightmapUV); \
        bakedGI = SampleLoogaDirectionalLightmap(input.staticLightmapUV, normalWS, input.normalWS, GetWorldSpaceNormalizeViewDir(input.positionWS), perceptualRoughness, modelParameters); \
        bakedGI += SampleLoogaAuxiliaryLightmaps(input.staticLightmapUV, normalWS, GetWorldSpaceNormalizeViewDir(input.positionWS), perceptualRoughness, modelParameters); \
        bakedGI = FinalizeLoogaUnoccludedBakedGI(bakedGI, input.positionWS, normalWS, shadowMask); \
    }
#elif !defined(LIGHTMAP_ON) && (defined(PROBE_VOLUMES_L1) || defined(PROBE_VOLUMES_L2))
    #define LOOGA_SAMPLE_UNOCCLUDED_BAKED_LIGHTING(input, normalWS, perceptualRoughness, modelParameters, bakedGI, shadowMask) { \
        shadowMask = half4(1.0h, 1.0h, 1.0h, 1.0h); \
        bakedGI = SAMPLE_GI(input.vertexSH, GetAbsolutePositionWS(input.positionWS), normalWS, GetWorldSpaceNormalizeViewDir(input.positionWS), input.positionCS.xy, input.probeOcclusion, shadowMask); \
        half loogaVolumeWeight; \
        half3 loogaVolumeGI = SampleLoogaRadianceProbeVolume(input.positionWS, normalWS, GetWorldSpaceNormalizeViewDir(input.positionWS), perceptualRoughness, modelParameters, loogaVolumeWeight); \
        bakedGI = lerp(bakedGI, loogaVolumeGI, loogaVolumeWeight); \
        bakedGI = FinalizeLoogaUnoccludedBakedGI(bakedGI, input.positionWS, normalWS, shadowMask); \
    }
#elif defined(LIGHTMAP_ON)
    #define LOOGA_SAMPLE_UNOCCLUDED_BAKED_LIGHTING(input, normalWS, perceptualRoughness, modelParameters, bakedGI, shadowMask) { \
        shadowMask = SAMPLE_SHADOWMASK(input.staticLightmapUV); \
        bakedGI = SAMPLE_GI(input.staticLightmapUV, input.vertexSH, normalWS); \
        bakedGI += SampleLoogaAuxiliaryLightmaps(input.staticLightmapUV, normalWS, GetWorldSpaceNormalizeViewDir(input.positionWS), perceptualRoughness, modelParameters); \
        bakedGI = FinalizeLoogaUnoccludedBakedGI(bakedGI, input.positionWS, normalWS, shadowMask); \
    }
#else
    #define LOOGA_SAMPLE_UNOCCLUDED_BAKED_LIGHTING(input, normalWS, perceptualRoughness, modelParameters, bakedGI, shadowMask) { \
        shadowMask = SAMPLE_SHADOWMASK(input.staticLightmapUV); \
        bakedGI = SAMPLE_GI(input.staticLightmapUV, input.vertexSH, normalWS); \
        half loogaVolumeWeight; \
        half3 loogaVolumeGI = SampleLoogaRadianceProbeVolume(input.positionWS, normalWS, GetWorldSpaceNormalizeViewDir(input.positionWS), perceptualRoughness, modelParameters, loogaVolumeWeight); \
        bakedGI = lerp(bakedGI, loogaVolumeGI, loogaVolumeWeight); \
        bakedGI = FinalizeLoogaUnoccludedBakedGI(bakedGI, input.positionWS, normalWS, shadowMask); \
    }
#endif

// The baked light times the sky visibility of the pixel: the sky ambient is only as strong as the sky that the point
// sees (cave volume, tree canopies).
#define LOOGA_SAMPLE_BAKED_LIGHTING(input, normalWS, perceptualRoughness, modelParameters, bakedGI, shadowMask) { \
    LOOGA_SAMPLE_UNOCCLUDED_BAKED_LIGHTING(input, normalWS, perceptualRoughness, modelParameters, bakedGI, shadowMask); \
    bakedGI *= GetLoogaPixelSkyVisibility(input.positionWS, normalWS); \
}

// 1 when the Looga lighting pass applies the sky visibility to GBuffer3 (LoogaLightingFeature sets it per camera: the
// lighting pass runs and the camera color has a float alpha). 0: the G-buffer passes apply it.
int _LoogaDeferredSkyVisibility;

// GBuffer3 of a Looga G-buffer pass: the emission plus the baked diffuse light, with the sky visibility applied once.
// bakedDiffuse is without the visibility (LOOGA_SAMPLE_UNOCCLUDED_BAKED_LIGHTING). As Unreal applies sky occlusion in
// its deferred sky pass, the Looga lighting pass applies it once per pixel: overlapping foliage fragments paid it many
// times per pixel here. The lighting pass cannot split the emission from the baked light, so a fragment with emission
// applies it here. The alpha (transmission) of a pixel that the lighting pass must occlude is stored as -1 - alpha.
half4 PackLoogaGBufferLighting(half3 emission, half3 bakedDiffuse, half alpha, float3 positionWS, half3 normalWS)
{
    if (_LoogaDeferredSkyVisibility != 0 && all(emission <= 0.0h))
        return half4(bakedDiffuse, -1.0h - alpha);

    return half4(emission + bakedDiffuse * GetLoogaPixelSkyVisibility(positionWS, normalWS), alpha);
}

// The alpha that PackLoogaGBufferLighting received, and whether the lighting pass must apply the sky visibility.
half UnpackLoogaGBufferLightingAlpha(half packedAlpha, out bool appliesSkyVisibility)
{
    appliesSkyVisibility = packedAlpha < -0.5h;
    return appliesSkyVisibility ? -1.0h - packedAlpha : packedAlpha;
}

float3 EvaluateLoogaBakedDiffuse(float3 diffuseColor, half3 bakedGI, float occlusion)
{
    return diffuseColor * bakedGI * occlusion;
}

float GetLoogaSafePerceptualRoughness(float perceptualRoughness)
{
    return max(perceptualRoughness, 0.08);
}

float GetLoogaMetalIndirectOcclusion(float occlusion, float metallic)
{
    return saturate(occlusion);
}

// How strongly reflections that normal maps bend below the geometric surface fade out.
#define LOOGA_HORIZON_OCCLUSION_FADE 1.0

// Fraction of the indirect specular lobe that reaches the surface. Ambient occlusion becomes a visibility
// cone around the bent normal that limits the reflection lobe by roughness (Jimenez et al. 2016), relative to
// the unoccluded value so open surfaces keep their reflections. Reflections that normal maps send below the
// geometric surface fade out (horizon occlusion), and light that inter-reflects in bright cavities returns
// (multi-bounce). Pass the shading normal as the geometric normal when it is unknown.
// The nearby surfaces leave a cone around the bent normal open. The bent normal knows nothing about the sky visibility of the larger
// scene (caves, tree crowns), so that has its own cone around the normal. One narrow cone around the bent normal gave bright spots on
// dense grass in a dark forest.
float GetLoogaSpecularOcclusion(float3 viewDirWS, float3 normalWS, float3 bentNormalWS, float3 geometricNormalWS,
    float occlusion, float skyVisibility, float perceptualRoughness, float3 f0)
{
    float roughness = max(perceptualRoughness, 0.01);
    float occluded = min(GetSpecularOcclusionFromBentAO(viewDirWS, bentNormalWS, normalWS, saturate(occlusion), roughness),
        GetSpecularOcclusionFromBentAO(viewDirWS, normalWS, normalWS, saturate(skyVisibility), roughness));
    float open = GetSpecularOcclusionFromBentAO(viewDirWS, normalWS, normalWS, 1.0, roughness);
    float visibility = saturate(occluded / max(open, 0.0001));
    visibility = Luminance(GTAOMultiBounce(visibility, f0));
    visibility *= GetHorizonOcclusion(viewDirWS, normalWS, geometricNormalWS, LOOGA_HORIZON_OCCLUSION_FADE);
    return saturate(visibility);
}

float3 EvaluateTransmission(float3 scatteringColor, float scatterWidth, float ambientScatterStrength,
    float transmissionShadowSoftness, float rimPower, float distortion, float3 lightDir,
    float3 viewDirWS, float3 normalWS, float3 unshadowedLightRadiance,
    float shadowAttenuation, float transmissionMask)
{
    if (_LoogaBacklightingEnabled == 0 || transmissionMask <= 0.0)
        return 0.0;

    float3 N = SafeNormalize(normalWS);
    float3 L = SafeNormalize(lightDir);
    float3 V = SafeNormalize(viewDirWS);
    float backFacing = saturate(-dot(N, L));
    if (backFacing <= 0.0)
        return 0.0;

    float3 bentLight = SafeNormalize(L + N * saturate(distortion));
    float forwardPhase = saturate(dot(V, -bentLight));
    float scatterPower = lerp(10.0, 1.25, saturate(scatterWidth / 5.0));
    float directionalGlow = pow(forwardPhase, scatterPower);
    float edge = pow(saturate(1.0 - abs(dot(N, V))), max(rimPower, 1.0));
    float broadBacklight = pow(backFacing, lerp(2.0, 0.5, saturate(ambientScatterStrength / 5.0)));
    float lobeProfile = broadBacklight * directionalGlow * lerp(0.35, 1.0, edge);
    // A thin surface lets light through to its far side as a diffuse emitter.
    // The diffuse profile uses only the angle between the light and the surface.
    float transmissionProfile = lerp(lobeProfile, backFacing, saturate(_LoogaBacklightDiffuseTransmission));
    float transmissionIntensity = transmissionProfile * max(scatterWidth, 0.1) * 0.5;
    float falloffExponent = lerp(8.0, 1.0, saturate(transmissionShadowSoftness));
    float softShadow = pow(saturate(shadowAttenuation), falloffExponent);
    return scatteringColor * unshadowedLightRadiance * transmissionIntensity * softShadow *
        transmissionMask * max(_LoogaBacklightingIntensity, 0.0);
}

#endif
