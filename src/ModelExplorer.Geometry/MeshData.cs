using System.Numerics;
using ModelExplorer.Geometry.Gcode;

namespace ModelExplorer.Geometry;

/// <summary>
/// What a file holds, independent of any renderer: a triangle mesh, or for G-code
/// the <see cref="Toolpath"/> that is printed.
/// </summary>
/// <remarks>
/// STL and 3MF geometry is stored unwelded: three distinct vertices per triangle,
/// with the face normal replicated across them. That is deliberate. STL has no
/// vertex sharing to begin with, printable models are faceted rather than smooth,
/// and welding would cost more time than it saves on load. STEP geometry shares
/// vertices within a face and carries the exact normals of the curved surface.
/// </remarks>
public sealed class MeshData
{
    public required Vector3[] Positions { get; init; }

    public required Vector3[] Normals { get; init; }

    public required int[] Indices { get; init; }

    /// <summary>The model's extent. For a toolpath: the printed object, without skirt or purge lines.</summary>
    public required BoundingBox Bounds { get; init; }

    /// <summary>
    /// The printed lines of a G-code file; null for everything else. A toolpath has
    /// no triangles, so what works on surfaces (solid cuts, differences) skips it.
    /// </summary>
    public ToolpathData? Toolpath { get; init; }

    /// <summary>Whether there is nothing to draw.</summary>
    public bool IsEmpty => TriangleCount == 0 && Toolpath is null;

    public int TriangleCount => Indices.Length / 3;

    public int VertexCount => Positions.Length;

    /// <summary>Approximate managed footprint, for diagnostics and cache sizing.</summary>
    public long ApproximateBytes =>
        ((long)Positions.Length * 12) + ((long)Normals.Length * 12) + ((long)Indices.Length * 4) +
        (Toolpath?.ApproximateBytes ?? 0);

    public static MeshData Empty { get; } = new()
    {
        Positions = [],
        Normals = [],
        Indices = [],
        Bounds = BoundingBox.Empty,
    };
}
