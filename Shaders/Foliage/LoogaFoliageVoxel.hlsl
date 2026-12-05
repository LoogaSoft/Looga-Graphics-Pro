#ifndef LOOGA_FOLIAGE_VOXEL_INCLUDED
#define LOOGA_FOLIAGE_VOXEL_INCLUDED

// Voxel foliage: a tree as baked voxels (InstanceVoxelAsset), drawn as one box for each instance.
// The fragment marches the grid inside the box. Each voxel holds an extinction (from the leaf and bark area in it),
// an albedo, a normal, a leaf transmission, an occlusion, a smoothness and a leaf share.
// A pixel takes the first sample where the opacity along the ray passes a noise value (stochastic coverage).
// TAA averages the noise, so a voxel that is half full covers half of the pixels.
// The grid level makes one voxel about one to two pixels (main view) or one shadow texel (shadow views).
// The shadow views march along the view direction of the light, with a fixed noise value for each texel.
// The cached shadow pages then keep their content.
//
// Include after LoogaFoliageCore.hlsl. The shader defines LOOGA_FOLIAGE_EXTRA_CBUFFER_FIELDS with the voxel fields.
// Material values (InstanceVoxelAsset.ApplyTo):
//   _VoxelGridMin  xyz grid minimum in object space, w level count
//   _VoxelGridSize xyz grid size in object space, w level 0 voxel size
//   _VoxelParams   x extinction (per object meter) of a density value of 1, with the extinction scale;
//                  y shadow threshold scale

TEXTURE3D(_VoxelAlbedo);   // rgb albedo (sRGB format)
TEXTURE3D(_VoxelDensity);  // r extinction / _VoxelParams.x
TEXTURE3D(_VoxelNormal);   // rgb object leaf axis * 0.5 + 0.5 (length 0.5 + 0.5 * agreement), a leaf transmission
TEXTURE3D(_VoxelSurface);  // r occlusion, g smoothness, b leaf share
SAMPLER(sampler_linear_clamp_LoogaVoxel);

// The longest march: the diagonal of a 128-cell grid at level 0.
#define LOOGA_VOXEL_MAX_STEPS 224

// Interleaved gradient noise (Jimenez 2014), from 0 to 1.
float LoogaVoxelNoise(float2 pixel)
{
    return frac(52.9829189 * frac(dot(pixel, float2(0.06711056, 0.00583715))));
}

// A pixel offset that changes with the TAA jitter of the projection, so the noise changes each frame.
// Without TAA the jitter is zero and the noise stays still.
float2 LoogaVoxelNoiseOffset()
{
    float seed = frac(dot(float2(UNITY_MATRIX_P._m02, UNITY_MATRIX_P._m12), float2(4096.7, 8191.3)));
    return float2(seed * 97.0, seed * 59.0);
}

float LoogaVoxelExtinction(float3 uvw, float level)
{
    float density = SAMPLE_TEXTURE3D_LOD(_VoxelDensity, sampler_linear_clamp_LoogaVoxel, uvw, level).r;
    return density * _VoxelParams.x;
}

// The entry and exit distances of a ray through the grid box (object space). False when the ray misses the box.
bool LoogaVoxelRayBox(float3 origin, float3 direction, out float enter, out float leave)
{
    float3 inverse = 1.0 / (abs(direction) > 1e-6 ? direction : (direction >= 0.0 ? 1e-6 : -1e-6));
    float3 a = (_VoxelGridMin.xyz - origin) * inverse;
    float3 b = (_VoxelGridMin.xyz + _VoxelGridSize.xyz - origin) * inverse;
    float3 near = min(a, b);
    float3 far = max(a, b);
    enter = max(max(near.x, near.y), near.z);
    leave = min(min(far.x, far.y), far.z);
    return leave > max(enter, 0.0);
}

// The grid level whose voxel covers a world footprint (meters): one level 0 voxel is _VoxelGridSize.w object meters.
float LoogaVoxelLevel(float footprint)
{
    float scale = length(UNITY_MATRIX_M._m00_m10_m20);
    float voxel = max(_VoxelGridSize.w * scale, 1e-5);
    return clamp(floor(log2(max(footprint / voxel, 1.0))), 0.0, max(_VoxelGridMin.w - 1.0, 0.0));
}

// Marches from enter to leave at one level. True with the hit distance when the opacity passes the threshold.
bool LoogaVoxelMarch(float3 origin, float3 direction, float enter, float leave, float level, float threshold, out float hit)
{
    float step = _VoxelGridSize.w * exp2(level);
    enter = max(enter, 0.0);
    int count = clamp((int)ceil((leave - enter) / step), 0, LOOGA_VOXEL_MAX_STEPS);
    float transmittance = 1.0;
    hit = leave;
    [loop]
    for (int index = 0; index < count; index++)
    {
        float rayDistance = enter + (index + 0.5) * step;
        float3 uvw = (origin + direction * rayDistance - _VoxelGridMin.xyz) / _VoxelGridSize.xyz;
        transmittance *= exp(-LoogaVoxelExtinction(uvw, level) * step);
        if (1.0 - transmittance >= threshold)
        {
            hit = rayDistance;
            return true;
        }
    }
    return false;
}

struct LoogaVoxelAttributes
{
    float4 positionOS : POSITION;
    UNITY_VERTEX_INPUT_INSTANCE_ID
};

struct LoogaVoxelVaryings
{
    float4 positionCS : SV_POSITION;
    float3 positionWS : TEXCOORD0;
    // Position relative to the camera. Far from the world origin the world position steps by about half a millimeter,
    // so its screen derivatives are noise for a small texel.
    float3 positionRWS : TEXCOORD1;
    UNITY_VERTEX_INPUT_INSTANCE_ID
};

LoogaVoxelVaryings LoogaVoxelVertex(LoogaVoxelAttributes input)
{
    UNITY_SETUP_INSTANCE_ID(input);
    LoogaVoxelVaryings output = (LoogaVoxelVaryings)0;
    UNITY_TRANSFER_INSTANCE_ID(input, output);
    output.positionWS = TransformObjectToWorld(input.positionOS.xyz);
    output.positionRWS = output.positionWS - GetCameraPositionWS();
    output.positionCS = TransformWorldToHClip(output.positionWS);
    return output;
}

// The camera ray of a box pixel: true with the object-space hit, the grid level and the hit depth.
bool LoogaVoxelCameraHit(LoogaVoxelVaryings input, out float3 hitOS, out float level, out float depth)
{
    float3 cameraOS = TransformWorldToObject(_WorldSpaceCameraPos);
    float3 directionOS = normalize(TransformWorldToObject(input.positionWS) - cameraOS);
    float enter, leave;
    hitOS = 0;
    level = 0;
    depth = 0;
    if (!LoogaVoxelRayBox(cameraOS, directionOS, enter, leave)) return false;

    // The level from the pixel size at the box entry: one voxel about one to two pixels.
    float3 entryWS = TransformObjectToWorld(cameraOS + directionOS * max(enter, 0.0));
    float pixelWorld = IsPerspectiveProjection() ?
        distance(entryWS, _WorldSpaceCameraPos) * 2.0 / (UNITY_MATRIX_P._m11 * _ScreenParams.y) :
        2.0 / (UNITY_MATRIX_P._m11 * _ScreenParams.y);
    level = LoogaVoxelLevel(2.0 * pixelWorld);
    float threshold = max(LoogaVoxelNoise(input.positionCS.xy + LoogaVoxelNoiseOffset()), 0.02);
    float hit;
    if (!LoogaVoxelMarch(cameraOS, directionOS, enter, leave, level, threshold, hit)) return false;

    hitOS = cameraOS + directionOS * hit;
    float4 hitCS = TransformWorldToHClip(TransformObjectToWorld(hitOS));
    depth = hitCS.z / hitCS.w;
    return true;
}

#if defined(LOOGA_VOXEL_GBUFFER)
LoogaGBufferOutput LoogaVoxelGBufferFragment(LoogaVoxelVaryings input, out float depth : SV_Depth)
{
    UNITY_SETUP_INSTANCE_ID(input);
#if defined(LOD_FADE_CROSSFADE)
    LODFadeCrossFade(input.positionCS);
#endif
    float3 hitOS;
    float level;
    if (!LoogaVoxelCameraHit(input, hitOS, level, depth)) discard;

    float3 positionWS = TransformObjectToWorld(hitOS);
    float3 uvw = (hitOS - _VoxelGridMin.xyz) / _VoxelGridSize.xyz;
    half3 albedo = (half3)SAMPLE_TEXTURE3D_LOD(_VoxelAlbedo, sampler_linear_clamp_LoogaVoxel, uvw, level).rgb;
    float4 normalData = SAMPLE_TEXTURE3D_LOD(_VoxelNormal, sampler_linear_clamp_LoogaVoxel, uvw, level);
    float4 surfaceData = SAMPLE_TEXTURE3D_LOD(_VoxelSurface, sampler_linear_clamp_LoogaVoxel, uvw, level);
    float3 viewWS = GetWorldSpaceNormalizeViewDir(positionWS);
    float3 normalOS = normalData.xyz * 2.0 - 1.0;
    float normalLength = length(normalOS);
    float3 normalWS = normalLength > 0.1 ? TransformObjectToWorldNormal(normalOS) : viewWS;
    // The leaf axis has no side: like a two-sided leaf of the mesh, it takes the side that faces the viewer.
    normalWS = dot(normalWS, viewWS) >= 0.0 ? normalWS : -normalWS;

    FoliageVaryings shading = (FoliageVaryings)0;
    shading.positionCS = float4(input.positionCS.xy, depth, 1.0);
    shading.positionWS = positionWS;
    shading.normalWS = normalWS;
    OUTPUT_SH4(positionWS, normalWS, viewWS, shading.vertexSH, shading.probeOcclusion);

    // The region grade of the tree (Looga Instancing placement data) and the leaf variation of the leaf voxels.
    half3 surfaceAlbedo = VegetationGradeColor(albedo, LoogaFoliageGradeShade());
    {
        float3 pivot = UNITY_MATRIX_M._m03_m13_m23;
        float3 q = hitOS / max(_LeafVariation.w, 0.1) + frac(pivot * 0.01731) * 97.0;
        float value = LoogaFoliageLeafNoise(q) * 0.65 + LoogaFoliageLeafNoise(q * 2.7 + 17.3) * 0.35;
        float hue = LoogaFoliageLeafNoise(q * 0.8 + 43.1) * 0.65 + LoogaFoliageLeafNoise(q * 2.3 + 71.9) * 0.35;
        float2 variation = clamp(float2(value, hue) * 3.0 - 1.5, -1.0, 1.0);
        surfaceAlbedo = lerp(surfaceAlbedo, LoogaFoliageVaryLeaf(surfaceAlbedo, variation), (half)saturate(surfaceData.b));
    }
    half occlusion = (half)saturate(surfaceData.r);
    half smoothness = (half)saturate(surfaceData.g);
    half transmission = (half)(normalData.w * _TransmissionStrength);
    half metallic = 0.0h;
    half3 specularF0 = kDielectricSpec.rgb;
    half3 visibleNormalWS = dot(normalWS, viewWS) >= 0.0 ? normalWS : -normalWS;
    ApplyLoogaDBuffer(shading.positionCS, surfaceAlbedo, normalWS, metallic, specularF0, occlusion, smoothness);
    half3 diffuseColor = GetLoogaDiffuseColor(surfaceAlbedo, metallic, specularF0);
    half perceptualRoughness = 1.0 - smoothness;
    half4 modelParameters = LOOGA_SAMPLE_MODEL_PARAMETERS(float2(0, 0));
    half3 bakedGI;
    half4 shadowMask;
    LOOGA_SAMPLE_UNOCCLUDED_BAKED_LIGHTING(shading, normalWS, perceptualRoughness, modelParameters, bakedGI, shadowMask);
    half3 ambientDiffuse = EvaluateLoogaBakedDiffuse(diffuseColor, bakedGI, occlusion);
    half3 backBakedGI;
    half4 backShadowMask;
    LOOGA_SAMPLE_UNOCCLUDED_BAKED_LIGHTING(shading, -normalWS, perceptualRoughness, modelParameters, backBakedGI,
        backShadowMask);
    ambientDiffuse += EvaluateLoogaLeafAmbientTransmission(surfaceAlbedo * transmission, backBakedGI, occlusion);

    // Normal spread: the stored axis length is 0.5 + 0.5 * agreement (1 = leaves on one axis, 0 = all directions).
    // The aligned share takes the light of the axis. The other leaves take the mean light of two-sided leaves in all
    // directions that turn to the viewer: (1 + V.L) / 4. The deferred pass lights the axis, so the albedo of the
    // direct light takes the ratio (darker only; the ambient light above keeps the full albedo).
    float3 lightWS = _MainLightPosition.xyz;
    half aligned = (half)saturate(normalLength * 2.0 - 1.0);
    half meanLight = (half)saturate(dot(normalWS, lightWS));
    half spreadLight = aligned * meanLight + (1.0h - aligned) * (half)(0.25 * (1.0 + dot(viewWS, lightWS)));
    half directScale = meanLight > spreadLight ? spreadLight / meanLight : 1.0h;

    LoogaGBufferOutput output;
    output.GBuffer0 = half4(surfaceAlbedo * directScale, PackLoogaMaterialFlags(GetLoogaCommonMaterialFlags()));
    output.GBuffer1 = half4(PackLoogaGBufferSpecular(metallic, specularF0), occlusion);
    output.GBuffer2 = half4(PackGBufferNormal(normalWS), smoothness);
    // The deferred pass has no leaf normal, so the leaf geometry term of the main light goes into the alpha.
    output.GBuffer3 = PackLoogaGBufferLighting(0.0h, ambientDiffuse,
        transmission * LoogaLeafTransmissionGeometry(visibleNormalWS, _MainLightPosition.xyz), shading.positionWS,
        normalWS);
    FillLoogaGBufferExtraOutputs(output, depth, shadowMask);
    return output;
}
#endif

#if defined(LOOGA_VOXEL_DEPTH)
half4 LoogaVoxelDepthFragment(LoogaVoxelVaryings input, out float depth : SV_Depth) : SV_Target
{
    UNITY_SETUP_INSTANCE_ID(input);
#if defined(LOD_FADE_CROSSFADE)
    LODFadeCrossFade(input.positionCS);
#endif
    float3 hitOS;
    float level;
    if (!LoogaVoxelCameraHit(input, hitOS, level, depth)) discard;

    return half4(depth, 0, 0, 0);
}
#endif

#if defined(LOOGA_VOXEL_SHADOW)
LoogaVoxelVaryings LoogaVoxelShadowVertex(LoogaVoxelAttributes input)
{
    LoogaVoxelVaryings output = LoogaVoxelVertex(input);
#if UNITY_REVERSED_Z
    output.positionCS.z = min(output.positionCS.z, output.positionCS.w * UNITY_NEAR_CLIP_VALUE);
#else
    output.positionCS.z = max(output.positionCS.z, output.positionCS.w * UNITY_NEAR_CLIP_VALUE);
#endif
    return output;
}

// The direction that the light travels, from the view projection of this shadow draw (orthographic): the world
// direction along which the clip x and y do not change, toward greater depth. The page writes use a matrix for each
// level, and _LightDirection and UNITY_MATRIX_V do not always belong to that view.
float3 LoogaVoxelLightTravelWS()
{
#if defined(LOOGA_SHADOW_PAGE_WRITE)
    float4x4 viewProjection = _LoogaPageWriteViewProjections[LoogaPageWriteLevel];
#else
    float4x4 viewProjection = UNITY_MATRIX_VP;
#endif
    float3 travel = normalize(cross(viewProjection[0].xyz, viewProjection[1].xyz));
#if UNITY_REVERSED_Z
    if (dot(viewProjection[2].xyz, travel) > 0.0) travel = -travel;
#else
    if (dot(viewProjection[2].xyz, travel) < 0.0) travel = -travel;
#endif
    return travel;
}

// The shadow depth of this texel: a march along the light through the box, at the level of the texel size, with a
// fixed noise threshold for each texel. The texel size is the box position change across the texel, without the part
// along the light. Call it before a discard: it uses derivatives.
bool LoogaVoxelShadowDepth(LoogaVoxelVaryings input, float2 texel, out float3 hitWS)
{
    float3 travelWS = LoogaVoxelLightTravelWS();
    float3 stepX = ddx(input.positionRWS);
    float3 stepY = ddy(input.positionRWS);
    stepX -= travelWS * dot(stepX, travelWS);
    stepY -= travelWS * dot(stepY, travelWS);
    float level = LoogaVoxelLevel(max(length(stepX), length(stepY)));

    float3 directionOS = normalize(TransformWorldToObjectDir(travelWS));
    float3 pointOS = TransformWorldToObject(input.positionWS);
    // The whole line through the texel: start beyond the grid on the light side.
    float3 originOS = pointOS - directionOS * dot(_VoxelGridSize.xyz, 1.0);
    float enter, leave;
    hitWS = 0;
    if (!LoogaVoxelRayBox(originOS, directionOS, enter, leave)) return false;

    float hit;
    // A shadow texel is either in shadow or not, and the soft shadow filter spreads a partly opaque edge thin, so the
    // threshold takes the shadow threshold scale of the asset (_VoxelParams.y, less than 1 = fuller shadows).
    float threshold = max(LoogaVoxelNoise(texel) * _VoxelParams.y, 0.02);
    if (!LoogaVoxelMarch(originOS, directionOS, enter, leave, level, threshold, hit)) return false;

    hitWS = TransformObjectToWorld(originOS + directionOS * hit);
    return true;
}

float LoogaVoxelClipDepth(float3 positionWS)
{
    float4 positionCS = TransformWorldToHClip(positionWS);
#if UNITY_REVERSED_Z
    positionCS.z = min(positionCS.z, positionCS.w * UNITY_NEAR_CLIP_VALUE);
#else
    positionCS.z = max(positionCS.z, positionCS.w * UNITY_NEAR_CLIP_VALUE);
#endif
    return positionCS.z / positionCS.w;
}

#if defined(LOOGA_SHADOW_PAGE_WRITE)
half4 LoogaVoxelShadowPageFragment(LoogaVoxelVaryings input) : SV_Target
{
    UNITY_SETUP_INSTANCE_ID(input);
    float3 hitWS;
    bool found = LoogaVoxelShadowDepth(input, (float2)LoogaPageWriteGlobalTexel(input.positionCS), hitWS);
    float depth = LoogaVoxelClipDepth(hitWS);
    // The bias uses derivatives: before the discard.
    float bias = LoogaShadowPageWriteBias(depth);
    if (!found) discard;

    LoogaShadowPageWrite(float4(input.positionCS.xy, depth, 1.0), bias);
    return 0;
}
#else
half4 LoogaVoxelShadowFragment(LoogaVoxelVaryings input, out float depth : SV_Depth) : SV_Target
{
    UNITY_SETUP_INSTANCE_ID(input);
    float3 hitWS;
    bool found = LoogaVoxelShadowDepth(input, input.positionCS.xy, hitWS);
    float3 towardLight = -LoogaVoxelLightTravelWS();
    depth = LoogaVoxelClipDepth(ApplyShadowBias(hitWS, towardLight, towardLight));
    if (!found) discard;

    return 0;
}
#endif
#endif

#endif
