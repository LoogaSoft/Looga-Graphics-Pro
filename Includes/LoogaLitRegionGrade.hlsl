#ifndef LOOGA_LIT_REGION_GRADE_INCLUDED
#define LOOGA_LIT_REGION_GRADE_INCLUDED
// Region grade of Looga Lit (keyword _LOOGA_REGION_GRADE). A Vegetation Grade Field recolors the material in the
// same way as the Looga foliage shaders, so one prefab can replace recolored copies.
// The material must have the override tag LoogaInstanceAppearance = Data. Looga Instancing then writes the placement
// data to _LoogaInstanceData: Y holds the group plus a stable random value, ZW hold the root XZ.
#include "Packages/com.loogasoft.loogagraphicspro/Shaders/Foliage/VegetationGrade.hlsl"

// The world pivot of the object. A pass without object matrices (a virtual geometry resolve) defines its own.
#ifndef LOOGA_LIT_GRADE_PIVOT
    #define LOOGA_LIT_GRADE_PIVOT TransformObjectToWorld(float3(0, 0, 0))
#endif

// Returns the grade shade of this object, or -1. All parts of one placement take the same shade. A renderer without
// placement data uses its pivot, so it takes the shade of its region.
float LoogaLitGradeShade()
{
    float4 data = _LoogaInstanceData;
    float3 pivot = LOOGA_LIT_GRADE_PIVOT;
    bool placed = data.y > 0;
    return VegetationGradeShade(placed ? data.zw : pivot.xz, placed ? data.y : VegetationGradeHash(pivot));
}

#endif
