using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Tisilia.Documents;
using Tisilia.Generator.Canonical;
using Tisilia.Generator.Diagnostics;
using GeneratedFile = Tisilia.Generator.TypeScript.GeneratedFile;

namespace Tisilia.Generator.Ownership;

public sealed record OutputPlan(IReadOnlyList<GeneratedFile> Files, GenerationManifest Manifest)
{
    public const string ManifestFileName = "tisilia.generation-manifest.json";
}

/// <summary>
/// Ownership: generation writes only files recorded in the manifest, refuses to touch edited or foreign
/// files, rejects paths outside the output root (including symlinks/reparse points, at the root, at a directory on the way
/// to a file and at the file) and replaces files atomically per file after every file was generated and checked.
/// </summary>
public static partial class OwnedOutput
{
    // A manifest records slash-separated names. Cleanup must compare the destinations that the
    // filesystem sees, so an older spelling cannot be mistaken for an obsolete output.
    internal static readonly StringComparer PathComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static string ManifestText(GenerationManifest manifest) => JsonSerializer.Serialize(manifest, TisiliaJson.IndentedOptions) + "\n";

    /// <summary>
    /// The previous generation's manifest, or null when there is none. One that cannot be read (broken, or written by a version
    /// of Tisilia with another format) is an error: without it, generated files cannot be told from foreign ones.
    /// </summary>
    public static GenerationManifest? ReadManifest(string outputRoot, DiagnosticBag bag)
    {
        var path = Path.Combine(outputRoot, OutputPlan.ManifestFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        // diagnostics about the manifest carry the manifest's file: their JSON Pointers point into it, not into the config
        var manifestBag = new DiagnosticBag { File = path };
        try
        {
            var node = Validation.TisiliaSchemas.ParseStrict(File.ReadAllText(path), manifestBag);
            if (node is not null && Validation.TisiliaSchemas.Instance.ValidateStructure(Validation.DocumentKind.GenerationManifest, node, manifestBag))
            {
                var manifest = JsonSerializer.Deserialize<GenerationManifest>(node, TisiliaJson.Options)!;
                var paths = new HashSet<string>(PathComparer);
                for (var i = 0; i < manifest.Files.Count; i++)
                {
                    var relative = manifest.Files[i].Path;
                    if (relative.Contains('\0') || relative.EndsWith('/') || relative.EndsWith("/.", StringComparison.Ordinal)
                        || PathContainment.Resolve(outputRoot, relative) is not { } full)
                    {
                        manifestBag.Error(TisiliaCodes.GenerationManifest, "SV48", $"/files/{i}/path",
                            "the path does not name a file in the output directory",
                            fix: "restore the previous manifest or generate into an empty directory");
                        return null;
                    }

                    if (!paths.Add(full))
                    {
                        manifestBag.Error(TisiliaCodes.GenerationManifest, "SV48", $"/files/{i}/path",
                            "the same file is listed more than once in the generation manifest",
                            fix: "restore the previous manifest or generate into an empty directory");
                        return null;
                    }
                }

                return manifest;
            }

            manifestBag.Error(TisiliaCodes.GenerationManifest, "SV48", "",
                $"cannot read the previous generation's manifest{WrittenBy(node)}, so the files it generated cannot be told from files of your own",
                fix: "delete the generated files and the manifest (or generate into an empty directory), then generate again; --force does not apply: it overrides edits only to files a readable manifest owns");
            return null;
        }
        finally
        {
            bag.AddRange(manifestBag.Items);
        }
    }

    /// <summary>" (version 0.3, written by Tisilia 0.2.0-alpha; this Tisilia reads 0.1)" for a manifest of another format version, else "".</summary>
    private static string WrittenBy(JsonNode? manifest)
    {
        var version = VersionText((manifest as JsonObject)?["version"]);
        if (version is null || version == TisiliaJson.DraftVersion)
        {
            return "";
        }

        var generator = VersionText((manifest as JsonObject)?["generatorVersion"]);
        return $" (version {version}{(generator is null ? "" : ", written by Tisilia " + generator)}; this Tisilia reads {TisiliaJson.DraftVersion})";
    }

    // the manifest failed validation, so only what looks like a version goes into the message
    private static string? VersionText(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) && VersionLike().IsMatch(text) ? text : null;

    [GeneratedRegex("^[0-9][0-9A-Za-z.+-]{0,63}$")]
    private static partial Regex VersionLike();

    /// <summary>
    /// Compares the plan with the current output directory. Returns the list of paths that differ (no writes). Line endings do
    /// not count: a CRLF checkout of the committed output is up to date (<see cref="LineEndings"/>).
    /// </summary>
    public static IReadOnlyList<string> Check(string outputRoot, OutputPlan plan)
    {
        var differences = new List<string>();
        foreach (var file in plan.Files)
        {
            var full = Path.Combine(outputRoot, file.Path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full) || !LineEndings.SameText(File.ReadAllBytes(full), file.Bytes))
            {
                differences.Add(file.Path);
            }
        }

        var manifestPath = Path.Combine(outputRoot, OutputPlan.ManifestFileName);
        if (!File.Exists(manifestPath) || File.ReadAllText(manifestPath).Replace("\r\n", "\n", StringComparison.Ordinal) != ManifestText(plan.Manifest))
        {
            differences.Add(OutputPlan.ManifestFileName);
        }

        return differences;
    }

    /// <summary>
    /// The files <paramref name="manifest"/> records that no longer hold what generation wrote, each with what became of it. Like
    /// <see cref="Check"/>, this does not count line endings.
    /// </summary>
    public static IReadOnlyList<string> Changed(string outputRoot, GenerationManifest manifest)
        => manifest.Files
            .Select(file => (file.Path, file.Digest, Full: Path.Combine(outputRoot, file.Path.Replace('/', Path.DirectorySeparatorChar))))
            .Where(file => !File.Exists(file.Full) || !LineEndings.StillWritten(File.ReadAllBytes(file.Full), file.Digest))
            .Select(file => $"{file.Path} ({(File.Exists(file.Full) ? "edited" : "missing")})")
            .ToList();

    /// <summary>
    /// The compiled files next to the generated files at <paramref name="paths"/>. A bundler that finds <c>client.js</c> next to
    /// <c>client.ts</c> loads the <c>.js</c>.
    /// </summary>
    public static IReadOnlyList<string> CompiledNextTo(string outputRoot, IEnumerable<string> paths)
        => paths
            .Where(path => path.EndsWith(".ts", StringComparison.Ordinal) && !path.EndsWith(".d.ts", StringComparison.Ordinal))
            .Select(path => path[..^".ts".Length] + ".js")
            .Where(path => File.Exists(Path.Combine(outputRoot, path.Replace('/', Path.DirectorySeparatorChar))))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>Writes the plan. Fails closed on foreign files, edited owned files (unless <paramref name="force"/>), traversal and reparse points.</summary>
    public static bool Write(string outputRoot, OutputPlan plan, GenerationManifest? previous, bool force, DiagnosticBag bag)
    {
        var root = PathContainment.NormalizeRoot(outputRoot);
        Directory.CreateDirectory(root);
        if (new DirectoryInfo(root).Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            bag.Error(TisiliaCodes.OutputPath, "SV38", "", $"output root '{root}' is a symlink or reparse point");
            return false;
        }

        var owned = previous?.Files.ToDictionary(f => f.Path, f => f.Digest, StringComparer.Ordinal) ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var ok = true;
        var generated = new HashSet<string>(PathComparer) { Path.Combine(root, OutputPlan.ManifestFileName) };
        var links = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in plan.Files)
        {
            var full = PathContainment.Resolve(root, file.Path);
            if (full is null)
            {
                bag.Error(TisiliaCodes.OutputPath, "SV38", "", $"generated path '{file.Path}' escapes the output root");
                ok = false;
                continue;
            }

            if (!generated.Add(full))
            {
                bag.Error(TisiliaCodes.OwnershipConflict, "SV48", "", $"more than one generated file targets '{file.Path}'");
                ok = false;
                continue;
            }

            // a directory on the way that is a link takes the write to wherever it points; one diagnostic per link, not per file
            if (PathContainment.LinkOnTheWay(root, full) is { } link)
            {
                if (links.Add(link))
                {
                    bag.Error(TisiliaCodes.OutputPath, "SV38", "", $"'{link}' in the output root is a symlink or reparse point; refusing to write through it", fix: "replace the link with a directory, or generate into another directory");
                }

                ok = false;
                continue;
            }

            if (File.Exists(full))
            {
                if (new FileInfo(full).Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    bag.Error(TisiliaCodes.OutputPath, "SV38", "", $"'{file.Path}' is a symlink or reparse point; refusing to write through it");
                    ok = false;
                    continue;
                }

                // a CRLF checkout of what generation wrote is neither foreign nor an edit
                var current = File.ReadAllBytes(full);
                var alreadyGenerated = LineEndings.SameText(current, file.Bytes);
                if (!owned.TryGetValue(file.Path, out var recorded))
                {
                    if (!alreadyGenerated)
                    {
                        bag.Error(TisiliaCodes.OwnershipConflict, "SV48", "", $"'{file.Path}' exists but is not owned by the previous generation manifest; refusing to overwrite a foreign file", fix: "move or delete the file, or generate into an empty directory");
                        ok = false;
                    }
                }
                else if (!alreadyGenerated && !LineEndings.StillWritten(current, recorded) && !force)
                {
                    bag.Error(TisiliaCodes.OwnershipConflict, "SV48", "", $"'{file.Path}' was edited after generation (digest differs from the manifest); use --force to overwrite", fix: "generated code is not a place for manual edits; move custom code out of the output root");
                    ok = false;
                }
            }
        }

        if (!ok)
        {
            return false;
        }

        // stage everything first, then replace per file. A file that already holds its text is left alone, whatever its line
        // endings: watchers see no change, and a CRLF checkout is not rewritten with LF, which git (core.autocrlf=true) would
        // then list as modified although its content is the same
        var staged = new List<(string Temp, string Final)>();
        var changed = new List<string>();
        try
        {
            foreach (var file in plan.Files)
            {
                var full = Path.Combine(root, file.Path.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(full) && LineEndings.SameText(File.ReadAllBytes(full), file.Bytes))
                {
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                var temp = full + ".tisilia-tmp";
                WriteNew(temp, file.Bytes);
                staged.Add((temp, full));
                changed.Add(file.Path);
            }

            var manifestFull = Path.Combine(root, OutputPlan.ManifestFileName);
            var manifestText = ManifestText(plan.Manifest);
            if (!File.Exists(manifestFull) || File.ReadAllText(manifestFull).Replace("\r\n", "\n", StringComparison.Ordinal) != manifestText)
            {
                var manifestTemp = manifestFull + ".tisilia-tmp";
                WriteNew(manifestTemp, System.Text.Encoding.UTF8.GetBytes(manifestText));
                staged.Add((manifestTemp, manifestFull));
            }
            foreach (var (temp, final) in staged)
            {
                File.Move(temp, final, overwrite: true);
            }
        }
        catch
        {
            foreach (var (temp, _) in staged)
            {
                try
                {
                    File.Delete(temp);
                }
                catch (IOException)
                {
                    // best effort cleanup
                }
            }

            throw;
        }

        // remove files the previous manifest owned that are no longer generated (never anything else)
        foreach (var old in previous?.Files ?? [])
        {
            if (RemoveLeftover(root, old.Path, old.Digest, generated))
            {
                changed.Add(old.Path);
            }
        }

        ReportStaleCompiledFiles(root, plan, changed, bag);
        return true;
    }

    /// <summary>
    /// Deletes a file that the previous generation wrote and this one (<paramref name="generated"/>, full paths) does not, and returns whether it did. A file
    /// that was edited stays, and so does a path that leaves the output root, by its text or through a link: it is not one generation wrote.
    /// </summary>
    internal static bool RemoveLeftover(string root, string path, string digest, HashSet<string> generated)
    {
        var full = PathContainment.Resolve(root, path);
        if (full is null || generated.Contains(full) || PathContainment.LinkOnTheWay(root, full) is not null
            || !File.Exists(full) || !LineEndings.StillWritten(File.ReadAllBytes(full), digest))
        {
            return false;
        }

        File.Delete(full);
        return true;
    }

    /// <summary>
    /// Writes a staging file that did not exist before. Whatever a previous, interrupted generation or anyone else left under
    /// that name is removed first and never written into: a link there (symbolic or hard) names a file outside the output root,
    /// and writing into it would change that file.
    /// </summary>
    internal static void WriteNew(string path, byte[] bytes)
    {
        File.Delete(path);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
    }

    /// <summary>
    /// Warns about JavaScript compiled from generated files this generation changed or removed. Generation never touches such a
    /// file, and a bundler loads it before the <c>.ts</c> next to it (<see cref="CompiledNextTo"/>), so the application would keep
    /// running the previous client while TypeScript checks it against the new one.
    /// </summary>
    private static void ReportStaleCompiledFiles(string root, OutputPlan plan, IEnumerable<string> changed, DiagnosticBag bag)
    {
        var stale = CompiledNextTo(root, changed).Except(plan.Files.Select(f => f.Path), StringComparer.Ordinal).ToList();
        if (stale.Count == 0)
        {
            return;
        }

        bag.Warning(TisiliaCodes.StaleCompiledOutput, "SV48", "",
            $"{string.Join(", ", stale)} {(stale.Count == 1 ? "was" : "were")} compiled from the previous output, and generation changed or removed the .ts next to {(stale.Count == 1 ? "it" : "them")}: a bundler loads that .js before the .ts, so the application would run the previous client while TypeScript checks it against this one",
            fix: "compile the output again (and run conformance again when evidence qualifies it); delete the .js of a file generation removed");
    }
}
