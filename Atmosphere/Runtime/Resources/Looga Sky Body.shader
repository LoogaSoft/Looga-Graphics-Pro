// Draws one sky body over the sky (LoogaSkyBodyRenderer). Passes 0 to 2: a quad or strip in the camera view.
// Passes 3 to 5: one face of the sky light capture. The order is the order of LoogaSkyBodyLook without the sun.
Shader "Hidden/Looga/Sky Body"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }

        ZWrite Off
        Cull Off
        Blend One OneMinusSrcAlpha

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.loogasoft.loogagraphicspro/Atmosphere/Runtime/Shaders/LoogaSkyBody.hlsl"
        #include "Packages/com.loogasoft.loogagraphicspro/Atmosphere/Runtime/Shaders/LoogaSkyCube.hlsl"

        #define LOOGA_SKY_ARC_SEGMENTS 64.0

        // x = half angle that the quad covers in radians.
        float4 _LoogaSkyBodyExtent;
        // x = face, y = face size in texels, z = height of the camera above the planet centre in km.
        float4 _LoogaSkyBodyCapture;

        struct Varyings
        {
            float4 positionCS : SV_POSITION;
            // Linear over the quad. Not normalized.
            float3 directionWS : TEXCOORD0;
            UNITY_VERTEX_OUTPUT_STEREO
        };

        Varyings GetSkyVertex(float3 directionWS)
        {
            Varyings output = (Varyings)0;
            UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
            // A direction has w = 0: the point is at infinity. The depth is the far plane, as the skybox.
            output.positionCS = mul(UNITY_MATRIX_VP, float4(directionWS, 0.0));
            output.positionCS.z = UNITY_RAW_FAR_CLIP_VALUE * output.positionCS.w;
            output.directionWS = directionWS;
            return output;
        }

        static const float2 LoogaSkyQuadCorners[6] =
        {
            float2(-1, -1), float2(-1, 1), float2(1, 1), float2(-1, -1), float2(1, 1), float2(1, -1)
        };

        Varyings QuadVertex(uint vertexID : SV_VertexID)
        {
            float3 center = _LoogaSkyBodyCenter.xyz;
            float3 reference = abs(center.y) < 0.9 ? float3(0, 1, 0) : float3(1, 0, 0);
            float3 right = normalize(cross(reference, center));
            float3 up = cross(center, right);
            float2 corner = LoogaSkyQuadCorners[vertexID] * tan(_LoogaSkyBodyExtent.x);
            return GetSkyVertex(center + corner.x * right + corner.y * up);
        }

        Varyings ArcVertex(uint vertexID : SV_VertexID)
        {
            float2 corner = LoogaSkyQuadCorners[vertexID % 6u];
            float segment = ((float)(vertexID / 6u) + corner.x * 0.5 + 0.5) / LOOGA_SKY_ARC_SEGMENTS;
            float angle = (segment * 2.0 - 1.0) * _LoogaSkyBodyArc.x;
            float3 center = _LoogaSkyBodyCenter.xyz;
            float3 along = cross(_LoogaSkyBodyAxis.xyz, center);
            float3 direction = cos(angle) * center + sin(angle) * along;
            return GetSkyVertex(direction + corner.y * _LoogaSkyBodyExtent.x * _LoogaSkyBodyAxis.xyz);
        }

        float4 CaptureVertex(uint vertexID : SV_VertexID) : SV_POSITION
        {
            return GetFullScreenTriangleVertexPosition(vertexID);
        }

        float GetCloudLod(float3 direction, float viewHeight)
        {
            float2 cloudUv = GetLoogaCloudLayerUvEstimate(direction, viewHeight);
            float footprint = max(length(ddx(cloudUv)), length(ddy(cloudUv))) * _LoogaCloudLayerLighting2.w;
            return max(0.0, log2(max(footprint, 1e-6)));
        }

        float3 GetCaptureDirection(float4 positionCS)
        {
            return LoogaCubeTexelDirection(uint3(positionCS.xy, _LoogaSkyBodyCapture.x), _LoogaSkyBodyCapture.y);
        }

        float GetCaptureCloudLod(float3 direction)
        {
            return GetLoogaCloudLayerLodForAngle(direction, _LoogaSkyBodyCapture.z, 0.5 * PI / _LoogaSkyBodyCapture.y);
        }
        ENDHLSL

        Pass
        {
            Name "Planet"
            HLSLPROGRAM
            #pragma vertex QuadVertex
            #pragma fragment Fragment
            float4 Fragment(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                float3 direction = normalize(input.directionWS);
                float viewHeight = GetLoogaAtmosphereViewHeight(_WorldSpaceCameraPos.y);
                return GetLoogaSkyPlanet(direction, viewHeight, GetCloudLod(direction, viewHeight));
            }
            ENDHLSL
        }

        Pass
        {
            Name "Flat"
            HLSLPROGRAM
            #pragma vertex QuadVertex
            #pragma fragment Fragment
            float4 Fragment(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                float3 direction = normalize(input.directionWS);
                float viewHeight = GetLoogaAtmosphereViewHeight(_WorldSpaceCameraPos.y);
                return GetLoogaSkyFlat(direction, viewHeight, GetCloudLod(direction, viewHeight));
            }
            ENDHLSL
        }

        Pass
        {
            Name "Arc"
            HLSLPROGRAM
            #pragma vertex ArcVertex
            #pragma fragment Fragment
            float4 Fragment(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                float3 direction = normalize(input.directionWS);
                float viewHeight = GetLoogaAtmosphereViewHeight(_WorldSpaceCameraPos.y);
                return GetLoogaSkyArc(direction, viewHeight, GetCloudLod(direction, viewHeight));
            }
            ENDHLSL
        }

        Pass
        {
            Name "Planet Capture"
            ZTest Always
            HLSLPROGRAM
            #pragma vertex CaptureVertex
            #pragma fragment Fragment
            float4 Fragment(float4 positionCS : SV_POSITION) : SV_Target
            {
                float3 direction = GetCaptureDirection(positionCS);
                return GetLoogaSkyPlanet(direction, _LoogaSkyBodyCapture.z, GetCaptureCloudLod(direction));
            }
            ENDHLSL
        }

        Pass
        {
            Name "Flat Capture"
            ZTest Always
            HLSLPROGRAM
            #pragma vertex CaptureVertex
            #pragma fragment Fragment
            float4 Fragment(float4 positionCS : SV_POSITION) : SV_Target
            {
                float3 direction = GetCaptureDirection(positionCS);
                return GetLoogaSkyFlat(direction, _LoogaSkyBodyCapture.z, GetCaptureCloudLod(direction));
            }
            ENDHLSL
        }

        Pass
        {
            Name "Arc Capture"
            ZTest Always
            HLSLPROGRAM
            #pragma vertex CaptureVertex
            #pragma fragment Fragment
            float4 Fragment(float4 positionCS : SV_POSITION) : SV_Target
            {
                float3 direction = GetCaptureDirection(positionCS);
                return GetLoogaSkyArc(direction, _LoogaSkyBodyCapture.z, GetCaptureCloudLod(direction));
            }
            ENDHLSL
        }
    }

    Fallback Off
}
