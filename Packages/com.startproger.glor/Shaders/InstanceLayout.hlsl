#ifndef GLOR_INSTANCE_LAYOUT_INCLUDED
#define GLOR_INSTANCE_LAYOUT_INCLUDED

struct GlorInstance
{
    float3 position;
    uint scaleAndYaw;
};

struct GlorCell
{
    float3 center;
    uint first;
    float3 extents;
    uint count;
    uint species;
};

StructuredBuffer<GlorInstance> _GlorInstances;
StructuredBuffer<uint3> _GlorQuantizedInstances;
StructuredBuffer<GlorCell> _GlorInstanceCells;

GlorInstance GlorDecodeInstance(uint index)
{
    const uint coordinateMask = 262143u;
    uint3 entry = _GlorQuantizedInstances[index];
    uint3 position = uint3(entry.x & coordinateMask,
        (entry.x >> 18) | ((entry.y & 15u) << 14),
        (entry.y >> 4) & coordinateMask);
    GlorCell cell = _GlorInstanceCells[entry.z >> 14];
    float3 fraction = (float3)position * (1.0 / 262143.0);
    GlorInstance instance;
    instance.position = (cell.center - cell.extents) + (2.0 * cell.extents) * fraction;
    instance.scaleAndYaw = (entry.y >> 22) | ((entry.z & 16383u) << 10);
    return instance;
}

#endif
