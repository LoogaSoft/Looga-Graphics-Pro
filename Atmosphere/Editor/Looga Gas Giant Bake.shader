// Renders the surface map of a gas giant (LoogaGasGiantSurface). u = longitude, v = latitude, the poles at v = 0 and 1.
Shader "Hidden/Looga/Gas Giant Bake"
{
    SubShader
    {
        Pass
        {
            ZTest Always
            ZWrite Off
            Cull Off

            HLSLPROGRAM
            #pragma vertex vert_img
            #pragma fragment Fragment
            #include "UnityCG.cginc"

            float4 _ZoneColor;
            float4 _BeltColor;
            float4 _AccentColor;
            float4 _PolarColor;
            // x = band count, y = turbulence, z = streaks, w = storm strength.
            float4 _Pattern;
            // x = albedo, y = longitude offset in radians.
            float4 _Surface;

            float Hash(float3 p)
            {
                p = frac(p * 0.3183099 + 0.1);
                p *= 17.0;
                return frac(p.x * p.y * p.z * (p.x + p.y + p.z));
            }

            float Noise(float3 p)
            {
                float3 cell = floor(p);
                float3 f = frac(p);
                f = f * f * (3.0 - 2.0 * f);
                return lerp(
                    lerp(lerp(Hash(cell), Hash(cell + float3(1, 0, 0)), f.x),
                        lerp(Hash(cell + float3(0, 1, 0)), Hash(cell + float3(1, 1, 0)), f.x), f.y),
                    lerp(lerp(Hash(cell + float3(0, 0, 1)), Hash(cell + float3(1, 0, 1)), f.x),
                        lerp(Hash(cell + float3(0, 1, 1)), Hash(cell + float3(1, 1, 1)), f.x), f.y),
                    f.z);
            }

            // Four octaves, from 0 to 1.
            float Fbm(float3 p)
            {
                float sum = 0.0;
                float amplitude = 0.5;
                [unroll]
                for (int i = 0; i < 4; i++)
                {
                    sum += amplitude * Noise(p);
                    p = p * 2.03 + 11.7;
                    amplitude *= 0.5;
                }
                return sum / 0.9375;
            }

            // Zones, belts and a few accent bands, chosen by a hash of the index.
            float3 BandColor(float index)
            {
                float pick = Hash(float3(index, 3.7, 1.3));
                float3 color = (fmod(abs(index), 2.0) < 1.0) ? _ZoneColor.rgb : _BeltColor.rgb;
                color = pick > 0.82 ? _AccentColor.rgb : color;
                return color * (0.88 + 0.24 * Hash(float3(index, 9.1, 4.2)));
            }

            float4 Fragment(v2f_img input) : SV_Target
            {
                float latitude = (input.uv.y - 0.5) * UNITY_PI;
                float longitude = (input.uv.x - 0.5) * 2.0 * UNITY_PI + _Surface.y;
                longitude = atan2(sin(longitude), cos(longitude));
                float2 around = float2(cos(longitude), sin(longitude)) * cos(latitude);

                // Noise space: around the axis at a low frequency, along the latitude at a high one. The zonal winds
                // stretch the clouds along the bands.
                float3 flow = float3(around.x * 2.2, latitude * 9.0, around.y * 2.2);
                float warp = Fbm(flow + float3(0.0, 0.0, 3.1));
                float turbulence = (Fbm(flow * 1.7 + warp * 1.5) - 0.5) * _Pattern.y;

                // Storm oval with a swirl that bends the bands around it.
                float2 storm = float2((longitude - 0.55) * cos(latitude) * 1.6, (latitude + 0.36) * 4.2);
                float stormDistance = length(storm);
                float stormMask = (1.0 - smoothstep(0.35, 1.0, stormDistance)) * _Pattern.w;
                turbulence += stormMask * 0.35 * sin(atan2(storm.y, storm.x) * 2.0 + stormDistance * 6.0);

                float band = latitude / UNITY_PI * _Pattern.x + turbulence * 2.0;
                float index = floor(band);
                float3 color = lerp(BandColor(index), BandColor(index + 1.0), smoothstep(0.32, 0.68, frac(band)));

                float streaks = Fbm(float3(around.x * 6.0, latitude * 60.0, around.y * 6.0) + warp * 2.0);
                color *= 1.0 + (streaks - 0.5) * _Pattern.z;

                float3 stormColor = lerp(_ZoneColor.rgb, _BeltColor.rgb, 0.35) * float3(1.08, 0.92, 0.85);
                color = lerp(color, stormColor, saturate(1.0 - smoothstep(0.2, 0.75, stormDistance)) * _Pattern.w);

                float polar = smoothstep(0.82, 0.97, abs(sin(latitude)) + turbulence * 0.1);
                return float4(lerp(color, _PolarColor.rgb, polar) * _Surface.x, 1.0);
            }
            ENDHLSL
        }
    }

    Fallback Off
}
