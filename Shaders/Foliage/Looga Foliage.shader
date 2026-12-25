Shader "LoogaSoft/Foliage"
{
    Properties
    {
        _RvtGroundParams ("RVT Ground (Color, Normal, Distance, Height Offset)", Vector) = (0,0,1,0)
        [MainTexture] _BaseMap ("Albedo & Alpha", 2D) = "white" {}
        [MainColor] [LoogaEffectorTarget] _BaseColor ("Color", Color) = (1, 1, 1, 1)
        [LoogaEffectorTarget] _Saturation ("Saturation", Range(0.0, 1.5)) = 1.0
        [LoogaEffectorTarget] _HueShift ("Hue Shift: radians, original color added, axis component (0 unit), plant spread (radians)", Vector) = (0, 0, 0, 0)
        [LoogaEffectorTarget] _BaseMapDesaturation ("Base Map Desaturation (before the tint)", Float) = 0
        [ToggleUI] _RegionGrade ("Region Grade (Vegetation Grade Field shades)", Float) = 0
        _LeafVariation ("Leaf Variation: hue (deg), saturation, value, clump size (m)", Vector) = (0, 0, 0, 3)
        [NoScaleOffset] _GlowMap ("Glow Map (R)", 2D) = "black" {}
        [HDR] [LoogaEffectorTarget] _GlowColor ("Glow Color", Color) = (1, 1, 1, 1)
        [LoogaEffectorTarget] _GlowParams ("Glow: intensity, world noise scale (1/m), pulse speed, minimum share", Vector) = (0, 0.05, 0.15, 0.2)
        [LoogaEffectorTarget] _GlowAlbedoTint ("Glow Tinted By Albedo", Range(0.0, 1.0)) = 0.0
        _FuzzyShading ("Fuzzy Shading: weight at albedo alpha 0, weight at albedo alpha 1", Vector) = (0, 0, 0, 0)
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
        [NoScaleOffset] _MaskMap ("Mask Map (G occlusion, A smoothness)", 2D) = "white" {}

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

        // Canopy depth, off by default. The default source is an ellipsoid crown in object space meters.
        _CanopyDepth ("Canopy Depth: amount, unused, core transmission, source (0 crown, 1 vertex)", Vector) = (0, 0.85, 0.3, 0)
        _CanopyShape ("Canopy Shape: core size, underside shade, unused, vertex channel", Vector) = (0.5, 0.5, 0, 0)
        _CanopyCrown ("Canopy Crown: center xyz, radius (Looga Instancing fits it)", Vector) = (0, 4, 0, 3)
        _CanopyCrownSize ("Canopy Crown: half height (Looga Instancing fits it)", Vector) = (3, 0, 0, 0)
        _CrownNormals ("Crown Normals (0 leaf normals, 1 round crown)", Range(0, 1)) = 0
        [ToggleUI] _CrownNormalsBaked ("Crown Normals Baked (mesh UV3, LoogaCrownNormalBaker)", Float) = 0

        _WindParams ("Wind: amplitude, speed, height, base", Vector) = (0.25, 1.5, 5, 0)
        _WindDirection ("Wind: local X, Z", Vector) = (1, 0, 0, 0)
        _WindTime ("Wind Time (-1 uses game time)", Float) = -1
        _BranchWind ("Branch: amplitude, frequency, height phase", Vector) = (0, 2, 3, 0)
        _LeafWind ("Leaf: amplitude, frequency", Vector) = (0.05, 5, 0, 0)
        [ToggleUI] _VertexWindMask ("Vertex RGB stiffness masks", Float) = 0
        _InteractionParams ("Interaction: maximum local displacement", Vector) = (0, 0, 0, 0)
        _GroundParams ("Ground: tint, normal, conformance limit, blend height", Vector) = (0, 0, 0, 1)
        [HideInInspector] _LoogaInstanceData ("Instance custom data", Vector) = (0, 0, 0, 0)
        [Toggle(_LOOGA_WIND_SKELETON)] _WindSkeletonOn ("Wind Skeleton", Float) = 0
        [NoScaleOffset] _WindSkeleton ("Wind Skeleton Texture", 2D) = "black" {}
        _WindSkeletonGrid ("Skeleton: grid width, grid height, elements, reach (m)", Vector) = (1, 1, 0, 0)
        _WindSkeletonAngle ("Skeleton: maximum angle of levels 0-3 (rad)", Vector) = (0.02, 0.05, 0.15, 0.25)
        _WindSkeletonFrequency ("Skeleton: frequency of levels 0-3", Vector) = (1, 1.5, 2.2, 3)
        _WindSkeletonParams ("Skeleton: bend length, cross share, bend power, anchor height (m)", Vector) = (1, 0.3, 2, 0)

        [Toggle(_LOOGA_COVERING)] _Covering ("Covering", Float) = 0.0
        _CoveringStrength ("Covering: layer 1, layer 2, edge sharpness, texture scale", Vector) = (1, 1, 4, 1)
        _CoveringTint0 ("Covering Layer 1 Tint (A: recolor)", Color) = (1, 1, 1, 0)
        _CoveringTint1 ("Covering Layer 2 Tint (A: recolor)", Color) = (1, 1, 1, 0)
        _GlobalGridScale ("Global Grid Scale", Float) = 0.1
        _GlobalHueVar ("Global Hue Var (X: Min, Y: Max)", Vector) = (0, 0, 0, 0)
        _GlobalSatVar ("Global Sat Var (X: Min, Y: Max)", Vector) = (0, 0, 0, 0)
        _GlobalLumVar ("Global Lum Var (X: Min, Y: Max)", Vector) = (0, 0, 0, 0)

        _LocalNoiseScale ("Local Noise Scale", Float) = 1.0
        [Enum(Blocky, 0, Smooth, 1, Wavy, 2)] _LocalNoiseType ("Local Noise Type", Int) = 1
        _LocalHueVar ("Local Hue Var (X: Min, Y: Max)", Vector) = (0, 0, 0, 0)
        _LocalSatVar ("Local Sat Var (X: Min, Y: Max)", Vector) = (0, 0, 0, 0)
        _LocalLumVar ("Local Lum Var (X: Min, Y: Max)", Vector) = (0, 0, 0, 0)

        [ToggleOff] _SpecularHighlights("Specular Highlights", Float) = 1.0
        [ToggleOff] _EnvironmentReflections("Environment Reflections", Float) = 1.0
    }

    SubShader
    {
        // Virtual geometry compute shading (VgComputeShading): VgShadeCompute names the compute form of the material
        // (Resources), VgShadeOptionalTextures the globals that it reads and that a feature sets only while it is on
        // (name:2D or name:3D; a dispatch binds black for an unset one). Keep the list in step with the kernel.
        // VgInstanceProperties lists the per-instance effector values that virtual geometry reads from the instance block
        // (LoogaVgInstanceProperties.hlsl), in the order of LoogaFoliageCore.hlsl (LOOGA_FOLIAGE_EFFECTORS).
        Tags { "RenderType" = "TransparentCutout" "RenderPipeline" = "UniversalPipeline" "UniversalMaterialType" = "Lit" "LoogaForwardPass" = "TransparentOnly" "AlwaysRenderMotionVectors"="true" "LoogaInstanceDeformation"="Vegetation" "LoogaInstanceAppearance"="Data" "VgMaskedProperty" = "_AlphaClip" "VgBrickAlpha" = "_BaseMap" "VgBrickCutoff" = "_Cutoff" "VgShadowBias" = "Urp" "VgShadeCompute" = "LoogaFoliageVgShade" "VgInstanceProperties" = "_BaseColor _Saturation _HueShift _GlowColor _GlowParams _GlowAlbedoTint _BaseMapDesaturation" "VgShadeOptionalTextures" = "_LoogaRvtAlbedoAtlas:2D _LoogaRvtNormalAtlas:2D _LoogaRvtHeightAtlas:2D _LoogaGradeRegion:2D _LoogaCoverRegion:2D _LoogaCoverColor0:2D _LoogaCoverColor1:2D _LoogaCoverNormal0:2D _LoogaCoverNormal1:2D _LoogaCoverMask0:2D _LoogaCoverMask1:2D _LoogaCoverHeight0:2D _LoogaCoverHeight1:2D _LoogaCanopyGround0:2D _LoogaCanopyGround1:2D _LoogaRadianceLobe0:3D _LoogaRadianceDirection0:3D _LoogaRadianceLobe1:3D _LoogaRadianceDirection1:3D _LoogaSkyVisibilityVolume:3D _LoogaCanopyVisibility0:3D _LoogaCanopyVisibility1:3D" "Queue" = "AlphaTest" }
        Cull [_Cull]

        HLSLINCLUDE
        #pragma shader_feature_local_vertex _LOOGA_WIND_SKELETON
        #define LOOGA_FOLIAGE_CANOPY_DEPTH 1
        #define LOOGA_FOLIAGE_THIN_LEAF 1
        #define LOOGA_FOLIAGE_GRADE 1
        #define LOOGA_FOLIAGE_LEAF_VARIATION 1
        #define LOOGA_FOLIAGE_GLOW 1
        // Per-instance color grade and glow values for Looga Instancing material effectors ([LoogaEffectorTarget]).
        #define LOOGA_FOLIAGE_EFFECTORS 1
        // Each pass includes DOTS.hlsl and the input file itself: the virtual geometry resolve defines
        // LOOGA_FOLIAGE_VG_RESOLVE before the input file, and only the mesh passes take the DOTS instancing variants.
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
            // Terrain surface cache as the ground color when no runtime virtual texture exists (LoogaFoliageGround).
            #pragma multi_compile_fragment _ LOOGA_GROUND_CACHE
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #include "LoogaFoliageCore.hlsl"
            #include_with_pragmas "LoogaFoliageGBufferPass.hlsl"
            ENDHLSL
        }

        // =========================================================
        // VIRTUAL GEOMETRY (Looga Graphics Pro; only virtual geometry draws these passes)
        // VgResolve writes the G-buffer of virtual geometry pixels with the body of the G-buffer pass
        // (LoogaFoliageVgResolvePass.hlsl). The masked passes clip alpha-clipped materials in the virtual geometry
        // rasters (LoogaFoliageVgMaskedPass.hlsl). The resolve defines LOOGA_FOLIAGE_VG_RESOLVE before the input file,
        // so each pass includes the input file itself (not the HLSLINCLUDE block).
        // =========================================================
        Pass
        {
            Name "VgResolve"
            Tags { "LightMode" = "VgResolve" }
            ZWrite Off
            ZTest Equal
            Cull Off
            Stencil
            {
                Ref 96
                Comp Always
                Pass Replace
                WriteMask 96
            }

            HLSLPROGRAM
            #define LOOGA_FOLIAGE_VG_RESOLVE 1
            // Terrain surface cache as the ground material, as in the G-buffer pass (LoogaFoliageGround).
            #pragma multi_compile_fragment _ LOOGA_GROUND_CACHE
            #include "LoogaFoliageCore.hlsl"
            #include_with_pragmas "LoogaFoliageVgResolvePass.hlsl"
            ENDHLSL
        }

        // VgShadeCopy writes the compute shading of a virtual geometry bin into the G-buffer
        // (LoogaFoliageVgShadeCopyPass.hlsl, VgComputeShading): the render state of VgResolve, no material work.
        Pass
        {
            Name "VgShadeCopy"
            Tags { "LightMode" = "VgShadeCopy" }
            ZWrite Off
            ZTest Equal
            Cull Off
            Stencil
            {
                Ref 96
                Comp Always
                Pass Replace
                WriteMask 96
            }

            HLSLPROGRAM
            #include_with_pragmas "LoogaFoliageVgShadeCopyPass.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "VgVisibilityMasked"
            Tags { "LightMode" = "VgVisibilityMasked" }
            ZWrite On
            ZTest LEqual
            Cull Back

            HLSLPROGRAM
            #include "LoogaFoliageCore.hlsl"
            #include_with_pragmas "LoogaFoliageVgMaskedPass.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "VgShadowCasterMasked"
            Tags { "LightMode" = "VgShadowCasterMasked" }
            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull Back

            HLSLPROGRAM
            #define LOOGA_FOLIAGE_VG_SHADOW 1
            #include "LoogaFoliageCore.hlsl"
            #include_with_pragmas "LoogaFoliageVgMaskedPass.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "VgShadowPagesMasked"
            Tags { "LightMode" = "VgShadowPagesMasked" }
            ZWrite Off
            ZTest Always
            ColorMask 0
            Cull Back

            HLSLPROGRAM
            #define LOOGA_FOLIAGE_VG_SHADOW 1
            #define LOOGA_FOLIAGE_VG_SHADOW_PAGES 1
            #include "LoogaFoliageCore.hlsl"
            #include_with_pragmas "LoogaFoliageVgMaskedPass.hlsl"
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
            // Terrain surface cache as the ground color when no runtime virtual texture exists (LoogaFoliageGround).
            #pragma multi_compile_fragment _ LOOGA_GROUND_CACHE
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #include "LoogaFoliageCore.hlsl"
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
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #include "LoogaFoliageCore.hlsl"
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
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #include "LoogaFoliageCore.hlsl"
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
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #include "LoogaFoliageCore.hlsl"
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
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #include "LoogaFoliageCore.hlsl"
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
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #include "LoogaFoliageCore.hlsl"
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
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #include "LoogaFoliageCore.hlsl"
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
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #include "LoogaFoliageCore.hlsl"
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
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            #include "LoogaFoliageCore.hlsl"
            #pragma target 4.5
            #pragma multi_compile_instancing
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #pragma vertex LoogaFoliageAuxVertex
            #pragma fragment LoogaFoliageAuxExtras

            #include "LoogaFoliageAuxiliary.hlsl"
            ENDHLSL
        }
    }

    CustomEditor "LoogaSoft.Lighting.Editor.LoogaFoliageShaderGUI"
    Fallback "Universal Render Pipeline/Lit"
}
