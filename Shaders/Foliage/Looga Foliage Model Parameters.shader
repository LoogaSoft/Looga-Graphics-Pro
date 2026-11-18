Shader "Hidden/LoogaSoft/Foliage Model Parameters"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }

        HLSLINCLUDE
        #include "LoogaFoliageCore.hlsl"

        struct ModelParameterAttributes
        {
            float4 positionOS : POSITION;
            float2 uv : TEXCOORD0;
            float4 color : COLOR;
        };

        struct ModelParameterVaryings
        {
            float4 positionCS : SV_POSITION;
            float2 uv : TEXCOORD0;
        };

        struct ModelParameterOutput
        {
            half4 materialExtras : SV_Target0;
            half4 modelParameters : SV_Target1;
        };

        // Bark, foliage and grass share the Looga vegetation wind, so one vertex function serves all three passes.
        ModelParameterVaryings VertModelParameters(ModelParameterAttributes input)
        {
            ModelParameterVaryings output = (ModelParameterVaryings)0;
            input.positionOS.xyz = VegetationDeform(input.positionOS.xyz, input.color, false);
            output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
            output.uv = input.uv;
            return output;
        }

        ModelParameterOutput FragModelParameters(ModelParameterVaryings input)
        {
            ModelParameterOutput output;
            output.materialExtras = 0.0h;
            output.modelParameters = LOOGA_SAMPLE_MODEL_PARAMETERS(input.uv);
            return output;
        }
        ENDHLSL

        Pass
        {
            Name "Bark Material Extras"
            Tags { "LightMode" = "LoogaMaterialExtras" }
            ZWrite Off
            ZTest Equal
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex VertModelParameters
            #pragma fragment FragModelParameters
            ENDHLSL
        }

        Pass
        {
            Name "Foliage Material Extras"
            Tags { "LightMode" = "LoogaMaterialExtras" }
            ZWrite Off
            ZTest Equal
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex VertModelParameters
            #pragma fragment FragModelParameters
            ENDHLSL
        }

        Pass
        {
            Name "Grass Material Extras"
            Tags { "LightMode" = "LoogaMaterialExtras" }
            ZWrite Off
            ZTest Equal
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex VertModelParameters
            #pragma fragment FragModelParameters
            ENDHLSL
        }
    }
}
