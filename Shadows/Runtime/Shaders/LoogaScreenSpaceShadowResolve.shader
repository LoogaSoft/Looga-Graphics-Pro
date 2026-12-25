Shader "Hidden/LoogaSoft/Shadows/VirtualShadowResolve"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "IgnoreProjector" = "True" }

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"
        #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/DynamicScalingClamping.hlsl"
        #define LOOGA_PENUMBRA_TEXTURE _BlitTexture
        #define LOOGA_PENUMBRA_TEXEL_SIZE _BlitTexture_TexelSize
        #include "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Shaders/LoogaScreenSpaceShadowFilter.hlsl"

        LoogaShadowEvaluation LoogaEvaluateScreen(float2 uv, out float3 positionWS, out float3 normalWS, out float deviceDepth)
        {
            deviceDepth = SampleLoogaShadowDepth(uv);
            float3 positionRWS = LoogaReconstructRelativePosition(uv, deviceDepth);
            positionWS = LoogaShadowReceiverPosition(uv, positionRWS);
            float3 positionDerivativeX = LoogaPositionDerivative(
                uv, positionRWS, float2(_LoogaShadowDepthTexture_TexelSize.x, 0.0));
            float3 positionDerivativeY = LoogaPositionDerivative(
                uv, positionRWS, float2(0.0, _LoogaShadowDepthTexture_TexelSize.y));
            normalWS = LoogaResolveSurfaceNormal(uv, positionRWS);
            float3 biasNormalWS = LoogaNormalFromPositionDerivatives(
                positionWS,
                positionDerivativeX,
                positionDerivativeY);
            // Material normal maps must not tilt the shadow receiver plane.
            // Project onto the geometric normal reconstructed from depth so
            // surface detail cannot punch light leaks through a solid shadow.
            positionDerivativeX -=
                biasNormalWS * dot(biasNormalWS, positionDerivativeX);
            positionDerivativeY -=
                biasNormalWS * dot(biasNormalWS, positionDerivativeY);
            if (LoogaIsSky(deviceDepth))
            {
                LoogaShadowEvaluation lit = (LoogaShadowEvaluation)0;
                lit.visibility = 1.0;
                lit.rawVisibility = 1.0;
                lit.clipmap = -1.0;
                return lit;
            }

            return LoogaEvaluateShadow(
                positionWS,
                biasNormalWS,
                positionDerivativeX,
                positionDerivativeY);
        }

        half4 FragResolve(Varyings input) : SV_Target
        {
            float3 positionWS;
            float3 normalWS;
            float deviceDepth;
            LoogaShadowEvaluation shadow = LoogaEvaluateScreen(input.texcoord, positionWS, normalWS, deviceDepth);
            // The eye depth lets the full-resolution refilter upsample the penumbra across silhouettes.
            return half4(shadow.visibility, shadow.penumbra, LinearEyeDepth(deviceDepth, _ZBufferParams), 1.0);
        }

        half4 FragRefilter(Varyings input) : SV_Target
        {
            return half4(LoogaRefilterPixel(input.texcoord, LoogaTilePhase((uint2)input.positionCS.xy), 16.0), 1.0);
        }

        // Short rays through the shadow depth, as Unreal's shadow map ray tracing: each ray goes from the receiver to a point of
        // the sun disk. The way to the light is cut into slabs that grow with the distance, and the ray reads the depth of one texel
        // in each slab. A caster blocks the ray when it lies in that slab, so each caster gets the penumbra of its own height: no
        // mean blocker distance is needed. A few rays for each pixel are noisy: the denoise and the temporal antialiasing average them.
        // x: the rays of a pixel, y: the slabs of a ray, z: the depth below the first caster that counts as solid, as a share of its
        // distance, w: the frame number, or -1 for the same noise in every frame.
        float4 _LoogaShadowRays;
        // x: the end of the first slab in texels of penumbra, y: the distance of the last slab in meters, z: the kernel share of a
        // level above which a slab reads the next level, w: the filter width in texels.
        float4 _LoogaShadowRayLimits;

        // A value in [0, 1) for each pixel, frame and dimension: blue noise over the screen, and over the frames the additive
        // sequence of M. Roberts for five dimensions. One step for all dimensions would move them together: the frames would then
        // fill the disk badly, and their mean would flicker.
        float LoogaRayNoise(uint2 pixel, uint dimension)
        {
            uint2 offset = uint2(dimension * 37u + (dimension >> 2) * 11u, dimension * 17u + (dimension >> 3) * 29u);
            float noise = _LoogaBlueNoiseAvailable > 0.5
                ? LOAD_TEXTURE2D_LOD(_LoogaBlueNoiseTexture, (pixel + offset) & 63u, 0).a
                : LoogaHashNoise((int2)(pixel + offset * 64u));
            float frame = _LoogaShadowRays.w >= 0.0 ? fmod(_LoogaShadowRays.w, 1024.0) : 0.0;
            static const float steps[6] = { 0.8812714, 0.7766393, 0.6844301, 0.6031687, 0.5315553, 0.4684445 };
            return frac(noise + frame * steps[dimension % 6u] + dimension * 0.7548777);
        }

        // 1 when the ray reaches the light. blockerDistance: the distance of the caster in meters.
        float LoogaTraceShadowRay(
            float3 positionWS,
            int level,
            float2 depthGradient,
            float bias,
            float3 rightWS,
            float3 upWS,
            float2 disk,
            float2 filterOffset,
            float slabNoise,
            float sourceSlope,
            out float blockerDistance)
        {
            blockerDistance = 0.0;
            float range = max(_LoogaShadowBiasData.z, 0.00001);
            int slabs = (int)_LoogaShadowRays.y;
            float worldTexel = _LoogaClipmapRadii[level].y;
            // In the first slab the ray stays inside about one texel.
            float first = max(_LoogaShadowRayLimits.x * worldTexel / max(sourceSlope, 0.000001), bias * 2.0);
            float growth = pow(max(_LoogaShadowRayLimits.y / first, 1.01), 1.0 / max(slabs - 1, 1));
            float3 sideWS = (rightWS * disk.x + upWS * disk.y) * sourceSlope;
            float3 rayWS = _LoogaShadowLightDirection.xyz + sideWS;
            float2 filterUv = filterOffset * _LoogaVirtualShadowAtlasSize.y;
            // The filter offset moves the sample over the receiver plane.
            float planeOffset = dot(depthGradient, filterUv);
            float low = bias;
            float high = first;
            float visibility = 1.0;
            // The caster over the receiver itself, or 0.
            float own = 0.0;
            [loop]
            for (int slab = 0; slab < slabs && visibility > 0.5; slab++)
            {
                // The place of the ray in this slab. The first slab reads the texel of the receiver.
                float along = slab == 0 ? 0.0 : low * pow(growth, slabNoise);
                float offset = along * sourceSlope;
                int sampleLevel = level;
                [loop]
                for (int step = 0; step < LOOGA_SHADOW_LEVEL_CAPACITY; step++)
                {
                    if (sampleLevel + 1 >= _LoogaClipmapCount ||
                        offset <= LoogaFilterRadius(sampleLevel) * _LoogaShadowRayLimits.z)
                        break;
                    sampleLevel++;
                }
                float4 coordinate = LoogaGetShadowCoordinate(positionWS + rayWS * along, sampleLevel);
                float2 uv = coordinate.xy + filterUv;
                float2 localUv = LoogaAtlasToLocalUv(uv, sampleLevel);
                float guard = _LoogaVirtualShadowAtlasSize.w * 1.5;
                if (all(localUv >= guard) && all(localUv <= 1.0 - guard))
                {
                    float stored = LoogaSampleRawDepth(uv, sampleLevel);
                    float receiver = coordinate.z + (slab == 0 ? planeOffset : 0.0);
                #if UNITY_REVERSED_Z
                    float height = along + (stored - receiver) * range;
                #else
                    float height = along + (receiver - stored) * range;
                #endif
                    // A caster above the last slab blocks too. Below the first caster the map is blind: casters hide there.
                    float top = slab + 1 >= slabs ? 1e20 : high * (1.0 + _LoogaShadowRays.z);
                    if (slab == 0) own = height;
                    // In the slab of the caster over the receiver, any cover counts: that caster goes on under the higher one.
                    if (own > low && own <= high) top = 1e20;
                    // The fixed filter takes the casters of the first slab (FragTraceRays).
                    if (slab > 0 && height > low && height <= top)
                    {
                        visibility = 0.0;
                        blockerDistance = height;
                    }
                }
                low = high;
                high *= growth;
            }

            return visibility;
        }

        half4 FragTraceRays(Varyings input) : SV_Target
        {
            float2 uv = input.texcoord;
            float deviceDepth = SampleLoogaShadowDepth(uv);
            if (LoogaIsSky(deviceDepth))
                return half4(1.0, 0.0, 0.0, 1.0);

            float3 positionRWS = LoogaReconstructRelativePosition(uv, deviceDepth);
            float3 positionWS = LoogaShadowReceiverPosition(uv, positionRWS);
            int level = LoogaFindClipmap(positionWS);
            if (level < 0)
                return half4(1.0, 0.0, 0.0, 1.0);

            float3 positionDerivativeX = LoogaPositionDerivative(
                uv, positionRWS, float2(_LoogaShadowDepthTexture_TexelSize.x, 0.0));
            float3 positionDerivativeY = LoogaPositionDerivative(
                uv, positionRWS, float2(0.0, _LoogaShadowDepthTexture_TexelSize.y));
            uint2 pixel = (uint2)input.positionCS.xy;
            // The handoff to the next level: a share of the pixels takes it, in turn over the frames.
            float edgeBlend = LoogaClipmapEdgeBlend(LoogaGetShadowCoordinate(positionWS, level), level, 0.0);
            if (edgeBlend > LoogaRayNoise(pixel, 5u))
                level = min(level + 1, _LoogaClipmapCount - 1);

            float2 depthGradient = LoogaReceiverDepthGradient(positionDerivativeX, positionDerivativeY, level);
            float worldTexel = _LoogaClipmapRadii[level].y;
            // As the other filters: a larger bias for the slope loses the contact shadows.
            float bias = max(_LoogaShadowBiasData.x, worldTexel * 0.0625);
            float3 rightWS = normalize(_LoogaWorldToShadow[level][0].xyz);
            float3 upWS = normalize(_LoogaWorldToShadow[level][1].xyz);
            float sourceSlope = tan(radians(_LoogaSoftShadowData.x) * 0.5) * _LoogaSoftShadowData.y;
            int rays = clamp((int)_LoogaShadowRays.x, 1, 16);
            float turn = LoogaRayNoise(pixel, 0u) * (2.0 * LOOGA_PI);
            float ring = LoogaRayNoise(pixel, 1u);
            float2 filterNoise = float2(LoogaRayNoise(pixel, 2u), LoogaRayNoise(pixel, 3u));
            float slabNoise = LoogaRayNoise(pixel, 4u);
            float visibility = 0.0;
            float penumbra = 0.0;
            [loop]
            for (int ray = 0; ray < rays; ray++)
            {
                // The rays of a pixel spread evenly over the disk, the texel and the slabs.
                float radius = sqrt((ray + ring) / rays);
                float2 disk;
                sincos(turn + ray * LOOGA_GOLDEN_ANGLE, disk.y, disk.x);
                float2 filterOffset =
                    (frac(filterNoise + ray * float2(0.7548777, 0.5698403)) - 0.5) * _LoogaShadowRayLimits.w;
                float blockerDistance;
                visibility += LoogaTraceShadowRay(positionWS, level, depthGradient, bias, rightWS, upWS, disk * radius,
                    filterOffset, frac(slabNoise + ray * 0.6180340), sourceSlope, blockerDistance);
                penumbra = max(penumbra, min(blockerDistance * sourceSlope, _LoogaSoftShadowData.z));
            }
            visibility /= rays;

            // The casters of the first slab have a penumbra below a texel: the texel tent filters them without noise. The share
            // of the tent that they cover is the difference of two comparisons, at the bottom and at the top of the slab.
            float first = max(_LoogaShadowRayLimits.x * worldTexel / max(sourceSlope, 0.000001), bias * 2.0);
            float4 coordinate = LoogaGetShadowCoordinate(positionWS, level);
            float open = LoogaFilterTexelTent(coordinate, bias, level);
            [branch]
            if (open < 1.0)
                visibility *= saturate(1.0 - (LoogaFilterTexelTent(coordinate, first, level) - open));

            float distanceFade = smoothstep(_LoogaShadowDistanceData.y, _LoogaShadowDistanceData.x, length(positionRWS));
            distanceFade = max(distanceFade, LoogaOuterEdgeFade(positionWS, level));
            return half4(lerp(visibility, 1.0, distanceFade), penumbra, LinearEyeDepth(deviceDepth, _ZBufferParams), 1.0);
        }

        // Half resolution resolve: visibility and penumbra of a full resolution pixel from the four nearest texels.
        // B of each texel holds the eye depth that its refilter used. Depth weights keep silhouettes from taking
        // the other surface's shadow. Falls back to the nearest-depth texel when every texel lies on another surface.
        half4 FragUpsampleVisibility(Varyings input) : SV_Target
        {
            float2 uv = input.texcoord;
            float deviceDepth = SampleLoogaShadowDepth(uv);
            if (LoogaIsSky(deviceDepth))
                return half4(1.0, 0.0, 0.0, 1.0);

            float eyeDepth = LinearEyeDepth(deviceDepth, _ZBufferParams);
            float2 sourceSize = _BlitTexture_TexelSize.zw;
            float2 sourcePosition = uv * sourceSize - 0.5;
            int2 basePixel = (int2)floor(sourcePosition);
            float2 fraction = sourcePosition - basePixel;
            float depthTolerance = max(eyeDepth * 0.01, 0.01);
            float2 shadowSum = 0.0;
            float weightSum = 0.0;
            float nearestDepthDifference = 1e20;
            float2 nearestShadow = float2(1.0, 0.0);
            [unroll]
            for (int tap = 0; tap < 4; tap++)
            {
                int2 offset = int2(tap & 1, tap >> 1);
                int2 pixel = clamp(basePixel + offset, int2(0, 0), (int2)sourceSize - 1);
                float3 sampleData = LOAD_TEXTURE2D_X(_BlitTexture, pixel).rgb;
                float bilinearWeight =
                    (offset.x == 0 ? 1.0 - fraction.x : fraction.x) *
                    (offset.y == 0 ? 1.0 - fraction.y : fraction.y);
                float depthDifference = abs(sampleData.b - eyeDepth);
                float depthWeight = 1.0 - smoothstep(depthTolerance, depthTolerance * 3.0, depthDifference);
                shadowSum += sampleData.rg * bilinearWeight * depthWeight;
                weightSum += bilinearWeight * depthWeight;
                if (depthDifference < nearestDepthDifference)
                {
                    nearestDepthDifference = depthDifference;
                    nearestShadow = sampleData.rg;
                }
            }

            float2 shadow = weightSum > 0.0001 ? shadowSum / weightSum : nearestShadow;
            return half4(shadow, 0.0, 1.0);
        }

        half4 FragDenoise(Varyings input) : SV_Target
        {
            float2 centerUv = input.texcoord;
            float centerDeviceDepth = SampleLoogaShadowDepth(centerUv);
            // B carries the blocker search's eye depth through the denoise passes.
            float3 centerData = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_PointClamp, centerUv).rgb;
            float2 centerShadow = centerData.rg;
            if (LoogaIsSky(centerDeviceDepth))
                return half4(centerData, 1.0);

            float2 direction = _LoogaDenoiseDirection.xy * _BlitTexture_TexelSize.xy;
            float2 sampleShadows[5];
            float highestPenumbra = centerShadow.y;
            bool uniformShadow = true;
            [unroll]
            for (int tap = 0; tap < 5; tap++)
            {
                sampleShadows[tap] = tap == 2 ? centerShadow : SAMPLE_TEXTURE2D_X(
                    _BlitTexture,
                    sampler_PointClamp,
                    saturate(centerUv + direction * (tap - 2))).rg;
                highestPenumbra = max(highestPenumbra, sampleShadows[tap].y);
                uniformShadow = uniformShadow && all(sampleShadows[tap] == centerShadow);
            }

            // Equal samples give the center again: most pixels are fully lit or far from a penumbra.
            [branch]
            if (uniformShadow)
                return half4(centerData, 1.0);

            // The denoise uses only position differences, so all its positions are relative to the camera.
            float3 centerPosition = LoogaReconstructRelativePosition(centerUv, centerDeviceDepth);
            // Reconstruct the pixel footprint at the center depth. Screen-space
            // derivatives span both surfaces at silhouettes and would otherwise
            // relax the bilateral depth rejection exactly where it must be strict.
            // The footprint is one pixel of the filtered texture, which may be half resolution.
            float3 footprintPositionX = LoogaReconstructRelativePosition(
                saturate(centerUv + float2(_BlitTexture_TexelSize.x, 0.0)),
                centerDeviceDepth);
            float3 footprintPositionY = LoogaReconstructRelativePosition(
                saturate(centerUv + float2(0.0, _BlitTexture_TexelSize.y)),
                centerDeviceDepth);
            float receiverFootprint = max(
                length(footprintPositionX - centerPosition),
                length(footprintPositionY - centerPosition));
            // A penumbra below the footprint has no denoise strength.
            [branch]
            if (highestPenumbra <= receiverFootprint * 1.5)
                return half4(centerData, 1.0);

            float3 centerNormal = LoogaResolveSurfaceNormal(
                centerUv,
                centerPosition);
            float denoiseStridePixels = max(
                abs(_LoogaDenoiseDirection.x) +
                abs(_LoogaDenoiseDirection.y),
                1.0);
            float visibility = 0.0;
            float penumbra = 0.0;
            float maximumPenumbra = centerShadow.y;
            float totalWeight = 0.0;

            [unroll]
            for (int sampleIndex = -2; sampleIndex <= 2; sampleIndex++)
            {
                float sampleOffset = sampleIndex;
                float2 sampleUv = saturate(
                    centerUv + direction * sampleOffset);
                float sampleDeviceDepth = SampleLoogaShadowDepth(sampleUv);
                if (LoogaIsSky(sampleDeviceDepth))
                    continue;

                float3 samplePosition = LoogaReconstructRelativePosition(sampleUv, sampleDeviceDepth);
                float3 sampleNormal = LoogaResolveSurfaceNormal(
                    sampleUv,
                    samplePosition);
                float planeDistance = abs(dot(samplePosition - centerPosition, centerNormal));
                float pixelDistance = abs(sampleOffset) * denoiseStridePixels;
                float planeTolerance = max(
                    0.002,
                    receiverFootprint * (1.5 + pixelDistance));
                float planeWeight = 1.0 - smoothstep(
                    planeTolerance,
                    planeTolerance * 3.0,
                    planeDistance);
                float normalWeight = smoothstep(
                    0.5,
                    0.95,
                    dot(centerNormal, sampleNormal));
                // The tile mean: the two outer samples have the same place in the 4 x 4 tile and take half a weight each.
                float spatialWeight = _LoogaDenoiseDirection.z > 0.5
                    ? (abs(sampleIndex) == 2 ? 0.5 : 1.0)
                    : exp2(-0.5 * sampleIndex * sampleIndex);
                float sampleWeight = spatialWeight * planeWeight * normalWeight;
                float2 sampleShadow = sampleShadows[sampleIndex + 2];
                maximumPenumbra = max(maximumPenumbra, sampleShadow.y);
                visibility += sampleShadow.x * sampleWeight;
                penumbra += sampleShadow.y * sampleWeight;
                totalWeight += sampleWeight;
            }

            float denoiseStrength = smoothstep(
                receiverFootprint * 1.5,
                receiverFootprint * 6.0,
                maximumPenumbra);
            float inverseWeight = rcp(max(totalWeight, 0.0001));
            float resolvedVisibility = lerp(
                centerShadow.x,
                visibility * inverseWeight,
                denoiseStrength);
            float resolvedPenumbra = lerp(
                centerShadow.y,
                penumbra * inverseWeight,
                denoiseStrength);
            return half4(
                resolvedVisibility,
                resolvedPenumbra,
                centerData.b,
                1.0);
        }

        half4 FragDebugFinal(Varyings input) : SV_Target
        {
            float visibility = SAMPLE_TEXTURE2D_X(
                _BlitTexture,
                sampler_PointClamp,
                input.texcoord).r;
            return half4(visibility.xxx, 1.0);
        }

        half4 FragDebugRaw(Varyings input) : SV_Target
        {
            float visibility = SAMPLE_TEXTURE2D_X(
                _BlitTexture,
                sampler_PointClamp,
                input.texcoord).r;
            return half4(visibility.xxx, 1.0);
        }

        half4 FragDebugPenumbra(Varyings input) : SV_Target
        {
            float2 shadow = SAMPLE_TEXTURE2D_X(
                _BlitTexture,
                sampler_PointClamp,
                input.texcoord).rg;
            float value = saturate(
                log2(1.0 + shadow.y * 64.0 / max(_LoogaSoftShadowData.z, 0.0001)) /
                6.0);
            float3 color = lerp(
                float3(0.02, 0.03, 0.08),
                float3(1.0, 0.18, 0.0),
                value);
            return half4(color, 1.0);
        }

        half4 FragDebugClipmaps(Varyings input) : SV_Target
        {
            float3 positionWS;
            float3 normalWS;
            float deviceDepth;
            deviceDepth = SampleLoogaShadowDepth(input.texcoord);
            if (LoogaIsSky(deviceDepth))
                return half4(0.0, 0.0, 0.0, 1.0);

            positionWS = LoogaReconstructWorldPosition(input.texcoord, deviceDepth);
            int level = LoogaFindClipmap(positionWS);
            const half3 colors[4] = {
                half3(0.20, 0.80, 1.00),
                half3(0.25, 1.00, 0.35),
                half3(1.00, 0.75, 0.20),
                half3(1.00, 0.25, 0.45)
            };
            if (level < 0)
                return half4(0.0, 0.0, 0.0, 1.0);

            float2 localUv = LoogaAtlasToLocalUv(
                LoogaGetShadowCoordinate(positionWS, level).xy,
                level);
            float2 centeredUv = abs(localUv * 2.0 - 1.0);
            float edgeProximity = saturate(max(centeredUv.x, centeredUv.y));
            float contour = 0.5 + 0.5 * cos(
                edgeProximity * 16.0 * LOOGA_PI);
            float pattern = lerp(0.25, 1.0, edgeProximity);
            pattern *= lerp(0.7, 1.0, contour);
            // More than 4 levels repeat the colours, darker from the fifth level on.
            float3 color = colors[level & 3] * pattern * (level < 4 ? 1.0 : 0.6);
            return half4(color, 1.0);
        }

        half4 FragDebugTexels(Varyings input) : SV_Target
        {
            float deviceDepth = SampleLoogaShadowDepth(input.texcoord);
            if (LoogaIsSky(deviceDepth))
                return half4(0.0, 0.0, 0.0, 1.0);

            float3 positionWS = LoogaReconstructWorldPosition(input.texcoord, deviceDepth);
            int level = LoogaFindClipmap(positionWS);
            if (level < 0)
                return half4(0.0, 0.0, 0.0, 1.0);

            float2 localUv = LoogaAtlasToLocalUv(
                LoogaGetShadowCoordinate(positionWS, level).xy,
                level);
            float2 texel = localUv * _LoogaVirtualShadowAtlasSize.z;
            float footprint = max(length(ddx(texel)), length(ddy(texel)));
            float gridStep = clamp(
                exp2(ceil(log2(max(footprint * 4.0, 1.0)))),
                1.0,
                64.0);
            float2 gridUv = texel / gridStep;
            float2 edge = min(frac(gridUv), 1.0 - frac(gridUv));
            float2 width = max(fwidth(gridUv) * 1.25, 0.0001);
            float gridLine = 1.0 - min(
                smoothstep(0.0, width.x, edge.x),
                smoothstep(0.0, width.y, edge.y));
            float footprintValue = saturate(log2(max(footprint, 1.0)) / 6.0);
            float3 baseColor = lerp(
                float3(0.04, 0.12, 0.20),
                float3(0.65, 0.12, 0.05),
                footprintValue);
            float coordinatePattern = 0.55 + 0.45 * (
                0.5 + 0.5 * cos(
                    (localUv.x + localUv.y) *
                    32.0 *
                    LOOGA_PI));
            baseColor *= coordinatePattern;
            return half4(lerp(baseColor, 1.0.xxx, gridLine), 1.0);
        }

        half4 FragDebugDepth(Varyings input) : SV_Target
        {
            float deviceDepth = SampleLoogaShadowDepth(input.texcoord);
            if (LoogaIsSky(deviceDepth))
                return half4(0.0, 0.0, 0.0, 1.0);

            float eyeDepth = LinearEyeDepth(deviceDepth, _ZBufferParams);
            float value = saturate(
                log2(1.0 + eyeDepth) /
                log2(1.0 + max(_LoogaShadowDistanceData.x, 1.0)));
            return half4(value.xxx, 1.0);
        }

        half4 FragDebugNormals(Varyings input) : SV_Target
        {
            float deviceDepth = SampleLoogaShadowDepth(input.texcoord);
            if (LoogaIsSky(deviceDepth))
                return half4(0.0, 0.0, 0.0, 1.0);

            float3 positionRWS = LoogaReconstructRelativePosition(
                input.texcoord,
                deviceDepth);
            float3 normalWS = LoogaResolveSurfaceNormal(
                input.texcoord,
                positionRWS);
            return half4(normalWS * 0.5 + 0.5, 1.0);
        }

        ENDHLSL

        Pass
        {
            Name "Resolve"
            ZTest Always ZWrite Off Cull Off Blend Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment FragResolve
            #pragma shader_feature_local_fragment _ _LOOGA_PAGE_CHECK
            #pragma multi_compile_local_fragment _ _LOOGA_SHADOW_PAGES _LOOGA_SHADOW_PAGES_PROPAGATED
            ENDHLSL
        }

        Pass
        {
            Name "Debug Final Visibility"
            ZTest Always ZWrite Off Cull Off Blend Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment FragDebugFinal
            ENDHLSL
        }

        Pass
        {
            Name "Debug Raw Visibility"
            ZTest Always ZWrite Off Cull Off Blend Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment FragDebugRaw
            ENDHLSL
        }

        Pass
        {
            Name "Debug Penumbra"
            ZTest Always ZWrite Off Cull Off Blend Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment FragDebugPenumbra
            ENDHLSL
        }

        Pass
        {
            Name "Debug Clipmap Levels"
            ZTest Always ZWrite Off Cull Off Blend Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment FragDebugClipmaps
            ENDHLSL
        }

        Pass
        {
            Name "Debug Virtual Texels"
            ZTest Always ZWrite Off Cull Off Blend Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment FragDebugTexels
            ENDHLSL
        }

        Pass
        {
            Name "Debug Linear Depth"
            ZTest Always ZWrite Off Cull Off Blend Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment FragDebugDepth
            ENDHLSL
        }

        Pass
        {
            Name "Debug World Normals"
            ZTest Always ZWrite Off Cull Off Blend Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment FragDebugNormals
            ENDHLSL
        }

        Pass
        {
            Name "Denoise Visibility"
            ZTest Always ZWrite Off Cull Off Blend Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment FragDenoise
            ENDHLSL
        }

        Pass
        {
            Name "Filter Denoised Blockers"
            ZTest Always ZWrite Off Cull Off Blend Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment FragRefilter
            #pragma shader_feature_local_fragment _ _LOOGA_PAGE_CHECK
            #pragma multi_compile_local_fragment _ _LOOGA_SHADOW_PAGES _LOOGA_SHADOW_PAGES_PROPAGATED
            ENDHLSL
        }

        Pass
        {
            Name "Upsample Visibility"
            ZTest Always ZWrite Off Cull Off Blend Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment FragUpsampleVisibility
            ENDHLSL
        }

        Pass
        {
            Name "Trace Rays"
            ZTest Always ZWrite Off Cull Off Blend Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment FragTraceRays
            #pragma multi_compile_local_fragment _ _LOOGA_SHADOW_PAGES _LOOGA_SHADOW_PAGES_PROPAGATED
            ENDHLSL
        }

    }

    Fallback Off
}
