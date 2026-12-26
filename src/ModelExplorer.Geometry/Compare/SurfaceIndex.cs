using System.Numerics;
using System.Runtime.InteropServices;

namespace ModelExplorer.Geometry.Compare;

/// <summary>
/// A mesh's triangles sorted into a tree of boxes, to ask quickly what is near a point
/// and whether a point is inside.
/// </summary>
/// <remarks>
/// <para>The tree is laid out in the order it is walked, and every node knows where to go on
/// if its box is of no interest. Walking it is a loop without a stack, which the pixel
/// shader of the differences view runs on the very same arrays.</para>
/// <para>Built by sorting the triangles along a space-filling curve and splitting where that
/// changes direction: not the best tree there is, but one a million triangles get in a
/// fraction of a second.</para>
/// </remarks>
public sealed class SurfaceIndex
{
    private const int LeafTriangles = 4;

    /// <summary>
    /// Towards each side of a box: -X, +X, -Y, +Y, -Z, +Z. A little askew, so that a ray
    /// hardly ever runs along a face or through an edge.
    /// </summary>
    private static readonly Vector3[] Rays =
    [
        new(-1, 0.0413f, 0.0271f), new(1, 0.0413f, 0.0271f),
        new(0.0271f, -1, 0.0413f), new(0.0271f, 1, 0.0413f),
        new(0.0413f, 0.0271f, -1), new(0.0413f, 0.0271f, 1),
    ];

    private SurfaceIndex(Node[] nodes, Vector3[] corners, int[] order, BoundingBox bounds)
    {
        Nodes = nodes;
        Order = order;
        Corners = corners;
        Bounds = bounds;
    }

    /// <summary>32 bytes, as the shader reads it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Node
    {
        public Vector3 Low;

        /// <summary>The node to go on with when this one and all below it are done with.</summary>
        public int Skip;

        public Vector3 High;

        /// <summary>For a leaf its first triangle times eight plus how many it has; -1 for an inner node.</summary>
        public int Leaf;
    }

    public Node[] Nodes { get; }

    /// <summary>Which triangle of the mesh each one here is.</summary>
    public int[] Order { get; }

    /// <summary>Three per triangle, in the order of the leaves, in the model's coordinates.</summary>
    public Vector3[] Corners { get; }

    public BoundingBox Bounds { get; }

    public int TriangleCount => Corners.Length / 3;

    public static SurfaceIndex Build(MeshData mesh, CancellationToken cancellationToken = default)
    {
        var positions = mesh.Positions;
        var indices = mesh.Indices;
        var origin = mesh.Bounds.Min;
        var scale = mesh.Bounds.MaxExtent > 0 ? ((1 << 21) - 1) / mesh.Bounds.MaxExtent : 0;
        var keys = new ulong[mesh.TriangleCount];
        var order = new int[keys.Length];
        Parallel.For(0, Chunks(keys.Length), new ParallelOptions { CancellationToken = cancellationToken }, chunk =>
        {
            for (var t = chunk * ChunkSize; t < Math.Min(keys.Length, (chunk + 1) * ChunkSize); t++)
            {
                var middle = (positions[indices[t * 3]] + positions[indices[(t * 3) + 1]] + positions[indices[(t * 3) + 2]]) / 3;
                order[t] = t;
                keys[t] = float.IsFinite(middle.X + middle.Y + middle.Z) ? CurvePosition((middle - origin) * scale) : ulong.MaxValue;
            }
        });

        Array.Sort(keys, order);
        cancellationToken.ThrowIfCancellationRequested();

        // Triangles without a place in space were sorted to the end, and stay out.
        var count = keys.Length;
        while (count > 0 && keys[count - 1] == ulong.MaxValue)
        {
            count--;
        }

        var corners = GC.AllocateUninitializedArray<Vector3>(count * 3);
        Parallel.For(0, Chunks(count), new ParallelOptions { CancellationToken = cancellationToken }, chunk =>
        {
            for (var t = chunk * ChunkSize; t < Math.Min(count, (chunk + 1) * ChunkSize); t++)
            {
                for (var corner = 0; corner < 3; corner++)
                {
                    corners[(t * 3) + corner] = positions[indices[(order[t] * 3) + corner]];
                }
            }
        });

        var leaves = (count + LeafTriangles - 1) / LeafTriangles;
        var nodes = new Node[Math.Max(0, (leaves * 2) - 1)];
        if (leaves > 0)
        {
            new Builder(nodes, corners, keys, count).Build(0, 0, leaves);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new SurfaceIndex(nodes, corners, order, mesh.Bounds);
    }

    /// <summary>Whether any part of the surface is at most <paramref name="distance"/> from a point.</summary>
    public bool IsNear(Vector3 point, float distance) => Search(point, distance * distance, any: true) <= distance * distance;

    /// <summary>
    /// How far the surface is from a point. <paramref name="guess"/> is a distance to
    /// begin the search with; a good one makes it fast, a bad one not wrong.
    /// </summary>
    public float Distance(Vector3 point, float guess)
    {
        if (Nodes.Length == 0)
        {
            return float.PositiveInfinity;
        }

        for (var reach = MathF.Max(guess, 1e-4f); reach < 1e18f; reach *= 4)
        {
            var found = Search(point, reach * reach, any: false);
            if (found <= reach * reach)
            {
                return MathF.Sqrt(found);
            }
        }

        return float.PositiveInfinity;
    }

    /// <summary>
    /// Whether a point is inside the solid the surface encloses. Parts that overlap, and a
    /// model wound the wrong way round as a whole, do no harm. Without meaning for a
    /// surface with holes.
    /// </summary>
    public bool Contains(Vector3 point) => Winding(point) != 0;

    /// <summary>
    /// Whether a point of the surface is where the solid ends. Bodies that overlap or
    /// touch without having been merged have surface inside the material as well, with
    /// solid on both sides of it.
    /// </summary>
    /// <param name="step">How far beside the surface to look.</param>
    public bool IsOutline(Vector3 point, Vector3 normal, float step)
    {
        // Passing through the surface against its normal adds one layer of solid.
        var outside = Winding(point + (normal * step));
        return (outside == 0) != (outside + 1 == 0);
    }

    /// <summary>
    /// How many layers of solid a point is in: how often a ray from it leaves the surface
    /// more than it enters. Sent towards the nearest side of the model, where there is
    /// least to meet.
    /// </summary>
    private int Winding(Vector3 point)
    {
        var toLow = point - Bounds.Min;
        var toHigh = Bounds.Max - point;
        var nearest = toLow.X;
        var direction = 0;
        Closer(toHigh.X, 1);
        Closer(toLow.Y, 2);
        Closer(toHigh.Y, 3);
        Closer(toLow.Z, 4);
        Closer(toHigh.Z, 5);
        if (nearest < 0)
        {
            return 0; // outside the box around everything
        }

        var ray = Rays[direction];
        var inverse = Vector3.One / ray;
        var winding = 0;
        for (var i = 0; i < Nodes.Length;)
        {
            ref readonly var node = ref Nodes[i];
            var t0 = (node.Low - point) * inverse;
            var t1 = (node.High - point) * inverse;
            var enter = Vector3.Min(t0, t1);
            var leave = Vector3.Max(t0, t1);
            var last = MathF.Min(leave.X, MathF.Min(leave.Y, leave.Z));
            if (last < 0 || MathF.Max(enter.X, MathF.Max(enter.Y, enter.Z)) > last)
            {
                i = node.Skip;
                continue;
            }

            if (node.Leaf >= 0)
            {
                var first = node.Leaf >> 3;
                for (var t = first; t < first + (node.Leaf & 7); t++)
                {
                    winding += Crossing(point, ray, Corners[t * 3], Corners[(t * 3) + 1], Corners[(t * 3) + 2]);
                }
            }

            i++;
        }

        return winding;

        void Closer(float distance, int side)
        {
            if (distance < nearest)
            {
                (nearest, direction) = (distance, side);
            }
        }
    }

    /// <summary>Adds the triangles (as numbered here) whose boxes reach into the box from <paramref name="low"/> to <paramref name="high"/>.</summary>
    public void Gather(Vector3 low, Vector3 high, List<int> triangles)
    {
        for (var i = 0; i < Nodes.Length;)
        {
            ref readonly var node = ref Nodes[i];
            if (Apart(node.Low, node.High, low, high))
            {
                i = node.Skip;
                continue;
            }

            if (node.Leaf >= 0)
            {
                var first = node.Leaf >> 3;
                for (var t = first; t < first + (node.Leaf & 7); t++)
                {
                    var (a, b, c) = (Corners[t * 3], Corners[(t * 3) + 1], Corners[(t * 3) + 2]);
                    if (!Apart(Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c)), low, high))
                    {
                        triangles.Add(t);
                    }
                }
            }

            i++;
        }
    }

    /// <summary>Whether a point is at most <paramref name="distance"/> from one of the triangles.</summary>
    public bool IsNear(Vector3 point, float distance, int triangle) =>
        DistanceSquared(point, Corners[triangle * 3], Corners[(triangle * 3) + 1], Corners[(triangle * 3) + 2]) <= distance * distance;

    private static bool Apart(Vector3 lowA, Vector3 highA, Vector3 lowB, Vector3 highB) =>
        lowA.X > highB.X || lowB.X > highA.X || lowA.Y > highB.Y || lowB.Y > highA.Y || lowA.Z > highB.Z || lowB.Z > highA.Z;

    private float Search(Vector3 point, float limit, bool any)
    {
        var best = float.PositiveInfinity;
        for (var i = 0; i < Nodes.Length;)
        {
            ref readonly var node = ref Nodes[i];
            var outside = Vector3.Max(Vector3.Max(node.Low - point, point - node.High), Vector3.Zero);
            if (outside.LengthSquared() > limit)
            {
                i = node.Skip;
                continue;
            }

            if (node.Leaf >= 0)
            {
                var first = node.Leaf >> 3;
                for (var t = first; t < first + (node.Leaf & 7); t++)
                {
                    var found = DistanceSquared(point, Corners[t * 3], Corners[(t * 3) + 1], Corners[(t * 3) + 2]);
                    if (found <= limit)
                    {
                        best = limit = found;
                        if (any)
                        {
                            return best;
                        }
                    }
                }
            }

            i++;
        }

        return best;
    }

    /// <summary>1 where the ray leaves through the triangle, -1 where it enters, 0 where it misses.</summary>
    private static int Crossing(Vector3 origin, Vector3 ray, Vector3 a, Vector3 b, Vector3 c)
    {
        var edge1 = b - a;
        var edge2 = c - a;
        var p = Vector3.Cross(ray, edge2);
        var determinant = Vector3.Dot(edge1, p);
        if (determinant == 0)
        {
            return 0;
        }

        var inverse = 1 / determinant;
        var s = origin - a;
        var u = Vector3.Dot(s, p) * inverse;
        var q = Vector3.Cross(s, edge1);
        var v = Vector3.Dot(ray, q) * inverse;
        return u >= 0 && v >= 0 && u + v <= 1 && Vector3.Dot(edge2, q) * inverse > 0 ? (determinant < 0 ? 1 : -1) : 0;
    }

    /// <summary>Ericson, Real-Time Collision Detection, 5.1.5: by the region of the triangle the point lies over.</summary>
    private static float DistanceSquared(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
    {
        var ab = b - a;
        var ac = c - a;
        var ap = p - a;
        var d1 = Vector3.Dot(ab, ap);
        var d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0)
        {
            return ap.LengthSquared();
        }

        var bp = p - b;
        var d3 = Vector3.Dot(ab, bp);
        var d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3)
        {
            return bp.LengthSquared();
        }

        var vc = (d1 * d4) - (d3 * d2);
        if (vc <= 0 && d1 >= 0 && d3 <= 0)
        {
            return (ap - (ab * (d1 / (d1 - d3)))).LengthSquared();
        }

        var cp = p - c;
        var d5 = Vector3.Dot(ab, cp);
        var d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6)
        {
            return cp.LengthSquared();
        }

        var vb = (d5 * d2) - (d1 * d6);
        if (vb <= 0 && d2 >= 0 && d6 <= 0)
        {
            return (ap - (ac * (d2 / (d2 - d6)))).LengthSquared();
        }

        var va = (d3 * d6) - (d5 * d4);
        if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0)
        {
            return (bp - ((c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6))))).LengthSquared();
        }

        var normal = Vector3.Cross(ab, ac);
        var distance = Vector3.Dot(ap, normal);
        return distance * distance / normal.LengthSquared();
    }

    private const int ChunkSize = 1 << 15;

    private static int Chunks(int count) => (count + ChunkSize - 1) / ChunkSize;

    /// <summary>Where a point comes on a curve that visits neighbours one after the other (Morton order, 21 bits an axis).</summary>
    private static ulong CurvePosition(Vector3 cell) => Spread((ulong)cell.X) << 2 | Spread((ulong)cell.Y) << 1 | Spread((ulong)cell.Z);

    private static ulong Spread(ulong value)
    {
        value &= 0x1FFFFF;
        value = (value | value << 32) & 0x1F00000000FFFF;
        value = (value | value << 16) & 0x1F0000FF0000FF;
        value = (value | value << 8) & 0x100F00F00F00F00F;
        value = (value | value << 4) & 0x10C30C30C30C30C3;
        return (value | value << 2) & 0x1249249249249249;
    }

    private sealed class Builder(Node[] nodes, Vector3[] corners, ulong[] keys, int triangles)
    {
        /// <summary>Fills in the subtree over leaves <paramref name="first"/> to <paramref name="end"/>, which begins at node <paramref name="at"/>.</summary>
        public void Build(int at, int first, int end)
        {
            ref var node = ref nodes[at];
            node.Skip = at + ((end - first) * 2) - 1;
            if (end - first == 1)
            {
                var start = first * LeafTriangles;
                var count = Math.Min(LeafTriangles, triangles - start);
                node.Leaf = (start << 3) | count;
                node.Low = node.High = corners[start * 3];
                foreach (var corner in corners.AsSpan(start * 3, count * 3))
                {
                    node.Low = Vector3.Min(node.Low, corner);
                    node.High = Vector3.Max(node.High, corner);
                }

                return;
            }

            var split = Split(first, end);
            var left = at + 1;
            var right = left + ((split - first) * 2) - 1;
            if (end - first > 4096)
            {
                Parallel.Invoke(() => Build(left, first, split), () => Build(right, split, end));
            }
            else
            {
                Build(left, first, split);
                Build(right, split, end);
            }

            node.Leaf = -1;
            node.Low = Vector3.Min(nodes[left].Low, nodes[right].Low);
            node.High = Vector3.Max(nodes[left].High, nodes[right].High);
        }

        /// <summary>Where the highest bit of the curve position changes: the widest gap between neighbours.</summary>
        private int Split(int first, int end)
        {
            var low = keys[first * LeafTriangles];
            var high = keys[(end - 1) * LeafTriangles];
            if (low == high)
            {
                return (first + end) / 2;
            }

            var bit = 63 - BitOperations.LeadingZeroCount(low ^ high);
            var (from, to) = (first, end - 1);
            while (to - from > 1)
            {
                var middle = (from + to) / 2;
                if ((keys[middle * LeafTriangles] >> bit & 1) == 0)
                {
                    from = middle;
                }
                else
                {
                    to = middle;
                }
            }

            return to;
        }
    }
}
