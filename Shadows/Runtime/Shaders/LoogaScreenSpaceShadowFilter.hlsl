#ifndef LOOGA_SCREEN_SPACE_SHADOW_FILTER_INCLUDED
#define LOOGA_SCREEN_SPACE_SHADOW_FILTER_INCLUDED

// The shadow filter of the screen-space resolve, for its pixel passes (LoogaScreenSpaceShadowResolve.shader) and for the compute filter
// of shared pixels (LoogaSharedShadowFilter.compute). Include it after the URP Core.hlsl and DynamicScalingClamping.hlsl. Before it, define
// LOOGA_PENUMBRA_TEXTURE and LOOGA_PENUMBRA_TEXEL_SIZE: the half resolution blocker search.

TEXTURE2D_X_FLOAT(_LoogaShadowDepthTexture);
float4 _LoogaShadowDepthTexture_TexelSize;

float SampleLoogaShadowDepth(float2 uv)
{
    uv = ClampAndScaleUVForBilinear(UnityStereoTransformScreenSpaceTex(uv), _LoogaShadowDepthTexture_TexelSize.xy);
    return SAMPLE_TEXTURE2D_X_LOD(_LoogaShadowDepthTexture, sampler_PointClamp, uv, 0.0).r;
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
// x: the samples of the blocker search, y: the samples of the filter, z: 1 to skip the filter in full shadow.
float4 _LoogaShadowSampleCounts;
float4 _LoogaShadowBiasData;
// The least depth difference of a blocker in the search, as a part of the depth range: 4 cm at a shadow distance of 2,500 m.
#define LOOGA_BLOCKER_DEPTH_BIAS (0.2 / 65535.0)
float4 _LoogaShadowDistanceData;
// xy: the direction in pixels. z: 1 = the mean of one 4 x 4 pixel tile (LoogaTilePhase), 0 = a narrow bell.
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
    return deviceDepth == 0.0;
#else
    return deviceDepth == 1.0;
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

// The position relative to the camera, as LoogaReconstructRelativePosition: the parts that are the same for all pixels run one time
// for each wave. position = (origin + x * right + y * up + depth * depthAxis) / (depth * w.x + w.y), x and y in pixels.
struct LoogaScreenBasis
{
    float3 origin;
    float3 right;
    float3 up;
    float3 depthAxis;
    float2 w;
    // The larger side of a pixel for a divisor of one.
    float footprint;
};

// texel: one over the size of the texture whose pixels count.
LoogaScreenBasis LoogaGetScreenBasis(float2 texel)
{
    float4x4 inverseProjection = UNITY_MATRIX_I_P;
    float3x3 inverseView = (float3x3)UNITY_MATRIX_I_V;
    float4 corner = ComputeClipSpacePosition(0.5 * texel, 0.0);
    float4 next = ComputeClipSpacePosition(1.5 * texel, 0.0);
    LoogaScreenBasis basis;
    basis.origin = mul(inverseView, mul(inverseProjection, corner).xyz);
    basis.right = mul(inverseView, inverseProjection._m00_m10_m20 * (next.x - corner.x));
    basis.up = mul(inverseView, inverseProjection._m01_m11_m21 * (next.y - corner.y));
    basis.depthAxis = mul(inverseView, inverseProjection._m02_m12_m22);
    basis.w = inverseProjection._m32_m33;
    basis.footprint = max(length(basis.right), length(basis.up));
    return basis;
}

float3 LoogaScreenPosition(LoogaScreenBasis basis, int2 pixel, float depth)
{
    return (basis.origin + pixel.x * basis.right + pixel.y * basis.up + depth * basis.depthAxis) /
        (depth * basis.w.x + basis.w.y);
}

// The depth of a pixel. A pixel past the border has the depth of the border.
float LoogaLoadShadowDepth(int2 pixel)
{
    return LOAD_TEXTURE2D_X_LOD(_LoogaShadowDepthTexture,
        clamp(pixel, 0, (int2)_LoogaShadowDepthTexture_TexelSize.zw - 1), 0).r;
}

// Where a pixel takes its shadow: the drawn position, or that of the shadow pose for a swaying plant.
#define LOOGA_SHADOW_RECEIVER_OFFSET_READ
#include "Packages/com.loogasoft.loogagraphicspro/Shadows/Runtime/Shaders/LoogaShadowReceiverOffset.hlsl"

float3 LoogaShadowReceiverPosition(float2 uv, float3 positionRWS)
{
    return positionRWS + _WorldSpaceCameraPos + LoogaReceiverOffset((uint2)(uv * _LoogaShadowDepthTexture_TexelSize.zw));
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
#if defined(SHADER_STAGE_COMPUTE)
    // Compute shaders have no quad derivatives. Their kernels do not read normals.
    return float3(0.0, 1.0, 0.0);
#else
    return LoogaNormalFromPositionDerivatives(
        positionRWS + _WorldSpaceCameraPos,
        ddx(positionRWS),
        ddy(positionRWS));
#endif
}

// positionRWS is the position relative to the camera (LoogaReconstructRelativePosition).
float3 LoogaResolveSurfaceNormal(float2 uv, float3 positionRWS)
{
    if (_LoogaNormalsSource == 1)
        return LoogaReconstructNormalFromDepth(positionRWS);

    float2 normalUv = ClampAndScaleUVForBilinear(
        UnityStereoTransformScreenSpaceTex(uv),
        _CameraNormalsTexture_TexelSize.xy);
    float3 normalWS = SAMPLE_TEXTURE2D_X_LOD(
        _CameraNormalsTexture,
        sampler_PointClamp,
        normalUv,
        0.0).xyz;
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
    out float blockedShare,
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
            LoogaKernelRadius(level) * 0.45),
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
            LOOGA_BLOCKER_DEPTH_BIAS;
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
    blockedShare = unweightedBlockerCount / blockerSampleCount;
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
// sampleRotation and ringOffset (0 to 1) place the disk samples of this pixel.
float LoogaFilterPCSS(
    LoogaFilterPlane plane,
    LoogaFilterPlane nextPlane,
    float nextWeight,
    float penumbraWorld,
    float blockerDistanceWorld,
    float sampleRotation,
    float ringOffset)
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
        diskPosition *= sqrt((sampleIndex + ringOffset) * inverseSampleCount);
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
    result.clipmap = level;
    level = LoogaSearchLevel(level);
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
    // The filter pass computes the visibility. Here the visibility is the share of the search samples without a blocker: 0 in
    // the full shadow (LoogaRefilterPixel).
    result.rawVisibility = 1.0;
    result.visibility = 1.0;
    float sourceSlope = tan(radians(_LoogaSoftShadowData.x) * 0.5) *
        _LoogaSoftShadowData.y;
    if (sourceSlope <= 0.000001)
    {
        result.penumbra = 0.0;
        return result;
    }

    float blockerConfidence;
    float blockedShare;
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
        blockedShare,
        nearBlockerDistance,
        farBlockerDistance,
        blockerLayerConfidence);
    result.visibility = 1.0 - blockedShare;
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

// The place of a pixel in the order of its 4 x 4 tile (ordered dither, 0 to 15).
uint LoogaTilePhase(uint2 pixel)
{
    uint2 low = pixel & 1u;
    uint2 high = (pixel >> 1) & 1u;
    return ((low.x ^ low.y) << 3) | (low.y << 2) | ((high.x ^ high.y) << 1) | high.y;
}

// phase: the place of the pixel among the pixels that share one disk of samples, 0 to phaseCount - 1.
float LoogaFilterShadow(
    float phase,
    float phaseCount,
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
        // The 16 pixels of a tile share one large disk: each takes its own rings and its own turn. The denoise then takes
        // the mean of one tile (_LoogaDenoiseDirection.z). Noise for each shadow texel is wider than the denoise on a
        // near receiver, and a wide penumbra then shows every texel as a speckle.
        float ringOffset = (phase + 0.5) / phaseCount;
        float sampleRotation = phase * 0.6180340 * (2.0 * LOOGA_PI);
        visibility = LoogaFilterPCSS(
            plane,
            nextPlane,
            sharesTaps ? nextWeight : 0.0,
            penumbraWorld,
            penumbraWorld / max(sourceSlope, 0.000001),
            sampleRotation,
            ringOffset);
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

// Penumbra of a full-resolution pixel from the lower-resolution blocker search: bilinear taps weighted
// by how close each tap's eye depth is to the pixel's, so silhouettes do not take the other surface's
// penumbra. Falls back to the nearest-depth tap when every tap lies on another surface.
// openShare: the largest share of open search samples of the taps, 0 when all samples of all taps found a blocker.
float LoogaUpsamplePenumbra(float2 uv, float eyeDepth, out float openShare)
{
    openShare = 0.0;
    float2 sourceSize = LOOGA_PENUMBRA_TEXEL_SIZE.zw;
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
        float3 sampleData = LOAD_TEXTURE2D_X(LOOGA_PENUMBRA_TEXTURE, pixel).gbr;
        openShare = max(openShare, sampleData.z);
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

// The visibility (x), the penumbra width (y) and the eye depth (z) of a full resolution pixel: the filter with the penumbra of the
// half resolution blocker search. B keeps the eye depth for the half resolution upsample. Full resolution targets drop it.
float3 LoogaRefilterPixel(float2 uv, float phase, float phaseCount)
{
    float deviceDepth = SampleLoogaShadowDepth(uv);
    if (LoogaIsSky(deviceDepth))
        return float3(1.0, 0.0, 0.0);

    float eyeDepth = LinearEyeDepth(deviceDepth, _ZBufferParams);
    float openShare;
    float penumbraWorld = LoogaUpsamplePenumbra(uv, eyeDepth, openShare);
    // Full shadow: the blocker search covers the largest penumbra around the four nearest half resolution pixels, and all its
    // samples found a blocker (the denoise of the search also holds the pixels around them). No filter tap can find light. The
    // penumbra of zero makes the area uniform, so the denoise skips it too.
    [branch]
    if (_LoogaShadowSampleCounts.z > 0.5 && openShare <= 0.0)
        return float3(0.0, 0.0, eyeDepth);

    float3 positionRWS = LoogaReconstructRelativePosition(uv, deviceDepth);
    float3 positionWS = LoogaShadowReceiverPosition(uv, positionRWS);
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
    float visibility = LoogaFilterShadow(
        phase,
        phaseCount,
        positionWS,
        penumbraWorld,
        positionDerivativeX,
        positionDerivativeY);
    return float3(visibility, penumbraWorld, eyeDepth);
}

#endif
