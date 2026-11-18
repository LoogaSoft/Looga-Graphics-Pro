#ifndef LOOGA_SCATTERING_PACKING_INCLUDED
#define LOOGA_SCATTERING_PACKING_INCLUDED

// LoogaLightingFeature sets this value. 0 gives the forward lobe toward the light.
// 1 gives diffuse transmission that does not change with the view angle.
float _LoogaBacklightDiffuseTransmission;

half PackLoogaBacklightShape(float rimPower, float distortion)
{
    uint rim = (uint)round(saturate((rimPower - 1.0) / 15.0) * 15.0);
    uint bend = (uint)round(saturate(distortion) * 15.0);
    return (half)(rim | (bend << 4u)) / 255.0h;
}

void UnpackLoogaBacklightShape(half packedShape, out half rimPower, out half distortion)
{
    uint packed = (uint)round(saturate(packedShape) * 255.0h);
    rimPower = 1.0h + 15.0h * ((packed & 15u) / 15.0h);
    distortion = ((packed >> 4u) & 15u) / 15.0h;
}

// The alpha of the scattering profile extra target selects the mode of a pixel. The SSSS blur runs at 0.5 and above.
// The Looga foliage leaf shaders write LOOGA_PROFILE_THIN_LEAF: no blur, and the deferred lighting pass lights the
// pixel as a thin leaf (EvaluateLoogaLeafTransmission). Profile extra R then holds the leaf transmission strength
// divided by LOOGA_THIN_LEAF_STRENGTH_RANGE.
#define LOOGA_PROFILE_THIN_LEAF 0.25
#define LOOGA_THIN_LEAF_STRENGTH_RANGE 4.0

bool IsLoogaThinLeafProfile(half profileMode)
{
    return abs(profileMode - LOOGA_PROFILE_THIN_LEAF) < 0.1h;
}

#endif
