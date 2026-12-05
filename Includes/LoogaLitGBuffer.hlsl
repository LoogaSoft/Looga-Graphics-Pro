#ifndef LOOGA_LIT_GBUFFER_INCLUDED
#define LOOGA_LIT_GBUFFER_INCLUDED

// The G-buffer surface of LoogaSoft/Lit: the vertex function and the fragment values of its G-buffer pass, also used by
// its virtual geometry resolve (LoogaLitVgResolve.hlsl). Include Lighting.hlsl, LoogaLightingHelpers.hlsl,
// LoogaImpastoMaterial.hlsl, LoogaMoss.hlsl and, with _LOOGA_REGION_GRADE, LoogaLitRegionGrade.hlsl first.
// With LOOGA_LIT_VG_RESOLVE the surface has no screen derivatives: the texture samples take the UV steps LoogaLitUvDx and
// LoogaLitUvDy, the specular anti-aliasing takes LoogaLitNormalVariance, and the alpha clip is off (the masked rasters
// clip). The resolve sets these values before it calls LoogaLitGBufferFragment.

#if defined(LOOGA_LIT_VG_RESOLVE)
    static float2 LoogaLitUvDx;
    static float2 LoogaLitUvDy;
    static float LoogaLitNormalVariance;
    #define LOOGA_LIT_SAMPLE(textureName, samplerName, uv) SAMPLE_TEXTURE2D_GRAD(textureName, samplerName, uv, LoogaLitUvDx, LoogaLitUvDy)
    // The resolve gives the tangent sign in world space: a mirrored instance needs no extra sign.
    #define LOOGA_LIT_ODD_NEGATIVE_SCALE 1.0
#else
    #define LOOGA_LIT_SAMPLE(textureName, samplerName, uv) SAMPLE_TEXTURE2D(textureName, samplerName, uv)
    #define LOOGA_LIT_ODD_NEGATIVE_SCALE GetOddNegativeScale()
#endif

struct Attributes
{
    UNITY_VERTEX_INPUT_INSTANCE_ID
    float4 positionOS : POSITION;
    float3 normalOS : NORMAL;
    float4 tangentOS : TANGENT;
    float2 uv : TEXCOORD0;
    float2 staticLightmapUV : TEXCOORD1;
    float2 dynamicLightmapUV : TEXCOORD2;
    #if defined(_LOOGA_VERTEX_CAVITY)
        half4 color : COLOR;
    #endif
};

struct Varyings
{
    UNITY_VERTEX_INPUT_INSTANCE_ID
    float4 positionCS : SV_POSITION;
    float2 uv : TEXCOORD0;
    float3 normalWS : TEXCOORD1;
    float3 positionWS : TEXCOORD2;
    float4 tangentWS : TEXCOORD3;
    DECLARE_LIGHTMAP_OR_SH(staticLightmapUV, vertexSH, 4);
    float2 dynamicLightmapUV : TEXCOORD5;
    float4 probeOcclusion : TEXCOORD6;
    #if defined(_LOOGA_VERTEX_CAVITY)
        half cavity : TEXCOORD7;
    #endif
    #if defined(_LOOGA_IMPASTO)
        // Position relative to the camera, for precise screen derivatives far from the world origin.
        float3 positionRWS : TEXCOORD8;
    #endif
};

TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);
TEXTURE2D(_BumpMap); SAMPLER(sampler_BumpMap);
TEXTURE2D(_MetallicGlossMap);
TEXTURE2D(_SpecGlossMap);
TEXTURE2D(_OcclusionMap);
TEXTURE2D(_MaskMap); SAMPLER(sampler_MaskMap);
TEXTURE2D(_EmissionMap);

TEXTURE2D(_ThicknessMap);
LOOGA_DECLARE_MODEL_PARAMETER_TEXTURES;

Varyings Vert(Attributes input)
{
    UNITY_SETUP_INSTANCE_ID(input);
    Varyings output = (Varyings)0;
    UNITY_TRANSFER_INSTANCE_ID(input, output);
    VertexPositionInputs vertexInput = GetVertexPositionInputs(input.positionOS.xyz);
    VertexNormalInputs normalInput = GetVertexNormalInputs(input.normalOS, input.tangentOS);
    output.positionCS = vertexInput.positionCS;
    output.positionWS = vertexInput.positionWS;
    #if defined(_LOOGA_IMPASTO)
        output.positionRWS = vertexInput.positionWS - GetCameraPositionWS();
    #endif
    output.uv = TRANSFORM_TEX(input.uv, _BaseMap);
    output.normalWS = normalInput.normalWS;
    output.tangentWS = float4(normalInput.tangentWS, input.tangentOS.w);
    #if defined(_LOOGA_VERTEX_CAVITY)
        output.cavity = input.color.g;
    #endif
    OUTPUT_LIGHTMAP_UV(input.staticLightmapUV, unity_LightmapST, output.staticLightmapUV);
    #if defined(DYNAMICLIGHTMAP_ON)
        output.dynamicLightmapUV = input.dynamicLightmapUV.xy * unity_DynamicLightmapST.xy + unity_DynamicLightmapST.zw;
    #else
        output.dynamicLightmapUV = 0.0;
    #endif
    OUTPUT_SH4(vertexInput.positionWS, output.normalWS.xyz, GetWorldSpaceNormalizeViewDir(vertexInput.positionWS), output.vertexSH, output.probeOcclusion);
    return output;
}

// The G-buffer values of a pixel. The mesh pass calls UNITY_SETUP_INSTANCE_ID before this function.
LoogaGBufferOutput LoogaLitGBufferFragment(Varyings input, bool isFrontFace)
{
    LoogaGBufferOutput outGBuffer;
    #if defined(_LOOGA_IMPASTO)
        float3 impastoNormal = NormalizeNormalPerPixel(input.normalWS);
        impastoNormal = (!isFrontFace && _BackfaceNormalMode > 0.5) ? -impastoNormal : impastoNormal;
        float3 impastoPosition = input.positionWS;
        float impastoLod = LoogaImpastoMaterialLod(input.positionRWS);
        #if defined(_LOOGA_IMPASTO_PARALLAX)
            // The paint displaces the material's textures, so every later sample uses the shifted UV.
            float2x3 impastoUvGradients = LoogaImpastoUvGradients(input.positionRWS, input.uv, impastoNormal);
            float3 impastoOffset = LoogaImpastoParallaxOffset(impastoPosition, impastoNormal, impastoLod);
            input.uv += mul(impastoUvGradients, impastoOffset);
            impastoPosition += impastoOffset;
        #endif
    #endif
    half4 albedo = LOOGA_LIT_SAMPLE(_BaseMap, sampler_BaseMap, input.uv) * _BaseColor;
    #if defined(_LOOGA_REGION_GRADE)
        float gradeShade = LoogaLitGradeShade();
        albedo.rgb = VegetationGradeColor(albedo.rgb, gradeShade);
    #endif
    #if !defined(LOOGA_LIT_VG_RESOLVE)
        // Virtual geometry clips in its masked rasters: its resolve must not discard.
        if (_AlphaClip > 0.5) clip(albedo.a - _Cutoff);
    #endif
    half4 normalSample = LOOGA_LIT_SAMPLE(_BumpMap, sampler_BumpMap, input.uv);

    half metallic = 0.0;
    half occlusion = 1.0;
    half baseSmoothness = 0.5;
    half3 specularF0 = kDielectricSpec.rgb;

    #if defined(_SPECULAR_SETUP)
        half4 specGlossSample = LOOGA_LIT_SAMPLE(_SpecGlossMap, sampler_BaseMap, input.uv);
        half4 occlusionSample = LOOGA_LIT_SAMPLE(_OcclusionMap, sampler_BaseMap, input.uv);
        specularF0 = specGlossSample.rgb * _SpecColor.rgb;
        occlusion = lerp(1.0, occlusionSample.g, _OcclusionStrength);
        baseSmoothness = (_SmoothnessTextureChannel == 1.0) ? (albedo.a * _BaseSmoothnessScale) : (specGlossSample.a * _BaseSmoothnessScale);
    #else
        #if defined(_USE_MASK_MAP)
            half4 maskSample = LOOGA_LIT_SAMPLE(_MaskMap, sampler_MaskMap, input.uv);
            metallic = maskSample.r;
            occlusion = maskSample.g;
            baseSmoothness = maskSample.a * _BaseSmoothnessScale;
        #else
            half4 metallicSample = LOOGA_LIT_SAMPLE(_MetallicGlossMap, sampler_BaseMap, input.uv);
            metallic = metallicSample.r * _Metallic;
            half4 occlusionSample = LOOGA_LIT_SAMPLE(_OcclusionMap, sampler_BaseMap, input.uv);
            occlusion = lerp(1.0, occlusionSample.g, _OcclusionStrength);
            baseSmoothness = (_SmoothnessTextureChannel == 1.0) ? (albedo.a * _BaseSmoothnessScale) : (metallicSample.a * _BaseSmoothnessScale);
        #endif
    #endif

    half3 normalTS = UnpackNormalScale(normalSample, _BumpScale);
    half sign = input.tangentWS.w * LOOGA_LIT_ODD_NEGATIVE_SCALE;
    half3 bitangentWS = cross(input.normalWS, input.tangentWS.xyz) * sign;
    half3x3 tangentToWorld = half3x3(input.tangentWS.xyz, bitangentWS, input.normalWS);
    half3 normalWS = TransformTangentToWorld(normalTS, tangentToWorld);
    normalWS = NormalizeNormalPerPixel(normalWS);
    normalWS = (!isFrontFace && _BackfaceNormalMode > 0.5) ? -normalWS : normalWS;
    #if defined(_LOOGA_IMPASTO)
        LoogaApplyImpasto(impastoPosition, impastoNormal, impastoLod, normalWS, occlusion, baseSmoothness);
    #endif
    #if defined(_LOOGA_VERTEX_CAVITY)
        half cavityShade = 1.0h - (half)input.cavity * (half)_VertexCavityStrength;
        occlusion *= cavityShade;
        albedo.rgb *= lerp(1.0h, cavityShade, 0.6h);
    #endif
    #if defined(_LOOGA_MOSS)
        // The normal-mapped normal: meshes baked with hard edges at their UV seams have vertex normals that
        // jump there, and the moss edge followed the UV islands.
        half3 mossAlbedo = albedo.rgb;
        LoogaApplyMoss(input.positionWS, normalWS, mossAlbedo, normalWS, baseSmoothness, occlusion);
        albedo.rgb = mossAlbedo;
    #endif
    ApplyLoogaDBuffer(input.positionCS, albedo.rgb, normalWS, metallic, specularF0, occlusion, baseSmoothness);
    #if defined(LOOGA_LIT_VG_RESOLVE)
        baseSmoothness = 1.0 - LoogaFilterSpecularRoughness(1.0 - baseSmoothness, LoogaLitNormalVariance);
    #else
        baseSmoothness = 1.0 - LoogaSpecularAntiAliasRoughness(1.0 - baseSmoothness, input.normalWS);
    #endif

    half3 emission = 0.0;
    #if defined(_EMISSION)
        emission = LOOGA_LIT_SAMPLE(_EmissionMap, sampler_BaseMap, input.uv).rgb * _EmissionColor.rgb;
    #endif
    half3 diffuseColor = GetLoogaDiffuseColor(albedo.rgb, metallic, specularF0);
    half perceptualRoughness = 1.0 - baseSmoothness;
    half4 modelParameters = LOOGA_SAMPLE_MODEL_PARAMETERS(input.uv);
    half3 bakedGI;
    half4 shadowMask;
    LOOGA_SAMPLE_UNOCCLUDED_BAKED_LIGHTING(input, normalWS, perceptualRoughness, modelParameters, bakedGI, shadowMask);
    half3 ambientDiffuse = EvaluateLoogaBakedDiffuse(diffuseColor, bakedGI, occlusion);

    uint loogaFlags = GetLoogaCommonMaterialFlags();

    #if defined(_USE_BACKLIGHTING)
        half thickness = LOOGA_LIT_SAMPLE(_ThicknessMap, sampler_BaseMap, input.uv).r;
        half transmissionMask = (1.0 - thickness) * _TransmissionStrength;
        outGBuffer.GBuffer3 = PackLoogaGBufferLighting(emission, ambientDiffuse, transmissionMask, input.positionWS,
            normalWS);
    #else
        outGBuffer.GBuffer3 = PackLoogaGBufferLighting(emission, ambientDiffuse, 0.0h, input.positionWS, normalWS);
    #endif

    outGBuffer.GBuffer0 = half4(albedo.rgb, PackLoogaMaterialFlags(loogaFlags));
    half3 packedSpecular = PackLoogaGBufferSpecular(metallic, specularF0);
    outGBuffer.GBuffer1 = half4(packedSpecular, occlusion);
    outGBuffer.GBuffer2 = half4(PackGBufferNormal(normalWS), baseSmoothness);
    FillLoogaGBufferExtraOutputs(outGBuffer, input.positionCS.z, shadowMask);
    return outGBuffer;
}

#endif
