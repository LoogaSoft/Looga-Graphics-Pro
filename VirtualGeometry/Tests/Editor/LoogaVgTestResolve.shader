// A minimal material for the virtual geometry tests: VgScene accepts only materials with a VgResolve pass. The pass
// writes a flat color for each pixel of the resolve contract.
Shader "Hidden/Looga/VG Test Resolve"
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
            #pragma fragment TestResolveFragment
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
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
    }
}
