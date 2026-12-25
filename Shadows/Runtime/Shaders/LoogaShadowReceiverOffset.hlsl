#ifndef LOOGA_SHADOW_RECEIVER_OFFSET_INCLUDED
#define LOOGA_SHADOW_RECEIVER_OFFSET_INCLUDED

// Per pixel: the way from the drawn surface to the place where it takes its main light shadow, in world meters
// (LoogaShadowReceiverOffsets). A plant that sways while its shadow stands still takes the shadow of its rest pose, so its
// leaves do not move through the shadow of their own tree.
// One word: three signed 9-bit parts and a shared 5-bit exponent (an error of at most 1/255 of the largest part). 0 = no
// offset.

#define LOOGA_RECEIVER_OFFSET_STEPS 255.0
#define LOOGA_RECEIVER_OFFSET_BIAS 20

uint LoogaPackReceiverOffset(float3 offset)
{
    float largest = max(abs(offset.x), max(abs(offset.y), abs(offset.z)));
    // Under 1 mm: no offset. Also false for a value that is not a number.
    if (!(largest > 0.001)) return 0u;

    int exponent = clamp((int)ceil(log2(min(largest, 1000.0))), -LOOGA_RECEIVER_OFFSET_BIAS + 1, 31 - LOOGA_RECEIVER_OFFSET_BIAS);
    int3 steps = (int3)round(clamp(offset * exp2(-(float)exponent), -1.0, 1.0) * LOOGA_RECEIVER_OFFSET_STEPS) + 256;
    return (uint)steps.x | ((uint)steps.y << 9) | ((uint)steps.z << 18) | ((uint)(exponent + LOOGA_RECEIVER_OFFSET_BIAS) << 27);
}

float3 LoogaUnpackReceiverOffset(uint packed)
{
    int3 steps = int3(packed & 511u, (packed >> 9) & 511u, (packed >> 18) & 511u) - 256;
    float scale = exp2((float)((int)(packed >> 27) - LOOGA_RECEIVER_OFFSET_BIAS)) / LOOGA_RECEIVER_OFFSET_STEPS;
    return packed == 0u ? float3(0.0, 0.0, 0.0) : (float3)steps * scale;
}

#if defined(LOOGA_SHADOW_RECEIVER_OFFSET_READ)
Texture2D<uint> _LoogaReceiverOffsets;
// 1: the camera of this frame has offsets, 0: a placeholder is bound.
float _LoogaReceiverOffsetsOn;

float3 LoogaReceiverOffset(uint2 pixel)
{
    float3 offset = 0.0;
    [branch]
    if (_LoogaReceiverOffsetsOn > 0.5)
    {
        offset = LoogaUnpackReceiverOffset(_LoogaReceiverOffsets.Load(int3(pixel, 0)));
    }
    return offset;
}
#endif

#endif
