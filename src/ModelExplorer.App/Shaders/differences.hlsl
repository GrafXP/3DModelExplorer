// What two versions of a model do not have in common. A pixel is kept only if the other
// version's surface is not near it. That is decided where the pixel is and not per triangle:
// a hole in a large face shows with its true outline, however the face is triangulated.
//
// ModelDifferences leaves out beforehand what is surely the same, says of most of the rest
// that it differs as a whole, and names for each other piece the few triangles of the other
// version that can be near it.

#include "mesh.hlsl"

struct Node
{
    float3 low;
    int skip;    // the node to go on with when this one and all below it are done with
    float3 high;
    int leaf;    // first triangle * 8 + how many; -1 for an inner node
};

StructuredBuffer<Node> nodes : register(t2);       // of the other version
StructuredBuffer<float3> corners : register(t3);   // its triangles, in its own coordinates
StructuredBuffer<uint2> patches : register(t4);    // of the triangles drawn, see Patch
StructuredBuffer<uint> nearby : register(t5);      // runs of the other version's triangles

cbuffer Difference : register(b3)
{
    float3 toOther;        // from where things are drawn to the other version's coordinates
    float tolerance;
    float4 addedColor;     // a: 0 hides it
    float4 removedColor;
    float3 otherLow;       // the box around the other version
    uint isAfter;          // whether this is the version after
    float3 otherHigh;
    uint solid;            // whether both versions have an inside
};

static const uint ADDED = 1, REMOVED = 2, PARTLY_ADDED = 3, PARTLY_REMOVED = 4, MIXED = 5;

// No tree is walked for longer than this, so that no model can stall the graphics card.
static const uint MOST_STEPS = 6000;

float DistanceSquared(float3 p, float3 a, float3 b, float3 c)
{
    float3 ab = b - a, ac = c - a, ap = p - a;
    float d1 = dot(ab, ap), d2 = dot(ac, ap);
    if (d1 <= 0 && d2 <= 0)
        return dot(ap, ap);
    float3 bp = p - b;
    float d3 = dot(ab, bp), d4 = dot(ac, bp);
    if (d3 >= 0 && d4 <= d3)
        return dot(bp, bp);
    float vc = d1 * d4 - d3 * d2;
    if (vc <= 0 && d1 >= 0 && d3 <= 0)
    {
        float3 q = ap - ab * (d1 / (d1 - d3));
        return dot(q, q);
    }
    float3 cp = p - c;
    float d5 = dot(ab, cp), d6 = dot(ac, cp);
    if (d6 >= 0 && d5 <= d6)
        return dot(cp, cp);
    float vb = d5 * d2 - d1 * d6;
    if (vb <= 0 && d2 >= 0 && d6 <= 0)
    {
        float3 q = ap - ac * (d2 / (d2 - d6));
        return dot(q, q);
    }
    float va = d3 * d6 - d5 * d4;
    if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0)
    {
        float3 q = bp - (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)));
        return dot(q, q);
    }
    float3 n = cross(ab, ac);
    float d = dot(ap, n);
    return d * d / dot(n, n);
}

bool IsNear(float3 p, uint first, uint count)
{
    float limit = tolerance * tolerance;
    [loop]
    for (uint i = first; i < first + count; i++)
    {
        uint t = nearby[i] * 3;
        if (DistanceSquared(p, corners[t], corners[t + 1], corners[t + 2]) <= limit)
            return true;
    }
    return false;
}

// 1 where the ray leaves through the triangle, -1 where it enters, 0 where it misses.
int Crossing(float3 origin, float3 ray, float3 a, float3 b, float3 c)
{
    float3 edge1 = b - a, edge2 = c - a;
    float3 p = cross(ray, edge2);
    float determinant = dot(edge1, p);
    if (determinant == 0)
        return 0;
    float inverse = 1 / determinant;
    float3 s = origin - a;
    float u = dot(s, p) * inverse;
    float3 q = cross(s, edge1);
    float v = dot(ray, q) * inverse;
    if (u < 0 || v < 0 || u + v > 1 || dot(edge2, q) * inverse <= 0)
        return 0;
    return determinant < 0 ? 1 : -1;
}

bool IsInside(float3 p, uint count)
{
    float3 toLow = p - otherLow, toHigh = otherHigh - p;
    if (any(toLow < 0) || any(toHigh < 0))
        return false;

    // Towards the nearest side, a little askew so that no edge is met exactly.
    float3 nearest = min(toLow, toHigh);
    float3 ray;
    if (nearest.x <= nearest.y && nearest.x <= nearest.z)
        ray = float3(toLow.x < toHigh.x ? -1 : 1, 0.0413, 0.0271);
    else if (nearest.y <= nearest.z)
        ray = float3(0.0271, toLow.y < toHigh.y ? -1 : 1, 0.0413);
    else
        ray = float3(0.0413, 0.0271, toLow.z < toHigh.z ? -1 : 1);

    float3 inverse = 1 / ray;
    int winding = 0;
    uint i = 0;
    [loop]
    for (uint step = 0; i < count && step < MOST_STEPS; step++)
    {
        Node node = nodes[i];
        float3 t0 = (node.low - p) * inverse;
        float3 t1 = (node.high - p) * inverse;
        float3 enter = min(t0, t1), leave = max(t0, t1);
        float last = min(leave.x, min(leave.y, leave.z));
        if (last < 0 || max(enter.x, max(enter.y, enter.z)) > last)
        {
            i = node.skip;
            continue;
        }
        if (node.leaf >= 0)
        {
            uint first = (uint)node.leaf >> 3;
            uint end = first + ((uint)node.leaf & 7);
            [loop]
            for (uint t = first; t < end; t++)
                winding += Crossing(p, ray, corners[t * 3], corners[t * 3 + 1], corners[t * 3 + 2]);
        }
        i++;
    }
    return winding != 0;
}

// PsIn, but positioned where the triangle covers the pixel. In the pixel's middle, an edge's
// position can lie beside the surface, which here would make it a difference.
struct EdgeIn
{
    float4 position : SV_Position;
    centroid float3 world : TEXCOORD0;
    centroid float3 normal : TEXCOORD1;
};

float4 ps_differences(EdgeIn e, uint primitive : SV_PrimitiveID, bool front : SV_IsFrontFace) : SV_Target
{
    PsIn i;
    i.position = e.position;
    i.world = e.world;
    i.normal = e.normal;
    float3 facet = Facet(i.world);
    uint2 patch = patches[primitiveBase + primitive];
    uint state = patch.x & 0xFF;
    float3 p = i.world + toOther;
    if (state >= PARTLY_ADDED && IsNear(p, patch.y, patch.x >> 8))
        discard;

    // On the version after, a surface outside the other bounds something new; one inside
    // it is the wall of something taken out. On the version before, the other way round.
    bool added = state == ADDED || state == PARTLY_ADDED;
    if (state == MIXED)
    {
        uint count, stride;
        nodes.GetDimensions(count, stride);
        added = (isAfter != 0) != (solid != 0 && IsInside(p, count));
    }

    float4 tint = added ? addedColor : removedColor;
    if (tint.a == 0)
        discard;
    return float4(Surface(i, front, tint.rgb, material.x, facet), 1);
}
