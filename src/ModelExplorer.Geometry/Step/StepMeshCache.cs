using System.Buffers;
using System.IO.Hashing;

namespace ModelExplorer.Geometry.Step;

/// <summary>
/// Converted STEP files on disk, so that only the first opening of each is slow.
/// </summary>
/// <remarks>
/// Keyed by the whole content, not by a sample of it as thumbnails are: two exports of
/// a part can differ in one dimension deep in the file, and showing the wrong one would
/// be a wrong model, not just a wrong picture. Hashing costs little next to the
/// conversion, which has to read the file as well.
/// </remarks>
public sealed class StepMeshCache(string directory, long limitBytes = StepMeshCache.DefaultLimit)
{
    public const long DefaultLimit = 1L << 30;

    private const string Extension = ".mesh";

    private readonly Lock _trimming = new();

    /// <summary>Beside the index and the thumbnails.</summary>
    public static string DefaultDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ModelExplorer",
        "meshes");

    public string Directory { get; } = directory;

    /// <summary>32 hex characters identifying a file's content.</summary>
    public static string KeyOf(string path, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 0, FileOptions.SequentialScan);
        var hash = new XxHash128();
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            int read;
            while ((read = stream.Read(buffer)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hash.Append(buffer.AsSpan(0, read));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return Convert.ToHexStringLower(hash.GetCurrentHash());
    }

    /// <summary>The converted model, or null if there is none. A damaged one is deleted.</summary>
    public MeshData? TryRead(string key, CancellationToken cancellationToken)
    {
        var path = PathFor(key);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var mesh = StepMeshFile.Read(path, cancellationToken);
            MarkUsed(path);
            return mesh;
        }
        catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException)
        {
            TryDelete(path);
            return null;
        }
    }

    /// <summary>Where a conversion writes to before <see cref="Add"/> puts its result into the cache.</summary>
    public string TemporaryPath()
    {
        System.IO.Directory.CreateDirectory(Directory);
        return Path.Combine(Directory, $"{Guid.NewGuid():N}.tmp");
    }

    /// <summary>Takes a complete mesh file over under <paramref name="key"/> and makes room for it if need be.</summary>
    public void Add(string key, string temporaryPath)
    {
        try
        {
            File.Move(temporaryPath, PathFor(key), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && File.Exists(PathFor(key)))
        {
            // Another instance converted the same file and has it open: that one is as good.
            TryDelete(temporaryPath);
        }

        Trim();
    }

    /// <summary>Deletes every converted model.</summary>
    /// <returns>How many files were removed.</returns>
    public int Clear() =>
        System.IO.Directory.Exists(Directory)
            ? System.IO.Directory.EnumerateFiles(Directory, "*" + Extension).ToList().Count(TryDelete)
            : 0;

    private string PathFor(string key) => Path.Combine(Directory, key + Extension);

    /// <summary>The files not used for longest go first, until a fifth of the space is free again.</summary>
    private void Trim()
    {
        lock (_trimming)
        {
            // Left behind by a crash or a power cut; no conversion takes a day.
            var files = new DirectoryInfo(Directory).GetFiles();
            foreach (var abandoned in files.Where(file => file.Extension == ".tmp" && file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1)))
            {
                TryDelete(abandoned.FullName);
            }

            var meshes = files.Where(file => file.Extension == Extension).OrderBy(file => file.LastWriteTimeUtc).ToList();
            var total = meshes.Sum(file => file.Length);
            if (total <= limitBytes)
            {
                return;
            }

            // The newest stays whatever its size: it was just asked for.
            foreach (var file in meshes.SkipLast(1))
            {
                if (total <= limitBytes / 5 * 4)
                {
                    break;
                }

                if (TryDelete(file.FullName))
                {
                    total -= file.Length;
                }
            }
        }
    }

    /// <summary>The write time doubles as the time of last use; Windows does not keep that reliably.</summary>
    private static void MarkUsed(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
