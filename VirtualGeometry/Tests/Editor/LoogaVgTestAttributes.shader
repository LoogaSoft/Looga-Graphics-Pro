// A material for the virtual geometry resolve tests: the VgResolve pass writes the resolved values of each pixel into
// five float targets, so that a test compares two meshes pixel by pixel (VgAssemblyResolveTests).
// Target 0: the world normal (normalized), w = 1 when the pixel has a colour channel. Target 1: UV0 xy, UV1 xy.
// Target 2: the colour. Target 3: UV1 w, UV3 xy (a missing UV3 reads the nearest lower channel), the UV0 x change for
// one pixel step to the right. Target 4: the triangle tangent of UV0 (xyz, w = the bitangent sign).
Shader "Hidden/Looga/VG Test Attributes"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }

        Pass
        {
            Name "VgResolve"
            Tags { "LightMode" = "VgResolve" }
            ZWrite Off
            ZTest Equal
            Cull Off

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex VgResolveVertex
            #pragma fragment TestAttributesFragment
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.loogasoft.loogagraphicspro/VirtualGeometry/Rendering/ShaderLibrary/LoogaVgResolve.hlsl"

            struct TestAttributesOutput
            {
                float4 normal : SV_Target0;
                float4 uv : SV_Target1;
                float4 color : SV_Target2;
                float4 extra : SV_Target3;
                float4 tangent : SV_Target4;
            };

            TestAttributesOutput TestAttributesFragment(float4 pixel : SV_POSITION, out float depth : SV_Depth)
            {
                VgResolveChannels = VG_CHANNEL_BIT(VG_CHANNEL_NORMAL) | VG_CHANNEL_BIT(VG_CHANNEL_COLOR) |
                    VG_CHANNEL_BIT(VG_CHANNEL_UV0) | VG_CHANNEL_BIT(VG_CHANNEL_UV1) | VG_CHANNEL_BIT(VG_CHANNEL_UV3);
                VgResolvePixel p;
                if (!VgLoadResolvePixel(pixel.xy, p)) discard;

                depth = p.depth;
                float3 normal = SafeNormalize(VgResolveNormalWS(p));
                VgAttribute uv0 = VgResolveInput(p, VG_CHANNEL_UV0);
                float4 uv1 = VgResolveInput(p, VG_CHANNEL_UV1).value;
                float4 uv3 = VgResolveInput(p, VG_CHANNEL_UV3).value;
                TestAttributesOutput output;
                output.normal = float4(normal, VgResolveHasAttribute(p, VG_CHANNEL_COLOR) ? 1.0 : 0.0);
                output.uv = float4(uv0.value.xy, uv1.xy);
                output.color = VgResolveInput(p, VG_CHANNEL_COLOR).value;
                output.extra = float4(uv1.w, uv3.xy, uv0.dx.x);
                output.tangent = VgResolveTriangleTangent(p, normal);
                return output;
            }
            ENDHLSL
        }
    }
}
