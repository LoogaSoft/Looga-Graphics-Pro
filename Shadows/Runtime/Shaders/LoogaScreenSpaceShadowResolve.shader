Shader "Hidden/LoogaSoft/Shadows/VirtualShadowResolve"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "IgnoreProjector" = "True" }

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"
        #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/DynamicScalingClamping.hlsl"
        TEXTURE2D_X_FLOAT(_LoogaShadowDepthTexture);
        float4 _LoogaShadowDepthTexture_TexelSize;

        float SampleLoogaShadowDepth(float2 uv)
        {
            uv = ClampAndScaleUVForBilinear(UnityStereoTransformScreenSpaceTex(uv), _LoogaShadowDepthTexture_TexelSize.xy);
            return SAMPLE_TEXTURE2D_X(_LoogaShadowDepthTexture, sampler_PointClamp, uv).r;
        }
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareNormalsTexture.hlsl"

        TEXTURE2D_SHADOW(_LoogaVirtualShadowAtlas);
        SAMPLER_CMP(sampler_LoogaVirtualShadowAtlas);
        // Either an R16 copy of the atlas or, where raw shadow-depth sampling is supported, the atlas itself,
        // whose own sampler compares depths. Always read it through a plain point sampler.
        TEXTURE2D(_LoogaVirtualShadowDepthAtlas);
        TEXTURE2D(_LoogaBlueNoiseTexture);
        TEXTURE2D_X(_LoogaDebugFinalTexture);
        TEXTURE2D_X(_LoogaDebugRawTexture);

        float4 _LoogaShadowLightDirection;
        float4 _LoogaShadowSampleCounts;
        float4 _LoogaShadowBiasData;
        float4 _LoogaShadowDistanceData;
        float4 _LoogaDenoiseDirection;
        float _LoogaBlueNoiseAvailable;
        int _LoogaNormalsSource;
        int _LoogaNormalsOctEncoded;

        #include "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Shaders/LoogaShadowClipmapLevels.hlsl"
        #include "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Shaders/LoogaShadowPages.hlsl"

        float4 _LoogaClipmapCenters[LOOGA_SHADOW_LEVEL_CAPACITY];

        #define LOOGA_MAX_BLOCKER_SAMPLES 16
        #define LOOGA_MAX_FILTER_SAMPLES 48
        #define LOOGA_FIRST_FILTER_TAPS 8
        #define LOOGA_FIRST_FILTER_TAPS_SHIFT 3
        #define LOOGA_MIN_FILTER_TEXELS 1.0
        #define LOOGA_GOLDEN_ANGLE 2.39996323
        #define LOOGA_PI 3.14159265

        struct LoogaShadowEvaluation
        {
            float visibility;
            float rawVisibility;
            float penumbra;
            float clipmap;
        };

        bool LoogaIsSky(float deviceDepth)
        {
        #if UNITY_REVERSED_Z
            return deviceDepth <= 0.000001;
        #else
            return deviceDepth >= 0.999999;
        #endif
        }

        // The position relative to the camera. It skips the camera translation, so it keeps full precision far
        // from the world origin. There the world position steps by about half a millimeter, as much as one pixel
        // near the camera covers. Take position differences and derivatives from this position.
        float3 LoogaReconstructRelativePosition(float2 uv, float deviceDepth)
        {
            float4 positionVS = mul(UNITY_MATRIX_I_P, ComputeClipSpacePosition(uv, deviceDepth));
            return mul((float3x3)UNITY_MATRIX_I_V, positionVS.xyz / positionVS.w);
        }

        float3 LoogaReconstructWorldPosition(float2 uv, float deviceDepth)
        {
            return LoogaReconstructRelativePosition(uv, deviceDepth) + _WorldSpaceCameraPos;
        }

        // Returns the change of the receiver position across one depth texel along texelOffset. It uses the
        // nearer of the two neighbours, so the result stays on one surface at silhouettes. Unlike ddx and ddy,
        // it does not depend on how the 2x2 pixel quads fall on the screen. On grass, quad derivatives changed
        // with each camera move and made the receiver plane, and so the penumbra, flicker.
        float3 LoogaPositionDerivative(float2 uv, float3 positionRWS, float2 texelOffset)
        {
            float2 forwardUv = uv + texelOffset;
            float2 backwardUv = uv - texelOffset;
            float3 forward =
                LoogaReconstructRelativePosition(forwardUv, SampleLoogaShadowDepth(forwardUv)) - positionRWS;
            float3 backward =
                positionRWS - LoogaReconstructRelativePosition(backwardUv, SampleLoogaShadowDepth(backwardUv));
            return dot(forward, forward) < dot(backward, backward) ? forward : backward;
        }

        float3 LoogaNormalFromPositionDerivatives(
            float3 positionWS,
            float3 positionDerivativeX,
            float3 positionDerivativeY)
        {
            float3 normalWS = cross(positionDerivativeX, positionDerivativeY);
            float normalLengthSquared = dot(normalWS, normalWS);
            // Relative to the pixel footprint, so near receivers with
            // millimetre-sized pixels are not mistaken for degenerate ones.
            float footprintSquared =
                dot(positionDerivativeX, positionDerivativeX) *
                dot(positionDerivativeY, positionDerivativeY);
            if (normalLengthSquared <= footprintSquared * 0.00000001)
                return float3(0.0, 1.0, 0.0);

            normalWS *= rsqrt(normalLengthSquared);
            float3 viewDirectionWS = normalize(_WorldSpaceCameraPos - positionWS);
            return dot(normalWS, viewDirectionWS) < 0.0
                ? -normalWS
                : normalWS;
        }

        float3 LoogaReconstructNormalFromDepth(float3 positionRWS)
        {
            return LoogaNormalFromPositionDerivatives(
                positionRWS + _WorldSpaceCameraPos,
                ddx(positionRWS),
                ddy(positionRWS));
        }

        // positionRWS is the position relative to the camera (LoogaReconstructRelativePosition).
        float3 LoogaResolveSurfaceNormal(float2 uv, float3 positionRWS)
        {
            if (_LoogaNormalsSource == 1)
                return LoogaReconstructNormalFromDepth(positionRWS);

            float2 normalUv = ClampAndScaleUVForBilinear(
                UnityStereoTransformScreenSpaceTex(uv),
                _CameraNormalsTexture_TexelSize.xy);
            float3 normalWS = SAMPLE_TEXTURE2D_X(
                _CameraNormalsTexture,
                sampler_PointClamp,
                normalUv).xyz;
            if (_LoogaNormalsOctEncoded != 0)
            {
                float2 remappedOctNormalWS = Unpack888ToFloat2(normalWS);
                float2 octNormalWS = remappedOctNormalWS * 2.0 - 1.0;
                normalWS = UnpackNormalOctQuadEncode(octNormalWS);
            }
            return normalize(normalWS);
        }

        float2 LoogaClampToTile(float2 atlasUv, int level)
        {
            float guard = _LoogaVirtualShadowAtlasSize.y * 1.5;
            float2 tileMin = LoogaTileOrigin(level) + guard;
            float2 tileMax = LoogaTileOrigin(level) + 0.5 - guard;
            return clamp(atlasUv, tileMin, tileMax);
        }

        // The page check reads a reference taller than the atlas when there are more than 4 levels (2 level tiles per
        // row): its UV y scales. 0 (not set) counts as 1.
        float _LoogaAtlasUvScaleY;

        float2 LoogaAtlasSampleUv(float2 uv)
        {
            return float2(uv.x, uv.y * (_LoogaAtlasUvScaleY > 0.0 ? _LoogaAtlasUvScaleY : 1.0));
        }

        float LoogaSampleComparisonDepth(
            float2 uv,
            float comparisonDepth,
            int level)
        {
        #if defined(_LOOGA_PAGE_CHECK)
            // Coverage check of the page marking: a tap on an unmarked page returns a wrong value on purpose.
            if (!LoogaIsBilinearTapMarked(uv))
                return LoogaPageCheckShadowsUnmarked() ? 0.0 : 1.0;
        #endif
        #if defined(_LOOGA_SHADOW_PAGES)
            return LoogaSamplePagedComparison(uv, comparisonDepth, level);
        #endif
            return SAMPLE_TEXTURE2D_SHADOW(
                _LoogaVirtualShadowAtlas,
                sampler_LoogaVirtualShadowAtlas,
                float3(LoogaAtlasSampleUv(uv), comparisonDepth));
        }

        // The receiver depth, moved toward the light by the bias.
        float LoogaGetComparisonDepth(float receiverDepth, float receiverBiasWorld)
        {
            float normalizedBias =
                receiverBiasWorld / max(_LoogaShadowBiasData.z, 0.00001);
        #if UNITY_REVERSED_Z
            return receiverDepth + normalizedBias;
        #else
            return receiverDepth - normalizedBias;
        #endif
        }

        float LoogaSampleComparison(
            float2 uv,
            float receiverDepth,
            float receiverBiasWorld,
            int level)
        {
            return LoogaSampleComparisonDepth(
                uv,
                LoogaGetComparisonDepth(receiverDepth, receiverBiasWorld),
                level);
        }

        float LoogaSampleRawDepth(float2 uv, int level)
        {
        #if defined(_LOOGA_PAGE_CHECK)
            // An unmarked page returns the far plane (no blocker) or the near plane (blocker).
            if (!LoogaIsPointTapMarked(uv))
            {
            #if UNITY_REVERSED_Z
                return LoogaPageCheckShadowsUnmarked() ? 1.0 : 0.0;
            #else
                return LoogaPageCheckShadowsUnmarked() ? 0.0 : 1.0;
            #endif
            }
        #endif
        #if defined(_LOOGA_SHADOW_PAGES)
            return LoogaSamplePagedRawDepth(uv, level);
        #endif
            return SAMPLE_TEXTURE2D_LOD(
                _LoogaVirtualShadowDepthAtlas,
                sampler_PointClamp,
                LoogaAtlasSampleUv(uv),
                0.0).r;
        }

        bool LoogaIsBlocker(
            float storedDepth,
            float receiverDepth,
            float receiverBiasWorld,
            float additionalNormalizedBias)
        {
            float normalizedBias =
                receiverBiasWorld / max(_LoogaShadowBiasData.z, 0.00001) +
                additionalNormalizedBias;
        #if UNITY_REVERSED_Z
            return storedDepth > receiverDepth + normalizedBias;
        #else
            return storedDepth < receiverDepth - normalizedBias;
        #endif
        }

        float LoogaBlockerDistance(float storedDepth, float receiverDepth)
        {
            return abs(storedDepth - receiverDepth) * _LoogaShadowBiasData.z;
        }

        float2 LoogaReceiverDepthGradient(
            float3 positionDerivativeX,
            float3 positionDerivativeY,
            int level)
        {
            // Evaluate screen derivatives before dynamic clipmap selection, then
            // transform vectors (w = 0) into the selected clipmap. Derivatives
            // evaluated inside divergent level branches create moving seams.
            float3 shadowDerivativeX = mul(
                _LoogaWorldToShadow[level],
                float4(positionDerivativeX, 0.0)).xyz;
            float3 shadowDerivativeY = mul(
                _LoogaWorldToShadow[level],
                float4(positionDerivativeY, 0.0)).xyz;
            float determinant =
                shadowDerivativeX.x * shadowDerivativeY.y -
                shadowDerivativeX.y * shadowDerivativeY.x;
            if (abs(determinant) <= 0.0000000001)
                return 0.0;

            return float2(
                shadowDerivativeX.z * shadowDerivativeY.y -
                    shadowDerivativeX.y * shadowDerivativeY.z,
                shadowDerivativeX.x * shadowDerivativeY.z -
                    shadowDerivativeX.z * shadowDerivativeY.x) / determinant;
        }

        float2 LoogaDiskSample(int sampleIndex, int sampleCount)
        {
            float radius = sqrt((sampleIndex + 0.5) / max((float)sampleCount, 1.0));
            float angle = sampleIndex * LOOGA_GOLDEN_ANGLE;
            return float2(cos(angle), sin(angle)) * radius;
        }

        float2 LoogaRotateSample(float2 samplePosition, float angle)
        {
            float sineAngle = sin(angle);
            float cosineAngle = cos(angle);
            return float2(
                samplePosition.x * cosineAngle - samplePosition.y * sineAngle,
                samplePosition.x * sineAngle + samplePosition.y * cosineAngle);
        }

        float LoogaHashNoise(int2 coordinate)
        {
            uint2 coordinateBits = asuint(coordinate);
            uint hash = coordinateBits.x * 0x9E3779B9u +
                coordinateBits.y * 0x85EBCA6Bu +
                0xC2B2AE35u;
            hash ^= hash >> 16;
            hash *= 0x7FEB352Du;
            hash ^= hash >> 15;
            hash *= 0x846CA68Bu;
            hash ^= hash >> 16;
            return (hash & 0x00FFFFFFu) * (1.0 / 16777216.0);
        }

        // Returns the disk rotation noise of the shadow texel that holds the receiver, in [0, 1).
        // The noise belongs to the texel in absolute light space, so it stays on the world when the camera moves.
        // Screen-space noise stays on the screen, and the penumbra grain then slides over the world.
        float LoogaShadowTexelNoise(float3 positionWS, int level)
        {
            // The x and y rows of the shadow transform are the light axes times the level scale. Without the
            // translation they give the absolute light-space position. The clipmap origin snaps to whole texels.
            float3 rightAxis = _LoogaWorldToShadow[level][0].xyz;
            float3 upAxis = _LoogaWorldToShadow[level][1].xyz;
            float2 lightSpacePosition = float2(
                dot(rightAxis, positionWS) * rsqrt(max(dot(rightAxis, rightAxis), 1e-20)),
                dot(upAxis, positionWS) * rsqrt(max(dot(upAxis, upAxis), 1e-20)));
            int2 texel = (int2)floor(lightSpacePosition * _LoogaClipmapRadii[level].z);
            float noise = LoogaHashNoise(texel);
            if (_LoogaBlueNoiseAvailable > 0.5)
            {
                // A hashed offset for each 64-texel tile hides the repetition of the blue-noise tile.
                int2 tile = texel >> 6;
                uint2 tileOffset = uint2(
                    LoogaHashNoise(tile) * 64.0,
                    LoogaHashNoise(tile + int2(17, 59)) * 64.0);
                noise = LOAD_TEXTURE2D_LOD(
                    _LoogaBlueNoiseTexture,
                    (asuint(texel) + tileOffset) & 63u,
                    0).a;
            }

            return noise;
        }

        float LoogaRawVisibility(
            float4 shadowCoord,
            float receiverBiasWorld,
            int level)
        {
            return LoogaSampleComparison(
                shadowCoord.xy,
                shadowCoord.z,
                receiverBiasWorld,
                level);
        }

        // Four bilinear comparisons at half-texel offsets form a 3x3 texel
        // tent: the narrowest kernel that resolves a clipmap's texel staircase
        // instead of aliasing it. The offsets stay within the caster slope
        // bias, so no receiver-plane correction is needed.
        float LoogaFilterTexelTent(
            float4 shadowCoord,
            float receiverBiasWorld,
            int level)
        {
            float halfTexelUv = _LoogaVirtualShadowAtlasSize.y * 0.5;
            float visibility = 0.0;
            [unroll]
            for (int tap = 0; tap < 4; tap++)
            {
                float2 offset = float2(
                    (tap & 1) ? halfTexelUv : -halfTexelUv,
                    (tap & 2) ? halfTexelUv : -halfTexelUv);
                visibility += LoogaSampleComparison(
                    LoogaClampToTile(shadowCoord.xy + offset, level),
                    shadowCoord.z,
                    receiverBiasWorld,
                    level);
            }

            return visibility * 0.25;
        }

        float LoogaFindAverageBlockerDistance(
            float4 shadowCoord,
            int level,
            float sourceSlope,
            float sampleRotation,
            float2 receiverDepthGradient,
            float receiverBiasWorld,
            out float blockerConfidence,
            out float nearBlockerDistance,
            out float farBlockerDistance,
            out float blockerLayerConfidence)
        {
            int blockerSampleCount = clamp(
                (int)_LoogaShadowSampleCounts.x,
                1,
                LOOGA_MAX_BLOCKER_SAMPLES);
            float worldTexel = _LoogaClipmapRadii[level].y;
            float atlasUvPerWorldUnit = _LoogaVirtualShadowAtlasSize.w * 0.5 /
                max(worldTexel, 0.00001);
            // Stop the search at the tile border instead of reserving the full
            // search radius at every clipmap edge. Receivers this close to the
            // border are blended into the next level by LoogaClipmapEdgeBlend.
            float availableSearchWorld = max(
                LoogaClipmapEdgeDistance(shadowCoord, level) -
                    _LoogaVirtualShadowAtlasSize.w * 1.5,
                0.0) * _LoogaClipmapRadii[level].x * 2.0;
            float maximumSearchWorld = min(
                min(
                    _LoogaSoftShadowData.z,
                    _LoogaClipmapRadii[level].x * 0.45),
                availableSearchWorld);
            float blockerDistanceSum = 0.0;
            float blockerWeightSum = 0.0;
            float unweightedBlockerDistanceSum = 0.0;
            float unweightedBlockerDistanceSquaredSum = 0.0;
            float unweightedBlockerCount = 0.0;
            float minimumBlockerDistance = 1e20;
            float maximumBlockerDistance = 0.0;
            [loop]
            for (int sampleIndex = 0; sampleIndex < LOOGA_MAX_BLOCKER_SAMPLES; sampleIndex++)
            {
                if (sampleIndex >= blockerSampleCount)
                    break;

                float2 diskPosition = 0.0;
                float radialDistance = 0.0;
                if (sampleIndex > 0)
                {
                    float2 uniformDisk = LoogaDiskSample(
                        sampleIndex - 1,
                        max(blockerSampleCount - 1, 1));
                    float uniformRadius = length(uniformDisk);
                    float concentratedRadius =
                        uniformRadius * uniformRadius *
                        uniformRadius * uniformRadius;
                    diskPosition = LoogaRotateSample(
                        normalize(uniformDisk) * concentratedRadius,
                        sampleRotation);
                    radialDistance = concentratedRadius * maximumSearchWorld;
                }

                float2 sampleUv = shadowCoord.xy +
                    diskPosition * maximumSearchWorld * atlasUvPerWorldUnit;
                sampleUv = LoogaClampToTile(sampleUv, level);
                float receiverDepthOffset = dot(
                    receiverDepthGradient,
                    sampleUv - shadowCoord.xy);
                float candidateBlockerDistance = max(
                    radialDistance / max(sourceSlope, 0.000001),
                    worldTexel);
                float maximumDepthOffset =
                    candidateBlockerDistance * 0.25 /
                    max(_LoogaShadowBiasData.z, 0.00001);
                receiverDepthOffset = clamp(
                    receiverDepthOffset,
                    -maximumDepthOffset,
                    maximumDepthOffset);
                float receiverDepth =
                    shadowCoord.z + receiverDepthOffset;
                float storedDepth = LoogaSampleRawDepth(sampleUv, level);
                float rawTexelHalfExtentUv =
                    worldTexel * atlasUvPerWorldUnit * 0.5;
                float rawDepthPlaneBias =
                    dot(abs(receiverDepthGradient), rawTexelHalfExtentUv.xx) +
                    (0.5 / 65535.0);
                bool isBlocker = LoogaIsBlocker(
                    storedDepth,
                    receiverDepth,
                    receiverBiasWorld,
                    rawDepthPlaneBias);
                if (!isBlocker)
                    continue;

                float blockerDistance = LoogaBlockerDistance(
                    storedDepth,
                    receiverDepth);
                unweightedBlockerDistanceSum += blockerDistance;
                unweightedBlockerDistanceSquaredSum +=
                    blockerDistance * blockerDistance;
                unweightedBlockerCount += 1.0;
                minimumBlockerDistance = min(
                    minimumBlockerDistance,
                    blockerDistance);
                maximumBlockerDistance = max(
                    maximumBlockerDistance,
                    blockerDistance);
                float coneRadius = max(
                    blockerDistance * sourceSlope,
                    worldTexel);
                float coneRatio = radialDistance / coneRadius;
                float coneWeight = exp2(
                    -1.5 * coneRatio * coneRatio);
                blockerDistanceSum += blockerDistance * coneWeight;
                blockerWeightSum += coneWeight;
            }

            blockerConfidence =
                unweightedBlockerCount > 0.0001 ? 1.0 : 0.0;
            float unweightedBlockerDistance =
                unweightedBlockerDistanceSum /
                max(unweightedBlockerCount, 0.0001);
            float coneBlockerDistance =
                blockerDistanceSum /
                max(blockerWeightSum, 0.0001);
            float coneBlend = smoothstep(
                0.0,
                1.0,
                saturate(blockerWeightSum));
            float averageBlockerDistance = lerp(
                unweightedBlockerDistance,
                coneBlockerDistance,
                coneBlend);
            float blockerVariance = max(
                unweightedBlockerDistanceSquaredSum /
                    max(unweightedBlockerCount, 0.0001) -
                    unweightedBlockerDistance *
                    unweightedBlockerDistance,
                0.0);
            float blockerDeviation = sqrt(blockerVariance);
            float blockerSpan = max(
                maximumBlockerDistance - minimumBlockerDistance,
                0.0);
            float distanceScale = max(
                unweightedBlockerDistance,
                worldTexel * 8.0);
            float absoluteSeparationThreshold = max(
                worldTexel * 6.0,
                0.01);
            float spanConfidence = smoothstep(
                absoluteSeparationThreshold,
                absoluteSeparationThreshold * 3.0,
                blockerSpan);
            float relativeSpanConfidence = smoothstep(
                0.2,
                0.75,
                blockerSpan / distanceScale);
            float deviationConfidence = smoothstep(
                0.08,
                0.3,
                blockerDeviation / distanceScale);
            float supportConfidence = saturate(
                (unweightedBlockerCount - 1.0) / 3.0);
            blockerLayerConfidence =
                spanConfidence *
                relativeSpanConfidence *
                deviationConfidence *
                supportConfidence;
            nearBlockerDistance = lerp(
                averageBlockerDistance,
                minimumBlockerDistance,
                blockerLayerConfidence);
            farBlockerDistance = lerp(
                averageBlockerDistance,
                maximumBlockerDistance,
                blockerLayerConfidence);
            return averageBlockerDistance;
        }

        // The level data of a filter tap.
        struct LoogaFilterPlane
        {
            float4 shadowCoord;
            float2 depthGradient;
            float receiverBiasWorld;
            // The depth of the receiver with its bias.
            float comparisonDepth;
            float atlasUvPerWorldUnit;
            int level;
        };

        LoogaFilterPlane LoogaGetFilterPlane(
            float3 positionWS,
            int level,
            float3 positionDerivativeX,
            float3 positionDerivativeY)
        {
            LoogaFilterPlane plane;
            float worldTexel = _LoogaClipmapRadii[level].y;
            plane.shadowCoord = LoogaGetShadowCoordinate(positionWS, level);
            plane.depthGradient = LoogaReceiverDepthGradient(
                positionDerivativeX,
                positionDerivativeY,
                level);
            plane.receiverBiasWorld = max(
                _LoogaShadowBiasData.x,
                worldTexel * 0.0625);
            plane.comparisonDepth = LoogaGetComparisonDepth(plane.shadowCoord.z, plane.receiverBiasWorld);
            plane.atlasUvPerWorldUnit = _LoogaVirtualShadowAtlasSize.w * 0.5 /
                max(worldTexel, 0.00001);
            plane.level = level;
            return plane;
        }

        // The disk sample of filter tap number tap. The first LOOGA_FIRST_FILTER_TAPS taps spread over the whole disk, rim
        // included, so they can end the filter when they agree.
        int LoogaFilterTapSample(int tap, int filterSampleCount)
        {
            int stride = filterSampleCount >> LOOGA_FIRST_FILTER_TAPS_SHIFT;
            return (stride << LOOGA_FIRST_FILTER_TAPS_SHIFT) == filterSampleCount
                ? (tap & (LOOGA_FIRST_FILTER_TAPS - 1)) * stride + stride - 1 - (tap >> LOOGA_FIRST_FILTER_TAPS_SHIFT)
                : tap;
        }

        // PCSS of a level and its handoff to the next level (nextWeight, 0 for none). Each tap reads one of the two levels,
        // in the ratio of the weight: a handoff costs no second filter. The filter ends after the first taps when all of
        // them are lit or all are in shadow (_LoogaShadowLevelOptions.z).
        float LoogaFilterPCSS(
            LoogaFilterPlane plane,
            LoogaFilterPlane nextPlane,
            float nextWeight,
            float penumbraWorld,
            float blockerDistanceWorld,
            float sampleRotation)
        {
            int filterSampleCount = clamp(
                (int)_LoogaShadowSampleCounts.y,
                1,
                LOOGA_MAX_FILTER_SAMPLES);
            int firstTaps = _LoogaShadowLevelOptions.z > 0.5 && (filterSampleCount & (LOOGA_FIRST_FILTER_TAPS - 1)) == 0
                ? LOOGA_FIRST_FILTER_TAPS
                : LOOGA_MAX_FILTER_SAMPLES + 1;
            float maximumDepthOffset =
                blockerDistanceWorld * 0.25 /
                max(_LoogaShadowBiasData.z, 0.00001);
            float guard = _LoogaVirtualShadowAtlasSize.w * 1.5;
            float inverseSampleCount = rcp((float)filterSampleCount);
            float visibility = 0.0;
            float weightSum = 0.0;
            [loop]
            for (int tap = 0; tap < LOOGA_MAX_FILTER_SAMPLES; tap++)
            {
                if (tap >= filterSampleCount ||
                    (tap == firstTaps && (visibility <= 0.0 || visibility >= weightSum)))
                    break;

                int sampleIndex = LoogaFilterTapSample(tap, filterSampleCount);
                float2 diskPosition;
                sincos(sampleIndex * LOOGA_GOLDEN_ANGLE + sampleRotation, diskPosition.y, diskPosition.x);
                diskPosition *= sqrt((sampleIndex + 0.5) * inverseSampleCount);
                // A low-discrepancy sequence over the tap numbers, so each weight takes its share of any run of taps.
                bool useNext = frac((tap + 0.5) * 0.6180340) < nextWeight;
                int level = useNext ? nextPlane.level : plane.level;
                float2 centerUv = useNext ? nextPlane.shadowCoord.xy : plane.shadowCoord.xy;
                float centerDepth = useNext ? nextPlane.comparisonDepth : plane.comparisonDepth;
                float2 depthGradient = useNext ? nextPlane.depthGradient : plane.depthGradient;
                float2 sampleOffset = diskPosition * penumbraWorld *
                    (useNext ? nextPlane.atlasUvPerWorldUnit : plane.atlasUvPerWorldUnit);
                float2 localUv = LoogaAtlasToLocalUv(centerUv + sampleOffset, level);
                if (any(localUv < guard) || any(localUv > 1.0 - guard))
                    continue;

                float receiverDepthOffset = clamp(
                    dot(depthGradient, sampleOffset),
                    -maximumDepthOffset,
                    maximumDepthOffset);
                visibility += LoogaSampleComparisonDepth(
                    centerUv + sampleOffset,
                    centerDepth + receiverDepthOffset,
                    level);
                weightSum += 1.0;
            }

            // All taps outside the level tiles: one tap at the receiver.
            if (weightSum <= 0.0)
            {
                visibility = LoogaRawVisibility(
                    plane.shadowCoord,
                    plane.receiverBiasWorld,
                    plane.level);
                weightSum = 1.0;
            }

            return visibility / weightSum;
        }

        LoogaShadowEvaluation LoogaEvaluateLevel(
            float3 positionWS,
            int level,
            float3 positionDerivativeX,
            float3 positionDerivativeY)
        {
            LoogaShadowEvaluation result;
            float4 shadowCoord = LoogaGetShadowCoordinate(positionWS, level);
            float2 receiverDepthGradient =
                LoogaReceiverDepthGradient(
                    positionDerivativeX,
                    positionDerivativeY,
                    level);
            float worldTexel = _LoogaClipmapRadii[level].y;
            // Receiver-plane depth gradients account for slope at every PCSS
            // tap. A second slope-scaled comparison bias detaches shadows from
            // contacting geometry, so retain only a sub-texel precision floor.
            float receiverBiasWorld = max(
                _LoogaShadowBiasData.x,
                worldTexel * 0.0625);
            // The blocker pass estimates penumbrae only. The filter pass computes the visibility.
            result.rawVisibility = 1.0;
            result.visibility = 1.0;
            result.clipmap = level;
            float sourceSlope = tan(radians(_LoogaSoftShadowData.x) * 0.5) *
                _LoogaSoftShadowData.y;
            if (sourceSlope <= 0.000001)
            {
                result.penumbra = 0.0;
                return result;
            }

            float blockerConfidence;
            float nearBlockerDistance;
            float farBlockerDistance;
            float blockerLayerConfidence;
            float blockerRotation = LoogaShadowTexelNoise(positionWS, level) * (2.0 * LOOGA_PI);
            float blockerDistance = LoogaFindAverageBlockerDistance(
                shadowCoord,
                level,
                sourceSlope,
                blockerRotation,
                receiverDepthGradient,
                receiverBiasWorld,
                blockerConfidence,
                nearBlockerDistance,
                farBlockerDistance,
                blockerLayerConfidence);
            if (blockerConfidence <= 0.0)
            {
                result.penumbra = 0.0;
                return result;
            }

            result.penumbra = min(
                blockerDistance * sourceSlope,
                _LoogaSoftShadowData.z);
            return result;
        }

        // The last level has no level to hand off to. The frustum fit cannot always push its square past
        // the shadow distance, so its shadows fade out across the blend band instead of ending at the
        // square's edge. Position-only, so the blocker and filter passes fade identically.
        float LoogaOuterEdgeFade(float3 positionWS, int level)
        {
            if (level + 1 < _LoogaClipmapCount)
                return 0.0;

            float edgeDistance = LoogaClipmapEdgeDistance(
                LoogaGetShadowCoordinate(positionWS, level),
                level);
            float guard = _LoogaVirtualShadowAtlasSize.w * 1.5;
            float blendWidth = max(_LoogaSoftShadowData.w, 0.0001);
            return 1.0 - smoothstep(
                guard,
                min(guard + blendWidth, 0.5),
                edgeDistance);
        }

        LoogaShadowEvaluation LoogaEvaluateShadow(
            float3 positionWS,
            float3 biasNormalWS,
            float3 positionDerivativeX,
            float3 positionDerivativeY)
        {
            LoogaShadowEvaluation lit = (LoogaShadowEvaluation)0;
            lit.visibility = 1.0;
            lit.rawVisibility = 1.0;
            lit.clipmap = -1.0;

            float3 biasedPosition = positionWS;
            int level = LoogaFindClipmap(biasedPosition);
            if (level < 0)
                return lit;

            LoogaShadowEvaluation result = LoogaEvaluateLevel(
                biasedPosition,
                level,
                positionDerivativeX,
                positionDerivativeY);
            [unroll]
            for (int transition = 0; transition < 3; transition++)
            {
                if (level + 1 >= _LoogaClipmapCount)
                    break;

                float edgeBlend = LoogaClipmapEdgeBlend(
                    LoogaGetShadowCoordinate(biasedPosition, level),
                    level,
                    0.0);
                if (edgeBlend <= 0.0)
                    break;

                LoogaShadowEvaluation next = LoogaEvaluateLevel(
                    biasedPosition,
                    level + 1,
                    positionDerivativeX,
                    positionDerivativeY);
                result.visibility = lerp(result.visibility, next.visibility, edgeBlend);
                result.rawVisibility = lerp(result.rawVisibility, next.rawVisibility, edgeBlend);
                result.penumbra = lerp(result.penumbra, next.penumbra, edgeBlend);
                level++;
                if (edgeBlend < 0.999)
                    break;
            }

            float cameraDistance = distance(positionWS, _WorldSpaceCameraPos);
            float distanceFade = smoothstep(
                _LoogaShadowDistanceData.y,
                _LoogaShadowDistanceData.x,
                cameraDistance);
            distanceFade = max(distanceFade, LoogaOuterEdgeFade(biasedPosition, level));
            result.visibility = lerp(result.visibility, 1.0, distanceFade);
            result.rawVisibility = lerp(result.rawVisibility, 1.0, distanceFade);
            return result;
        }

        // True when a level filters the penumbra with PCSS taps. A kernel narrower than one texel of the level samples the
        // shadow map below its Nyquist rate, so a physical penumbra smaller than a texel would show the texel staircase.
        // The texel tent filters it instead.
        bool LoogaUsesPenumbraFilter(int level, float penumbraWorld, float sourceSlope)
        {
            return sourceSlope > 0.000001 &&
                penumbraWorld > _LoogaClipmapRadii[level].y * LOOGA_MIN_FILTER_TEXELS;
        }

        float LoogaFilterShadow(
            float3 positionWS,
            float penumbraWorld,
            float3 positionDerivativeX,
            float3 positionDerivativeY)
        {
            int level = LoogaFindClipmap(positionWS);
            if (level < 0)
                return 1.0;

            // The finer levels would hand this kernel to the kernel level in full (stage C2 step 6d2).
            level = LoogaKernelLevel(level, penumbraWorld);
            float nextWeight = 0.0;
            [loop]
            for (int transition = 0; transition < 3; transition++)
            {
                if (level + 1 >= _LoogaClipmapCount)
                    break;

                float edgeBlend = max(
                    LoogaClipmapEdgeBlend(
                        LoogaGetShadowCoordinate(positionWS, level),
                        level,
                        penumbraWorld),
                    LoogaClipmapFootprintBlend(level, penumbraWorld));
                if (edgeBlend < LOOGA_FULL_HANDOFF)
                {
                    nextWeight = edgeBlend;
                    break;
                }

                level++;
            }

            float sourceSlope = tan(radians(_LoogaSoftShadowData.x) * 0.5) *
                _LoogaSoftShadowData.y;
            int nextLevel = nextWeight > 0.0 ? level + 1 : level;
            bool filters = LoogaUsesPenumbraFilter(level, penumbraWorld, sourceSlope);
            bool nextFilters = LoogaUsesPenumbraFilter(nextLevel, penumbraWorld, sourceSlope);
            LoogaFilterPlane plane = LoogaGetFilterPlane(
                positionWS,
                level,
                positionDerivativeX,
                positionDerivativeY);
            LoogaFilterPlane nextPlane = LoogaGetFilterPlane(
                positionWS,
                nextLevel,
                positionDerivativeX,
                positionDerivativeY);
            // The next level has larger texels: when it filters the penumbra, this level does too.
            bool sharesTaps = filters && nextFilters;
            float visibility = 1.0;
            [branch]
            if (filters)
            {
                float sampleRotation = LoogaShadowTexelNoise(positionWS, level) * (2.0 * LOOGA_PI);
                visibility = LoogaFilterPCSS(
                    plane,
                    nextPlane,
                    sharesTaps ? nextWeight : 0.0,
                    penumbraWorld,
                    penumbraWorld / max(sourceSlope, 0.000001),
                    sampleRotation);
            }
            else
            {
                visibility = LoogaFilterTexelTent(
                    plane.shadowCoord,
                    plane.receiverBiasWorld,
                    level);
            }

            [branch]
            if (nextWeight > 0.0 && !sharesTaps)
            {
                float nextVisibility = LoogaFilterTexelTent(
                    nextPlane.shadowCoord,
                    nextPlane.receiverBiasWorld,
                    nextLevel);
                visibility = lerp(visibility, nextVisibility, nextWeight);
            }

            float cameraDistance = distance(positionWS, _WorldSpaceCameraPos);
            float distanceFade = smoothstep(
                _LoogaShadowDistanceData.y,
                _LoogaShadowDistanceData.x,
                cameraDistance);
            distanceFade = max(distanceFade, LoogaOuterEdgeFade(positionWS, nextLevel));
            return lerp(
                visibility,
                1.0,
                distanceFade);
        }

        LoogaShadowEvaluation LoogaEvaluateScreen(float2 uv, out float3 positionWS, out float3 normalWS, out float deviceDepth)
        {
            deviceDepth = SampleLoogaShadowDepth(uv);
            float3 positionRWS = LoogaReconstructRelativePosition(uv, deviceDepth);
            positionWS = positionRWS + _WorldSpaceCameraPos;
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

        // Penumbra of a full-resolution pixel from the lower-resolution blocker search: bilinear taps weighted
        // by how close each tap's eye depth is to the pixel's, so silhouettes do not take the other surface's
        // penumbra. Falls back to the nearest-depth tap when every tap lies on another surface.
        float LoogaUpsamplePenumbra(float2 uv, float eyeDepth)
        {
            float2 sourceSize = _BlitTexture_TexelSize.zw;
            float2 sourcePosition = uv * sourceSize - 0.5;
            int2 basePixel = (int2)floor(sourcePosition);
            float2 fraction = sourcePosition - basePixel;
            float depthTolerance = max(eyeDepth * 0.03, 0.01);
            float penumbraSum = 0.0;
            float weightSum = 0.0;
            float nearestDepthDifference = 1e20;
            float nearestPenumbra = 0.0;
            [unroll]
            for (int tap = 0; tap < 4; tap++)
            {
                int2 offset = int2(tap & 1, tap >> 1);
                int2 pixel = clamp(basePixel + offset, int2(0, 0), (int2)sourceSize - 1);
                float3 sampleData = LOAD_TEXTURE2D_X(_BlitTexture, pixel).gbr;
                float bilinearWeight =
                    (offset.x == 0 ? 1.0 - fraction.x : fraction.x) *
                    (offset.y == 0 ? 1.0 - fraction.y : fraction.y);
                float depthDifference = abs(sampleData.y - eyeDepth);
                float depthWeight = 1.0 - smoothstep(depthTolerance, depthTolerance * 3.0, depthDifference);
                penumbraSum += sampleData.x * bilinearWeight * depthWeight;
                weightSum += bilinearWeight * depthWeight;
                if (depthDifference < nearestDepthDifference)
                {
                    nearestDepthDifference = depthDifference;
                    nearestPenumbra = sampleData.x;
                }
            }

            return weightSum > 0.0001 ? penumbraSum / weightSum : nearestPenumbra;
        }

        half4 FragRefilter(Varyings input) : SV_Target
        {
            float2 uv = input.texcoord;
            float deviceDepth = SampleLoogaShadowDepth(uv);
            if (LoogaIsSky(deviceDepth))
                return half4(1.0, 0.0, 0.0, 1.0);

            float3 positionRWS = LoogaReconstructRelativePosition(uv, deviceDepth);
            float3 positionWS = positionRWS + _WorldSpaceCameraPos;
            float3 positionDerivativeX = LoogaPositionDerivative(
                uv, positionRWS, float2(_LoogaShadowDepthTexture_TexelSize.x, 0.0));
            float3 positionDerivativeY = LoogaPositionDerivative(
                uv, positionRWS, float2(0.0, _LoogaShadowDepthTexture_TexelSize.y));

            float3 biasNormalWS = LoogaNormalFromPositionDerivatives(
                positionWS,
                positionDerivativeX,
                positionDerivativeY);
            positionDerivativeX -=
                biasNormalWS * dot(biasNormalWS, positionDerivativeX);
            positionDerivativeY -=
                biasNormalWS * dot(biasNormalWS, positionDerivativeY);
            float eyeDepth = LinearEyeDepth(deviceDepth, _ZBufferParams);
            float penumbraWorld = LoogaUpsamplePenumbra(
                uv,
                eyeDepth);
            float visibility = LoogaFilterShadow(
                positionWS,
                penumbraWorld,
                positionDerivativeX,
                positionDerivativeY);
            // B keeps the eye depth for the half resolution upsample. Full resolution targets drop it.
            return half4(
                visibility,
                penumbraWorld,
                eyeDepth,
                1.0);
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
                float spatialWeight = exp2(
                    -0.5 * sampleIndex * sampleIndex);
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

    }

    Fallback Off
}
