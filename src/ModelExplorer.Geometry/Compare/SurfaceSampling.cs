using System.Numerics;

namespace ModelExplorer.Geometry.Compare;

/// <summary>Points spread evenly over a surface, each standing for the area around it.</summary>
internal static class SurfaceSampling
{
    /// <summary>
    /// Calls <paramref name="visit"/> with the points of one triangle, about
    /// <paramref name="spacing"/> apart but at least one, its unit normal, and the area
    /// each of them stands for.
    /// </summary>
    public static void Triangle<TState>(Vector3 a, Vector3 b, Vector3 c, float spacing, ref TState state, Visit<TState> visit)
        where TState : allows ref struct
    {
        var normal = Vector3.Cross(b - a, c - a);
        var twice = normal.Length();
        if (!(twice > 1e-20f))
        {
            return;
        }

        normal /= twice;

        // Rows parallel to the longest edge, so that a sliver gets a line of points and
        // not a square of them.
        var (ab, bc, ca) = ((b - a).LengthSquared(), (c - b).LengthSquared(), (a - c).LengthSquared());
        if (bc >= ab && bc >= ca)
        {
            (a, b, c) = (b, c, a);
        }
        else if (ca >= ab && ca >= bc)
        {
            (a, b, c) = (c, a, b);
        }

        var length = Vector3.Distance(a, b);
        var rows = Math.Clamp((int)MathF.Ceiling(twice / length / spacing), 1, 4096);
        for (var row = 0; row < rows; row++)
        {
            var height = (row + 0.5f) / rows;
            var points = Math.Clamp((int)MathF.Ceiling(length * (1 - height) / spacing), 1, 4096);
            var area = twice * (1 - height) / rows / points;
            var start = Vector3.Lerp(a, c, height);
            var step = (Vector3.Lerp(b, c, height) - start) / points;
            for (var i = 0; i < points; i++)
            {
                visit(ref state, start + (step * (i + 0.5f)), normal, area);
            }
        }
    }

    public delegate void Visit<TState>(ref TState state, Vector3 point, Vector3 normal, float area)
        where TState : allows ref struct;
}
