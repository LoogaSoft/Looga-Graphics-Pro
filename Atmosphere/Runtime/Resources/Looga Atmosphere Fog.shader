// Full-screen height fog and aerial perspective over the opaque scene and the sky (LoogaAtmosphereRendererFeature).
// Blend: color x transmittance + in-scattering. Sky pixels get the height fog only: the sky already holds the
// aerial perspective. The sky fog ray ends at the camera far plane. Pass 1 also draws the volumetric clouds between the
// camera and far land: such a cloud has less air in front of it than the land, so it goes over the fog of the land.
Shader "Hidden/Looga/Atmosphere Fog"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }

        ZTest Always
        ZWrite Off
        Cull Off
        Blend One SrcAlpha

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
        #include "Packages/com.loogasoft.loogagraphicspro/Atmosphere/Runtime/Shaders/LoogaAtmosphereCommon.hlsl"
        #include "Packages/com.loogasoft.loogagraphicspro/Atmosphere/Runtime/Shaders/LoogaAtmosphereFog.hlsl"
        #include "Packages/com.loogasoft.loogagraphicspro/Atmosphere/Runtime/Shaders/LoogaCloudPicture.hlsl"

        // Unreal Light Shaft Occlusion: darkens the fog in-scattering where objects block the sun.
        TEXTURE2D(_LoogaLightShaftOcclusion);
        // x = 1 when the occlusion is on.
        float4 _LoogaLightShaftOcclusionParams;

        struct Varyings
        {
            float4 positionCS : SV_POSITION;
            UNITY_VERTEX_OUTPUT_STEREO
        };

        Varyings Vertex(uint vertexId : SV_VertexID)
        {
            Varyings output;
            UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
            output.positionCS = GetFullScreenTriangleVertexPosition(vertexId);
            return output;
        }

        float4 GetFog(Varyings input, bool clouds)
        {
            UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
            float deviceDepth = LoadSceneDepth((uint2)input.positionCS.xy);
            #if UNITY_REVERSED_Z
                bool sky = deviceDepth <= 0.0;
            #else
                bool sky = deviceDepth >= 1.0;
            #endif

            // The URP reconstruction: the camera matrices hold the flip of the current target.
            float2 screenUv = input.positionCS.xy / _ScaledScreenParams.xy;
            float3 positionWS = ComputeWorldSpacePosition(screenUv, deviceDepth, UNITY_MATRIX_I_VP);
            float4 fog = GetLoogaAtmosphereFog(positionWS, !sky);
            float occlusion = 1.0;
            if (_LoogaLightShaftOcclusionParams.x > 0.5)
            {
                occlusion = SAMPLE_TEXTURE2D_LOD(_LoogaLightShaftOcclusion, sampler_LinearClamp, screenUv, 0).r;
            }
            fog.rgb *= occlusion;
            if (clouds && !sky)
            {
                float3 toLand = positionWS - _WorldSpaceCameraPos.xyz;
                float distance = length(toLand);
                float3 direction = toLand / distance;
                float4 cloud = GetCloudsInFront(direction, distance * 0.001);
                if (cloud.a < 1.0)
                {
                    // The same haze as for the clouds in the sky, so a cloud has no seam where the land ends.
                    float4 haze = GetLoogaHeightFog(direction * _ProjectionParams.z);
                    fog.rgb = fog.rgb * cloud.a + cloud.rgb * haze.a + haze.rgb * (occlusion * (1.0 - cloud.a));
                    fog.a *= cloud.a;
                }
            }
            return fog;
        }
        ENDHLSL

        Pass
        {
            Name "Atmosphere Fog"
            HLSLPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            float4 Fragment(Varyings input) : SV_Target
            {
                return GetFog(input, false);
            }
            ENDHLSL
        }

        Pass
        {
            Name "Atmosphere Fog And Clouds"
            HLSLPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            float4 Fragment(Varyings input) : SV_Target
            {
                return GetFog(input, true);
            }
            ENDHLSL
        }
    }

    Fallback Off
}
