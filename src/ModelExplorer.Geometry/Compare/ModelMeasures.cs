using System.Numerics;
using ModelExplorer.Geometry.Gcode;

namespace ModelExplorer.Geometry.Compare;

/// <summary>What can be said about a model in numbers.</summary>
/// <param name="Volume">
/// Cubic millimetres: of the solid, or of the plastic a print lays down. Null for a
/// surface that does not enclose one.
/// </param>
/// <param name="Area">Square millimetres of surface; null for a print.</param>
/// <param name="PathLength">Millimetres of printed line; null for a mesh.</param>
public sealed record ModelMeasures(double? Volume, double? Area, double? PathLength)
{
    private const int ChunkTriangles = 1 << 16;

    /// <summary>Whether the surface has no boundary, so that inside and outside mean something.</summary>
    public bool IsClosed => Area is not null && Volume is not null;

    public static ModelMeasures Of(MeshData mesh, CancellationToken cancellationToken = default) =>
        mesh.Toolpath is { } toolpath ? Of(toolpath) : OfSurface(mesh, cancellationToken);

    private static ModelMeasures OfSurface(MeshData mesh, CancellationToken cancellationToken)
    {
        var center = mesh.Bounds.Center;
        var positions = mesh.Positions;
        var indices = mesh.Indices;
        double volume = 0, area = 0, x = 0, y = 0, z = 0;
        var gate = new Lock();
        Parallel.For(0, (mesh.TriangleCount + ChunkTriangles - 1) / ChunkTriangles, new ParallelOptions { CancellationToken = cancellationToken }, chunk =>
        {
            double chunkVolume = 0, chunkArea = 0, sumX = 0, sumY = 0, sumZ = 0;
            var end = Math.Min(mesh.TriangleCount, (chunk + 1) * ChunkTriangles) * 3;
            for (var i = chunk * ChunkTriangles * 3; i < end; i += 3)
            {
                var a = positions[indices[i]] - center;
                var b = positions[indices[i + 1]] - center;
                var c = positions[indices[i + 2]] - center;
                var normal = Vector3.Cross(b - a, c - a);
                chunkVolume += Vector3.Dot(a, normal);
                chunkArea += normal.Length();
                (sumX, sumY, sumZ) = (sumX + normal.X, sumY + normal.Y, sumZ + normal.Z);
            }

            lock (gate)
            {
                volume += chunkVolume;
                area += chunkArea;
                (x, y, z) = (x + sumX, y + sumY, z + sumZ);
            }
        });

        // Around a closed surface the areas facing any way are matched by those facing
        // the other way, so their normals cancel out. A hole leaves its size over.
        var open = Math.Sqrt((x * x) + (y * y) + (z * z)) > area * 1e-3;
        return new ModelMeasures(open || !double.IsFinite(volume) ? null : Math.Abs(volume) / 6, area / 2, null);
    }

    private static ModelMeasures Of(ToolpathData toolpath)
    {
        double volume = 0, length = 0;
        for (var i = 1; i < toolpath.Points.Length; i++)
        {
            ref readonly var point = ref toolpath.Points[i];
            if (point.IsDrawn)
            {
                var step = Vector3.Distance(toolpath.Points[i - 1].Position, point.Position);
                length += step;

                // A rectangle with round sides, as the reader assumes when it has to work out the width.
                volume += step * point.Height * (point.Width - (point.Height * (1 - (MathF.PI / 4))));
            }
        }

        return new ModelMeasures(volume, null, length);
    }
}
