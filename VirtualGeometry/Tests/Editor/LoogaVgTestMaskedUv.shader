// A masked material for the virtual geometry tests (VgScene.IsMasked): cut away where UV0 x is below _MaskU. The masked
// passes read UV0 with VgMaskedVertexInput, so a test checks that the masked rasters read the vertex inputs of each
// cluster (also of rigid assembly parts). The resolve pass writes a flat color, as Hidden/Looga/VG Test Resolve.
Shader "Hidden/Looga/VG Test Masked Uv"
{
    Properties
    {
        _MaskU ("Mask U", Float) = 0.5
    }

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }

        HLSLINCLUDE
        #pragma target 4.5
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

        CBUFFER_START(UnityPerMaterial)
        float _MaskU;
        CBUFFER_END
        ENDHLSL

        Pass
        {
            Name "VgResolve"
            Tags { "LightMode" = "VgResolve" }
            ZWrite Off
            ZTest Equal
            Cull Off

            HLSLPROGRAM
            #pragma vertex VgResolveVertex
            #pragma fragment TestResolveFragment
            #include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgResolve.hlsl"

            half4 TestResolveFragment(float4 pixel : SV_POSITION, out float depth : SV_Depth) : SV_Target
            {
                VgResolvePixel p;
                if (!VgLoadResolvePixel(pixel.xy, p)) discard;

                depth = p.depth;
                return half4(VgHashColor(p.materialSlot), 1.0h);
            }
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
            #pragma vertex MaskedVertex
            #pragma fragment MaskedFragment
            #include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgData.hlsl"
            ByteAddressBuffer _VgVisible;
            #include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgVisibility.hlsl"

            struct MaskedVaryings
            {
                float4 positionCS : SV_POSITION;
                nointerpolation uint id : TEXCOORD0;
                float2 uv : TEXCOORD1;
            };

            MaskedVaryings MaskedVertex(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
            {
                VgMaskedCorner c = VgLoadMaskedCorner(vertexId, instanceId);
                MaskedVaryings output;
                output.positionCS = c.positionCS;
                output.id = c.id;
                output.uv = VgMaskedVertexInput(c, VG_CHANNEL_UV0).xy;
                return output;
            }

            uint2 MaskedFragment(MaskedVaryings input) : SV_Target
            {
                clip(input.uv.x - _MaskU);
                return VgMaskedVisibilityOutput(input.id, input.positionCS);
            }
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
            #pragma vertex MaskedShadowVertex
            #pragma fragment MaskedShadowFragment
            #include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgData.hlsl"
            ByteAddressBuffer _VgVisible;
            #include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgShadowCaster.hlsl"

            struct MaskedShadowVaryings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            MaskedShadowVaryings MaskedShadowVertex(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
            {
                VgMaskedCorner c = VgLoadMaskedShadowCorner(vertexId, instanceId);
                MaskedShadowVaryings output;
                output.positionCS = c.positionCS;
                output.uv = VgMaskedVertexInput(c, VG_CHANNEL_UV0).xy;
                return output;
            }

            half4 MaskedShadowFragment(MaskedShadowVaryings input) : SV_Target
            {
                clip(input.uv.x - _MaskU);
                return 0;
            }
            ENDHLSL
        }
    }
}
