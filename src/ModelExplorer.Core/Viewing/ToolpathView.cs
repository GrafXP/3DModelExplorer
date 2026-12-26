using ModelExplorer.Geometry.Gcode;

namespace ModelExplorer.Core.Viewing;

/// <summary>
/// How much of a print is shown: up to which height, and which types of line.
/// </summary>
/// <remarks>
/// One setting for every pane, like the cutting plane. The limit is a height, not a
/// layer number, so two prints sliced at different layer heights are always shown up
/// to the same point.
/// </remarks>
public sealed class ToolpathView
{
    /// <summary>The height in millimetres up to which layers are drawn; infinite for all of them.</summary>
    public float Limit { get; set; } = float.PositiveInfinity;

    /// <summary>Draw only the topmost of those layers.</summary>
    public bool OnlyTop { get; set; }

    /// <summary>A bit per <see cref="ToolpathRole"/> that is not drawn.</summary>
    public uint HiddenRoles { get; set; }

    public bool Shows(ToolpathRole role) => (HiddenRoles >> (int)role & 1) == 0;

    public void Show(ToolpathRole role, bool visible)
    {
        var bit = 1u << (int)role;
        HiddenRoles = visible ? HiddenRoles & ~bit : HiddenRoles | bit;
    }

    public void ShowAllLayers()
    {
        Limit = float.PositiveInfinity;
        OnlyTop = false;
    }

    /// <summary>
    /// Index into <see cref="ToolpathData.LayerHeights"/> of the topmost layer shown;
    /// -1 when the limit is below the first one.
    /// </summary>
    public int TopLayer(ToolpathData toolpath) => toolpath.LayerAt(Limit);

    /// <summary>
    /// Limits the view to a layer of <paramref name="toolpath"/>. Its last layer lifts
    /// the limit, so that a taller print beside it is then shown whole as well.
    /// </summary>
    public void SetTopLayer(ToolpathData toolpath, int layer)
    {
        var heights = toolpath.LayerHeights;
        Limit = layer >= heights.Length - 1 ? float.PositiveInfinity : heights[Math.Max(layer, 0)];
    }
}
