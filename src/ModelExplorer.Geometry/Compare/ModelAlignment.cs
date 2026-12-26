using System.Numerics;

namespace ModelExplorer.Geometry.Compare;

/// <summary>Finds how to move one version of a model onto another.</summary>
/// <remarks>
/// Versions of a part rarely share an origin: exporters centre them, drop them on the bed,
/// or keep what the drawing had. Lining up the centres only helps while the size is the
/// same. But a change to a part mostly leaves some of its sides where they were, so what is
/// tried is lining up either side or the middle on each axis, and what is kept is the
/// position in which most of the two surfaces coincides. Models are moved, never turned.
/// </remarks>
public static class ModelAlignment
{
    private const int PointsPerModel = 1500;

    /// <summary>What to add to <paramref name="model"/>'s coordinates to get to <paramref name="reference"/>'s.</summary>
    /// <returns>The shift, and the share of the surfaces that coincides with it, from 0 to 1.</returns>
    public static (Vector3 Shift, float Match) BestMatch(SurfaceIndex reference, SurfaceIndex model, float tolerance, CancellationToken cancellationToken = default)
    {
        var (a, b) = (reference.Bounds, model.Bounds);
        if (reference.TriangleCount == 0 || model.TriangleCount == 0)
        {
            return (Vector3.Zero, 0);
        }

        tolerance = MathF.Max(tolerance, a.Size.Length() * 0.0005f);
        var x = Candidates(a.Min.X, a.Max.X, b.Min.X, b.Max.X, tolerance);
        var y = Candidates(a.Min.Y, a.Max.Y, b.Min.Y, b.Max.Y, tolerance);
        var z = Candidates(a.Min.Z, a.Max.Z, b.Min.Z, b.Max.Z, tolerance);
        var shifts = (from sx in x from sy in y from sz in z select new Vector3(sx, sy, sz)).ToArray();

        var ofReference = Points(reference);
        var ofModel = Points(model);
        var matches = new float[shifts.Length];
        Parallel.For(0, shifts.Length, new ParallelOptions { CancellationToken = cancellationToken }, i =>
        {
            var near = ofReference.Count(point => model.IsNear(point - shifts[i], tolerance)) +
                ofModel.Count(point => reference.IsNear(point + shifts[i], tolerance));
            matches[i] = near / (float)(ofReference.Length + ofModel.Length);
        });

        // The order the candidates come in is the order of preference: the files' own
        // positions first. Another has to be clearly better to be chosen over it.
        var best = 0;
        for (var i = 1; i < shifts.Length; i++)
        {
            if (matches[i] > matches[best] + 0.01f)
            {
                best = i;
            }
        }

        // Nothing fits on anything: at least put them in the same place.
        return matches[best] < 0.02f ? (a.Center - b.Center, matches[best]) : (shifts[best], matches[best]);
    }

    private static List<float> Candidates(float lowA, float highA, float lowB, float highB, float tolerance)
    {
        var shifts = new List<float>();
        foreach (var shift in (ReadOnlySpan<float>)[0, ((lowA + highA) - (lowB + highB)) / 2, lowA - lowB, highA - highB])
        {
            if (!shifts.Any(known => MathF.Abs(known - shift) < tolerance / 4))
            {
                shifts.Add(shift);
            }
        }

        return shifts;
    }

    /// <summary>Points at even steps of area along the surface, always the same ones.</summary>
    private static Vector3[] Points(SurfaceIndex surface)
    {
        var corners = surface.Corners;
        double total = 0;
        for (var i = 0; i < corners.Length; i += 3)
        {
            total += Vector3.Cross(corners[i + 1] - corners[i], corners[i + 2] - corners[i]).Length();
        }

        var points = new Vector3[PointsPerModel];
        double sum = 0;
        var next = 0;
        for (var i = 0; i < corners.Length && next < points.Length; i += 3)
        {
            var (a, b, c) = (corners[i], corners[i + 1], corners[i + 2]);
            sum += Vector3.Cross(b - a, c - a).Length();
            while (next < points.Length && (next + 0.5) / points.Length * total <= sum)
            {
                // Spread within the triangle as well: a large face takes many of them.
                var u = Fraction(next * 0.7548776662466927);
                var v = Fraction(next * 0.5698402909980532);
                if (u + v > 1)
                {
                    (u, v) = (1 - u, 1 - v);
                }

                points[next++] = a + ((b - a) * u) + ((c - a) * v);
            }
        }

        return points[..next];
    }

    private static float Fraction(double value) => (float)(value - Math.Floor(value));
}
