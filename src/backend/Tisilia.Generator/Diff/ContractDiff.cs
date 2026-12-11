using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Validation;

namespace Tisilia.Generator.Diff;

public sealed record DiffEntry(string Kind, string Id, string Message);

public sealed record DiffResult(string OldHash, string NewHash, IReadOnlyList<DiffEntry> Breaking, IReadOnlyList<DiffEntry> Compatible, IReadOnlyList<DiffEntry> ReviewRequired);

/// <summary>
/// The per-direction compatibility diff. Every difference in what the two contracts say is reported: a rule classifies the
/// ones it reads, and a difference no rule reads is <c>review-required</c>, never passed over as compatible. Another id for
/// a JSON form that is the same, and another order of members whose order means nothing, are not differences.
/// Only structural facts are compared; equivalence of arbitrary code is never inferred.
/// </summary>
public static class ContractDiff
{
    public static DiffResult? Compare(string oldPath, string newPath, DiagnosticBag bag)
    {
        var oldLoaded = ContractLoader.LoadFile(oldPath, bag);
        var newLoaded = ContractLoader.LoadFile(newPath, bag);
        return oldLoaded is null || newLoaded is null ? null : Compare(oldLoaded, newLoaded, bag);
    }

    internal static DiffResult? Compare(LoadedContract oldLoaded, LoadedContract newLoaded, DiagnosticBag bag)
    {
        var oldIndex = SemanticValidator.Validate(oldLoaded, bag);
        var newIndex = SemanticValidator.Validate(newLoaded, bag);
        if (oldIndex is null || newIndex is null)
        {
            return null;
        }

        return new ContractComparison(new ContractSide(oldLoaded.Root, oldIndex), new ContractSide(newLoaded.Root, newIndex)).Run();
    }
}
