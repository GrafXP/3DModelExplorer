using ModelExplorer.Geometry.Gcode;
using ModelExplorer.Geometry.Step;
using ModelExplorer.Geometry.Stl;
using ModelExplorer.Geometry.ThreeMf;

namespace ModelExplorer.Geometry;

/// <summary>
/// Routes a file to the loader that handles its format.
/// </summary>
public sealed class GeometryLoaderRegistry
{
    private readonly List<IGeometryLoader> _loaders;

    public GeometryLoaderRegistry(IEnumerable<IGeometryLoader> loaders)
    {
        _loaders = [.. loaders];
        Formats = [.. _loaders.Select(l => new ModelFormat(l.FormatName, l.SupportedExtensions))];
        SupportedExtensions = [.. _loaders
            .SelectMany(l => l.SupportedExtensions)
            .Select(e => e.ToLowerInvariant())
            .Distinct()
            .Order()];
    }

    /// <summary>The registry the app runs with.</summary>
    public static GeometryLoaderRegistry CreateDefault() => new([new StlLoader(), new ThreeMfLoader(), new StepLoader(), new GcodeLoader()]);

    public IReadOnlyList<string> SupportedExtensions { get; }

    /// <summary>The formats that can be opened, the most common first.</summary>
    public IReadOnlyList<ModelFormat> Formats { get; }

    /// <summary>A file dialog filter covering every registered format.</summary>
    public string BuildFileDialogFilter()
    {
        var all = string.Join(';', SupportedExtensions.Select(e => $"*{e}"));
        var perFormat = SupportedExtensions.Select(e => $"{e.TrimStart('.').ToUpperInvariant()} files (*{e})|*{e}");
        return string.Join('|', [$"3D models ({all})|{all}", .. perFormat, "All files (*.*)|*.*"]);
    }

    public bool IsSupported(string path) => _loaders.Any(l => l.CanLoad(path));

    /// <summary>Whether a file is a print, which has lines and no surface.</summary>
    public bool IsPrint(string path) => _loaders.Any(l => l is GcodeLoader && l.CanLoad(path));

    /// <inheritdoc cref="IGeometryLoader.IsSlow"/>
    public bool IsSlow(string path) => _loaders.Any(l => l.IsSlow && l.CanLoad(path));

    public MeshData Load(string path, CancellationToken cancellationToken = default) => Load(path, cancellationToken, null);

    /// <inheritdoc cref="IGeometryLoader.Load"/>
    public MeshData Load(string path, CancellationToken cancellationToken, IProgress<float>? progress)
    {
        foreach (var loader in _loaders)
        {
            if (loader.CanLoad(path))
            {
                return loader.Load(path, cancellationToken, progress);
            }
        }

        throw new GeometryFormatException(
            $"No loader registered for '{Path.GetExtension(path)}' files.");
    }
}
