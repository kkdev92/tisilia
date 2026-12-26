using Tisilia.AspNetCore.Bindings;
using Tisilia.Contract;
using Tisilia.Generator.Canonical;
using Tisilia.Generator.Diagnostics;

namespace Tisilia.AspNetCore.Export;

/// <summary>
/// The files of the codec modules as one export records them: a path and the digest of the bytes. Without <paramref name="read"/> no
/// file is opened, for an export of which only the semantic hash is used: the hash leaves the files out, and a published application
/// need not have them.
/// </summary>
internal sealed class ModuleFiles(DiagnosticBag bag, bool read)
{
    private static readonly string NotRead = "sha256:" + new string('0', 64);
    private readonly Dictionary<(string ModuleId, string Path), string?> _digests = [];

    /// <summary>The artifacts of a module. A file without a digest is an error (SV44), reported once however many registrations name it.</summary>
    public List<Artifact> Artifacts(string moduleId, IReadOnlyList<ModuleArtifactSpec> specs, string path)
    {
        var artifacts = new List<Artifact>();
        foreach (var spec in specs)
        {
            if ((spec.Digest ?? Digest(moduleId, spec, path)) is { } digest)
            {
                artifacts.Add(new Artifact { Target = spec.Target, Path = spec.Path, Digest = digest });
            }
        }

        return artifacts;
    }

    private string? Digest(string moduleId, ModuleArtifactSpec spec, string path)
    {
        if (_digests.TryGetValue((moduleId, spec.Path), out var known))
        {
            return known;
        }

        string? digest = null;
        if (spec.Bytes is null)
        {
            bag.Error(TisiliaCodes.ModuleArtifact, "SV44", path, $"module '{moduleId}' artifact '{spec.Path}' has neither a digest nor bytes; artifact digests bind the contract to the executing code", [moduleId],
                "give the artifact its Bytes, or the Digest of them");
        }
        else if (!read)
        {
            digest = NotRead;
        }
        else
        {
            try
            {
                digest = TisiliaHash.Sha256OfBytes(spec.Bytes());
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                bag.Error(TisiliaCodes.ModuleArtifact, "SV44", path, $"module '{moduleId}' artifact '{spec.Path}' cannot be read ({e.GetType().Name}: {e.Message})", [moduleId],
                    "a contract records the digests of the module files, so it is exported where they are: from the project, or from an application published with them and not as a single file");
            }
        }

        _digests[(moduleId, spec.Path)] = digest;
        return digest;
    }
}
