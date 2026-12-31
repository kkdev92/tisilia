namespace Tisilia.Tool;

/// <summary>
/// The files that one generation run depends on, and what each was when the run was about to read it. <c>watch</c> looks at them again
/// at an interval instead of asking the file system to report changes: a file system watcher ends with the directory it watches,
/// cannot be set up before there is one, and hears nothing on some network and container mounts.
/// </summary>
internal sealed class WatchedInputs
{
    // paths name the same file whatever their case on Windows, and different files elsewhere
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Dictionary<string, (DateTime Written, long Length)?> _files = new(Paths);

    public int Count => _files.Count;

    /// <summary>Takes note of files before they are read: whatever is written to them from now on is a change, also while the run is going on.</summary>
    public void Add(IReadOnlyList<string> files)
    {
        foreach (var file in files.Select(Path.GetFullPath))
        {
            _files.TryAdd(file, Look(file));
        }
    }

    /// <summary>
    /// Whether one of the files is there and is not what the run was about to read. A file that is gone is not a change yet: many
    /// programs replace a file by removing it first, and a run without it could only fail.
    /// </summary>
    public bool Changed() => _files.Any(file => Look(file.Key) is { } now && now != file.Value);

    public bool SameFilesAs(WatchedInputs other) => _files.Count == other._files.Count && _files.Keys.All(other._files.ContainsKey);

    private static (DateTime Written, long Length)? Look(string file)
    {
        var info = new FileInfo(file);
        return info.Exists ? (info.LastWriteTimeUtc, info.Length) : null;
    }
}
