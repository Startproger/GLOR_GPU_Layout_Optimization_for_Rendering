#ifndef GLOR_HIZ_QUERY_INCLUDED
#define GLOR_HIZ_QUERY_INCLUDED

// Pixel limits are inclusive. Depth runs from near 0 to far 1.
// Supply an expanded screen rectangle and the nearest possible depth of the object.
bool GlorHiZOccluded(StructuredBuffer<float> pyramid, uint2 sourceSize,
    int2 firstPixel, int2 lastPixel, float nearestDepth, float bias)
{
    if (any(firstPixel < 0) || any(lastPixel < firstPixel) ||
        any(uint2(lastPixel) >= sourceSize) ||
        !(nearestDepth >= 0.0 && nearestDepth <= 1.0 && bias >= 0.0))
        return false;

    uint2 first = uint2(firstPixel) >> 1u;
    uint2 last = uint2(lastPixel) >> 1u;
    uint2 size = (sourceSize + 1u) >> 1u;
    uint offset = 0u;
    while (any(last - first > 1u))
    {
        offset += size.x * size.y;
        size = (size + 1u) >> 1u;
        first >>= 1u;
        last >>= 1u;
    }

    float farthest = max(
        max(pyramid[offset + first.y * size.x + first.x], pyramid[offset + first.y * size.x + last.x]),
        max(pyramid[offset + last.y * size.x + first.x], pyramid[offset + last.y * size.x + last.x]));
    return nearestDepth > farthest + bias;
}

#endif
