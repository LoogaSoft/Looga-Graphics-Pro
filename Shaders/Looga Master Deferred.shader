Shader "Hidden/LoogaSoft/Lighting/MasterDeferred"
{
    SubShader
    {
        Tags { "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" }
        Pass
        {
            Name "Looga Master Deferred Lighting"
            ZWrite Off ZTest Always ZClip False Cull Off

            HLSLPROGRAM
            #pragma target 4.5
            #pragma exclude_renderers gles3 glcore
            #pragma vertex Vert
            #pragma fragment LoogaDeferredLightingFrag
            #define _CLUSTER_LIGHT_LOOP 1

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"
            #define LOOGA_FIXED_LIGHTING_MODEL 0
            #pragma require cubearray
            #include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLightingPass.hlsl"

            ENDHLSL
        }

        Pass
        {
            Name "Looga Clear Deferred Stencil"
            ZWrite Off ZTest Always ZClip False Cull Off
            ColorMask 0
            Stencil
            {
                Ref 0
                Comp Always
                Pass Replace
                WriteMask 96
            }

            HLSLPROGRAM
            #pragma target 4.5
            #pragma exclude_renderers gles3 glcore
            #pragma vertex Vert
            #pragma fragment LoogaDeferredStencilClearFrag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"

            half4 LoogaDeferredStencilClearFrag(Varyings input) : SV_Target
            {
                return 0.0h;
            }

            ENDHLSL
        }

        // External Indirect Diffuse: moves the material bits of every G-buffer pixel (32, 64 or 96) to the reserved
        // bit 128, so the URP deferred lights skip those pixels. The URP G-buffer pass replaces the Looga marker
        // with the URP Lit mark (32) for shaders tagged UniversalMaterialType Lit.
        Pass
        {
            Name "Looga Hold Deferred Stencil"
            ZWrite Off ZTest Always ZClip False Cull Off
            ColorMask 0
            Stencil
            {
                Ref 128
                ReadMask 96
                WriteMask 224
                Comp NotEqual
                Pass Replace
            }

            HLSLPROGRAM
            #pragma target 4.5
            #pragma exclude_renderers gles3 glcore
            #pragma vertex Vert
            #pragma fragment LoogaDeferredStencilClearFrag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"

            half4 LoogaDeferredStencilClearFrag(Varyings input) : SV_Target
            {
                return 0.0h;
            }

            ENDHLSL
        }

        // External Indirect Diffuse, after the URP deferred lights: turns the held bit (128) into the URP Lit mark (32,
        // bits 128 and 32 inverted), so a feature that composes indirect light onto Lit pixels finds them.
        Pass
        {
            Name "Looga External Indirect Stencil"
            ZWrite Off ZTest Always ZClip False Cull Off
            ColorMask 0
            Stencil
            {
                Ref 128
                ReadMask 160
                WriteMask 160
                Comp Equal
                Pass Invert
            }

            HLSLPROGRAM
            #pragma target 4.5
            #pragma exclude_renderers gles3 glcore
            #pragma vertex Vert
            #pragma fragment LoogaDeferredStencilClearFrag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"

            half4 LoogaDeferredStencilClearFrag(Varyings input) : SV_Target
            {
                return 0.0h;
            }

            ENDHLSL
        }
    }
}
