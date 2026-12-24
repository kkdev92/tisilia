using System.Text.Json;
using Tisilia.Contract;
using Tisilia.Documents;
using Tisilia.Generator.Canonical;
using Tisilia.Generator.Closure;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Validation;

namespace Tisilia.Generator.Conformance;

/// <summary>
/// SV45/SV46/SV53: an evidence record qualifies operations only when its scope, semantic hash, recomputed closure
/// digest, limits, verdict, counts, required tests and issuer all check out. A mismatch produces a warning and
/// unqualified coverage with a reason code.
/// </summary>
public static class EvidenceValidator
{
    public sealed record Checked(string Path, ConformanceEvidence? Evidence, IReadOnlyList<string> ReasonCodes)
    {
        public bool Valid => Evidence is not null && ReasonCodes.Count == 0;

        /// <summary>
        /// The generated TypeScript the run executed, for a run that compiled it itself: relative to the config directory, each with the
        /// digest generation records for it. Empty for the evidence of a client that was compiled before.
        /// </summary>
        internal IReadOnlyList<Artifact> GeneratedFiles => Evidence is null ? [] : Evidence.ApplicationArtifacts.Where(IsGenerated).ToList();
    }

    private static bool IsGenerated(Artifact artifact) => artifact.Target != ArtifactTarget.Dotnet && artifact.Path.EndsWith(".ts", StringComparison.Ordinal);

    public const string ReasonNoEvidence = "no-evidence";
    public const string ReasonUnreadable = "evidence-unreadable";
    public const string ReasonHashMismatch = "evidence-hash-mismatch";
    public const string ReasonClosureMismatch = "evidence-closure-mismatch";
    public const string ReasonScopeUnknown = "evidence-scope-unknown";
    public const string ReasonFailed = "evidence-failed";
    public const string ReasonSkipped = "evidence-skipped";
    public const string ReasonNoPasses = "evidence-no-passes";
    public const string ReasonUntrustedIssuer = "untrusted-issuer";
    public const string ReasonMissingRequiredTests = "missing-required-tests";
    public const string ReasonProtocol = "evidence-protocol-mismatch";
    public const string ReasonArtifactMismatch = "evidence-artifact-mismatch";

    /// <summary>
    /// Checks one evidence file against the contract. When <paramref name="artifactRoot"/> (the config directory) and
    /// <paramref name="outputRoot"/> (the generation output) are given, the evidence's node/browser application
    /// artifacts must still exist under the output with the recorded digests: evidence is bound to the executed client build.
    /// </summary>
    public static Checked Check(string path, ContractIndex index, IReadOnlySet<string> trustedIssuers, DiagnosticBag bag, string? artifactRoot = null, string? outputRoot = null)
        => Check(path, index, trustedIssuers, bag, artifactRoot, outputRoot, expectedLimits: null, generating: false);

    /// <summary>
    /// With <paramref name="generating"/> the generated files the evidence names are about to be written: the caller compares them with
    /// those (<see cref="Checked.GeneratedFiles"/>), and what lies on disk under their names does not count.
    /// </summary>
    internal static Checked Check(string path, ContractIndex index, IReadOnlySet<string> trustedIssuers, DiagnosticBag bag, string? artifactRoot, string? outputRoot, Limits? expectedLimits, bool generating)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            bag.Error(TisiliaCodes.EvidenceInvalid, "SV45", "", $"evidence file not found: {full}");
            return new Checked(full, null, [ReasonUnreadable]);
        }

        var local = new DiagnosticBag { File = full };
        var node = TisiliaSchemas.ParseStrict(File.ReadAllText(full), local);
        if (node is null || !TisiliaSchemas.Instance.ValidateStructure(DocumentKind.ConformanceEvidence, node, local))
        {
            bag.AddRange(local.Items);
            return new Checked(full, null, [ReasonUnreadable]);
        }

        ConformanceEvidence evidence;
        try
        {
            evidence = JsonSerializer.Deserialize<ConformanceEvidence>(node, TisiliaJson.Options)!;
        }
        catch (JsonException e)
        {
            bag.Error(TisiliaCodes.EvidenceInvalid, "SV45", "", $"evidence '{full}' cannot be read: {e.Message}");
            return new Checked(full, null, [ReasonUnreadable]);
        }

        var reasons = new List<string>();
        void Reason(string code, string message, string pointer = "")
        {
            reasons.Add(code);
            bag.Add(new Diagnostic { Code = TisiliaCodes.EvidenceInvalid, Severity = DiagnosticSeverity.Warning, Rule = "SV45", Path = pointer, File = full, Message = $"evidence '{evidence.Id}': {message}", RelatedIds = [evidence.Id] });
        }

        if (evidence.Abi != TisiliaJson.DraftVersion || evidence.Suite.Protocol != RunnerProtocol.ProtocolVersion || evidence.Claim != "observed-conformance")
        {
            Reason(ReasonProtocol, "abi/protocol/claim are not the 0.1 observed-conformance values");
        }

        if (!string.Equals(evidence.SemanticHash, index.Document.SemanticHash, StringComparison.Ordinal))
        {
            Reason(ReasonHashMismatch, $"semanticHash {evidence.SemanticHash} is not the contract's {index.Document.SemanticHash}; the evidence belongs to a different contract");
        }

        // The closure digest binds the recorded limits. The generation config can change independently of the contract.
        if (expectedLimits is not null && evidence.Limits != expectedLimits)
        {
            Reason(ReasonClosureMismatch, "the limits differ from the current config. Run conformance again with this config", "/limits");
        }

        var unknownOps = evidence.Scope.OperationIds.Where(id => !index.Operations.ContainsKey(id)).ToList();
        if (unknownOps.Count > 0)
        {
            Reason(ReasonScopeUnknown, "scope names unknown operations: " + string.Join(", ", unknownOps));
        }

        if (!trustedIssuers.Contains(evidence.IssuerId))
        {
            Reason(ReasonUntrustedIssuer, $"issuer '{evidence.IssuerId}' is not in the trusted issuer list (pass --trusted-issuer)");
        }

        if (evidence.Verdict != Verdict.Passed)
        {
            Reason(ReasonFailed, "verdict is not 'passed'");
        }

        if (evidence.Counts.Failed > 0)
        {
            Reason(ReasonFailed, $"{evidence.Counts.Failed} failed case(s)");
        }

        if (evidence.Counts.Skipped > 0)
        {
            Reason(ReasonSkipped, $"{evidence.Counts.Skipped} skipped case(s); skips are never hidden as passes");
        }

        var categories = evidence.RequiredTests.ToHashSet(StringComparer.Ordinal);
        if (evidence.Counts.Passed == 0)
        {
            Reason(ReasonNoPasses, "no passed case");
        }
        else if (evidence.Counts.Passed < categories.Count)
        {
            // Each case belongs to exactly one category. Even one pass per category would exceed this total.
            Reason(ReasonMissingRequiredTests, $"{evidence.Counts.Passed} passed case(s) cannot cover {categories.Count} required categories", "/counts/passed");
        }

        if (artifactRoot is not null)
        {
            // Evidence is bound to the executed client build; a rebuilt client is a new artifact
            foreach (var artifact in evidence.ApplicationArtifacts.Where(a => a.Target != ArtifactTarget.Dotnet))
            {
                var fullArtifact = Path.GetFullPath(Path.Combine(artifactRoot, artifact.Path.Replace('/', Path.DirectorySeparatorChar)));
                if (outputRoot is not null && Path.GetRelativePath(Path.GetFullPath(outputRoot), fullArtifact).StartsWith("..", StringComparison.Ordinal))
                {
                    Reason(ReasonArtifactMismatch, $"application artifact '{artifact.Path}' is outside the generation output {outputRoot}; the evidence observed a different client build");
                    break;
                }

                // the run compiled this file itself. A compiled one next to it is what a bundler loads, and nobody observed that
                var generated = IsGenerated(artifact);
                if (generated && File.Exists(Path.ChangeExtension(fullArtifact, ".js")))
                {
                    Reason(ReasonArtifactMismatch, $"a compiled file lies next to application artifact '{artifact.Path}', and a bundler loads it in place of the TypeScript the evidence observed; delete it, or compile the whole client there and run conformance again");
                    break;
                }

                if (generated && generating)
                {
                    continue;
                }

                if (!File.Exists(fullArtifact))
                {
                    Reason(ReasonArtifactMismatch, $"application artifact '{artifact.Path}' is not present under {artifactRoot}; the evidence observed a client build that no longer exists");
                    break;
                }

                // generated TypeScript in a CRLF checkout is the same client, as generate and check take it
                var bytes = File.ReadAllBytes(fullArtifact);
                var actual = TisiliaHash.Sha256OfBytes(generated ? LineEndings.ToLf(bytes) : bytes);
                if (!string.Equals(actual, artifact.Digest, StringComparison.Ordinal))
                {
                    Reason(ReasonArtifactMismatch, $"application artifact '{artifact.Path}' has digest {actual} but the evidence observed {artifact.Digest}; " + (LineEndings.ArtifactHint(bytes, artifact.Digest, fullArtifact) ?? "rebuild the client and re-run conformance"));
                    break;
                }
            }
        }

        if (unknownOps.Count == 0 && string.Equals(evidence.SemanticHash, index.Document.SemanticHash, StringComparison.Ordinal))
        {
            var closure = ContractClosure.Compute(index, evidence.Scope.OperationIds);
            var record = closure.ToRecord(evidence.SemanticHash, evidence.ModuleArtifacts, evidence.ApplicationArtifacts, evidence.Matrix, evidence.Context, evidence.Limits);
            var recordNode = JsonSerializer.SerializeToNode(record, TisiliaJson.Options)!.AsObject();
            var digest = TisiliaHash.ClosureDigest(recordNode);
            if (!string.Equals(digest, evidence.ClosureDigest, StringComparison.Ordinal))
            {
                Reason(ReasonClosureMismatch, $"closureDigest {evidence.ClosureDigest} does not match the recomputed {digest} (SV53): artifacts, environment, context, limits or the reached definitions changed");
            }

            // the digest above binds the evidence to the files it names; that the contract declares these files is another question,
            // which the semantic hash does not answer
            foreach (var moduleId in closure.ModulesWithOtherFiles(evidence.ModuleArtifacts))
            {
                Reason(ReasonArtifactMismatch, $"module '{moduleId}': the evidence observed other files than the contract declares; run conformance again with this contract", "/moduleArtifacts");
            }

            if (!record.Capabilities.SequenceEqual(evidence.Scope.Capabilities) || !record.EquivalenceIds.SequenceEqual(evidence.Scope.EquivalenceIds, StringComparer.Ordinal) || !record.OperationIds.SequenceEqual(evidence.Scope.OperationIds, StringComparer.Ordinal))
            {
                Reason(ReasonClosureMismatch, "scope capabilities/equivalences/operations are not the sorted closure of the scope's operations");
            }

            if (!record.ModuleArtifacts.SequenceEqual(evidence.ModuleArtifacts) || !record.ApplicationArtifacts.SequenceEqual(evidence.ApplicationArtifacts) || !record.Context.SequenceEqual(evidence.Context))
            {
                Reason(ReasonClosureMismatch, "moduleArtifacts/applicationArtifacts/context are not in the closure-record order or include unreached modules");
            }

            var required = SuiteBuilder.RequiredCategories(index, closure);
            var missing = required.Where(r => !categories.Contains(r)).ToList();
            if (missing.Count > 0)
            {
                Reason(ReasonMissingRequiredTests, $"requiredTests lacks {missing.Count} categor{(missing.Count == 1 ? "y" : "ies")} the closure needs: {string.Join(", ", missing.Take(5))}{(missing.Count > 5 ? ", …" : "")}");
            }
        }

        return new Checked(full, evidence, reasons.Distinct(StringComparer.Ordinal).ToList());
    }

    /// <summary>Coverage per operation from checked evidences (SV46): qualified only through valid evidence covering the operation.</summary>
    public static IReadOnlyList<CoverageEntry> Coverage(ContractIndex index, IReadOnlyList<Checked> evidences)
    {
        var entries = new List<CoverageEntry>();
        foreach (var id in index.Operations.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!NamesCodec(index, index.Operations[id]) && !ContractClosure.Compute(index, [id]).RegistryRefs.Any(r => r.Registry == RegistryName.Codecs))
            {
                entries.Add(new CoverageEntry { OperationId = id, Status = CoverageStatus.Unqualified, EvidenceIds = [], ReasonCodes = ["codec-not-applicable", "http-unobserved"] });
                continue;
            }
            var covering = evidences.Where(e => e.Evidence is not null && e.Evidence.Scope.OperationIds.Contains(id, StringComparer.Ordinal)).ToList();
            var valid = covering.Where(e => e.Valid).ToList();
            if (valid.Count > 0)
            {
                entries.Add(new CoverageEntry
                {
                    OperationId = id,
                    Status = CoverageStatus.Qualified,
                    EvidenceIds = valid.Select(e => e.Evidence!.Id).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList(),
                    ReasonCodes = [],
                });
                continue;
            }

            var reasons = covering.SelectMany(e => e.ReasonCodes).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
            entries.Add(new CoverageEntry
            {
                OperationId = id,
                Status = CoverageStatus.Unqualified,
                EvidenceIds = [],
                ReasonCodes = reasons.Count == 0 ? [ReasonNoEvidence] : reasons,
            });
        }

        return entries;
    }

    /// <summary>
    /// Whether a parameter or a JSON body of the operation has a codec. This answers for most operations without their closure, which is as large as the models that
    /// it leads to.
    /// </summary>
    private static bool NamesCodec(ContractIndex index, Operation operation)
        => operation.Parameters.Select(p => p.Use)
            .Concat(operation.RequestBody is JsonRequestBody body ? [body.Use] : [])
            .Concat(operation.Responses.Select(r => r.Body).OfType<JsonResponseBody>().Select(b => b.Use))
            .Any(use => index.Codecs.ContainsKey(use.CodecId));
}
