#ifndef LOOGA_VEGETATION_WIND_FIELD_INCLUDED
#define LOOGA_VEGETATION_WIND_FIELD_INCLUDED
float4 _LoogaFieldDirection;
float4 _LoogaFieldGust;
float4 _LoogaFieldWave;
float4 _LoogaFieldPreviousDirection;
float4 _LoogaFieldPreviousGust;
float4 _LoogaFieldPreviousWave;
int _LoogaFieldVolumeCount;
int _LoogaFieldPreviousVolumeCount;
float4 _LoogaFieldPositions[8];
float4 _LoogaFieldDirections[8];
float4 _LoogaFieldPreviousPositions[8];
float4 _LoogaFieldPreviousDirections[8];

float VegetationFieldHash(float2 cell)
{
    float3 value = frac(cell.xyx * 0.1031);
    value += dot(value, value.yzx + 33.33);
    return frac((value.x + value.y) * value.z);
}

// Smooth value noise in [0, 1].
float VegetationFieldNoise(float2 position)
{
    float2 cell = floor(position);
    float2 f = position - cell;
    f = f * f * (3 - 2 * f);
    float bottom = lerp(VegetationFieldHash(cell), VegetationFieldHash(cell + float2(1, 0)), f.x);
    float top = lerp(VegetationFieldHash(cell + float2(0, 1)), VegetationFieldHash(cell + float2(1, 1)), f.x);
    return lerp(bottom, top, f.y);
}

// Gradient noise with a mean of 0 and a standard deviation near VegetationFieldGradientSpread. The gradients come from
// the hash with no trigonometry. Unlike value noise it has no grid-aligned ridges, so a soft threshold of it gives
// round, irregular outlines and no straight edges.
float VegetationFieldGradientCorner(float2 cell, float2 offset)
{
    float hash = VegetationFieldHash(cell);
    return dot(float2(hash, frac(hash * 43.7)) * 2 - 1, offset);
}

float VegetationFieldGradientNoise(float2 position)
{
    float2 cell = floor(position);
    float2 f = position - cell;
    float2 u = f * f * f * (f * (f * 6 - 15) + 10);
    float bottom = lerp(VegetationFieldGradientCorner(cell, f),
        VegetationFieldGradientCorner(cell + float2(1, 0), f - float2(1, 0)), u.x);
    float top = lerp(VegetationFieldGradientCorner(cell + float2(0, 1), f - float2(0, 1)),
        VegetationFieldGradientCorner(cell + float2(1, 1), f - float2(1, 1)), u.x);
    return lerp(bottom, top, u.y);
}

// Standard deviation of the 0.7 + 0.3 octave sum of VegetationFieldGradientNoise, measured over a large area.
static const float VegetationFieldGradientSpread = 0.133;

// Gust strength in [0, 1] that travels downwind at Frequency x Wavelength / 2 pi meters per second. Shape is the
// gust size in meters, the share of the ground in a gust and the strength of the waves inside a gust.
// With a coverage above 0, gusts are soft patches of strong wind between calm areas, as on a real field. The patches
// are wider across the wind than along it, and they change shape while they travel. Inside a patch, smaller soft
// ripples at Gust Wavelength roll downwind. Both are smooth noise with wide transitions, so no edge or band line
// moves over the plants. A coverage of 0 gives the old even train of fronts.
float VegetationFieldGust(float2 position, float2 flow, float time, float frequency, float wavelength, float3 shape)
{
    float speed = frequency * wavelength / 6.283185;
    float2 drift = position - flow * (speed * time);
    float bend = VegetationFieldNoise(drift / (wavelength * 2.3));
    float front = 0.5 + 0.5 * sin((dot(drift, flow) / wavelength + bend * 0.6) * 6.283185);
    if (shape.y <= 0)
    {
        float patch = VegetationFieldNoise(drift / (wavelength * 3.7) + 17.3);
        return front * lerp(0.35, 1, patch);
    }
    float2 across = float2(-flow.y, flow.x);
    float2 local = float2(dot(drift, flow), dot(drift, across));
    float2 cell = local * float2(1, 0.6) / max(shape.x, 1);
    // A slow sideways shift between the two noise layers changes the patch shape while it travels. Each octave is
    // turned, so the octaves do not share grid lines.
    float change = time * speed / max(shape.x, 1) * 0.3;
    float2 first = float2(0.825 * cell.x - 0.565 * cell.y, 0.565 * cell.x + 0.825 * cell.y);
    float2 second = float2(0.622 * cell.x + 0.783 * cell.y, -0.783 * cell.x + 0.622 * cell.y) * 2.03;
    float noise = (VegetationFieldGradientNoise(first + float2(0, change)) * 0.7 +
        VegetationFieldGradientNoise(second + float2(5.2, 1.3 - change)) * 0.3) / VegetationFieldGradientSpread;
    // The noise is in standard deviations. The coverage moves the threshold. The transition is 5 deviations wide, so
    // the steepest gust edge takes about 20 m and a typical edge 40 m or more: a low view compresses a narrower edge
    // into a few pixels, and it then looks like a hard line.
    float threshold = (0.5 - saturate(shape.y)) * 2.6;
    float envelope = smoothstep(threshold - 2.5, threshold + 2.5, noise);
    // Ripples inside a gust: noise at the wavelength, longer across the wind than along it, that moves with the gust.
    float2 ripplePosition = local / (wavelength * float2(1, 2.2));
    float ripple = (VegetationFieldGradientNoise(ripplePosition + float2(3.7, 8.1)) * 0.7 +
        VegetationFieldGradientNoise(ripplePosition * 2.1 + float2(-1.9, 4.4)) * 0.3) / VegetationFieldGradientSpread;
    return envelope * lerp(1, saturate(0.5 + ripple * 0.25), saturate(shape.z));
}

// World direction at the pivot after the local volumes.
float3 VegetationFieldWorldDirection(float3 direction, float3 pivot, bool previous)
{
    int count = previous ? _LoogaFieldPreviousVolumeCount : _LoogaFieldVolumeCount;
    for (int i = 0; i < count; i++)
    {
        float4 sphere = previous ? _LoogaFieldPreviousPositions[i] : _LoogaFieldPositions[i];
        float4 local = previous ? _LoogaFieldPreviousDirections[i] : _LoogaFieldDirections[i];
        float falloff = saturate(1 - distance(pivot, sphere.xyz) / max(sphere.w, 0.001));
        falloff = falloff * falloff * (3 - 2 * falloff) * saturate(local.w);
        direction = lerp(direction, local.xyz, falloff);
    }
    return direction;
}

// Returns the local bend direction. Strength scales the material amplitudes. Lean is the part of the trunk
// amplitude that bends steadily downwind; it is zero without a field. Base strength is the strength without the
// gust fronts, for materials that make their own gusts.
float2 VegetationField(float2 materialDirection, float3 pivot, float time, bool previous, out float strength, out float lean,
    out float baseStrength)
{
    strength = 1;
    lean = 0;
    baseStrength = 1;
    float4 field = previous ? _LoogaFieldPreviousDirection : _LoogaFieldDirection;
    if (field.w == 0) return materialDirection;
    float4 gust = previous ? _LoogaFieldPreviousGust : _LoogaFieldGust;
    baseStrength = gust.x;
    float4 wave = previous ? _LoogaFieldPreviousWave : _LoogaFieldWave;
    float3 worldDirection = VegetationFieldWorldDirection(field.xyz, pivot, previous);
    float3 localDirection = previous ? mul((float3x3)UNITY_PREV_MATRIX_I_M, worldDirection) : mul((float3x3)UNITY_MATRIX_I_M, worldDirection);
    float2 direction = localDirection.xz / max(length(localDirection.xz), 0.001);
    float2 flow = worldDirection.xz / max(length(worldDirection.xz), 0.001);
    strength = gust.x;
    // A gust amplitude of 0 turns the gusts off, and the gust noise is not evaluated.
    if (gust.y > 0)
    {
        float front = VegetationFieldGust(pivot.xz, flow, time, gust.z, max(wave.x, 1), float3(wave.z, wave.w, gust.w));
        strength = gust.x * lerp(1, front, gust.y);
    }
    lean = saturate(wave.y);
    return direction;
}

// The extra bend of the passing gust front at the pivot in [0, 1], for surface effects. Flow is the world XZ wind
// direction. Both are zero without a field or with a gust amplitude of 0.
float VegetationGust(float3 pivot, float time, out float2 flow)
{
    flow = 0;
    if (_LoogaFieldDirection.w == 0 || _LoogaFieldGust.y <= 0) return 0;
    float3 worldDirection = VegetationFieldWorldDirection(_LoogaFieldDirection.xyz, pivot, false);
    flow = worldDirection.xz / max(length(worldDirection.xz), 0.001);
    float front = VegetationFieldGust(pivot.xz, flow, time, _LoogaFieldGust.z, max(_LoogaFieldWave.x, 1),
        float3(_LoogaFieldWave.z, _LoogaFieldWave.w, _LoogaFieldGust.w));
    return saturate(_LoogaFieldGust.x) * saturate(_LoogaFieldGust.y) * front;
}
#endif
