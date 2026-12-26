namespace ModelExplorer.Geometry.Gcode;

/// <inheritdoc />
public sealed class GcodeLoader : IGeometryLoader
{
    public string FormatName => "G-code";

    public IReadOnlyList<string> SupportedExtensions { get; } = [".gcode", ".gco"];

    public bool CanLoad(string path)
    {
        var extension = Path.GetExtension(path.AsSpan());
        return extension.Equals(".gcode", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".gco", StringComparison.OrdinalIgnoreCase);
    }

    public MeshData Load(string path, CancellationToken cancellationToken = default, IProgress<float>? progress = null)
    {
        var toolpath = GcodeReader.Read(path, cancellationToken, progress);
        return new MeshData
        {
            Positions = [],
            Normals = [],
            Indices = [],
            Bounds = toolpath.ModelBounds,
            Toolpath = toolpath,
        };
    }
}
