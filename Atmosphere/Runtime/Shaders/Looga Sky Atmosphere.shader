// Skybox material for the Looga sky atmosphere. URP draws it in its own skybox pass, so Game views, Scene views,
// reflection probes and Unity's ambient update all show the same sky.
// The sky luminance comes from the sky view LUT of the current camera (LoogaAtmosphereRendererFeature).
// Output unit: Unity light units. A luminance L (per lux) gives pi x sun intensity x L.
Shader "Looga/Sky Atmosphere"
{
    Properties
    {
    }

    SubShader
    {
        Tags
        {
            "Queue" = "Background"
            "RenderType" = "Background"
            "PreviewType" = "Skybox"
            "RenderPipeline" = "UniversalPipeline"
        }

        Pass
        {
            Name "Sky"
            ZWrite Off
            Cull Off

            HLSLPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.loogasoft.loogagraphicspro/Atmosphere/Runtime/Shaders/LoogaSkyComposite.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 directionWS : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings Vertex(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                // Put the sky exactly on the far plane. Unity draws the skybox mesh a little inside it, so with a small
                // near clip plane its depth was larger than that of far terrain, and the sky covered the terrain.
                output.positionCS.z = UNITY_RAW_FAR_CLIP_VALUE * output.positionCS.w;
                // The skybox mesh surrounds the camera. Its object space position is the view direction.
                output.directionWS = input.positionOS.xyz;
                return output;
            }

            float4 Fragment(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                float3 direction = normalize(input.directionWS);
                float viewHeight = GetLoogaAtmosphereViewHeight(_WorldSpaceCameraPos.y);

                // Mip level of the cloud map from a flat estimate, before any branch on the direction.
                float2 cloudUv = GetLoogaCloudLayerUvEstimate(direction, viewHeight);
                float footprint = max(length(ddx(cloudUv)), length(ddy(cloudUv))) * _LoogaCloudLayerLighting2.w;
                float cloudLod = max(0.0, log2(max(footprint, 1e-6)));

                float3 color = GetLoogaSkyColor(direction, viewHeight, cloudLod, true, false, 0.0, 0.0);
                return float4(color, 1.0);
            }
            ENDHLSL
        }
    }

    Fallback Off
}
