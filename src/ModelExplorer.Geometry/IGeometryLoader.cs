namespace ModelExplorer.Geometry;

/// <summary>
/// Loads a mesh from a single file. One implementation per file format.
/// </summary>
/// <remarks>
/// Everything downstream — the viewer, the thumbnail renderer, the indexer —
/// talks to this interface rather than to a specific format.
/// </remarks>
public interface IGeometryLoader
{
    /// <summary>What people call the format, e.g. "STEP" for .step and .stp files.</summary>
    string FormatName { get; }

    /// <summary>Lower-case extensions including the leading dot, e.g. ".stl".</summary>
    IReadOnlyList<string> SupportedExtensions { get; }

    /// <summary>
    /// Cheap extension test. A true result is a candidate, not a guarantee —
    /// <see cref="Load"/> still validates the actual content.
    /// </summary>
    bool CanLoad(string path);

    /// <summary>
    /// Whether loading typically takes seconds rather than milliseconds. Work done
    /// ahead of being asked for, such as thumbnails, runs only a few of these at once.
    /// </summary>
    bool IsSlow => false;

    /// <summary>
    /// Reads the file into a mesh.
    /// </summary>
    /// <param name="progress">
    /// Told now and then how far the load has got, from 0 to 1. From any thread, and
    /// from several at once, so a value can be lower than the one before it.
    /// </param>
    /// <exception cref="GeometryFormatException">The file is malformed or not the expected format.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    MeshData Load(string path, CancellationToken cancellationToken = default, IProgress<float>? progress = null);
}

/// <summary>A file format and the extensions its files have, lower case with the dot.</summary>
public sealed record ModelFormat(string Name, IReadOnlyList<string> Extensions);

/// <summary>
/// Raised when a file cannot be interpreted as its apparent format. Distinct
/// from <see cref="IOException"/> so the UI can tell "file is corrupt" apart
/// from "file could not be read".
/// </summary>
public sealed class GeometryFormatException : Exception
{
    public GeometryFormatException(string message)
        : base(message)
    {
    }

    public GeometryFormatException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
