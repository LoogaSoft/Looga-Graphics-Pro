// Texture bakes of the Looga material migration (LoogaMaterialBake.cs, LoogaMeshBake.cs).
// Pass 0 "Grade": the source color texture with desaturation, tint, brightness and a hue rotation.
// Pass 1 "Pack": four texture channels or constants packed into one data texture.
// Passes 2 to 6 draw in UV0 space: the view-projection maps the UV area of the bake to the target.
// Pass 2 "Coverage": adds 1 for each mesh triangle on a texel. Pass 3 "Attribute": a vertex attribute of the mesh.
// Pass 4 "Dilate": one step of edge dilation. Pass 5 "Finish": sets the alpha and fills the texels that the dilation
// did not reach. Pass 6 "Crop": copies a texture area.
Shader "Hidden/Looga/Material Bake"
{
    Properties
    {
        _MainTex ("Source", 2D) = "white" {}
        _Tint ("Tint", Color) = (1, 1, 1, 1)
        _Brightness ("Brightness", Float) = 1
        _Desaturation ("Desaturation (negative values add saturation)", Float) = 0
        _HueRotation ("Hue Rotation (radians)", Float) = 0
        _HueOriginalWeight ("Original Color Added After The Hue Rotation", Float) = 0
        _HueAxisComponent ("Hue Axis Component (0 = unit axis)", Float) = 0
        _BakeRegion ("UV Area Of The Full-Screen Passes (x, y, width, height)", Vector) = (0, 0, 1, 1)

        _SourceR ("Source R", 2D) = "white" {}
        _SourceG ("Source G", 2D) = "white" {}
        _SourceB ("Source B", 2D) = "white" {}
        _SourceA ("Source A", 2D) = "white" {}
        _SelectR ("Channel Weights R", Vector) = (1, 0, 0, 0)
        _SelectG ("Channel Weights G", Vector) = (0, 1, 0, 0)
        _SelectB ("Channel Weights B", Vector) = (0, 0, 1, 0)
        _SelectA ("Channel Weights A", Vector) = (0, 0, 0, 1)
        _RemapR ("Remap R (from, to)", Vector) = (0, 1, 0, 0)
        _RemapG ("Remap G (from, to)", Vector) = (0, 1, 0, 0)
        _RemapB ("Remap B (from, to)", Vector) = (0, 1, 0, 0)
        _RemapA ("Remap A (from, to)", Vector) = (0, 1, 0, 0)
        _SourceSrgb ("Source Is sRGB (R, G, B, A sources)", Vector) = (0, 0, 0, 0)

        _AttributeSource ("Attribute (0 color, 1 UV1, 2 UV2, 3 UV3)", Float) = 1
        _DilateColor ("Dilation Color", 2D) = "black" {}
        _DilateMask ("Dilation Mask", 2D) = "black" {}
        _DilateSize ("Dilation Target Size", Vector) = (1, 1, 0, 0)
        _FinishColor ("Finish Color", 2D) = "black" {}
        _FinishMask ("Finish Mask", 2D) = "white" {}
        _FillColor ("Color Of Texels Outside The Dilated Islands", Color) = (0, 0, 0, 0)
        _AlphaTexture ("Alpha Texture", 2D) = "white" {}
        _AlphaMode ("Alpha (0 keep, 1 one, 2 alpha texture)", Float) = 0
        _CropSource ("Crop Source", 2D) = "white" {}
        _CropNormal ("Crop Source Is A Normal Map", Float) = 0
    }

    SubShader
    {
        Cull Off
        ZWrite Off
        ZTest Always

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"

        float4 _BakeRegion;
        float4 _SelectR;
        float4 _SelectG;
        float4 _SelectB;
        float4 _SelectA;
        float4 _RemapR;
        float4 _RemapG;
        float4 _RemapB;
        float4 _RemapA;
        float _AttributeSource;

        struct BakeAttributes
        {
            float4 positionOS : POSITION;
            float2 uv : TEXCOORD0;
        };

        struct BakeVaryings
        {
            float4 positionCS : SV_POSITION;
            float2 uv : TEXCOORD0;
        };

        // Full-screen passes: the quad UV 0 to 1 covers the bake area.
        BakeVaryings BakeVertex(BakeAttributes input)
        {
            BakeVaryings output;
            output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
            output.uv = _BakeRegion.xy + input.uv * _BakeRegion.zw;
            return output;
        }

        struct UvAttributes
        {
            float4 positionOS : POSITION;
            float2 uv : TEXCOORD0;
            float4 color : COLOR;
            float4 uv1 : TEXCOORD1;
            float4 uv2 : TEXCOORD2;
            float4 uv3 : TEXCOORD3;
        };

        struct UvVaryings
        {
            float4 positionCS : SV_POSITION;
            float2 uv : TEXCOORD0;
            float4 attribute : TEXCOORD1;
        };

        // UV0 space passes: the UV0 position is the world position, so the view-projection selects the bake area.
        UvVaryings UvVertex(UvAttributes input)
        {
            UvVaryings output;
            output.positionCS = TransformWorldToHClip(float3(input.uv, 0.0));
            output.uv = input.uv;
            output.attribute = _AttributeSource < 0.5 ? input.color
                : _AttributeSource < 1.5 ? input.uv1
                : _AttributeSource < 2.5 ? input.uv2
                : input.uv3;
            return output;
        }

        // One output channel: the weighted inputs, then a linear remap from x to y.
        float RemapChannel(float4 value, float4 select, float4 remap)
        {
            return saturate(lerp(remap.x, remap.y, dot(value, select)));
        }
        ENDHLSL

        Pass
        {
            Name "Grade"

            HLSLPROGRAM
            #pragma vertex BakeVertex
            #pragma fragment GradeFragment

            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);
            float4 _Tint;
            float _Brightness;
            float _Desaturation;
            float _HueRotation;
            float _HueOriginalWeight;
            float _HueAxisComponent;

            // Turns the color around the gray axis with the axis-angle matrix of the Amplify RotateAroundAxis node. Each
            // axis component is _HueAxisComponent (0 = unit axis, a true rotation).
            float3 RotateHue(float3 color, float angle)
            {
                float3 axis = (_HueAxisComponent > 0.0 ? _HueAxisComponent : 0.57735027).xxx;
                float s = sin(angle);
                float c = cos(angle);
                return color * c + cross(axis, color) * s + axis * dot(axis, color) * (1.0 - c);
            }

            float4 GradeFragment(BakeVaryings input) : SV_Target
            {
                float4 source = SAMPLE_TEXTURE2D_LOD(_MainTex, sampler_MainTex, input.uv, 0);
                float luminance = dot(source.rgb, float3(0.299, 0.587, 0.114));
                float3 color = lerp(source.rgb, luminance.xxx, _Desaturation) * _Tint.rgb * _Brightness;
                color = RotateHue(color, _HueRotation) + color * _HueOriginalWeight;
                return float4(max(color, 0.0), source.a * _Tint.a);
            }
            ENDHLSL
        }

        Pass
        {
            Name "Pack"

            HLSLPROGRAM
            #pragma vertex BakeVertex
            #pragma fragment PackFragment

            TEXTURE2D(_SourceR);
            TEXTURE2D(_SourceG);
            TEXTURE2D(_SourceB);
            TEXTURE2D(_SourceA);
            SAMPLER(sampler_linear_clamp);
            float4 _SourceSrgb;

            // An sRGB source is encoded again, so the pack reads the stored values of a data texture that was imported
            // as sRGB.
            float PackChannel(TEXTURE2D_PARAM(source, unusedSampler), float2 uv, float4 select, float4 remap, float srgb)
            {
                float4 sample = SAMPLE_TEXTURE2D_LOD(source, sampler_linear_clamp, uv, 0);
                sample.rgb = srgb > 0.5 ? LinearToSRGB(sample.rgb) : sample.rgb;
                return RemapChannel(sample, select, remap);
            }

            float4 PackFragment(BakeVaryings input) : SV_Target
            {
                return float4(
                    PackChannel(TEXTURE2D_ARGS(_SourceR, sampler_linear_clamp), input.uv, _SelectR, _RemapR, _SourceSrgb.x),
                    PackChannel(TEXTURE2D_ARGS(_SourceG, sampler_linear_clamp), input.uv, _SelectG, _RemapG, _SourceSrgb.y),
                    PackChannel(TEXTURE2D_ARGS(_SourceB, sampler_linear_clamp), input.uv, _SelectB, _RemapB, _SourceSrgb.z),
                    PackChannel(TEXTURE2D_ARGS(_SourceA, sampler_linear_clamp), input.uv, _SelectA, _RemapA, _SourceSrgb.w));
            }
            ENDHLSL
        }

        Pass
        {
            Name "Coverage"
            Blend One One

            HLSLPROGRAM
            #pragma vertex UvVertex
            #pragma fragment CoverageFragment

            float4 CoverageFragment(UvVaryings input) : SV_Target
            {
                return float4(1.0, 0.0, 0.0, 0.0);
            }
            ENDHLSL
        }

        Pass
        {
            Name "Attribute"

            HLSLPROGRAM
            #pragma vertex UvVertex
            #pragma fragment AttributeFragment

            float4 AttributeFragment(UvVaryings input) : SV_Target
            {
                return float4(
                    RemapChannel(input.attribute, _SelectR, _RemapR),
                    RemapChannel(input.attribute, _SelectG, _RemapG),
                    RemapChannel(input.attribute, _SelectB, _RemapB),
                    RemapChannel(input.attribute, _SelectA, _RemapA));
            }
            ENDHLSL
        }

        Pass
        {
            Name "Dilate"

            HLSLPROGRAM
            #pragma vertex UvVertex
            #pragma fragment DilateFragment

            TEXTURE2D(_DilateColor);
            TEXTURE2D(_DilateMask);
            float4 _DilateSize;

            struct DilateOutput
            {
                float4 color : SV_Target0;
                float4 mask : SV_Target1;
            };

            // A covered texel keeps its color. An empty texel takes the mean of its covered neighbors.
            DilateOutput DilateFragment(UvVaryings input)
            {
                int2 texel = int2(input.positionCS.xy);
                int2 last = int2(_DilateSize.xy) - 1;
                DilateOutput output;
                if (LOAD_TEXTURE2D(_DilateMask, texel).r > 0.5)
                {
                    output.color = LOAD_TEXTURE2D(_DilateColor, texel);
                    output.mask = 1.0;
                    return output;
                }

                float4 sum = 0.0;
                float count = 0.0;
                [unroll]
                for (int y = -1; y <= 1; y++)
                {
                    [unroll]
                    for (int x = -1; x <= 1; x++)
                    {
                        int2 neighbor = clamp(texel + int2(x, y), 0, last);
                        float covered = LOAD_TEXTURE2D(_DilateMask, neighbor).r > 0.5 ? 1.0 : 0.0;
                        sum += LOAD_TEXTURE2D(_DilateColor, neighbor) * covered;
                        count += covered;
                    }
                }
                output.color = count > 0.0 ? sum / count : 0.0;
                output.mask = count > 0.0 ? 1.0 : 0.0;
                return output;
            }
            ENDHLSL
        }

        Pass
        {
            Name "Finish"

            HLSLPROGRAM
            #pragma vertex UvVertex
            #pragma fragment FinishFragment

            TEXTURE2D(_FinishColor);
            TEXTURE2D(_FinishMask);
            TEXTURE2D(_AlphaTexture);
            SAMPLER(sampler_AlphaTexture);
            float _AlphaMode;
            float4 _FillColor;

            // A texel outside the dilated islands takes the fill color (the island mean, alpha 0 for a color bake), so
            // other content of the source texture does not bleed into the mip maps.
            float4 FinishFragment(UvVaryings input) : SV_Target
            {
                int2 texel = int2(input.positionCS.xy);
                if (LOAD_TEXTURE2D(_FinishMask, texel).r < 0.5) return _FillColor;

                float4 color = LOAD_TEXTURE2D(_FinishColor, texel);
                if (_AlphaMode > 1.5)
                {
                    color.a = SAMPLE_TEXTURE2D_LOD(_AlphaTexture, sampler_AlphaTexture, input.uv, 0).a;
                }
                else if (_AlphaMode > 0.5)
                {
                    color.a = 1.0;
                }
                return color;
            }
            ENDHLSL
        }

        Pass
        {
            Name "Crop"

            HLSLPROGRAM
            #pragma vertex UvVertex
            #pragma fragment CropFragment

            TEXTURE2D(_CropSource);
            SAMPLER(sampler_linear_clamp);
            float _CropNormal;

            // A normal map is decoded from its GPU layout (RG or AG) and stored as RGB, as a normal map source file.
            float4 CropFragment(UvVaryings input) : SV_Target
            {
                float4 source = SAMPLE_TEXTURE2D_LOD(_CropSource, sampler_linear_clamp, input.uv, 0);
                if (_CropNormal > 0.5)
                {
                    float3 normal = UnpackNormalMapRGorAG(source, 1.0);
                    return float4(normal * 0.5 + 0.5, 1.0);
                }
                return source;
            }
            ENDHLSL
        }
    }
}
