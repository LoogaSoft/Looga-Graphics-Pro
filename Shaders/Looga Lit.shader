Shader "LoogaSoft/Lit"
{
    Properties
    {
        [MainTexture] _BaseMap ("Albedo", 2D) = "white" {}
        [MainColor] _BaseColor ("Base Color", Color) = (1, 1, 1, 1)
        [Enum(Specular, 0, Metallic, 1)] _WorkflowMode ("Workflow Mode", Float) = 1.0
        [Enum(Opaque, 0, Transparent, 1)] _Surface ("Surface Type", Float) = 0.0
        _Cull ("Render Face", Float) = 2.0
        [Enum(Mirror, 0, Flip, 1)] _BackfaceNormalMode ("Backface Normals", Float) = 0.0
        [ToggleUI] _AlphaClip ("Alpha Clipping", Float) = 0.0
        _Cutoff ("Alpha Cutoff", Range(0.0, 1.0)) = 0.5
        [ToggleUI] _ReceiveShadows ("Receive Shadows", Float) = 1.0
        [HideInInspector] _Blend ("__blend", Float) = 0.0
        [HideInInspector] _SrcBlend ("__src", Float) = 1.0
        [HideInInspector] _DstBlend ("__dst", Float) = 0.0
        [HideInInspector] _SrcBlendAlpha ("__srcA", Float) = 1.0
        [HideInInspector] _DstBlendAlpha ("__dstA", Float) = 0.0
        [HideInInspector] _ZWrite ("__zw", Float) = 1.0
        [HideInInspector] _AlphaToMask ("__alphaToMask", Float) = 0.0
        [HideInInspector] _QueueOffset ("Queue Offset", Float) = 0.0
        _BumpMap ("Normal Map", 2D) = "bump" {}
        _BumpScale ("Normal Scale", Float) = 1.0

        [Toggle(_USE_MASK_MAP)] _UseMaskMap ("Use Mask Map", Float) = 0.0
        _MaskMap ("Mask (R:Met, G:AO, A:Smooth)", 2D) = "white" {}
        _MetallicGlossMap ("Metallic Map", 2D) = "white" {}
        _SpecColor ("Specular", Color) = (0.2, 0.2, 0.2, 1.0)
        _SpecGlossMap ("Specular Map", 2D) = "white" {}
        _Metallic ("Metallic", Range(0, 1)) = 0.0
        _OcclusionMap ("Occlusion Map", 2D) = "white" {}
        _OcclusionStrength ("Occlusion Strength", Range(0, 1)) = 1.0
        [Enum(Met Alpha, 0, Alb Alpha, 1)] _SmoothnessTextureChannel ("Smoothness Source", Float) = 0.0
        _BaseSmoothnessScale ("Smoothness", Range(0, 1)) = 0.5
        _EmissionMap("Emission Map", 2D) = "white" {}
        [HDR] _EmissionColor ("Emission Color", Color) = (0, 0, 0, 1)

        _OrenNayarSigma ("Oren-Nayar Sigma", Range(0, 90)) = 30.0
        _MinnaertK ("Minnaert k", Range(0, 2)) = 0.7
        _OverwatchWrap ("Overwatch Wrap", Range(0, 0.5)) = 0.08
        _ArkaneBandCount ("Arkane Band Count", Range(1, 8)) = 3.0
        _ArkaneBandFeather ("Arkane Band Feather", Range(0.01, 0.5)) = 0.15
        [Enum(GGX, 0, Beckmann Approx., 1, Phong, 2)] _MinnaertIndirectSpecularModel ("Minnaert Indirect", Float) = 1.0
        [Enum(GGX, 0, Beckmann Approx., 1, Phong, 2)] _OrenNayarIndirectSpecularModel ("Oren-Nayar Indirect", Float) = 0.0

        [Toggle(_USE_SSSS)] _UseSSSS ("Enable SSSS", Float) = 0.0
        _SubsurfaceColor ("Subsurface Color", Color) = (0.85, 0.4, 0.25, 1.0)
        _AmbientScatterStrength ("Ambient Scatter Strength", Range(0.0, 5.0)) = 1.0
        _ScatterWidth ("Scatter Width", Range(0.1, 5.0)) = 2.0
        _ThicknessMap ("Thickness Map (Black=Glow, White=Solid)", 2D) = "black" {}
        _TransmissionStrength ("Transmission Strength", Range(0.0, 5.0)) = 1.0
        _TransmissionShadowSoftness ("Transmission Shadow Softness", Range(0.0, 1.0)) = 0.5
        [Toggle(_USE_BACKLIGHTING)] _UseBacklighting ("Enable Backlighting", Float) = 0.0
        _BacklightRimPower ("Backlight Rim Tightness", Range(1.0, 16.0)) = 4.0
        _BacklightDistortion ("Backlight Distortion", Range(0.0, 1.0)) = 0.2

        [ToggleOff] _SpecularHighlights("Specular Highlights", Float) = 1.0
        [ToggleOff] _EnvironmentReflections("Environment Reflections", Float) = 1.0

        [Toggle(_LOOGA_IMPASTO)] _Impasto ("Impasto", Float) = 0.0
        [NoScaleOffset] _ImpastoStrokeMap ("Stroke Map", 2D) = "gray" {}
        _ImpastoTileSize ("Stroke Tile Size", Range(0.05, 20.0)) = 1.5
        _ImpastoStrength ("Normal Strength", Range(0.0, 4.0)) = 1.0
        _ImpastoDetailReplacement ("Detail Replacement", Range(0.0, 1.0)) = 0.6
        _ImpastoSharpness ("Projection Sharpness", Range(1.0, 16.0)) = 4.0
        _ImpastoCellsPerTile ("Cells Per Tile", Range(0.25, 4.0)) = 1.0
        _ImpastoRotation ("Stroke Rotation", Range(0.0, 1.0)) = 1.0
        _ImpastoOverlap ("Overlap Sharpness", Range(0.0, 1.0)) = 0.7
        _ImpastoCavity ("Cavity Occlusion", Range(0.0, 1.0)) = 0.5
        _ImpastoRidgeGloss ("Ridge Gloss", Range(-1.0, 1.0)) = 0.2
        [Toggle(_LOOGA_IMPASTO_PARALLAX)] _ImpastoParallax ("Deep Impasto", Float) = 0.0
        _ImpastoParallaxDepth ("Paint Depth", Range(0.0, 0.1)) = 0.01

        [Toggle(_LOOGA_VERTEX_CAVITY)] _VertexCavity ("Vertex Cavity", Float) = 0.0
        _VertexCavityStrength ("Vertex Cavity Strength", Range(0.0, 1.0)) = 0.7

        [Toggle(_LOOGA_MOSS)] _Moss ("Moss", Float) = 0.0
        [NoScaleOffset] _MossMap ("Moss Albedo (A Smoothness)", 2D) = "white" {}
        [NoScaleOffset] _MossNormalMap ("Moss Normal", 2D) = "bump" {}
        [NoScaleOffset] _MossMaskMap ("Moss Mask (G AO, B Height, A Smoothness)", 2D) = "white" {}
        _MossAmount ("Moss Amount", Range(0.0, 2.0)) = 1.0
        _MossStart ("Moss Start (Normal Y)", Range(-1.0, 1.0)) = 0.3
        _MossScale ("Moss Patch Size", Float) = 2.5
        _MossTiling ("Moss Tiling (m)", Float) = 1.2
        _MossTint ("Moss Tint", Color) = (0.42, 0.48, 0.36, 1.0)
        _MossHeightBlend ("Moss Height Blend", Range(0.0, 2.0)) = 0.6
        _MossEdge ("Moss Edge Sharpness", Range(1.0, 16.0)) = 8.0
        _MossNormalStrength ("Moss Normal Strength", Range(0.0, 2.0)) = 1.0
        _MossSunAvoid ("Moss Sun Avoid", Range(0.0, 1.0)) = 0.0

        [Toggle(_LOOGA_REGION_GRADE)] _RegionGrade ("Region Grade", Float) = 0.0
        [HideInInspector] _LoogaInstanceData ("Instance custom data", Vector) = (0, 0, 0, 0)
    }

    SubShader
    {
        Tags { "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" "UniversalMaterialType" = "Lit" "LoogaForwardPass" = "TransparentOnly" "Queue" = "Geometry" }

        // =========================================================
        // 1. GBUFFER PASS
        // =========================================================
        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaModelParameters.hlsl"
        #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaImpastoCommon.hlsl"
        CBUFFER_START(UnityPerMaterial)
            float4 _BaseColor;
            float _AlphaClip;
            float _Cutoff;
            float _BumpScale;
            float _BackfaceNormalMode;
            float4 _SpecColor;
            float _Metallic;
            float _OcclusionStrength;
            float _SmoothnessTextureChannel;
            float _BaseSmoothnessScale;
            float4 _EmissionColor;
            float4 _SubsurfaceColor;
            float _AmbientScatterStrength;
            float _ScatterWidth;
            float _TransmissionStrength;
            float _TransmissionShadowSoftness;
            float _BacklightRimPower;
            float _BacklightDistortion;
            LOOGA_MODEL_PARAMETER_CBUFFER_FIELDS;
            LOOGA_IMPASTO_CBUFFER_FIELDS;
            float _VertexCavityStrength;
            float4 _MossTint;
            float _MossAmount;
            float _MossStart;
            float _MossScale;
            float _MossTiling;
            float _MossHeightBlend;
            float _MossEdge;
            float _MossNormalStrength;
            float _MossSunAvoid;
            float4 _BaseMap_ST;
            float4 _BaseMap_TexelSize;
            float4 _BumpMap_TexelSize;
            float _RegionGrade;
            float4 _LoogaInstanceData;
        CBUFFER_END
        // Looga Instancing writes the placement data of each instance (region grade).
        #if defined(UNITY_DOTS_INSTANCING_ENABLED)
        UNITY_DOTS_INSTANCING_START(MaterialPropertyMetadata)
            UNITY_DOTS_INSTANCED_PROP(float4, _LoogaInstanceData)
        UNITY_DOTS_INSTANCING_END(MaterialPropertyMetadata)
        #define _LoogaInstanceData UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float4, _LoogaInstanceData)
        #endif
        ENDHLSL

        Pass
        {
            Name "GBuffer"
            Tags { "LightMode" = "UniversalGBuffer" }
            Cull [_Cull]
            Stencil
            {
                Ref 96
                Comp Always
                Pass Replace
                WriteMask 96
            }

            HLSLPROGRAM
            #pragma multi_compile_instancing
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma shader_feature_local_fragment _ _USE_MASK_MAP _SPECULAR_SETUP
            #pragma dynamic_branch_local_fragment _ _RECEIVE_SHADOWS_OFF
            #pragma dynamic_branch_local_fragment _ _SPECULARHIGHLIGHTS_OFF
            #pragma dynamic_branch_local_fragment _ _ENVIRONMENTREFLECTIONS_OFF
            #pragma shader_feature_local_fragment _USE_BACKLIGHTING
            #pragma shader_feature_local_fragment _EMISSION
            #pragma shader_feature_local_fragment _LOOGA_IMPASTO
            #pragma shader_feature_local_fragment _LOOGA_IMPASTO_PARALLAX
            #pragma shader_feature_local _LOOGA_VERTEX_CAVITY
            #pragma shader_feature_local_fragment _LOOGA_MOSS
            #pragma shader_feature_local_fragment _LOOGA_REGION_GRADE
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

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #pragma require cubearray
            #define LOOGA_DISABLE_MODEL_REFLECTIONS 1
            #define LOOGA_DYNAMIC_MATERIAL_OPTIONS 1
            #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLightingHelpers.hlsl"
            #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaImpastoMaterial.hlsl"
            #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaMoss.hlsl"
            #if defined(_LOOGA_REGION_GRADE)
                #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLitRegionGrade.hlsl"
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



            #define FragmentOutput LoogaGBufferOutput

            Varyings Vert(Attributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                Varyings output = (Varyings)0;
                UNITY_TRANSFER_INSTANCE_ID(input, output);
                VertexPositionInputs vertexInput = GetVertexPositionInputs(input.positionOS.xyz);
                VertexNormalInputs normalInput = GetVertexNormalInputs(input.normalOS, input.tangentOS);
                output.positionCS = vertexInput.positionCS;
                output.positionWS = vertexInput.positionWS;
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

            FragmentOutput Frag(Varyings input, bool isFrontFace : SV_IsFrontFace)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                FragmentOutput outGBuffer;
                #if defined(_LOOGA_IMPASTO)
                    float3 impastoNormal = NormalizeNormalPerPixel(input.normalWS);
                    impastoNormal = (!isFrontFace && _BackfaceNormalMode > 0.5) ? -impastoNormal : impastoNormal;
                    float3 impastoPosition = input.positionWS;
                    float impastoLod = LoogaImpastoMaterialLod(LoogaImpastoStrokePosition(impastoPosition));
                    #if defined(_LOOGA_IMPASTO_PARALLAX)
                        // The paint displaces the material's textures, so every later sample uses the shifted UV.
                        float2x3 impastoUvGradients = LoogaImpastoUvGradients(input.positionWS, input.uv, impastoNormal);
                        float3 impastoOffset = LoogaImpastoParallaxOffset(impastoPosition, impastoNormal, impastoLod);
                        input.uv += mul(impastoUvGradients, impastoOffset);
                        impastoPosition += impastoOffset;
                    #endif
                #endif
                half4 albedo = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv) * _BaseColor;
                #if defined(_LOOGA_REGION_GRADE)
                    float gradeShade = LoogaLitGradeShade();
                    albedo.rgb = VegetationGradeColor(albedo.rgb, gradeShade);
                #endif
                if (_AlphaClip > 0.5) clip(albedo.a - _Cutoff);
                half4 normalSample = SAMPLE_TEXTURE2D(_BumpMap, sampler_BumpMap, input.uv);

                half metallic = 0.0;
                half occlusion = 1.0;
                half baseSmoothness = 0.5;
                half3 specularF0 = kDielectricSpec.rgb;

                #if defined(_SPECULAR_SETUP)
                    half4 specGlossSample = SAMPLE_TEXTURE2D(_SpecGlossMap, sampler_BaseMap, input.uv);
                    half4 occlusionSample = SAMPLE_TEXTURE2D(_OcclusionMap, sampler_BaseMap, input.uv);
                    specularF0 = specGlossSample.rgb * _SpecColor.rgb;
                    occlusion = lerp(1.0, occlusionSample.g, _OcclusionStrength);
                    baseSmoothness = (_SmoothnessTextureChannel == 1.0) ? (albedo.a * _BaseSmoothnessScale) : (specGlossSample.a * _BaseSmoothnessScale);
                #else
                    #if defined(_USE_MASK_MAP)
                        half4 maskSample = SAMPLE_TEXTURE2D(_MaskMap, sampler_MaskMap, input.uv);
                        metallic = maskSample.r;
                        occlusion = maskSample.g;
                        baseSmoothness = maskSample.a * _BaseSmoothnessScale;
                    #else
                        half4 metallicSample = SAMPLE_TEXTURE2D(_MetallicGlossMap, sampler_BaseMap, input.uv);
                        metallic = metallicSample.r * _Metallic;
                        half4 occlusionSample = SAMPLE_TEXTURE2D(_OcclusionMap, sampler_BaseMap, input.uv);
                        occlusion = lerp(1.0, occlusionSample.g, _OcclusionStrength);
                        baseSmoothness = (_SmoothnessTextureChannel == 1.0) ? (albedo.a * _BaseSmoothnessScale) : (metallicSample.a * _BaseSmoothnessScale);
                    #endif
                #endif

                half3 normalTS = UnpackNormalScale(normalSample, _BumpScale);
                half sign = input.tangentWS.w * GetOddNegativeScale();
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
                baseSmoothness = 1.0 - LoogaSpecularAntiAliasRoughness(1.0 - baseSmoothness, input.normalWS);

                half3 emission = 0.0;
                #if defined(_EMISSION)
                    emission = SAMPLE_TEXTURE2D(_EmissionMap, sampler_BaseMap, input.uv).rgb * _EmissionColor.rgb;
                #endif
                half3 diffuseColor = GetLoogaDiffuseColor(albedo.rgb, metallic, specularF0);
                half perceptualRoughness = 1.0 - baseSmoothness;
                half4 modelParameters = LOOGA_SAMPLE_MODEL_PARAMETERS(input.uv);
                half3 bakedGI;
                half4 shadowMask;
                LOOGA_SAMPLE_BAKED_LIGHTING(input, normalWS, perceptualRoughness, modelParameters, bakedGI, shadowMask);
                half3 ambientDiffuse = EvaluateLoogaGBufferAmbient(diffuseColor, bakedGI, occlusion);

                uint loogaFlags = GetLoogaCommonMaterialFlags();

                #if defined(_USE_BACKLIGHTING)
                    half thickness = SAMPLE_TEXTURE2D(_ThicknessMap, sampler_BaseMap, input.uv).r;
                    half transmissionMask = (1.0 - thickness) * _TransmissionStrength;
                    outGBuffer.GBuffer3 = half4(emission + ambientDiffuse, transmissionMask);
                #else
                    outGBuffer.GBuffer3 = half4(emission + ambientDiffuse, 0.0);
                #endif

                outGBuffer.GBuffer0 = half4(albedo.rgb, PackLoogaMaterialFlags(loogaFlags));
                half3 packedSpecular = PackLoogaGBufferSpecular(metallic, specularF0);
                outGBuffer.GBuffer1 = half4(packedSpecular, occlusion);
                outGBuffer.GBuffer2 = half4(PackGBufferNormal(normalWS), baseSmoothness);
                FillLoogaGBufferExtraOutputs(outGBuffer, input.positionCS.z, shadowMask);
                return outGBuffer;
            }
            ENDHLSL
        }

        // =========================================================
        // 2. FORWARD LIT PASS
        // =========================================================
        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }

            Blend[_SrcBlend][_DstBlend], [_SrcBlendAlpha][_DstBlendAlpha]
            ZWrite[_ZWrite]
            AlphaToMask[_AlphaToMask]
            Cull [_Cull]

            HLSLPROGRAM
            #pragma multi_compile_instancing
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #pragma target 4.5
            #pragma vertex VertForward
            #pragma fragment FragForward
            #pragma shader_feature_local_fragment _ _USE_MASK_MAP _SPECULAR_SETUP
            #pragma dynamic_branch_local_fragment _ _RECEIVE_SHADOWS_OFF
            #pragma dynamic_branch_local_fragment _ _SPECULARHIGHLIGHTS_OFF
            #pragma dynamic_branch_local_fragment _ _ENVIRONMENTREFLECTIONS_OFF
            #pragma shader_feature_local_fragment _USE_BACKLIGHTING
            #pragma shader_feature_local_fragment _EMISSION
            #pragma shader_feature_local_fragment _LOOGA_IMPASTO
            #pragma shader_feature_local_fragment _LOOGA_IMPASTO_PARALLAX
            #pragma shader_feature_local _LOOGA_VERTEX_CAVITY
            #pragma shader_feature_local_fragment _LOOGA_MOSS
            #pragma shader_feature_local_fragment _LOOGA_REGION_GRADE
            #pragma multi_compile _ EVALUATE_SH_MIXED EVALUATE_SH_VERTEX
            #pragma multi_compile_fragment _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHTS
            #pragma multi_compile_fragment _ _CLUSTER_LIGHT_LOOP
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
            #pragma multi_compile_fragment _ _LIGHT_COOKIES
            #pragma multi_compile_fragment _ _DBUFFER_MRT1 _DBUFFER_MRT2 _DBUFFER_MRT3
            #pragma multi_compile_fragment _ _LIGHT_LAYERS
            #include_with_pragmas "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLightingModelKeywords.hlsl"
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

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #pragma require cubearray
            #define LOOGA_DYNAMIC_MATERIAL_OPTIONS 1
            #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLightingHelpers.hlsl"
            #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaMasterLighting.hlsl"
            #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaImpastoMaterial.hlsl"
            #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaMoss.hlsl"
            #if defined(_LOOGA_REGION_GRADE)
                #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLitRegionGrade.hlsl"
            #endif

            struct AttributesForward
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

            struct VaryingsForward
            {
                UNITY_VERTEX_INPUT_INSTANCE_ID
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float2 uv : TEXCOORD1;
                float3 normalWS : TEXCOORD3;
                float4 tangentWS : TEXCOORD4;
                DECLARE_LIGHTMAP_OR_SH(staticLightmapUV, vertexSH, 5);
                float2 dynamicLightmapUV : TEXCOORD6;
                float4 probeOcclusion : TEXCOORD7;
                #if defined(_LOOGA_VERTEX_CAVITY)
                    half cavity : TEXCOORD2;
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



            VaryingsForward VertForward(AttributesForward input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                VaryingsForward output = (VaryingsForward)0;
                UNITY_TRANSFER_INSTANCE_ID(input, output);
                VertexPositionInputs vertexInput = GetVertexPositionInputs(input.positionOS.xyz);
                VertexNormalInputs normalInput = GetVertexNormalInputs(input.normalOS, input.tangentOS);
                output.positionCS = vertexInput.positionCS;
                output.positionWS = vertexInput.positionWS;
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

            half4 FragForward(VaryingsForward input, bool isFrontFace : SV_IsFrontFace) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                #if defined(_LOOGA_IMPASTO)
                    float3 impastoNormal = NormalizeNormalPerPixel(input.normalWS);
                    impastoNormal = (!isFrontFace && _BackfaceNormalMode > 0.5) ? -impastoNormal : impastoNormal;
                    float3 impastoPosition = input.positionWS;
                    float impastoLod = LoogaImpastoMaterialLod(LoogaImpastoStrokePosition(impastoPosition));
                    #if defined(_LOOGA_IMPASTO_PARALLAX)
                        float2x3 impastoUvGradients = LoogaImpastoUvGradients(input.positionWS, input.uv, impastoNormal);
                        float3 impastoOffset = LoogaImpastoParallaxOffset(impastoPosition, impastoNormal, impastoLod);
                        input.uv += mul(impastoUvGradients, impastoOffset);
                        impastoPosition += impastoOffset;
                    #endif
                #endif
                half4 albedoSample = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv) * _BaseColor;
                #if defined(_LOOGA_REGION_GRADE)
                    float gradeShade = LoogaLitGradeShade();
                    albedoSample.rgb = VegetationGradeColor(albedoSample.rgb, gradeShade);
                #endif
                if (_AlphaClip > 0.5) clip(albedoSample.a - _Cutoff);
                half3 albedo = albedoSample.rgb;
                half alpha = albedoSample.a;

                half4 normalSample = SAMPLE_TEXTURE2D(_BumpMap, sampler_BumpMap, input.uv);
                half3 normalTS = UnpackNormalScale(normalSample, _BumpScale);
                half sign = input.tangentWS.w * GetOddNegativeScale();
                half3 bitangentWS = cross(input.normalWS, input.tangentWS.xyz) * sign;
                half3x3 tangentToWorld = half3x3(input.tangentWS.xyz, bitangentWS, input.normalWS);
                half3 normalWS = TransformTangentToWorld(normalTS, tangentToWorld);
                normalWS = NormalizeNormalPerPixel(normalWS);
                normalWS = (!isFrontFace && _BackfaceNormalMode > 0.5) ? -normalWS : normalWS;

                half metallic = 0.0;
                half occlusion = 1.0;
                half baseSmoothness = 0.5;
                half3 specularF0 = kDielectricSpec.rgb;

                #if defined(_SPECULAR_SETUP)
                    half4 specGlossSample = SAMPLE_TEXTURE2D(_SpecGlossMap, sampler_BaseMap, input.uv);
                    half4 occlusionSample = SAMPLE_TEXTURE2D(_OcclusionMap, sampler_BaseMap, input.uv);
                    specularF0 = specGlossSample.rgb * _SpecColor.rgb;
                    occlusion = lerp(1.0, occlusionSample.g, _OcclusionStrength);
                    baseSmoothness = (_SmoothnessTextureChannel == 1.0) ? (albedoSample.a * _BaseSmoothnessScale) : (specGlossSample.a * _BaseSmoothnessScale);
                #else
                    #if defined(_USE_MASK_MAP)
                        half4 maskSample = SAMPLE_TEXTURE2D(_MaskMap, sampler_MaskMap, input.uv);
                        metallic = maskSample.r;
                        occlusion = maskSample.g;
                        baseSmoothness = maskSample.a * _BaseSmoothnessScale;
                    #else
                        half4 metallicSample = SAMPLE_TEXTURE2D(_MetallicGlossMap, sampler_BaseMap, input.uv);
                        metallic = metallicSample.r * _Metallic;
                        half4 occlusionSample = SAMPLE_TEXTURE2D(_OcclusionMap, sampler_BaseMap, input.uv);
                        occlusion = lerp(1.0, occlusionSample.g, _OcclusionStrength);
                        baseSmoothness = (_SmoothnessTextureChannel == 1.0) ? (albedoSample.a * _BaseSmoothnessScale) : (metallicSample.a * _BaseSmoothnessScale);
                    #endif
                #endif

                #if defined(_LOOGA_IMPASTO)
                    LoogaApplyImpasto(impastoPosition, impastoNormal, impastoLod, normalWS, occlusion, baseSmoothness);
                #endif
                #if defined(_LOOGA_VERTEX_CAVITY)
                    half cavityShade = 1.0h - (half)input.cavity * (half)_VertexCavityStrength;
                    occlusion *= cavityShade;
                    albedo *= lerp(1.0h, cavityShade, 0.6h);
                #endif
                #if defined(_LOOGA_MOSS)
                    LoogaApplyMoss(input.positionWS, normalWS, albedo, normalWS, baseSmoothness, occlusion);
                #endif
                ApplyLoogaDBuffer(input.positionCS, albedo, normalWS, metallic, specularF0, occlusion, baseSmoothness);

                half perceptualRoughness = 1.0 - baseSmoothness;
                perceptualRoughness = LoogaSpecularAntiAliasRoughness(perceptualRoughness, input.normalWS);
                #if defined(_SPECULAR_SETUP)
                    half3 f0 = specularF0;
                #else
                    half3 f0 = lerp(kDielectricSpec.rgb, albedo, metallic);
                #endif
                half3 diffuseColor = GetLoogaDiffuseColor(albedo, metallic, f0);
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
                float3 color = EvaluateLoogaAdditionalLight(mainLight, meshRenderingLayers, diffuseColor, directF0, perceptualRoughness, normalWS, 1.0, viewDirWS, NoV, modelParameters, false, false, 0.0, 0.0);

                #if defined(_USE_BACKLIGHTING)
                    half thickness = SAMPLE_TEXTURE2D(_ThicknessMap, sampler_BaseMap, input.uv).r;
                    half transmissionMask = (1.0 - thickness) * _TransmissionStrength;
                    color += EvaluateLoogaAdditionalBacklight(mainLight, meshRenderingLayers,
                        _SubsurfaceColor.rgb, _ScatterWidth, _AmbientScatterStrength,
                        _TransmissionShadowSoftness, _BacklightRimPower,
                        _BacklightDistortion, normalWS, viewDirWS, transmissionMask, false);
                    color += EvaluateLoogaAdditionalBacklights(input.positionWS, screenUV,
                        shadowMask, _SubsurfaceColor.rgb, _ScatterWidth,
                        _AmbientScatterStrength, _TransmissionShadowSoftness,
                        _BacklightRimPower, _BacklightDistortion, normalWS, viewDirWS,
                        transmissionMask, false);
                #endif

                color += EvaluateLoogaAdditionalLights(diffuseColor, directF0, perceptualRoughness, normalWS, 1.0, viewDirWS, NoV, modelParameters, input.positionWS, screenUV, shadowMask, false, false, 0.0, 0.0);

                color += EvaluateLoogaBakedDiffuse(diffuseColor, bakedGI, occlusion);
                if (LoogaEnvironmentReflectionsEnabled())
                {
                    half indirectOcclusion = GetLoogaMetalIndirectOcclusion(occlusion, metallic);
                    half3 geometricNormalWS = NormalizeNormalPerPixel(input.normalWS);
                    geometricNormalWS = (!isFrontFace && _BackfaceNormalMode > 0.5) ? -geometricNormalWS : geometricNormalWS;
                    color += EvaluateGlobalLoogaIndirect(f0, perceptualRoughness, indirectOcclusion, viewDirWS, normalWS, normalWS, geometricNormalWS, NoV, input.positionWS, input.uv, modelParameters);
                }
                #if defined(_EMISSION)
                    color += SAMPLE_TEXTURE2D(_EmissionMap, sampler_BaseMap, input.uv).rgb * _EmissionColor.rgb;
                #endif

                return half4(color, alpha);
            }
            ENDHLSL
        }

        // =========================================================
        // 3. SSSS PROFILE PASS
        // =========================================================
        Pass
        {
            Name "SSSSProfile"
            Tags { "LightMode" = "SSSSProfile" }

            ZWrite Off
            ZTest Equal
            Cull [_Cull]

            HLSLPROGRAM
            #pragma multi_compile_instancing
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #pragma vertex VertProfile
            #pragma fragment FragProfile
            #pragma shader_feature_local_fragment _USE_SSSS
            #pragma shader_feature_local_fragment _USE_BACKLIGHTING

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaScatteringPacking.hlsl"

            struct AttributesProfile
            {
                UNITY_VERTEX_INPUT_INSTANCE_ID
                float4 positionOS : POSITION;
            };

            struct VaryingsProfile
            {
                UNITY_VERTEX_INPUT_INSTANCE_ID
                float4 positionCS : SV_POSITION;
            };



            VaryingsProfile VertProfile(AttributesProfile input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                VaryingsProfile output = (VaryingsProfile)0;
                UNITY_TRANSFER_INSTANCE_ID(input, output);
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                return output;
            }

            struct ProfileOutput
            {
                half4 profile : SV_Target0;
                half4 profileExtra : SV_Target1;
            };

            ProfileOutput FragProfile(VaryingsProfile input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                #if !defined(_USE_SSSS) && !defined(_USE_BACKLIGHTING)
                    discard;
                #endif

                ProfileOutput output;
                output.profile = half4(_SubsurfaceColor.rgb, _ScatterWidth / 5.0);
                #if defined(_USE_SSSS)
                    const half diffusionEnabled = 1.0h;
                #else
                    const half diffusionEnabled = 0.0h;
                #endif
                output.profileExtra = half4(_AmbientScatterStrength / 5.0,
                    _TransmissionShadowSoftness,
                    PackLoogaBacklightShape(_BacklightRimPower, _BacklightDistortion),
                    diffusionEnabled);
                return output;
            }
            ENDHLSL
        }

        // Marks material impasto pixels in stencil so the global Looga Impasto pass skips them. URP's
        // G-buffer pass overrides material stencil state, so the mark is drawn by the impasto feature.
        Pass
        {
            Name "LoogaImpastoMask"
            Tags { "LightMode" = "LoogaImpastoMask" }

            ZWrite Off
            ZTest LEqual
            ColorMask 0
            Cull [_Cull]
            Stencil
            {
                Ref 8
                Comp Always
                Pass Replace
                WriteMask 8
            }

            HLSLPROGRAM
            #pragma target 4.5
            #pragma multi_compile_instancing
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #pragma vertex VertImpastoMask
            #pragma fragment FragImpastoMask
            #pragma shader_feature_local _LOOGA_IMPASTO

            TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);

            struct AttributesImpastoMask
            {
                UNITY_VERTEX_INPUT_INSTANCE_ID
                float4 positionOS : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct VaryingsImpastoMask
            {
                UNITY_VERTEX_INPUT_INSTANCE_ID
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            VaryingsImpastoMask VertImpastoMask(AttributesImpastoMask input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                VaryingsImpastoMask output = (VaryingsImpastoMask)0;
                UNITY_TRANSFER_INSTANCE_ID(input, output);
                #if defined(_LOOGA_IMPASTO)
                    output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                #else
                    output.positionCS = float4(0.0, 0.0, 0.0, 0.0);
                #endif
                output.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                return output;
            }

            half4 FragImpastoMask(VaryingsImpastoMask input) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                if (_AlphaClip > 0.5)
                    clip(SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv).a * _BaseColor.a - _Cutoff);
                return 0.0;
            }
            ENDHLSL
        }

        // =========================================================
        // 4. META PASS
        // =========================================================
        Pass
        {
            Name "Meta"
            Tags { "LightMode" = "Meta" }

            Cull Off

            HLSLPROGRAM
            #pragma vertex LoogaStaticMetaVertex
            #pragma fragment LoogaStaticMetaFragment
            #pragma shader_feature_local_fragment _EMISSION
            #pragma shader_feature EDITOR_VISUALIZATION


            #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaStaticMeshPasses.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode"="ShadowCaster" }
            Cull [_Cull]
            ZWrite On ZTest LEqual ColorMask 0
            HLSLPROGRAM
            #pragma target 4.5
            #pragma multi_compile_instancing
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #pragma vertex LoogaStaticShadow
            #pragma fragment LoogaStaticDepth
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW
            #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaStaticMeshPasses.hlsl"
            ENDHLSL
        }
        // Looga Shadows page writes (LoogaShadowPageWrite.hlsl): the ShadowCaster pass into the shadow pages.
        Pass
        {
            Name "LoogaShadowPages"
            Tags { "LightMode"="LoogaShadowPages" }
            Cull [_Cull]
            ZWrite Off ZTest Always ColorMask 0
            HLSLPROGRAM
            #pragma target 4.5
            #pragma multi_compile_instancing
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #pragma vertex LoogaStaticShadow
            #pragma fragment LoogaStaticPageWrite
            #define LOOGA_SHADOW_PAGE_WRITE 1
            #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaStaticMeshPasses.hlsl"
            ENDHLSL
        }
        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode"="DepthOnly" }
            Cull [_Cull]
            ZWrite On ColorMask R
            HLSLPROGRAM
            #pragma target 4.5
            #pragma multi_compile_instancing
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #pragma vertex LoogaStaticVertex
            #pragma fragment LoogaStaticDepth
            #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaStaticMeshPasses.hlsl"
            ENDHLSL
        }
        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode"="DepthNormals" }
            Cull [_Cull]
            ZWrite On
            HLSLPROGRAM
            #pragma target 4.5
            #pragma multi_compile_instancing
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #pragma vertex LoogaStaticVertex
            #pragma fragment LoogaStaticNormals
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
            #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaStaticMeshPasses.hlsl"
            ENDHLSL
        }
        Pass
        {
            Name "MotionVectors"
            Tags { "LightMode"="MotionVectors" }
            Cull [_Cull]
            ColorMask RG
            HLSLPROGRAM
            #pragma shader_feature_local _ALPHATEST_ON
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/SurfaceInput.hlsl"
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/ObjectMotionVectors.hlsl"
            ENDHLSL
        }
        Pass
        {
            Name "Looga Material Extras"
            Tags { "LightMode" = "LoogaMaterialExtras" }

            ZWrite Off
            ZTest Equal
            Cull [_Cull]

            HLSLPROGRAM
            #pragma multi_compile_instancing
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #pragma vertex VertModelParameters
            #pragma fragment FragModelParameters

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaModelParameters.hlsl"

            struct AttributesModelParameters
            {
                UNITY_VERTEX_INPUT_INSTANCE_ID
                float4 positionOS : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct VaryingsModelParameters
            {
                UNITY_VERTEX_INPUT_INSTANCE_ID
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            LOOGA_DECLARE_MODEL_PARAMETER_TEXTURES;



            VaryingsModelParameters VertModelParameters(AttributesModelParameters input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                VaryingsModelParameters output = (VaryingsModelParameters)0;
                UNITY_TRANSFER_INSTANCE_ID(input, output);
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                output.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                return output;
            }

            struct ModelParameterOutput
            {
                half4 materialExtras : SV_Target0;
                half4 modelParameters : SV_Target1;
            };

            ModelParameterOutput FragModelParameters(VaryingsModelParameters input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                ModelParameterOutput output;
                output.materialExtras = 0.0h;
                output.modelParameters = LOOGA_SAMPLE_MODEL_PARAMETERS(input.uv);
                return output;
            }
            ENDHLSL
        }

    }

    CustomEditor "LoogaSoft.Lighting.Editor.LoogaLitShaderGUI"
    Fallback "Universal Render Pipeline/Lit"
}
