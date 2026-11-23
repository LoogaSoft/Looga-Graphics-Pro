// A masked material for virtual geometry tests and benchmarks (VgScene.IsMasked): the benchmark surface, cut away
// where the world x is below _MaskX. The masked passes clip in the visibility raster and in the shadow views; the
// resolve pass writes the same targets as Hidden/Looga/VG Benchmark Resolve.
Shader "Hidden/Looga/VG Benchmark Masked"
{
    Properties
    {
        _MaskX ("Mask X", Float) = 0
    }

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }

        HLSLINCLUDE
        #pragma target 4.5
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

        CBUFFER_START(UnityPerMaterial)
        float _MaskX;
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
            #pragma fragment BenchmarkResolveFragment
            #include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgResolve.hlsl"

            struct BenchmarkTargets
            {
                half4 albedo : SV_Target0;
                half4 specular : SV_Target1;
                half4 normal : SV_Target2;
                half4 emission : SV_Target3;
            };

            BenchmarkTargets BenchmarkResolveFragment(float4 pixel : SV_POSITION, out float depth : SV_Depth)
            {
                VgResolvePixel p;
                if (!VgLoadResolvePixel(pixel.xy, p)) discard;

                depth = p.depth;
                float3 normal = VgResolveNormalWS(p);
                half3 albedo = VgHashColor(p.materialSlot) * 0.5h + 0.25h;
                BenchmarkTargets targets;
                targets.albedo = half4(albedo, 1.0h);
                targets.specular = half4(0.04h, 0.04h, 0.04h, 0.5h);
                targets.normal = half4(normal * 0.5 + 0.5, 1.0h);
                targets.emission = half4(albedo * saturate(normal.y * 0.5 + 0.5) * 0.1h, 1.0h);
                return targets;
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
                float3 positionWS : TEXCOORD1;
            };

            MaskedVaryings MaskedVertex(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
            {
                VgMaskedCorner c = VgLoadMaskedCorner(vertexId, instanceId);
                MaskedVaryings output;
                output.positionCS = c.positionCS;
                output.id = c.id;
                output.positionWS = c.positionWS;
                return output;
            }

            uint2 MaskedFragment(MaskedVaryings input) : SV_Target
            {
                clip(input.positionWS.x - _MaskX);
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
                float3 positionWS : TEXCOORD0;
            };

            MaskedShadowVaryings MaskedShadowVertex(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
            {
                VgMaskedCorner c = VgLoadMaskedShadowCorner(vertexId, instanceId);
                MaskedShadowVaryings output;
                output.positionCS = c.positionCS;
                output.positionWS = c.positionWS;
                return output;
            }

            half4 MaskedShadowFragment(MaskedShadowVaryings input) : SV_Target
            {
                clip(input.positionWS.x - _MaskX);
                return 0;
            }
            ENDHLSL
        }
    }
}
