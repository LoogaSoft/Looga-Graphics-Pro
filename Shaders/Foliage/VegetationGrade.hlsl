#ifndef LOOGA_VEGETATION_GRADE_INCLUDED
#define LOOGA_VEGETATION_GRADE_INCLUDED
// Color grades that a Vegetation Grade Field publishes for the whole world.
// A plant takes the shades of its group (for example the stamp that placed it), else the shades of its region.
// It takes one shade of the list by a stable random value. A shade moves each hue class of a color to a new hue,
// saturation and value, in sRGB space. A shade with a variant shade blends to the variant by a second stable random
// value, so each plant takes its own color between the two shades. The fraction of the shade value holds this share.
// _LoogaGradeGroupShades[group * 2 + 0 and 1]: up to eight shade slots of a group. A slot holds shade index + 1.
//   0 marks an unused slot, so a group without slots uses the region.
// _LoogaGradeRegionRect: world XZ rectangle of the region map (min X, min Z, 1 / width, 1 / depth). Z 0 turns it off.
// _LoogaGradeRegion: R first region, G second region (index / 255), B share of the second region.
// _LoogaGradeRegionShades[region * 2 + 0 and 1]: up to eight shade slots of a region, as for the groups.
// _LoogaGradeShades[shade * 12 + class * 2]: target hue (turns), hue spread, saturation scale, saturation offset.
// _LoogaGradeShades[shade * 12 + class * 2 + 1]: value scale, value gamma, 1 when the class changes, unused.
//   W of the first class (shade * 12 + 1) holds the variant shade index + 1, or 0 for no variant.
// _LoogaGradeSubsurface: share of the grade that subsurface colors take, from 0 to 1.
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"

#define LOOGA_GRADE_GROUPS 128
#define LOOGA_GRADE_REGIONS 32
#define LOOGA_GRADE_SHADES 32

float4 _LoogaGradeRegionRect;
float _LoogaGradeSubsurface;
float4 _LoogaGradeGroupShades[LOOGA_GRADE_GROUPS * 2];
float4 _LoogaGradeRegionShades[LOOGA_GRADE_REGIONS * 2];
float4 _LoogaGradeShades[LOOGA_GRADE_SHADES * 12];
TEXTURE2D(_LoogaGradeRegion);

// A stable value from 0 to 1, both excluded, for a world position.
float VegetationGradeHash(float3 position)
{
    uint3 p = (uint3)(int3)round(position * 1000.0);
    uint hash = p.x * 73856093u ^ p.y * 19349663u ^ p.z * 83492791u;
    hash ^= hash >> 16;
    hash *= 0x7feb352du;
    hash ^= hash >> 15;
    hash *= 0x846ca68bu;
    hash ^= hash >> 16;
    return ((hash & 0xffffu) + 1u) / 65538.0;
}

// Picks one of up to eight shade slots (shade index + 1, 0 unused) by a random value. Returns -1 without slots.
float VegetationGradePick(float4 first, float4 second, float random)
{
    int count = (int)(dot((float4)(first > 0.0), 1.0) + dot((float4)(second > 0.0), 1.0));
    if (count == 0) return -1;
    int slot = min((int)(random * count), count - 1);
    return (slot < 4 ? first[slot] : second[slot - 4]) - 1.0;
}

// Returns the shade of a plant plus its variant share in the fraction, or -1 when no grade applies.
// rootXZ selects the region. data is the group plus a stable random value from 0 to 1 (both excluded).
float VegetationGradeShade(float2 rootXZ, float data)
{
    int group = (int)data;
    float random = frac(data);
    float shade = -1;
    if (group > 0 && group < LOOGA_GRADE_GROUPS)
    {
        shade = VegetationGradePick(_LoogaGradeGroupShades[group * 2], _LoogaGradeGroupShades[group * 2 + 1], random);
    }
    float2 uv = (rootXZ - _LoogaGradeRegionRect.xy) * _LoogaGradeRegionRect.zw;
    if (shade < 0 && _LoogaGradeRegionRect.z > 0 && all(uv >= 0.0) && all(uv <= 1.0))
    {
        float3 region = SAMPLE_TEXTURE2D_LOD(_LoogaGradeRegion, sampler_PointClamp, uv, 0).rgb;
        // The random value selects the region near a border. Its lower bits select the shade.
        int index = clamp((int)round((random <= region.b ? region.g : region.r) * 255.0), 0, LOOGA_GRADE_REGIONS - 1);
        shade = VegetationGradePick(_LoogaGradeRegionShades[index * 2], _LoogaGradeRegionShades[index * 2 + 1],
            frac(random * 16.0));
    }
    // Other bits of the random value give the variant share. The share stays below 1, so the index stays.
    return shade < 0 ? shade : shade + min(frac(random * 251.0), 0.99);
}

// The hue classes of the grade looks: 0 warm, 1 violet, 2 bloom, 3 cyan, 4 green, 5 grey.
// The hue is in turns. Low saturation, very dark colors and greyish violet are grey.
int VegetationGradeClass(float3 hsv)
{
    float hue = hsv.x * 360.0;
    if (hsv.y < 0.14 || (hue >= 240.0 && hue < 345.0 && hsv.y < 0.3) || hsv.z < 0.06) return 5;
    if (hue < 50.0 || hue >= 330.0) return 0;
    if (hue >= 255.0) return 1;
    if (hue >= 200.0) return 2;
    if (hue >= 160.0) return 3;
    return 4;
}

// Grades a linear color of one hue class with one shade index and returns a linear color. hsv is the sRGB HSV of the
// color. A class without a grade keeps the color.
float3 VegetationGradeClassColor(float3 color, float3 hsv, int hueClass, int shade)
{
    int row = shade * 12 + hueClass * 2;
    float4 hueGrade = _LoogaGradeShades[row];
    float4 valueGrade = _LoogaGradeShades[row + 1];
    if (valueGrade.z < 0.5) return color;
    // Class center hues in turns, in class order. Grey has no center.
    const float centers[6] = { 15.0 / 360.0, 290.0 / 360.0, 225.0 / 360.0, 180.0 / 360.0, 100.0 / 360.0, 0.0 };
    float offset = frac(hsv.x - centers[hueClass] + 0.5) - 0.5;
    float3 graded = float3(frac(hueGrade.x + offset * hueGrade.y), saturate(hsv.y * hueGrade.z + hueGrade.w),
        pow(max(hsv.z, 0.0), valueGrade.y) * valueGrade.x);
    return SRGBToLinear(saturate(HsvToRgb(graded)));
}

// Grades a linear color with a shade and returns a linear color. A negative shade keeps the color.
// The fraction of the shade is the share of the variant shade (VegetationGradeShade).
half3 VegetationGradeColor(half3 color, float shade)
{
    if (shade < 0) return color;
    float3 hsv = RgbToHsv(LinearToSRGB(saturate((float3)color)));
    int hueClass = VegetationGradeClass(hsv);
    int index = (int)shade;
    float3 graded = VegetationGradeClassColor(color, hsv, hueClass, index);
    int variant = (int)_LoogaGradeShades[index * 12 + 1].w - 1;
    if (variant >= 0)
    {
        graded = lerp(graded, VegetationGradeClassColor(color, hsv, hueClass, variant), frac(shade));
    }
    return (half3)graded;
}

// Grades a linear subsurface color by the subsurface share of the field.
half3 VegetationGradeSubsurface(half3 color, float shade)
{
    return lerp(color, VegetationGradeColor(color, shade), saturate(_LoogaGradeSubsurface));
}
#endif
