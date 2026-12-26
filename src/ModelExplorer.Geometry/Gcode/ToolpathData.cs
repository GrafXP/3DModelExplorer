using System.Numerics;
using System.Runtime.InteropServices;

namespace ModelExplorer.Geometry.Gcode;

/// <summary>What a line of plastic is for, as far as the slicer's comments say.</summary>
/// <remarks>The values are stored in <see cref="ToolpathPoint.Bead"/> and index the renderer's colour table.</remarks>
public enum ToolpathRole : byte
{
    /// <summary>The file does not say.</summary>
    Unknown,
    OuterWall,
    InnerWall,
    Overhang,
    Infill,
    SolidInfill,
    TopSurface,
    Ironing,
    Bridge,
    GapFill,
    SkirtBrim,
    Support,
    SupportInterface,
    PrimeTower,

    /// <summary>The printer's own start and end code: purge lines and the like.</summary>
    Custom,
}

/// <summary>
/// One position of the nozzle. If <see cref="IsDrawn"/>, a bead of plastic runs to
/// here from the point before it.
/// </summary>
/// <remarks>
/// Sixteen bytes, uploaded to the GPU as they are: a long print has millions of
/// moves, and as triangles each would take thirty times as much.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
public readonly struct ToolpathPoint
{
    /// <summary>Widths and heights are stored in units of 2 µm, up to 8.19 mm.</summary>
    public const float BeadUnit = 0.002f;

    private const uint SizeMask = 0xFFF;
    private const int HeightShift = 12;
    private const int RoleShift = 24;
    private const uint RoleMask = 0x1F;
    private const uint DrawnFlag = 1u << 29;

    /// <summary>The nozzle's position in millimetres: the middle of the bead's top.</summary>
    public readonly Vector3 Position;

    /// <summary>Width (12 bits), height (12 bits), role (5 bits) and whether a bead leads here (1 bit).</summary>
    public readonly uint Bead;

    /// <summary>A bead from the previous point to <paramref name="position"/>.</summary>
    public ToolpathPoint(Vector3 position, float width, float height, ToolpathRole role)
    {
        Position = position;
        Bead = Quantize(width) | (Quantize(height) << HeightShift) | ((uint)role << RoleShift) | DrawnFlag;
    }

    /// <summary>The nozzle moved to <paramref name="position"/> without printing.</summary>
    public ToolpathPoint(Vector3 position) => Position = position;

    private ToolpathPoint(Vector3 position, uint bead)
    {
        Position = position;
        Bead = bead;
    }

    public bool IsDrawn => (Bead & DrawnFlag) != 0;

    public float Width => (Bead & SizeMask) * BeadUnit;

    public float Height => ((Bead >> HeightShift) & SizeMask) * BeadUnit;

    public ToolpathRole Role => (ToolpathRole)((Bead >> RoleShift) & RoleMask);

    internal ToolpathPoint WithRole(ToolpathRole role) =>
        new(Position, (Bead & ~(RoleMask << RoleShift)) | ((uint)role << RoleShift));

    internal ToolpathPoint WithSize(float width, float height) =>
        new(Position, (Bead & ~(SizeMask | (SizeMask << HeightShift))) | Quantize(width) | (Quantize(height) << HeightShift));

    private static uint Quantize(float millimetres) =>
        (uint)Math.Clamp((int)MathF.Round(millimetres / BeadUnit), 1, (int)SizeMask);
}

/// <summary>A run of points printed as one layer.</summary>
/// <param name="First">Index of its first point.</param>
/// <param name="Count">How many points it has.</param>
/// <param name="Z">The nozzle height it is printed at; its highest one where that rises within the layer.</param>
public readonly record struct ToolpathLayer(int First, int Count, float Z);

/// <summary>What a G-code file prints: the beads in printing order, and the layers they form.</summary>
public sealed class ToolpathData
{
    /// <summary>What belongs to the print job but not to the model: it is left out of the model's size.</summary>
    public const uint AuxiliaryRoles =
        (1u << (int)ToolpathRole.SkirtBrim) | (1u << (int)ToolpathRole.PrimeTower) | (1u << (int)ToolpathRole.Custom);

    /// <summary>Two layers this close in height are the same height: slicers write three decimals.</summary>
    private const float SameHeight = 0.002f;

    public ToolpathData(ToolpathPoint[] points, ToolpathLayer[] layers)
    {
        Points = points;
        Layers = layers;

        var model = BoundingBox.Empty;
        var all = BoundingBox.Empty;
        for (var i = 1; i < points.Length; i++)
        {
            ref readonly var end = ref points[i];
            if (!end.IsDrawn)
            {
                continue;
            }

            MoveCount++;
            RolesPresent |= 1u << (int)end.Role;
            var side = new Vector3(end.Width * 0.5f, end.Width * 0.5f, 0);
            var below = new Vector3(0, 0, end.Height);
            var start = points[i - 1].Position;
            var low = Vector3.Min(start, end.Position) - side - below;
            var high = Vector3.Max(start, end.Position) + side;
            all = new BoundingBox(Vector3.Min(all.Min, low), Vector3.Max(all.Max, high));
            if ((AuxiliaryRoles >> (int)end.Role & 1) == 0)
            {
                model = new BoundingBox(Vector3.Min(model.Min, low), Vector3.Max(model.Max, high));
            }
        }

        FullBounds = all;
        ModelBounds = model.IsEmpty ? all : model;
        LayerHeights = DistinctHeights(layers);
    }

    public ToolpathPoint[] Points { get; }

    /// <summary>The layers in printing order. They cover every drawn point.</summary>
    public ToolpathLayer[] Layers { get; }

    /// <summary>
    /// The heights there are layers at, lowest first. Shorter than <see cref="Layers"/>
    /// when objects are printed one after another.
    /// </summary>
    public float[] LayerHeights { get; }

    /// <summary>How many beads there are.</summary>
    public int MoveCount { get; }

    /// <summary>A bit per <see cref="ToolpathRole"/> that occurs.</summary>
    public uint RolesPresent { get; }

    /// <summary>The printed object, without skirt, brim, prime tower and purge lines.</summary>
    public BoundingBox ModelBounds { get; }

    /// <summary>Everything that is printed.</summary>
    public BoundingBox FullBounds { get; }

    public long ApproximateBytes => (Points.Length * 16L) + (Layers.Length * 12L);

    public bool Has(ToolpathRole role) => (RolesPresent >> (int)role & 1) != 0;

    /// <summary>Index into <see cref="LayerHeights"/> of the highest layer not above <paramref name="limit"/>; -1 if there is none.</summary>
    public int LayerAt(float limit)
    {
        var low = 0;
        var high = LayerHeights.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (LayerHeights[middle] <= limit + SameHeight)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low - 1;
    }

    /// <summary>
    /// The runs of points to draw to show the print up to the height
    /// <paramref name="limit"/>, or only the topmost layer of that. One run for an
    /// ordinary print; one per object when they are printed one after another.
    /// </summary>
    public List<(int First, int Count)> VisibleRuns(float limit = float.PositiveInfinity, bool onlyTop = false)
    {
        var runs = new List<(int First, int Count)>();
        var top = LayerAt(limit);
        if (top < 0)
        {
            return runs;
        }

        var highest = LayerHeights[top] + SameHeight;
        var lowest = onlyTop ? LayerHeights[top] - SameHeight : float.NegativeInfinity;
        foreach (var layer in Layers)
        {
            if (layer.Z > highest || layer.Z < lowest)
            {
                continue;
            }

            if (runs.Count > 0 && runs[^1].First + runs[^1].Count == layer.First)
            {
                runs[^1] = (runs[^1].First, runs[^1].Count + layer.Count);
            }
            else
            {
                runs.Add((layer.First, layer.Count));
            }
        }

        return runs;
    }

    private static float[] DistinctHeights(ToolpathLayer[] layers)
    {
        var heights = new List<float>(layers.Length);
        foreach (var z in layers.Select(layer => layer.Z).Order())
        {
            if (heights.Count == 0 || z > heights[^1] + SameHeight)
            {
                heights.Add(z);
            }
        }

        return [.. heights];
    }
}
