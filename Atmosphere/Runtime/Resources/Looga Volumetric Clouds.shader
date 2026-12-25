// Puts the volumetric clouds over the sky (LoogaSkyCloudsRenderer). Pass 0: the sky pixels of a camera. Pass 1: one face of
// the sky light capture. The fog pass draws the clouds in front of far land (Looga Atmosphere Fog).
Shader "Hidden/Looga/Volumetric Clouds"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }

        ZWrite Off
        Cull Off
        Blend One SrcAlpha, Zero One

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

        #include "Packages/com.loogasoft.loogagraphicspro/Atmosphere/Runtime/Shaders/LoogaCloudPicture.hlsl"

        TEXTURE2D_ARRAY(_CloudCaptureFaces);

        struct Varyings
        {
            float4 positionCS : SV_POSITION;
            float2 uv : TEXCOORD0;
        };

        Varyings Vertex(uint vertexID : SV_VertexID)
        {
            Varyings output;
            output.positionCS = GetFullScreenTriangleVertexPosition(vertexID, UNITY_RAW_FAR_CLIP_VALUE);
            output.uv = GetFullScreenTriangleTexCoord(vertexID);
            return output;
        }

        float3 GetSkyDirection(float2 uv)
        {
            float3 position = ComputeWorldSpacePosition(uv, UNITY_RAW_FAR_CLIP_VALUE, UNITY_MATRIX_I_VP);
            return normalize(position - GetCameraPositionWS());
        }
        ENDHLSL

        Pass
        {
            Name "Screen"
            HLSLPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            float4 Fragment(Varyings input) : SV_Target
            {
                return SampleCloudPicture(GetCloudPictureUv(GetSkyDirection(input.uv)));
            }
            ENDHLSL
        }

        Pass
        {
            Name "Capture"
            ZTest Always
            HLSLPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            float4 Fragment(Varyings input) : SV_Target
            {
                float2 uv = input.positionCS.xy / _CloudPictureSize.x;
                return SAMPLE_TEXTURE2D_ARRAY_LOD(_CloudCaptureFaces, sampler_CloudPicture_linear_clamp, uv, _CloudPictureSize.y, 0.0);
            }
            ENDHLSL
        }
    }

    Fallback Off
}
