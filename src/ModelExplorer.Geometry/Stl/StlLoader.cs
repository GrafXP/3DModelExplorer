namespace ModelExplorer.Geometry.Stl;

/// <inheritdoc />
public sealed class StlLoader : IGeometryLoader
{
    public string FormatName => "STL";

    public IReadOnlyList<string> SupportedExtensions { get; } = [".stl"];

    public bool CanLoad(string path) =>
        Path.GetExtension(path.AsSpan()).Equals(".stl", StringComparison.OrdinalIgnoreCase);

    public MeshData Load(string path, CancellationToken cancellationToken = default, IProgress<float>? progress = null) =>
        StlReader.Read(path, cancellationToken, progress);
}
