// A material for the Looga Instancing virtual geometry tests: the URP Lit passes (with DOTS instancing) let the instance
// renderer draw the meshes, and the VgResolve pass lets VgScene take the instances.
Shader "Hidden/Looga/VG Test Instance"
{
    Properties
    {
        _BaseColor("Color", Color) = (1, 1, 1, 1)
        _BaseMap("Albedo", 2D) = "white" {}
    }

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "RenderType" = "Opaque" "Queue" = "Geometry" }

        UsePass "Universal Render Pipeline/Lit/FORWARDLIT"
        UsePass "Universal Render Pipeline/Lit/GBUFFER"
        UsePass "Universal Render Pipeline/Lit/SHADOWCASTER"
        UsePass "Universal Render Pipeline/Lit/DEPTHONLY"
        UsePass "Universal Render Pipeline/Lit/DEPTHNORMALS"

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
