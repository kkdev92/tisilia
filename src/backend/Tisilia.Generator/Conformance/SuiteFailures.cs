using Tisilia.Generator.Closure;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Validation;

namespace Tisilia.Generator.Conformance;

/// <summary>
/// What keeps the verdict of a run from being passed, as errors that name the operations concerned. A case is about a codec or an
/// equivalence and not about an operation, so each of these is one error, with every operation whose own suite has such a case.
/// </summary>
public static class SuiteFailures
{
    /// <summary>Adds the errors for <paramref name="results"/>, which are in the order of the suite's cases.</summary>
    public static void Report(ContractIndex index, ConformanceSuite suite, IReadOnlyList<CaseResult> results, DiagnosticBag bag)
    {
        var passed = results.Where(result => result.Status == CaseStatus.Passed).Select(result => result.Category);
        var failed = suite.Cases.Zip(results).Where(run => run.Second.Status != CaseStatus.Passed).ToList();
        var withoutCase = suite.RequiredTests.Except(passed.Concat(failed.Select(run => run.Second.Category)), StringComparer.Ordinal).ToList();
        if (failed.Count == 0 && withoutCase.Count == 0)
        {
            return;
        }

        var operations = suite.OperationIds.Select(id =>
        {
            var own = SuiteBuilder.Smallest(index, ContractClosure.Compute(index, [id]));
            return (Id: id, Kinds: own.Cases.Select(Kind).ToHashSet(), Categories: own.RequiredTests);
        }).ToList();
        var bySubject = failed.GroupBy(run => Subject(run.First)).Select(group => (Subject: group.Key, Count: group.Count(), First: group.First().Second, Kinds: group.Select(run => Kind(run.First)).Distinct().ToList()));
        // a runner that stops fails every case after it with one message: that is one error, not one for each codec left
        foreach (var same in bySubject.GroupBy(subject => subject.First.Message, StringComparer.Ordinal))
        {
            var subjects = same.ToList();
            bag.Error(TisiliaCodes.EvidenceInvalid, "SV45", "",
                $"{subjects[0].Subject}{(subjects.Count == 1 ? "" : $" and {subjects.Count - 1} more")}: {subjects.Sum(subject => subject.Count)} case(s) failed. {subjects[0].First.Id}: {same.Key}",
                operations.Where(operation => subjects.Any(subject => subject.Kinds.Any(operation.Kinds.Contains))).Select(operation => operation.Id).ToList());
        }

        foreach (var category in withoutCase)
        {
            bag.Error(TisiliaCodes.EvidenceInvalid, "SV45", "",
                $"no case of '{category}' ran: the domain rules of the codec modules reject every value the suite has for it",
                operations.Where(operation => operation.Categories.Contains(category, StringComparer.Ordinal)).Select(operation => operation.Id).ToList());
        }
    }

    private static (Type Case, string Subject) Kind(ConformanceCase @case) => (@case.GetType(), Subject(@case));

    private static string Subject(ConformanceCase @case) => @case switch
    {
        ResponseRoundTripCase roundTrip => $"codec '{roundTrip.CodecId}'",
        RequestRoundTripCase roundTrip => $"codec '{roundTrip.CodecId}'",
        KeyRoundTripCase roundTrip => $"codec '{roundTrip.CodecId}'",
        NegativeWireCase negative => $"codec '{negative.CodecId}'",
        DomainValidationCase validation => $"codec '{validation.CodecId}'",
        OracleDiscriminationCase oracle => $"equivalence '{oracle.EquivalenceId}'",
        _ => throw new InvalidOperationException($"unknown case kind {@case.GetType().Name}"),
    };
}
