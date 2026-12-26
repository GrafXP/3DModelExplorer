using ModelExplorer.Indexing;

namespace ModelExplorer.Core.Library;

/// <summary>
/// Finds versions of a file by its name, as CAD programs number their exports:
/// "Main Plate v29.stl", "Main Plate v30.stl".
/// </summary>
public static class ModelVersions
{
    /// <summary>
    /// The version before <paramref name="path"/> among <paramref name="files"/>: the same
    /// name with the next lower number there is. Of several with that number, the one in
    /// the same folder and of the same type is preferred. Null if there is none.
    /// </summary>
    public static ModelFile? Previous(string path, IEnumerable<ModelFile> files)
    {
        var name = System.IO.Path.GetFileName(path);
        if (!TryParse(name, out var stem, out var number))
        {
            return null;
        }

        var folder = System.IO.Path.GetDirectoryName(path) ?? string.Empty;
        var extension = System.IO.Path.GetExtension(name);
        return files
            .Select(file => (File: file, Is: TryParse(file.Name, out var other, out var version) && version < number &&
                other.Equals(stem, StringComparison.OrdinalIgnoreCase), Version: version))
            .Where(candidate => candidate.Is && IsPrint(candidate.File.Name) == IsPrint(name))
            .OrderByDescending(candidate => candidate.Version)
            .ThenByDescending(candidate => folder.Equals(System.IO.Path.GetDirectoryName(candidate.File.FullPath), StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(candidate => extension.Equals(System.IO.Path.GetExtension(candidate.File.Name), StringComparison.OrdinalIgnoreCase))
            .Select(candidate => candidate.File)
            .FirstOrDefault();
    }

    /// <summary>Splits "Main Plate v30.stl" into "Main Plate" and 30.</summary>
    private static bool TryParse(string fileName, out string stem, out int number)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(fileName.AsSpan());
        var digits = name.Length;
        while (digits > 0 && char.IsAsciiDigit(name[digits - 1]))
        {
            digits--;
        }

        number = 0;
        stem = string.Empty;
        if (digits == name.Length || digits < 2 || name[digits - 1] is not ('v' or 'V') || !int.TryParse(name[digits..], out number))
        {
            return false;
        }

        // "Main Plate v3" and "part_v3", but not "rev3" or "drive3v2".
        var before = name[..(digits - 1)].TrimEnd(" _-.+");
        if (before.IsEmpty || before.Length == digits - 1)
        {
            return false;
        }

        stem = before.ToString();
        return true;
    }

    /// <summary>A print is only ever a version of another print.</summary>
    private static bool IsPrint(string fileName) =>
        System.IO.Path.GetExtension(fileName.AsSpan()) is var extension &&
        (extension.Equals(".gcode", StringComparison.OrdinalIgnoreCase) || extension.Equals(".gco", StringComparison.OrdinalIgnoreCase));
}
