Shader "LoogaSoft/Grass"
{
    Properties
    {
        _RvtGroundParams ("RVT Ground (Color, Normal, Distance, Height Offset)", Vector) = (0,0,1,0)
        [MainTexture] _BaseMap ("Albedo & Alpha", 2D) = "white" {}
        // Shared foliage input (LoogaFoliageCore.hlsl). Grass keeps the neutral values.
        [HideInInspector] _BaseColor ("Color", Color) = (1, 1, 1, 1)
        [HideInInspector] _Saturation ("Saturation", Float) = 1.0
        [HideInInspector] _HueShift ("Hue Shift: radians, original color added, axis component (0 unit), plant spread (radians)", Vector) = (0, 0, 0, 0)
        [HideInInspector] _BaseMapDesaturation ("Base Map Desaturation (before the tint)", Float) = 0
        [HideInInspector] _WindSkeletonGrid ("Skeleton: grid width, grid height, elements, reach (m)", Vector) = (1, 1, 0, 0)
        [HideInInspector] _WindSkeletonAngle ("Skeleton: maximum angle of levels 0-3 (rad)", Vector) = (0.02, 0.05, 0.15, 0.25)
        [HideInInspector] _WindSkeletonFrequency ("Skeleton: frequency of levels 0-3", Vector) = (1, 1.5, 2.2, 3)
        [HideInInspector] _WindSkeletonParams ("Skeleton: bend length, cross share, bend power, anchor height (m)", Vector) = (1, 0.3, 2, 0)
        [HideInInspector] _CanopyDepth ("Canopy Depth: amount, unused, core transmission, source (0 crown, 1 vertex)", Vector) = (0, 0.85, 0.3, 0)
        [HideInInspector] _CanopyShape ("Canopy Shape: core size, underside shade, unused, vertex channel", Vector) = (0.5, 0.5, 0, 0)
        [HideInInspector] _CanopyCrown ("Canopy Crown: center xyz, radius (Looga Instancing fits it)", Vector) = (0, 4, 0, 3)
        [HideInInspector] _CanopyCrownSize ("Canopy Crown: half height (Looga Instancing fits it)", Vector) = (3, 0, 0, 0)
        [HideInInspector] _CrownNormals ("Crown Normals (0 leaf normals, 1 round crown)", Range(0, 1)) = 0
        [HideInInspector] _CrownNormalsBaked ("Crown Normals Baked (mesh UV3, LoogaCrownNormalBaker)", Float) = 0
        [HideInInspector] _RegionGrade ("Region Grade (Vegetation Grade Field shades)", Float) = 0
        [HideInInspector] _LeafVariation ("Leaf Variation: hue (deg), saturation, value, clump size (m)", Vector) = (0, 0, 0, 3)
        [HideInInspector] _GlowColor ("Glow Color", Color) = (1, 1, 1, 1)
        [HideInInspector] _GlowParams ("Glow: intensity, world noise scale (1/m), pulse speed, minimum share", Vector) = (0, 0.05, 0.15, 0.2)
        [HideInInspector] _GlowAlbedoTint ("Glow Tinted By Albedo", Range(0.0, 1.0)) = 0.0
        [HideInInspector] _FuzzyShading ("Fuzzy Shading: weight at albedo alpha 0, weight at albedo alpha 1", Vector) = (0, 0, 0, 0)
        [Enum(Opaque, 0, Transparent, 1)] _Surface ("Surface Type", Float) = 0.0
        _Cull ("Render Face", Float) = 0.0
        [Enum(Mirror, 0, Flip, 1)] _BackfaceNormalMode ("Backface Normals", Float) = 1.0
        [ToggleUI] _AlphaClip ("Alpha Clipping", Float) = 1.0
        [ToggleUI] _ReceiveShadows ("Receive Shadows", Float) = 1.0
        [HideInInspector] _Blend ("__blend", Float) = 0.0
        [HideInInspector] _SrcBlend ("__src", Float) = 1.0
        [HideInInspector] _DstBlend ("__dst", Float) = 0.0
        [HideInInspector] _SrcBlendAlpha ("__srcA", Float) = 1.0
        [HideInInspector] _DstBlendAlpha ("__dstA", Float) = 0.0
        [HideInInspector] _ZWrite ("__zw", Float) = 1.0
        [HideInInspector] _AlphaToMask ("__alphaToMask", Float) = 0.0
        [HideInInspector] _QueueOffset ("Queue Offset", Float) = 0.0
        _Cutoff ("Alpha Cutoff", Range(0.0, 1.0)) = 0.5
        _BumpMap ("Normal Map", 2D) = "bump" {}
        _BumpScale ("Normal Scale", Float) = 1.0
        _Smoothness ("Smoothness", Range(0, 1)) = 0.1

        _OrenNayarSigma ("Oren-Nayar Sigma", Range(0, 90)) = 30.0
        _MinnaertK ("Minnaert k", Range(0, 2)) = 0.7
        _OverwatchWrap ("Overwatch Wrap", Range(0, 0.5)) = 0.08
        _ArkaneBandCount ("Arkane Band Count", Range(1, 8)) = 3.0
        _ArkaneBandFeather ("Arkane Band Feather", Range(0.01, 0.5)) = 0.15
        [Enum(GGX, 0, Beckmann Approx., 1, Phong, 2)] _MinnaertIndirectSpecularModel ("Minnaert Indirect", Float) = 1.0
        [Enum(GGX, 0, Beckmann Approx., 1, Phong, 2)] _OrenNayarIndirectSpecularModel ("Oren-Nayar Indirect", Float) = 0.0

        [Toggle(_USE_SSSS)] _UseSSSS ("Enable SSSS", Float) = 1.0
        _SubsurfaceColor ("Subsurface Color", Color) = (0.6, 0.8, 0.2, 1.0)
        _AmbientScatterStrength ("Ambient Scatter Strength", Range(0.0, 5.0)) = 1.0
        _ScatterWidth ("Scatter Width", Range(0.1, 5.0)) = 1.5
        _ThicknessMap ("Thickness Map (Black=Glow, White=Solid)", 2D) = "black" {}
        _TransmissionStrength ("Transmission Strength", Range(0.0, 5.0)) = 1.0
        _TransmissionShadowSoftness ("Transmission Shadow Softness", Range(0.0, 1.0)) = 0.5
        [Toggle(_USE_BACKLIGHTING)] _UseBacklighting ("Enable Backlighting", Float) = 1.0
        _BacklightRimPower ("Backlight Rim Tightness", Range(1.0, 16.0)) = 4.0
        _BacklightDistortion ("Backlight Distortion", Range(0.0, 1.0)) = 0.2

        _WindParams ("Wind: amplitude, speed, height, base", Vector) = (0.15, 1.5, 1, 0)
        _WindDirection ("Wind: local X, Z", Vector) = (1, 0, 0, 0)
        _WindTime ("Wind Time (-1 uses game time)", Float) = -1
        _BranchWind ("Branch: amplitude, frequency, height phase", Vector) = (0, 2, 3, 0)
        _LeafWind ("Leaf: amplitude, frequency", Vector) = (0.03, 5, 0, 0)
        [ToggleUI] _VertexWindMask ("Vertex RGB stiffness masks", Float) = 0
        _InteractionParams ("Interaction: maximum local displacement", Vector) = (0.5, 0, 0, 0)
        _GroundParams ("Ground: tint, normal, conformance limit, blend height", Vector) = (0, 0, 0, 1)
        [HideInInspector] _LoogaInstanceData ("Instance custom data", Vector) = (0, 0, 0, 0)

        [Toggle(_LOOGA_COVERING)] _Covering ("Covering", Float) = 0.0
        _CoveringStrength ("Covering: layer 1, layer 2, edge sharpness, texture scale", Vector) = (1, 1, 4, 1)
        _CoveringTint0 ("Covering Layer 1 Tint (A: recolor)", Color) = (1, 1, 1, 0)
        _CoveringTint1 ("Covering Layer 2 Tint (A: recolor)", Color) = (1, 1, 1, 0)
        _WindTint ("Wind Gust Tint", Color) = (1.2, 1.2, 0.8, 1.0)
        _WindTintStrength ("Wind Tint Strength", Range(0, 1)) = 0.5

        _GlobalGridScale ("Global Grid Scale", Float) = 0.1
        _GlobalHueVar ("Global Hue Var", Vector) = (0, 0, 0, 0)
        _GlobalSatVar ("Global Sat Var", Vector) = (0, 0, 0, 0)
        _GlobalLumVar ("Global Lum Var", Vector) = (0, 0, 0, 0)

        _LocalNoiseScale ("Local Noise Scale", Float) = 1.0
        [Enum(Blocky, 0, Smooth, 1, Wavy, 2)] _LocalNoiseType ("Local Noise Type", Int) = 1
        _LocalHueVar ("Local Hue Var", Vector) = (0, 0, 0, 0)
        _LocalSatVar ("Local Sat Var", Vector) = (0, 0, 0, 0)
        _LocalLumVar ("Local Lum Var", Vector) = (0, 0, 0, 0)

        [ToggleOff] _SpecularHighlights("Specular Highlights", Float) = 1.0
        [ToggleOff] _EnvironmentReflections("Environment Reflections", Float) = 1.0
    }

    SubShader
    {
        Tags { "RenderType" = "TransparentCutout" "RenderPipeline" = "UniversalPipeline" "UniversalMaterialType" = "Lit" "LoogaForwardPass" = "TransparentOnly" "AlwaysRenderMotionVectors"="true" "LoogaInstanceDeformation"="Vegetation" "Queue" = "AlphaTest" }
        Cull [_Cull]

        HLSLINCLUDE
        #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
        #define LOOGA_FOLIAGE_GUST_TINT 1
        #define LOOGA_FOLIAGE_THIN_LEAF 1
        #include "LoogaFoliageCore.hlsl"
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

    CustomEditor "LoogaSoft.Lighting.Editor.LoogaGrassShaderGUI"
    Fallback "Universal Render Pipeline/Lit"
}
