#ifndef LOOGA_LIGHTING_PASS_INCLUDED
#define LOOGA_LIGHTING_PASS_INCLUDED

#define LOOGA_DEFERRED_GBUFFER_INPUT 1

// The reflection of the environment for a full-screen pass. Without reflection probe blending, URP samples unity_SpecCube0, the
// probe of the drawn object. A full-screen draw has no such probe: Unity leaves there what an earlier draw used, so the reflection
// was black or an old baked sky. The sky reflection of the camera (_GlossyEnvironmentCubeMap) is always set.
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
#define LOOGA_TRACED_REFLECTIONS 1
// The reflection of the rays (LoogaReflections) for this pixel. Alpha: how much of the reflection it gives. After
// LoogaMixTracedReflection, rgb is the light that the lighting models add to the sky.
static float4 s_LoogaTracedReflection = 0.0;
// The part of the sky reflection that stays.
static float s_LoogaSkyReflection = 1.0;

// The rays know what blocks the sky and the nearby light, so their part has no occlusion. The lighting models have one occlusion for all
// light, so the part of the sky gets its own here. One evaluation of the model then does both parts: a second one slowed all pixels.
void LoogaMixTracedReflection(inout float occlusion, inout float specularOcclusion)
{
    const float share = s_LoogaTracedReflection.a;
    const float mixed = max(lerp(specularOcclusion, 1.0, share), 0.001);
    s_LoogaSkyReflection = (1.0 - share) * max(specularOcclusion, 0.001) / mixed;
    s_LoogaTracedReflection.rgb *= share / mixed;
    occlusion = lerp(occlusion, 1.0, share);
    specularOcclusion = mixed;
}

half3 LoogaFullScreenEnvironmentReflection(half3 reflectVector, float3 positionWS, half perceptualRoughness, half occlusion,
    float2 normalizedScreenSpaceUV)
{
#if defined(_REFLECTION_PROBE_BLENDING)
    half3 sky = GlossyEnvironmentReflection(reflectVector, positionWS, perceptualRoughness, occlusion, normalizedScreenSpaceUV);
#else
    half mip = PerceptualRoughnessToMipmapLevel(perceptualRoughness);
    half4 encoded = half4(SAMPLE_TEXTURECUBE_LOD(_GlossyEnvironmentCubeMap, sampler_GlossyEnvironmentCubeMap, reflectVector, mip));
    half3 sky = DecodeHDREnvironment(encoded, _GlossyEnvironmentCubeMap_HDR) * occlusion;
#endif
    return sky * s_LoogaSkyReflection + s_LoogaTracedReflection.rgb;
}

// The lighting models below call the URP name.
#define GlossyEnvironmentReflection LoogaFullScreenEnvironmentReflection

#if defined(_LOOGA_EXACT_LIGHT_SHADOWS)
// Test pictures only (LoogaExactLightShadows.cs): one bit for each additional light, 32 lights in each slice. 1 = no shadow.
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLightAttenuation.hlsl"
Texture2DArray<uint> _LoogaExactLightShadows;

Light GetLoogaExactAdditionalLight(uint loopIndex, InputData inputData, half4 shadowMask, AmbientOcclusionFactor aoFactor)
{
    Light light = GetLoogaAdditionalLight(loopIndex, inputData, shadowMask, aoFactor);
    uint lightIndex = (uint)GetLoogaAdditionalLightDataIndex(loopIndex);
    uint2 pixel = uint2(inputData.normalizedScreenSpaceUV * _ScaledScreenParams.xy);
    uint bits = _LoogaExactLightShadows.Load(int4(pixel, lightIndex / 32u, 0));
    light.shadowAttenuation *= (bits >> (lightIndex % 32u)) & 1u;
    return light;
}

// The lighting loops below call the usual name.
#define GetLoogaAdditionalLight GetLoogaExactAdditionalLight
#endif

#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaMasterLighting.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLightSwarm.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Atmosphere/Runtime/Shaders/LoogaCloudShadow.hlsl"
#include "Packages/com.loogasoft.loogagraphicspro/Includes/LoogaLightingTiles.hlsl"

// The simple shader has only the light of common surfaces and thin leaves: no local lights, no skin, no second specular lobe and no
// debug view. It lights the tiles where the full shader takes none of these paths (LoogaLightingTiles.compute), so the light is the same.
// The full shader costs more in all pixels, also where it does not take the paths. A new path that only the full shader has needs a test
// in LoogaLightingTiles.compute.
#if defined(_LOOGA_SIMPLE_LIGHTING)
static const bool IsSimpleLighting = true;
#else
static const bool IsSimpleLighting = false;
#endif

// The kind of each screen tile, and the list of the full tiles.
StructuredBuffer<uint> _LoogaLightingTileKinds;
StructuredBuffer<uint> _LoogaLightingTiles;
// xy: the size of the target in pixels. z: the tiles in a row.
float4 _LoogaLightingTileParameters;

// The full screen, or two triangles for each full tile.
Varyings LoogaLightingVert(Attributes input)
{
#if defined(_LOOGA_LIGHTING_TILES)
    Varyings output;
    UNITY_SETUP_INSTANCE_ID(input);
    UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
    uint tile = _LoogaLightingTiles[input.vertexID / 6u];
    uint vertex = input.vertexID % 6u;
    uint2 corner = uint2(vertex == 1u || vertex == 2u || vertex == 4u, vertex == 2u || vertex == 4u || vertex == 5u);
    float2 pixel = float2((uint2(tile & 0xFFFFu, tile >> 16) + corner) * LOOGA_LIGHTING_TILE_SIZE);
    float2 uv = min(pixel, _LoogaLightingTileParameters.xy) / _LoogaLightingTileParameters.xy;
    output.positionCS = float4(uv * 2.0 - 1.0, UNITY_NEAR_CLIP_VALUE, 1.0);
    #if UNITY_UV_STARTS_AT_TOP
        output.positionCS.y = -output.positionCS.y;
    #endif
    output.texcoord = uv;
    return output;
#else
    return Vert(input);
#endif
}

TEXTURE2D_X_FLOAT(_LoogaLightingDepthTexture);

TEXTURE2D_X_HALF(_SSSSProfileTexture);
TEXTURE2D_X_HALF(_SSSSProfileExtraTexture);
TEXTURE2D_X_HALF(_LoogaMaterialExtrasTexture);
TEXTURE2D_X_HALF(_LoogaModelParametersTexture);
TEXTURE2D_X_HALF(_LoogaSourceColorTexture);
TYPED_TEXTURE2D_X(uint4, _LoogaRenderingLayersTexture);
TEXTURE2D_X_HALF(_LoogaShadowMaskTexture);
int _LoogaHasRenderingLayersTexture;
int _LoogaHasShadowMaskTexture;
int _LoogaGBufferNormalsAreOct;
// The realtime global illumination (LoogaGi). Alpha 0: outside its volume. 1 = on, 2 = show only the light.
TEXTURE2D_X_HALF(_LoogaGiTexture);
int _LoogaGiEnabled;
// The open ambient light (LoogaGi.SetAmbient). A full-screen draw has no unity_SH values.
float4 _LoogaGiAmbient[7];
// 1 = the global illumination of a thin leaf holds the light that comes through it.
int _LoogaGiLeafLight;
// 1 = the global illumination already has the occlusion and the light of nearby surfaces (LoogaNearFieldPass).
int _LoogaGiNearLight;
// The reflections of the rays (LoogaReflections). Alpha: how much of the reflection they give.
TEXTURE2D_X_HALF(_LoogaReflectionTexture);
// 1 for each tile of 8 x 8 pixels with reflections. The texture has old values in the other tiles.
TEXTURE2D(_LoogaReflectionTileMap);
int _LoogaReflectionsEnabled;
// The part of the ambient occlusion that a leaf takes with that light. Keep in sync with GI_LEAF_OCCLUSION in LoogaGiLeaf.hlsl.
#define LOOGA_GI_LEAF_OCCLUSION 0.7h

half3 DecodeLoogaGBufferNormal(half3 packedNormalWS)
{
    half3 normalWS = packedNormalWS;
    if (_LoogaGBufferNormalsAreOct != 0)
    {
        float2 octNormalWS = Unpack888ToFloat2(packedNormalWS) * 2.0 - 1.0;
        normalWS = half3(UnpackNormalOctQuadEncode(octNormalWS));
    }

    return normalWS;
}

GBufferData UnpackLoogaGBuffers(uint2 pixelCoord)
{
    half4 gBuffer0;
    half4 gBuffer1;
    half4 gBuffer2;
    float gBufferDepth;
    uint renderingLayers;
    half4 shadowMask;
    LoadGBuffers(
        pixelCoord,
        gBuffer0,
        gBuffer1,
        gBuffer2,
        gBufferDepth,
        renderingLayers,
        shadowMask);

    GBufferData gBufferData;
    ZERO_INITIALIZE(GBufferData, gBufferData);
    gBufferData.baseColor = gBuffer0.rgb;
    gBufferData.materialFlags = UnpackGBufferMaterialFlags(gBuffer0.a);
    gBufferData.specularColor = gBuffer1.rgb;
    gBufferData.occlusion = gBuffer1.a;
    gBufferData.normalWS = SafeNormalize(DecodeLoogaGBufferNormal(gBuffer2.rgb));
    gBufferData.smoothness = gBuffer2.a;
    gBufferData.depth = LOAD_TEXTURE2D_X(_LoogaLightingDepthTexture, pixelCoord).r;
    gBufferData.shadowMask = shadowMask;
    gBufferData.meshRenderingLayers = renderingLayers;
    return gBufferData;
}

float3 LoogaDeferredPositionAt(int2 pixel)
{
    pixel = clamp(pixel, int2(0, 0), int2(_ScaledScreenParams.xy) - 1);
    float rawDepth = LOAD_TEXTURE2D_X(_LoogaLightingDepthTexture, pixel).x;
    #if !UNITY_REVERSED_Z
        rawDepth = lerp(UNITY_NEAR_CLIP_VALUE, 1, rawDepth);
    #endif
    return ComputeWorldSpacePosition(GetNormalizedScreenSpaceUV(float2(pixel) + 0.5), rawDepth, UNITY_MATRIX_I_VP);
}

// The surface normal without normal maps, rebuilt from depth for horizon occlusion. Each axis takes the
// neighbour on the nearer side, so pixels at depth edges keep their own surface. Falls back to the shading
// normal when the two disagree about which side faces the camera.
half3 LoogaDeferredGeometricNormal(int2 pixel, half3 normalWS, half3 viewDirectionWS)
{
    float3 center = LoogaDeferredPositionAt(pixel);
    float3 toRight = LoogaDeferredPositionAt(pixel + int2(1, 0)) - center;
    float3 toLeft = center - LoogaDeferredPositionAt(pixel - int2(1, 0));
    float3 toUp = LoogaDeferredPositionAt(pixel + int2(0, 1)) - center;
    float3 toDown = center - LoogaDeferredPositionAt(pixel - int2(0, 1));
    float3 alongX = dot(toRight, toRight) < dot(toLeft, toLeft) ? toRight : toLeft;
    float3 alongY = dot(toUp, toUp) < dot(toDown, toDown) ? toUp : toDown;
    float3 geometricNormalWS = SafeNormalize(cross(alongX, alongY));
    geometricNormalWS = dot(geometricNormalWS, viewDirectionWS) < 0.0 ? -geometricNormalWS : geometricNormalWS;
    return dot(geometricNormalWS, normalWS) > 0.0 ? half3(geometricNormalWS) : normalWS;
}

// Screen-space contact shadow of the thin leaves that mark themselves in GBuffer1 G, such as the Looga Terrain
// procedural grass. Those leaves cast no shadow-map shadows, so a short march toward the main light through the depth
// buffer gives the leaf-on-leaf shading. x length in meters, y step count, z hit thickness in meters, w strength.
// The grass renderer sets it. A strength of 0 turns it off.
float4 _LoogaLeafContactShadows;
// 1 to 8 when the camera uses temporal antialiasing: the frame of an 8-frame noise cycle, so the march start changes
// every frame. 0 for a camera without temporal antialiasing: the march starts at the middle of the first step in every
// pixel. A fixed noise pattern showed as hatching on the blades, because no history averages it.
float _LoogaLeafContactShadowJitter;
// Distance fade of the leaf contact shadow: x the camera distance in meters where the fade starts, y the distance where
// the shadow ends. The march finds a hit or a miss in each pixel, so on far blades only a few pixels wide the shadow
// flickers as the blades or the camera move. y = 0 turns the fade off: the value when the grass renderer does not set it.
float4 _LoogaLeafContactShadowFade;

// Share of the leaf contact shadow at a world position: 1 before the fade, 0 after it.
half LoogaLeafContactShadowShare(float3 positionWS)
{
    float end = _LoogaLeafContactShadowFade.y;
    if (end <= 0.0) return 1.0h;
    float start = min(_LoogaLeafContactShadowFade.x, end);
    float cameraDistance = length(positionWS - GetCameraPositionWS());
    return (half)saturate((end - cameraDistance) / max(end - start, 0.001));
}

half LoogaLeafContactShadow(float3 positionWS, float3 lightDirectionWS, float2 pixel)
{
    int steps = max((int)_LoogaLeafContactShadows.y, 1);
    float3 stepWS = lightDirectionWS * (_LoogaLeafContactShadows.x / steps);
    // Interleaved gradient noise offsets the first step, so the temporal antialiasing averages the step bands. The
    // frame offset 5.588238 (Jimenez 2014) gives the cycle frames a low-discrepancy order. A random offset from the
    // clock gave a new pattern each frame, which the history could not average.
    float noise = 0.5;
    if (_LoogaLeafContactShadowJitter > 0.5)
    {
        float2 offset = 5.588238 * (_LoogaLeafContactShadowJitter - 1.0);
        noise = frac(52.9829189 * frac(dot(pixel + offset, float2(0.06711056, 0.00583715))));
    }
    float3 sampleWS = positionWS + stepWS * noise;
    float2 originPixel = floor(pixel);
    for (int index = 0; index < steps; index++)
    {
        sampleWS += stepWS;
        float2 uv = ComputeNormalizedDeviceCoordinates(sampleWS, UNITY_MATRIX_VP);
        if (any(uv <= 0.0) || any(uv >= 1.0)) break;
        float2 samplePixel = uv * _ScaledScreenParams.xy;
        // A step shorter than a pixel reads the depth of the start pixel. That depth belongs to the pixel center, not
        // to the sample, so the sample shadowed its own pixel when the march went away from the camera. Far ground
        // then went dark beyond one view depth, which showed as a hard line across the screen.
        if (all(floor(samplePixel) == originPixel)) continue;
        float rawDepth = LOAD_TEXTURE2D_X(_LoogaLightingDepthTexture, samplePixel).x;
        float sceneDepth = LinearEyeDepth(rawDepth, _ZBufferParams);
        float delta = LinearEyeDepth(sampleWS, UNITY_MATRIX_V) - sceneDepth;
        if (delta > 0.01 && delta < _LoogaLeafContactShadows.z)
        {
            // Near hits shade fully. Hits at the end of the march shade less, so the shadow edge is soft.
            return 1.0h - (half)(_LoogaLeafContactShadows.w * (1.0 - 0.5 * index / steps));
        }
    }
    return 1.0h;
}

half4 LoogaDeferredLightingFrag(Varyings input) : SV_Target
{
    UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
    float2 uv = input.texcoord;

#if defined(_LOOGA_SIMPLE_LIGHTING)
    uint2 tile = uint2(input.positionCS.xy) / LOOGA_LIGHTING_TILE_SIZE;
    [branch] if (_LoogaLightingTileKinds[tile.y * (uint)_LoogaLightingTileParameters.z + tile.x] != LOOGA_LIGHTING_TILE_SIMPLE)
        return 0.0h;
#endif

    float rawDepth = LOAD_TEXTURE2D_X(_LoogaLightingDepthTexture, input.positionCS.xy).x;
    #if UNITY_REVERSED_Z
        float depth = rawDepth;
    #else
        float depth = lerp(UNITY_NEAR_CLIP_VALUE, 1, rawDepth);
    #endif

    half sourceAlpha = SAMPLE_TEXTURE2D_X_LOD(_LoogaSourceColorTexture, sampler_LinearClamp, uv, 0).a;
    #if UNITY_REVERSED_Z
        half sceneAlpha = rawDepth != 0.0 ? 1.0h : 0.0h;
    #else
        half sceneAlpha = rawDepth != 1.0 ? 1.0h : 0.0h;
    #endif
    half outputAlpha = max(sourceAlpha, sceneAlpha);

    float3 positionWS = ComputeWorldSpacePosition(uv, depth, UNITY_MATRIX_I_VP);
    GBufferData gBufferData = UnpackLoogaGBuffers(input.positionCS.xy);
    half4 gbuffer3 = SAMPLE_TEXTURE2D_X_LOD(_LoogaSourceColorTexture, sampler_LinearClamp, uv, 0);
    uint meshRenderingLayers = 0xFFFFFFFFu;
    #if defined(_LIGHT_LAYERS)
        if (_LoogaHasRenderingLayersTexture != 0)
            meshRenderingLayers = LOAD_TEXTURE2D_X(_LoogaRenderingLayersTexture, input.positionCS.xy).x;
    #endif
    half4 shadowMask = _LoogaHasShadowMaskTexture != 0
        ? LOAD_TEXTURE2D_X(_LoogaShadowMaskTexture, input.positionCS.xy)
        : half4(1.0h, 1.0h, 1.0h, 1.0h);

    half3 albedo = gBufferData.baseColor;
    // The simple tiles have only Looga materials without other flags that change the light.
    uint materialFlags = IsSimpleLighting ? LOOGA_MATERIAL_FLAG_MARKER : gBufferData.materialFlags;
    bool isLoogaMaterial = (materialFlags & LOOGA_MATERIAL_FLAG_MARKER) != 0;

    bool isSpecularWorkflow = (materialFlags & kMaterialFlagSpecularSetup) != 0;
    bool specularHighlightsOff = (materialFlags & kMaterialFlagSpecularHighlightsOff) != 0;
    bool environmentReflectionsOff = isLoogaMaterial && (materialFlags & LOOGA_MATERIAL_FLAG_ENVIRONMENT_REFLECTIONS_OFF) != 0;
    bool hasAdvancedMaterialData = isLoogaMaterial && _LoogaAdvancedMaterialDataEnabled != 0 &&
        (materialFlags & LOOGA_MATERIAL_FLAG_ADVANCED_DATA) != 0;
    bool isDualLobe = hasAdvancedMaterialData && (materialFlags & LOOGA_MATERIAL_FLAG_DUAL_LOBE) != 0;
    bool receiveShadowsOff = (materialFlags & kMaterialFlagReceiveShadowsOff) != 0;
    half secondaryRoughness = 0.0;
    half lobeMix = 0.0;
    half4 modelParameters = GetDefaultLoogaModelParameters();

    if (hasAdvancedMaterialData)
        modelParameters = SAMPLE_TEXTURE2D_X_LOD(_LoogaModelParametersTexture, sampler_PointClamp, uv, 0);

    if (isDualLobe)
    {
        half4 materialExtras = SAMPLE_TEXTURE2D_X_LOD(_LoogaMaterialExtrasTexture, sampler_LinearClamp, uv, 0);
        secondaryRoughness = materialExtras.r;
        lobeMix = materialExtras.g;
    }

    half3 diffuseColor;
    half3 f0;
    half metallic = 0.0;

    if (isSpecularWorkflow)
    {
        f0 = gBufferData.specularColor;
        half reflectivity = ReflectivitySpecular(f0);
        diffuseColor = albedo * (1.0 - reflectivity);
    }
    else
    {
        half reflectivity = gBufferData.specularColor.r;
        metallic = saturate(MetallicFromReflectivity(reflectivity));
        f0 = lerp(kDielectricSpec.rgb, albedo, metallic);
        diffuseColor = albedo * (1.0 - reflectivity);
    }

    half materialOcclusion = gBufferData.occlusion;
    half gtbnOcclusion = 1.0;
    half3 bakedGIAndEmission = gbuffer3.rgb;
    bool appliesSkyVisibility;
    half transmissionMask = UnpackLoogaGBufferLightingAlpha(gbuffer3.a, appliesSkyVisibility);

    half4 ssssProfile = 0.0h;
    half4 ssssProfileExtra = 0.0h;
    bool hasScatteringProfiles = !IsSimpleLighting && _LoogaHasSSSSProfileTexture != 0;
    if (hasScatteringProfiles)
    {
        ssssProfile = SAMPLE_TEXTURE2D_X_LOD(_SSSSProfileTexture, sampler_LinearClamp, uv, 0);
        ssssProfileExtra = SAMPLE_TEXTURE2D_X_LOD(_SSSSProfileExtraTexture, sampler_LinearClamp, uv, 0);
    }
    // Thin leaves (Looga foliage) use the leaf transmission. GBuffer3 alpha then holds the transmission strength times
    // the leaf geometry term of the main light (LoogaFoliageGBufferPass.hlsl), and profile extra R the strength.
    // Metallic workflow Looga materials can mark a thin leaf in GBuffer1 G (PackLoogaThinLeafStrength), without the
    // SSSSProfile marker pass. The mark also tells whether the leaf takes the leaf contact shadow.
    bool gBufferLeafContact = false;
    half gBufferLeafStrength = isLoogaMaterial && !isSpecularWorkflow
        ? UnpackLoogaThinLeaf(gBufferData.specularColor.g, gBufferLeafContact)
        : 0.0h;
    bool isThinLeaf = gBufferLeafStrength > 0.004h ||
        (hasScatteringProfiles && IsLoogaThinLeafProfile(ssssProfileExtra.a));
    bool hasBacklighting = _LoogaBacklightingEnabled != 0 && transmissionMask > 0.0001h && ssssProfile.a > 0.001h &&
        !isThinLeaf;
    half3 ssssColor = ssssProfile.rgb;
    float ssssWidth = ssssProfile.a * 5.0; // Unpack from 0-1
    half ambientScatterStrength = ssssProfileExtra.r * 5.0; // Unpack from 0-1
    half transmissionShadowSoftness = ssssProfileExtra.g;
    half backlightRimPower;
    half backlightDistortion;
    UnpackLoogaBacklightShape(ssssProfileExtra.b, backlightRimPower, backlightDistortion);

    half3 normalWS = SafeNormalize(gBufferData.normalWS);
    half3 bentNormalWS = normalWS;

    if (_LoogaGTBNEnabled != 0)
    {
        half4 gtbnData = SAMPLE_TEXTURE2D_X_LOD(_GTBNTexture, sampler_PointClamp, uv, 0);
        gtbnOcclusion = saturate(gtbnData.a);
        half3 packedGTBN = gtbnData.rgb * 2.0 - 1.0;
        half3 gtbnBentNormalWS = SafeNormalize(packedGTBN);
        gtbnBentNormalWS = dot(gtbnBentNormalWS, normalWS) > 0.0 ? gtbnBentNormalWS : normalWS;

        if (_LoogaBentNormalsEnabled != 0)
        {
            half bentNormalStrength = saturate((1.0 - gtbnOcclusion) * 4.0);
            bentNormalWS = SafeNormalize(lerp(normalWS, gtbnBentNormalWS, bentNormalStrength));
        }

        int debugMode = IsSimpleLighting ? 0 : _LoogaGTBNDebugMode;
        if (debugMode == 1)
            return half4(half3(gtbnData.a, gtbnData.a, gtbnData.a), outputAlpha);

        if (debugMode == 2)
            return half4(half3(1.0 - gtbnData.a, 1.0 - gtbnData.a, 1.0 - gtbnData.a), outputAlpha);

        if (debugMode == 3)
            return half4(gtbnBentNormalWS * 0.5h + 0.5h, outputAlpha);

        if (debugMode == 4)
            return half4(saturate(abs(bentNormalWS - normalWS) * 4.0), outputAlpha);

        if (debugMode == 5)
            return half4(half3(materialOcclusion, materialOcclusion, materialOcclusion), outputAlpha);

        if (debugMode == 6)
        {
            half combinedOcclusionDebug = saturate(materialOcclusion * gtbnOcclusion);
            return half4(half3(combinedOcclusionDebug, combinedOcclusionDebug, combinedOcclusionDebug), outputAlpha);
        }
    }

    AmbientOcclusionFactor aoFactor = GetScreenSpaceAmbientOcclusion(uv);
    half indirectSurfaceOcclusion = min(materialOcclusion, aoFactor.indirectAmbientOcclusion);
    half combinedOcclusion = saturate(indirectSurfaceOcclusion * gtbnOcclusion);
    // GetMainLight/GetAdditionalLight already apply URP's direct SSAO. The model
    // input only carries GTBN so direct ambient occlusion is not evaluated twice.
    half directOcclusion = gtbnOcclusion;

    half smoothness = gBufferData.smoothness;
    half perceptualRoughness = 1.0 - smoothness;

    half3 viewDirectionWS = SafeNormalize(GetCameraPositionWS() - positionWS);
    float NoV = saturate(dot(normalWS, viewDirectionWS));
    LoogaSetSpecularEnergyCompensation(f0, perceptualRoughness, NoV);

    float3 finalColor = 0;
    float4 shadowCoord = TransformWorldToShadowCoord(positionWS);

    // Evaluate Main Light
    InputData lightInput = (InputData)0;
    lightInput.positionWS = positionWS;
    lightInput.normalWS = normalWS;
    lightInput.viewDirectionWS = viewDirectionWS;
    lightInput.normalizedScreenSpaceUV = uv;
    lightInput.shadowCoord = shadowCoord;

    Light mainLight = GetMainLight(lightInput, shadowMask, aoFactor);
    // Clouds take sunlight away before it reaches the world, so this also dims the light through leaves.
    mainLight.color *= GetLoogaCloudShadow(positionWS);
    if (receiveShadowsOff)
        mainLight.shadowAttenuation = 1.0;
    if (gBufferLeafContact && gBufferLeafStrength > 0.004h && _LoogaLeafContactShadows.w > 0.0 &&
        mainLight.shadowAttenuation > 0.0)
    {
        half contactShare = LoogaLeafContactShadowShare(positionWS);
        if (contactShare > 0.0h)
        {
            mainLight.shadowAttenuation *= lerp(1.0h,
                LoogaLeafContactShadow(positionWS, mainLight.direction, input.positionCS.xy), contactShare);
        }
    }
    // Canopy shadow of metallic workflow Looga materials in GBuffer1 B (PackLoogaCanopyShadow).
    if (isLoogaMaterial && !isSpecularWorkflow)
        mainLight.shadowAttenuation *= 1.0h - gBufferData.specularColor.b;
    float3 mainRadiance = mainLight.color * mainLight.shadowAttenuation * mainLight.distanceAttenuation;
    half3 directF0 = specularHighlightsOff ? half3(0.0, 0.0, 0.0) : f0;

    // NEW: Call the master global switch function
    #if defined(_LIGHT_LAYERS)
        bool mainLightMatchesLayers = IsMatchingLightLayer(mainLight.layerMask, meshRenderingLayers);
    #else
        bool mainLightMatchesLayers = true;
    #endif

    if (mainLightMatchesLayers)
        finalColor += EvaluateGlobalLoogaLighting(diffuseColor, directF0, perceptualRoughness, normalWS, GetLoogaMainLightDirectOcclusion(directOcclusion), viewDirectionWS, NoV, mainLight.direction, mainRadiance, modelParameters);

    // Add Transmission for the Sun
    if (mainLightMatchesLayers && hasBacklighting)
    {
        finalColor += EvaluateTransmission(ssssColor, ssssWidth, ambientScatterStrength,
            transmissionShadowSoftness, backlightRimPower, backlightDistortion,
            mainLight.direction, viewDirectionWS, normalWS,
            mainLight.color * mainLight.distanceAttenuation, mainLight.shadowAttenuation,
            transmissionMask);
    }
    if (mainLightMatchesLayers && isDualLobe)
    {
        finalColor += EvaluateSecondaryGGXLobe(directF0, secondaryRoughness, normalWS, mainLight.direction, viewDirectionWS, NoV, mainRadiance, lobeMix);
    }

    // LightSwarm already holds the light of all local lights, also through leaves. It has no light through thin skin yet.
    bool hasLightSwarm = !IsSimpleLighting && _LoogaLightSwarm != 0;
    [branch] if (hasLightSwarm)
    {
        finalColor += LoadLoogaLightSwarm(input.positionCS.xy, diffuseColor) * GetLoogaGTBNDirectOcclusion(directOcclusion) *
            aoFactor.directAmbientOcclusion;
    }
    else if (!IsSimpleLighting)
    {
        finalColor += EvaluateLoogaAdditionalLights(diffuseColor, directF0, perceptualRoughness, normalWS, directOcclusion, viewDirectionWS, NoV, modelParameters, lightInput, shadowMask, aoFactor, meshRenderingLayers, receiveShadowsOff, isDualLobe, secondaryRoughness, lobeMix);
    }
    if (hasBacklighting && !hasLightSwarm)
    {
        finalColor += EvaluateLoogaAdditionalBacklights(lightInput, shadowMask, aoFactor,
            meshRenderingLayers, ssssColor, ssssWidth, ambientScatterStrength,
            transmissionShadowSoftness, backlightRimPower, backlightDistortion,
            normalWS, viewDirectionWS, transmissionMask, receiveShadowsOff);
    }

    if (isThinLeaf)
    {
        // The leaf color is the transmittance color, so the light through a leaf keeps the hue of that leaf.
        if (mainLightMatchesLayers)
        {
            finalColor += EvaluateLoogaLeafTransmission(albedo, transmissionMask, viewDirectionWS,
                mainLight.direction, mainLight.color * mainLight.distanceAttenuation * mainLight.shadowAttenuation);
        }

        // The G-buffer keeps no leaf normal, so the additional lights use the shading normal in its place.
        half leafStrength = gBufferLeafStrength > 0.004h
            ? gBufferLeafStrength
            : ssssProfileExtra.r * LOOGA_THIN_LEAF_STRENGTH_RANGE;
        // LightSwarm finds a leaf only with the mark in GBuffer1 G.
        [branch] if (!IsSimpleLighting && (!hasLightSwarm || gBufferLeafStrength <= 0.004h))
        {
            finalColor += EvaluateLoogaAdditionalLeafTransmissions(lightInput, shadowMask, aoFactor,
                meshRenderingLayers, albedo * leafStrength, normalWS, viewDirectionWS, receiveShadowsOff);
        }
    }

    // Sky visibility of the G-buffer baked light (PackLoogaGBufferLighting), once per pixel at the shading normal that
    // the G-buffer used. The sky reflection below reuses the value (GetLoogaPixelSkyVisibility).
    half bakedSkyVisibility = appliesSkyVisibility ? GetLoogaPixelSkyVisibility(positionWS, normalWS) : 1.0h;
    // The G-buffer light is the open ambient light on the surface. Its ratio to the global illumination replaces the
    // ambient light and its sky visibility. The sky reflection keeps the sky visibility.
    half3 bakedLightScale = bakedSkyVisibility;
    half indirectOcclusionStrength = _GTBNIndirectLightStrength;
    if (_LoogaGiEnabled != 0)
    {
        half4 globalIllumination = LOAD_TEXTURE2D_X(_LoogaGiTexture, input.positionCS.xy);
        half3 openLight = max(SampleSH9(_LoogaGiAmbient, float3(normalWS)), 1.0e-4);
        // The G-buffer light of a thin leaf is the light on its front plus the light through it (LoogaFoliageGBuffer.hlsl).
        if (_LoogaGiLeafLight != 0 && _LoogaBacklightingEnabled != 0 && gBufferLeafStrength > 0.004h)
        {
            openLight += gBufferLeafStrength * max(SampleSH9(_LoogaGiAmbient, -float3(normalWS)), 0.0);
            indirectOcclusionStrength *= lerp(1.0h, LOOGA_GI_LEAF_OCCLUSION, globalIllumination.a);
        }
        if (_LoogaGiNearLight != 0 && (appliesSkyVisibility || isLoogaMaterial))
        {
            // This light needs no more occlusion, so it does not go through the G-buffer light, which gets the occlusion below. The ratio
            // of the other branches is also not stable for it: nearby surfaces light directions that have almost no ambient light.
            half3 surfaceColor = diffuseColor * materialOcclusion * globalIllumination.a;
            finalColor += surfaceColor * globalIllumination.rgb;
            if (appliesSkyVisibility)
                bakedLightScale *= 1.0h - globalIllumination.a;
            else
            {
                half3 ambientLight = openLight * GetLoogaPixelSkyVisibility(positionWS, normalWS);
                bakedGIAndEmission = max(bakedGIAndEmission - surfaceColor * ambientLight, 0.0h);
            }
        }
        else if (appliesSkyVisibility)
            bakedLightScale = lerp(bakedLightScale, globalIllumination.rgb / openLight, globalIllumination.a);
        else if (isLoogaMaterial)
        {
            // A surface that glows holds its emission and its ambient light in one value (PackLoogaGBufferLighting).
            // This takes the ambient light out and adds the global illumination.
            half3 ambientLight = openLight * GetLoogaPixelSkyVisibility(positionWS, normalWS);
            half3 change = diffuseColor * materialOcclusion * (globalIllumination.rgb - ambientLight);
            bakedGIAndEmission = max(bakedGIAndEmission + change * globalIllumination.a, 0.0h);
        }
        if (!IsSimpleLighting && _LoogaGiEnabled == 2)
            return half4(lerp(openLight * bakedSkyVisibility, globalIllumination.rgb, globalIllumination.a), 1.0h);
    }

    // NEW: Call the master indirect switch function
    half indirectOcclusion = GetLoogaMetalIndirectOcclusion(combinedOcclusion, metallic);
    if (isLoogaMaterial && !environmentReflectionsOff)
    {
        [branch] if (_LoogaReflectionsEnabled != 0)
        {
            [branch] if (LOAD_TEXTURE2D(_LoogaReflectionTileMap, uint2(input.positionCS.xy) / 8u).r > 0.0)
                s_LoogaTracedReflection = LOAD_TEXTURE2D_X(_LoogaReflectionTexture, input.positionCS.xy);
        }
        half3 geometricNormalWS = LoogaDeferredGeometricNormal(input.positionCS.xy, normalWS, viewDirectionWS);
        finalColor += EvaluateGlobalLoogaIndirect(f0, perceptualRoughness, indirectOcclusion, viewDirectionWS, normalWS, bentNormalWS, geometricNormalWS, NoV, positionWS, uv, modelParameters);
    }
    half3 bakedLightingOcclusion = 1.0;
    #if defined(_SCREEN_SPACE_OCCLUSION)
        // GBuffer3 already contains material AO. Match URP ClusterDeferred by
        // applying only the extra correction needed when SSAO is more occluded.
        bakedLightingOcclusion = aoFactor.indirectAmbientOcclusion < materialOcclusion
            ? aoFactor.indirectAmbientOcclusion * rcp(max(materialOcclusion, HALF_MIN))
            : 1.0;
    #endif
    // Multi-bounce: bright surfaces return light that inter-reflects in their creases, so GTAO darkens them
    // less, and tints what remains with their albedo.
    if (_LoogaGTBNEnabled != 0)
        bakedLightingOcclusion *= lerp(1.0, GTAOMultiBounce(gtbnOcclusion, albedo), indirectOcclusionStrength);
    finalColor += bakedGIAndEmission * bakedLightingOcclusion * bakedLightScale;
    // Interior fill: readability light in sky-occluded interiors while the viewer is adapted to daylight.
    finalColor += albedo * (1.0h - metallic) * GetLoogaInteriorFill(positionWS, normalWS);

    return half4(finalColor, outputAlpha);
}

half4 LoogaDeferredStencilClearFrag(Varyings input) : SV_Target
{
    return 0;
}
#endif
