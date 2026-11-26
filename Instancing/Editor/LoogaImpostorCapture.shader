Shader "Hidden/Looga/Instancing/Impostor Capture"
{
    // InstanceImpostorBaker draws the source renderers with copies of this shader in a command buffer.
    // The baker copies the source material properties. It maps _MainTex and _Color to _BaseMap and _BaseColor
    // when the source has no _BaseMap or _BaseColor.
    Properties
    {
        _BaseMap("Base Map", 2D) = "white" {}
        _BaseColor("Base Color", Color) = (1,1,1,1)
        _Cutoff("Cutoff", Range(0,1)) = 0.33
        _Metallic("Metallic", Range(0,1)) = 0
        _Smoothness("Smoothness", Range(0,1)) = 0.2
        _OcclusionStrength("Occlusion", Range(0,1)) = 1
        _EmissionColor("Emission", Color) = (0,0,0,0)
        // 1 for a source without alpha clip. The base map alpha of such a source can hold other data.
        _CaptureOpaque("Capture Opaque", Float) = 0
        // The Looga foliage crown normal blend of the source (0 for other shaders).
        _CrownNormals("Crown Normals", Range(0,1)) = 0
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" }
        Cull Off
        ZWrite On
        Pass
        {
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vertex
            #pragma fragment Fragment
            #include "UnityCG.cginc"

            sampler2D _BaseMap;
            float4 _BaseMap_ST;
            float4 _BaseColor;
            float _Cutoff;
            float _Metallic;
            float _Smoothness;
            float _OcclusionStrength;
            float4 _EmissionColor;
            float _CaptureOpaque;
            float _CrownNormals;
            int _LoogaImpostorCaptureMode;
            // The direction from the source to the capture camera, in the source root space.
            float4 _LoogaImpostorCaptureView;
            // The canopy crown of the drawn part in mesh space (as Looga Instancing fits it): xyz center,
            // w horizontal radius. _LoogaImpostorCaptureCrownSize.x is the vertical radius.
            float4 _LoogaImpostorCaptureCrown;
            float4 _LoogaImpostorCaptureCrownSize;

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
                float2 uv : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 normalOS : TEXCOORD0;
                float2 uv0 : TEXCOORD1;
                float3 positionMesh : TEXCOORD2;
            };

            Varyings Vertex(Attributes input)
            {
                Varyings output;
                output.positionCS = UnityObjectToClipPos(input.positionOS);
                output.normalOS = normalize(UnityObjectToWorldNormal(input.normalOS));
                output.uv0 = TRANSFORM_TEX(input.uv, _BaseMap);
                output.positionMesh = input.positionOS.xyz;
                return output;
            }

            float4 Fragment(Varyings input) : SV_Target
            {
                float4 albedo = tex2D(_BaseMap, input.uv0) * _BaseColor;
                if (_CaptureOpaque > 0.5) albedo.a = 1;
                clip(albedo.a - _Cutoff);
                if (_LoogaImpostorCaptureMode == 1)
                {
                    // Double-sided leaves show their back faces. Store the normal of the visible side.
                    float3 normal = normalize(input.normalOS);
                    normal = dot(normal, _LoogaImpostorCaptureView.xyz) < 0 ? -normal : normal;
                    // As LoogaFoliageCrownNormalWS and LoogaFoliageCrownNormal: near the crown shell, the leaf normals
                    // lean away from the crown base.
                    float3 radii = max(float3(_LoogaImpostorCaptureCrown.w, _LoogaImpostorCaptureCrownSize.x,
                        _LoogaImpostorCaptureCrown.w), 0.001);
                    float3 offset = (input.positionMesh - _LoogaImpostorCaptureCrown.xyz) / radii;
                    float amount = saturate(_CrownNormals) * smoothstep(0.35, 0.85, length(offset));
                    if (amount > 0.001)
                    {
                        float3 crown = UnityObjectToWorldNormal((offset + float3(0, 1, 0)) / radii);
                        normal = normalize(lerp(normal, crown, amount) + crown * (0.05 * amount));
                    }
                    return float4(normal * 0.5 + 0.5, albedo.a);
                }
                if (_LoogaImpostorCaptureMode == 2)
                {
                    float emission = max(_EmissionColor.r, max(_EmissionColor.g, _EmissionColor.b));
                    return float4(_Metallic, 1 - _Smoothness, _OcclusionStrength, saturate(emission));
                }
                return albedo;
            }
            ENDHLSL
        }
    }
}
