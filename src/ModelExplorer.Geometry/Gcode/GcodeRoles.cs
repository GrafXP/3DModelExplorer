using System.Numerics;

namespace ModelExplorer.Geometry.Gcode;

/// <summary>The slicers' names for what a line is for, and ours.</summary>
public static class GcodeRoles
{
    /// <summary>
    /// The role behind a slicer's own name for it, in lower case: "external perimeter"
    /// (PrusaSlicer), "wall-outer" (Cura), "outer wall" (Bambu Studio, OrcaSlicer) and
    /// "outer perimeter" (Simplify3D) are all the same thing.
    /// </summary>
    /// <remarks>
    /// By keyword rather than by a list of every slicer's vocabulary, which would be out
    /// of date with their next release. The order matters: "support material interface"
    /// is both kinds of support, "internal solid infill" is solid before it is infill.
    /// </remarks>
    public static ToolpathRole Parse(ReadOnlySpan<byte> name)
    {
        if (Has(name, "support"u8) || Has(name, "raft"u8))
        {
            return Has(name, "interface"u8) || Has(name, "dense"u8) ? ToolpathRole.SupportInterface : ToolpathRole.Support;
        }

        if (Has(name, "skirt"u8) || Has(name, "brim"u8))
        {
            return ToolpathRole.SkirtBrim;
        }

        if (Has(name, "tower"u8) || Has(name, "pillar"u8) || Has(name, "ooze"u8))
        {
            return ToolpathRole.PrimeTower;
        }

        if (Has(name, "custom"u8))
        {
            return ToolpathRole.Custom;
        }

        if (Has(name, "overhang"u8))
        {
            return ToolpathRole.Overhang;
        }

        if (Has(name, "bridge"u8))
        {
            return ToolpathRole.Bridge;
        }

        if (Has(name, "iron"u8))
        {
            return ToolpathRole.Ironing;
        }

        if (Has(name, "gap"u8))
        {
            return ToolpathRole.GapFill;
        }

        if (Has(name, "outer"u8) || Has(name, "external"u8))
        {
            return ToolpathRole.OuterWall;
        }

        if (Has(name, "wall"u8) || Has(name, "perimeter"u8) || Has(name, "shell"u8) || Has(name, "single extrusion"u8))
        {
            return ToolpathRole.InnerWall;
        }

        if (Has(name, "top"u8))
        {
            return ToolpathRole.TopSurface;
        }

        if (Has(name, "solid"u8) || Has(name, "skin"u8) || Has(name, "bottom"u8))
        {
            return ToolpathRole.SolidInfill;
        }

        return Has(name, "fill"u8) ? ToolpathRole.Infill : ToolpathRole.Unknown;
    }

    public static string Label(ToolpathRole role) => role switch
    {
        ToolpathRole.OuterWall => "Outer wall",
        ToolpathRole.InnerWall => "Inner wall",
        ToolpathRole.Overhang => "Overhang",
        ToolpathRole.Infill => "Infill",
        ToolpathRole.SolidInfill => "Solid infill",
        ToolpathRole.TopSurface => "Top surface",
        ToolpathRole.Ironing => "Ironing",
        ToolpathRole.Bridge => "Bridge",
        ToolpathRole.GapFill => "Gap fill",
        ToolpathRole.SkirtBrim => "Skirt, brim",
        ToolpathRole.Support => "Support",
        ToolpathRole.SupportInterface => "Support interface",
        ToolpathRole.PrimeTower => "Prime tower",
        ToolpathRole.Custom => "Start/end code",
        _ => "Not labelled",
    };

    /// <summary>
    /// The colour a role is drawn in, close to PrusaSlicer's and OrcaSlicer's, so a
    /// print looks familiar. Unlabelled lines take the model colour instead.
    /// </summary>
    public static Vector3 Color(ToolpathRole role) => role switch
    {
        ToolpathRole.OuterWall => Rgb(0xFF7D38),
        ToolpathRole.InnerWall => Rgb(0xFFE64D),
        ToolpathRole.Overhang => Rgb(0x4A6CFF),
        ToolpathRole.Infill => Rgb(0xB03029),
        ToolpathRole.SolidInfill => Rgb(0x9654CC),
        ToolpathRole.TopSurface => Rgb(0xF04040),
        ToolpathRole.Ironing => Rgb(0xFF8C69),
        ToolpathRole.Bridge => Rgb(0x4D80BA),
        ToolpathRole.GapFill => Rgb(0xF0F0F0),
        ToolpathRole.SkirtBrim => Rgb(0x00876E),
        ToolpathRole.Support => Rgb(0x3CDC3C),
        ToolpathRole.SupportInterface => Rgb(0x1E9A3C),
        ToolpathRole.PrimeTower => Rgb(0xB3E3AB),
        ToolpathRole.Custom => Rgb(0x5ED194),
        _ => Rgb(0x9EABBD),
    };

    private static Vector3 Rgb(int value) =>
        new Vector3(value >> 16, (value >> 8) & 0xFF, value & 0xFF) / 255f;

    private static bool Has(ReadOnlySpan<byte> name, ReadOnlySpan<byte> word) => name.IndexOf(word) >= 0;
}
