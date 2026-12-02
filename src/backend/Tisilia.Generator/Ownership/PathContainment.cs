namespace Tisilia.Generator.Ownership;

/// <summary>
/// Whether a path stays inside a directory: by its text (no "..", no rooted path) and by what the file system resolves on the way
/// (no directory between the two that is a symlink or reparse point). Every place that writes or bundles files under a root asks
/// here, so a root written with a trailing separator, or one that is a drive, is handled the same everywhere.
/// </summary>
public static class PathContainment
{
    /// <summary>The full path of a directory without a trailing separator; a drive or file-system root keeps its own.</summary>
    public static string NormalizeRoot(string directory) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    /// <summary>
    /// The full path of <paramref name="relative"/> ('/'-separated) under <paramref name="root"/>, or null when it is not strictly
    /// inside it: the root itself, a path that leaves it through "..", and a rooted path are all outside.
    /// </summary>
    public static string? Resolve(string root, string relative)
    {
        var normalized = NormalizeRoot(root);
        var full = Path.GetFullPath(Path.Combine(normalized, relative.Replace('/', Path.DirectorySeparatorChar)));
        return IsInside(normalized, full) ? full : null;
    }

    /// <summary>Whether the full path <paramref name="fullPath"/> is strictly inside <paramref name="root"/>, by its text.</summary>
    public static bool IsInside(string root, string fullPath)
    {
        var normalized = NormalizeRoot(root);
        // "C:\" and "/" already end with the separator; "C:\out" must not match "C:\output\file"
        var prefix = Path.EndsInDirectorySeparator(normalized) ? normalized : normalized + Path.DirectorySeparatorChar;
        return fullPath.Length > prefix.Length && fullPath.StartsWith(prefix, StringComparison.Ordinal);
    }

    /// <summary>
    /// The first directory between <paramref name="root"/> and the file <paramref name="fullPath"/> that is a symlink or reparse
    /// point, as a '/'-separated path relative to the root; null when there is none. A write to the file would follow that link
    /// to wherever it points. The root itself and the file are not looked at, and a directory that does not exist yet ends the walk.
    /// </summary>
    public static string? LinkOnTheWay(string root, string fullPath)
    {
        var normalized = NormalizeRoot(root);
        if (!IsInside(normalized, fullPath))
        {
            return null;
        }

        var directory = normalized;
        var segments = Path.GetRelativePath(normalized, fullPath).Split(Path.DirectorySeparatorChar);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            directory = Path.Combine(directory, segments[i]);
            var info = new DirectoryInfo(directory);
            if (!info.Exists && info.LinkTarget is null)
            {
                return null;
            }

            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return string.Join('/', segments[..(i + 1)]);
            }
        }

        return null;
    }
}
