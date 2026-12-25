#ifndef LOOGA_VG_INSTANCE_PROPERTIES_INCLUDED
#define LOOGA_VG_INSTANCE_PROPERTIES_INCLUDED

// Looga virtual geometry: per-instance material values (VgScene.SetInstanceProperties), as Unreal per-instance custom
// data with Nanite. A shader lists its per-instance properties in the tag VgInstanceProperties. Each instance with values
// has one block in the pool: for each material slot of its mesh, one float4 for each property, in tag order (a float
// property uses x). Instances without values have none, and the shader keeps the material values.

// For each instance slot: x = first float4 of the block + 1 (0 = no values), y = float4s for each material slot. Range
// slots and slots past the end of the table have no values. The buffers are globals (VgScene.BindInstances), because a
// compute shader reads global buffers but not global numbers.
StructuredBuffer<uint2> _VgInstanceProperties;
StructuredBuffer<float4> _VgInstancePropertyPool;

// Loads the values of one material slot of an instance into values[0 .. count - 1]. Returns false when the instance has
// no values, and then leaves values unchanged.
bool VgLoadInstanceProperties(uint instanceSlot, uint materialSlot, uint count, inout float4 values[8])
{
    uint slots;
    uint stride;
    _VgInstanceProperties.GetDimensions(slots, stride);
    // One exit: FXC reports an early return as a possibly uninitialized value.
    uint2 entry = uint2(0u, 0u);
    [branch]
    if (instanceSlot < slots)
    {
        entry = _VgInstanceProperties[instanceSlot];
    }
    bool found = entry.x != 0u;
    [branch]
    if (found)
    {
        uint first = entry.x - 1u + materialSlot * entry.y;
        uint loaded = min(count, min(entry.y, 8u));
        for (uint index = 0u; index < loaded; index++)
        {
            values[index] = _VgInstancePropertyPool[first + index];
        }
    }
    return found;
}

#endif
