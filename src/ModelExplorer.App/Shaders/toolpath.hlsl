// The lines of a G-code file. There is no vertex buffer: the only input is the list
// of nozzle positions as ToolpathData holds it, sixteen bytes each, and every bead is
// one instance of eight corners placed by the vertex shader.
//
// A bead's cross-section is a diamond with normals pointing out of its corners, which
// interpolate to the look of a round line for a third of the triangles of one. Where a
// line turns, both beads end on the same mitred section, so there is neither a gap
// nor an overlap.

#include "mesh.hlsl"

Buffer<uint4> points : register(t1);  // xyz: position as float bits, w: ToolpathPoint.Bead

cbuffer Toolpath : register(b2)
{
    float4 roleColor[16];  // rgb by ToolpathRole; a: 0 hides it
};

static const uint DRAWN = 1u << 29;
static const float BEAD_UNIT = 0.002;

struct BeadOut
{
    float4 position : SV_Position;
    float3 world : TEXCOORD0;
    float3 normal : TEXCOORD1;
    nointerpolation float3 tint : TEXCOORD2;
    float clip : SV_ClipDistance0;
};

struct BeadIn
{
    float4 position : SV_Position;
    float3 world : TEXCOORD0;
    float3 normal : TEXCOORD1;
    nointerpolation float3 tint : TEXCOORD2;
};

// To the right of a direction of travel, level; anything level when it goes straight up.
float3 Across(float3 along)
{
    float3 side = float3(along.y, -along.x, 0);
    float size = length(side);
    return size > 1e-5 ? side / size : float3(1, 0, 0);
}

BeadOut vs_toolpath(uint corner : SV_VertexID, uint instance : SV_InstanceID)
{
    BeadOut o = (BeadOut)0;
    uint index = primitiveBase + instance;
    uint4 to = points[index];
    float4 tint = roleColor[min((to.w >> 24) & 0x1F, 15)];
    if (!(to.w & DRAWN) || tint.a == 0)
        return o;  // all corners in one place: nothing is drawn

    uint4 from = points[index - 1];
    float3 a = asfloat(from.xyz);
    float3 b = asfloat(to.xyz);
    float3 along = b - a;
    along /= max(length(along), 1e-9);
    float3 across = Across(along);
    float3 up = cross(across, along);

    // The bead this end joins on to, if any.
    bool atEnd = corner >= 4;
    float3 neighbour;
    bool joined;
    if (atEnd)
    {
        uint4 next = points[index + 1];
        joined = (next.w & DRAWN) != 0;
        neighbour = asfloat(next.xyz) - b;
    }
    else
    {
        joined = (from.w & DRAWN) != 0;
        neighbour = a - asfloat(points[index - 2].xyz);
    }

    // Half way between the two directions, longer the sharper the turn. Beyond 120
    // degrees the mitre would become a spike; the bead then ends square.
    float3 side = across;
    if (joined)
    {
        float3 both = across + Across(neighbour);
        float squared = dot(both, both);
        if (squared > 1)
            side = both * (2 / squared);
    }

    float width = (to.w & 0xFFF) * BEAD_UNIT;
    float height = ((to.w >> 12) & 0xFFF) * BEAD_UNIT;
    float3 p = atEnd ? b : a;
    p.z -= height * 0.5;  // the nozzle is at the bead's top
    switch (corner & 3)
    {
        case 0: p += side * (width * 0.5); o.normal = normalize(side); break;
        case 1: p += up * (height * 0.5); o.normal = up; break;
        case 2: p -= side * (width * 0.5); o.normal = -normalize(side); break;
        default: p -= up * (height * 0.5); o.normal = -up; break;
    }

    float4 w = mul(float4(p, 1), world);
    o.world = w.xyz;
    o.position = mul(w, viewProjection);
    o.tint = tint.rgb;
    o.clip = (flags & FLAG_CLIP) ? dot(clipPlane.xyz, p) + clipPlane.w : 1;
    return o;
}

float4 ps_toolpath(BeadIn i, bool front : SV_IsFrontFace) : SV_Target
{
    PsIn surface;
    surface.position = i.position;
    surface.world = i.world;
    surface.normal = i.normal;
    return float4(Surface(surface, front, i.tint, material.x, Facet(i.world)), 1);
}
