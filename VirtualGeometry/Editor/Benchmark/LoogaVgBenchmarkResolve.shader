// The material of the virtual geometry benchmark content. The VgResolve pass reads the resolve pixel and the world
// normal, and writes four G-buffer-like targets. It gives the resolve cost of a simple surface without textures.
Shader "Hidden/Looga/VG Benchmark Resolve"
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
            #pragma fragment BenchmarkResolveFragment
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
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
    }
}
