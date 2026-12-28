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

GlorInstance GlorDecodeFullInstance(uint3 entry, GlorCell cell)
{
    const uint coordinateMask = 262143u;
    uint3 position = uint3(entry.x & coordinateMask,
        (entry.x >> 18) | ((entry.y & 15u) << 14),
        (entry.y >> 4) & coordinateMask);
    float3 fraction = (float3)position * (1.0 / 262143.0);
    GlorInstance instance;
    instance.position = (cell.center - cell.extents) + (2.0 * cell.extents) * fraction;
    instance.scaleAndYaw = (entry.y >> 22) | ((entry.z & 16383u) << 10);
    return instance;
}

GlorInstance GlorDecodeInstance(uint index)
{
    uint3 entry = _GlorQuantizedInstances[index];
    return GlorDecodeFullInstance(entry, _GlorInstanceCells[entry.z >> 14]);
}

#if defined(GLOR_COMPACT_TRANSFORMS)
ByteAddressBuffer _GlorCompactRecords;

GlorInstance GlorDecodeCompactInstance(uint index)
{
    uint cellIndex = index >> 14u;
    uint local = index & 16383u;
    GlorCell cell = _GlorInstanceCells[cellIndex];
    uint header = _GlorCompactRecords.Load(4u * cellIndex);
    uint first = header & 0x7fffffffu;
    if ((header & 0x80000000u) != 0u)
        return GlorDecodeFullInstance(_GlorCompactRecords.Load3(4u * (first + 3u * local)), cell);

    uint2 entry = _GlorCompactRecords.Load2(4u * (first + 2u * local));
    uint3 position = uint3(entry.x & 16383u, (entry.x >> 14u) & 4095u, (entry.x >> 26u) | ((entry.y & 255u) << 6u));
    float3 fraction = (float3)position * float3(1.0 / 16383.0, 1.0 / 4095.0, 1.0 / 16383.0);
    GlorInstance instance;
    instance.position = (cell.center - cell.extents) + (2.0 * cell.extents) * fraction;
    instance.scaleAndYaw = entry.y >> 8u;
    return instance;
}
#endif

#endif
