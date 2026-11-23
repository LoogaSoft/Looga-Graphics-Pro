Shader "LoogaSoft/Foliage/SpeedTree8"
{
    // Adapter for SpeedTree 8 materials (leaves, trunks and ivy). LoogaSpeedTree8Input.hlsl describes the inputs.
    Properties
    {
        [MainTexture] _BaseMap ("Base Color & Alpha", 2D) = "white" {}
        [MainColor] _BaseColor ("Color", Color) = (1, 1, 1, 1)
        [Enum(Opaque, 0, Transparent, 1)] _Surface ("Surface Type", Float) = 0.0
        _Cull ("Render Face", Float) = 0.0
        [Enum(Mirror, 0, Flip, 1)] _BackfaceNormalMode ("Backface Normals", Float) = 0.0
        [ToggleUI] _AlphaClip ("Alpha Clipping", Float) = 1.0
        _Cutoff ("Alpha Threshold", Range(0.0, 1.0)) = 0.33
        [ToggleUI] _ReceiveShadows ("Receive Shadows", Float) = 1.0
        [HideInInspector] _Blend ("__blend", Float) = 0.0
        [HideInInspector] _SrcBlend ("__src", Float) = 1.0
        [HideInInspector] _DstBlend ("__dst", Float) = 0.0
        [HideInInspector] _SrcBlendAlpha ("__srcA", Float) = 1.0
        [HideInInspector] _DstBlendAlpha ("__dstA", Float) = 0.0
        [HideInInspector] _ZWrite ("__zw", Float) = 1.0
        [HideInInspector] _AlphaToMask ("__alphaToMask", Float) = 0.0
        [HideInInspector] _QueueOffset ("Queue Offset", Float) = 0.0
        [Normal] _BumpMap ("Normal", 2D) = "bump" {}
        _BumpScale ("Normal Intensity", Float) = 1.0
        [ToggleUI] _ExtraMapEnabled ("Use Extra Map", Float) = 0.0
        [NoScaleOffset] _ExtraMap ("Extra (R Smoothness, G Metallic, B Occlusion)", 2D) = "white" {}
        _Glossiness ("Smoothness", Range(0, 1)) = 0.5
        _Metallic ("Metallic", Range(0, 1)) = 0.0
        [Enum(None, 0, Fastest, 1, Fast, 2, Better, 3, Best, 4, Palm, 5)] _WindQuality ("SpeedTree Wind Quality", Float) = 0.0
        [HideInInspector] [ToggleUI] _SpeedTreeSubsurface ("SpeedTree Subsurface", Float) = 0.0
        [HideInInspector] _SpeedTreeSubsurfaceColor ("SpeedTree Subsurface Color", Color) = (1, 1, 1, 1)
        [HideInInspector] _SpeedTreeSubsurfaceIndirect ("SpeedTree Subsurface Indirect", Range(0, 1)) = 0.25

        _OrenNayarSigma ("Oren-Nayar Sigma", Range(0, 90)) = 30.0
        _MinnaertK ("Minnaert k", Range(0, 2)) = 0.7
        _OverwatchWrap ("Overwatch Wrap", Range(0, 0.5)) = 0.08
        _ArkaneBandCount ("Arkane Band Count", Range(1, 8)) = 3.0
        _ArkaneBandFeather ("Arkane Band Feather", Range(0.01, 0.5)) = 0.15
        [Enum(GGX, 0, Beckmann Approx., 1, Phong, 2)] _MinnaertIndirectSpecularModel ("Minnaert Indirect", Float) = 1.0
        [Enum(GGX, 0, Beckmann Approx., 1, Phong, 2)] _OrenNayarIndirectSpecularModel ("Oren-Nayar Indirect", Float) = 0.0

        [HideInInspector] [Toggle(_USE_SSSS)] _UseSSSS ("Enable SSSS", Float) = 0.0
        [HideInInspector] _SubsurfaceColor ("Subsurface Color", Color) = (0.6, 0.8, 0.2, 1.0)
        [HideInInspector] _AmbientScatterStrength ("Ambient Scatter Strength", Range(0.0, 5.0)) = 1.0
        [HideInInspector] _ScatterWidth ("Scatter Width", Range(0.1, 5.0)) = 1.5
        [Toggle(_USE_BACKLIGHTING)] _UseBacklighting ("Enable Backlighting", Float) = 0.0
        _TransmissionStrength ("Transmission Strength", Range(0.0, 5.0)) = 0.5
        [HideInInspector] _TransmissionShadowSoftness ("Transmission Shadow Softness", Range(0.0, 1.0)) = 0.5
        [HideInInspector] _BacklightRimPower ("Backlight Rim Tightness", Range(1.0, 16.0)) = 4.0
        [HideInInspector] _BacklightDistortion ("Backlight Distortion", Range(0.0, 1.0)) = 0.2
        // Hidden: the thin leaf model (LOOGA_FOLIAGE_THIN_LEAF) always takes the leaf color and uses only the strength.
        [HideInInspector] _SubsurfaceFromLeaf ("Backlight Color From Leaf", Range(0.0, 1.0)) = 0.0

        // Canopy depth from the SpeedTree vertex occlusion (vertex color R), off by default.
        _CanopyDepth ("Canopy Depth: amount, unused, core transmission, source (0 crown, 1 vertex)", Vector) = (0, 0.85, 0.3, 1)
        _CanopyShape ("Canopy Shape: core size, underside shade, unused, vertex channel", Vector) = (0.5, 0.5, 0, 0)
        _CanopyCrown ("Canopy Crown: center xyz, radius (Looga Instancing fits it)", Vector) = (0, 4, 0, 3)
        _CanopyCrownSize ("Canopy Crown: half height (Looga Instancing fits it)", Vector) = (3, 0, 0, 0)
        _CrownNormals ("Crown Normals (0 leaf normals, 1 round crown)", Range(0, 1)) = 0
        [ToggleUI] _CrownNormalsBaked ("Crown Normals Baked (mesh UV3, LoogaCrownNormalBaker)", Float) = 0
        _LeafVariation ("Leaf Variation: hue (deg), saturation, value, clump size (m)", Vector) = (0, 0, 0, 3)

        [Toggle(_LOOGA_COVERING)] _Covering ("Covering", Float) = 0.0
        _CoveringStrength ("Covering: layer 1, layer 2, edge sharpness, texture scale", Vector) = (1, 1, 4, 1)
        _CoveringTint0 ("Covering Layer 1 Tint (A: recolor)", Color) = (1, 1, 1, 0)
        _CoveringTint1 ("Covering Layer 2 Tint (A: recolor)", Color) = (1, 1, 1, 0)

        [ToggleOff] _SpecularHighlights("Specular Highlights", Float) = 1.0
        [ToggleOff] _EnvironmentReflections("Environment Reflections", Float) = 1.0
    }

    SubShader
    {
        Tags { "RenderType" = "TransparentCutout" "RenderPipeline" = "UniversalPipeline" "UniversalMaterialType" = "Lit" "LoogaForwardPass" = "TransparentOnly" "AlwaysRenderMotionVectors"="true" "Queue" = "AlphaTest" }
        Cull [_Cull]

        HLSLINCLUDE
        #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
        #define LOOGA_FOLIAGE_CANOPY_DEPTH 1
        #define LOOGA_FOLIAGE_THIN_LEAF 1
        #define LOOGA_FOLIAGE_LEAF_VARIATION 1
        #include "LoogaSpeedTree8Input.hlsl"
        ENDHLSL

        // =========================================================
        // 1. GBUFFER PASS
        // =========================================================
        Pass
        {
            Name "GBuffer"
            Tags { "LightMode" = "UniversalGBuffer" }
            Stencil
            {
                Ref 96
                Comp Always
                Pass Replace
                WriteMask 96
            }

            HLSLPROGRAM
            #include_with_pragmas "LoogaFoliageGBufferPass.hlsl"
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
            #include_with_pragmas "LoogaFoliageForwardPass.hlsl"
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
            ZTest LEqual
            Cull [_Cull]

            HLSLPROGRAM
            #include_with_pragmas "LoogaFoliageProfilePass.hlsl"
            ENDHLSL
        }

        // =========================================================
        // 4. META PASS
        // =========================================================
        Pass
        {
            Name "Meta"
            Tags { "LightMode"="Meta" }
            Cull Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma multi_compile_instancing
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #pragma vertex LoogaFoliageMetaVertex
            #pragma fragment LoogaFoliageMetaFragment

            #include "LoogaFoliageAuxiliary.hlsl"
            ENDHLSL
        }
        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode"="ShadowCaster" }
            ZWrite On
            ColorMask 0
            HLSLPROGRAM
            #pragma target 4.5
            #pragma multi_compile_instancing
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #pragma vertex LoogaFoliageAuxShadow
            #pragma fragment LoogaFoliageAuxDepth
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW
            #include "LoogaFoliageAuxiliary.hlsl"
            ENDHLSL
        }
        // Looga Shadows page writes (LoogaShadowPageWrite.hlsl): the ShadowCaster pass into the shadow pages.
        Pass
        {
            Name "LoogaShadowPages"
            Tags { "LightMode"="LoogaShadowPages" }
            ZWrite Off ZTest Always
            ColorMask 0
            HLSLPROGRAM
            #pragma target 4.5
            #pragma multi_compile_instancing
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #pragma vertex LoogaFoliageAuxShadow
            #pragma fragment LoogaFoliageAuxPageWrite
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW
            #define LOOGA_SHADOW_PAGE_WRITE 1
            #include "LoogaFoliageAuxiliary.hlsl"
            ENDHLSL
        }
        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode"="DepthOnly" }
            ZWrite On
            ColorMask R
            HLSLPROGRAM
            #pragma target 4.5
            #pragma multi_compile_instancing
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #pragma vertex LoogaFoliageAuxVertex
            #pragma fragment LoogaFoliageAuxDepth

            #include "LoogaFoliageAuxiliary.hlsl"
            ENDHLSL
        }
        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode"="DepthNormals" }
            ZWrite On
            HLSLPROGRAM
            #pragma target 4.5
            #pragma multi_compile_instancing
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #pragma vertex LoogaFoliageAuxVertex
            #pragma fragment LoogaFoliageAuxNormal
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
            #include "LoogaFoliageAuxiliary.hlsl"
            ENDHLSL
        }
        Pass
        {
            Name "MotionVectors"
            Tags { "LightMode"="MotionVectors" }
            ZWrite On
            ColorMask RG
            HLSLPROGRAM
            #pragma target 4.5
            #pragma multi_compile_instancing
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #pragma vertex LoogaFoliageAuxVertex
            #pragma fragment LoogaFoliageAuxMotion

            #include "LoogaFoliageAuxiliary.hlsl"
            ENDHLSL
        }
        Pass
        {
            Name "MaterialExtras"
            Tags { "LightMode"="LoogaMaterialExtras" }
            ZWrite Off
            ZTest Equal
            HLSLPROGRAM
            #pragma target 4.5
            #pragma multi_compile_instancing
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #pragma vertex LoogaFoliageAuxVertex
            #pragma fragment LoogaFoliageAuxExtras

            #include "LoogaFoliageAuxiliary.hlsl"
            ENDHLSL
        }
    }

    Fallback "Universal Render Pipeline/Lit"
}
