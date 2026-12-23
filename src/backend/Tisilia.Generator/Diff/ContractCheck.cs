using System.Text.Json.Nodes;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Validation;

namespace Tisilia.Generator.Diff;

/// <summary>Whether a contract file says what the application exports now.</summary>
/// <param name="UpToDate">The file holds the exported contract, whatever its line endings and white space.</param>
/// <param name="Problem">Why the file cannot be compared: there is none, or it is no contract this version reads. It is out of date either way.</param>
/// <param name="Differences">What differs in the operations and what they use, as <c>diff</c> reports it; null when nothing was compared.</param>
/// <param name="Other">What differs besides: the documentation, and ids or an order that mean nothing by themselves.</param>
/// <param name="RebuiltModules">
/// The modules whose .NET assemblies are not the ones the file names. That alone is no difference: an assembly built on another
/// machine or in another configuration has other bytes, and conformance compares the ones it runs with the contract (SV44).
/// </param>
public sealed record ContractCheckResult(bool UpToDate, string? Problem, DiffResult? Differences, IReadOnlyList<string> Other, IReadOnlyList<string> RebuiltModules);

/// <summary>Compares a contract file with a fresh export of the application, for <c>export --check</c>. It writes nothing.</summary>
public static class ContractCheck
{
    /// <param name="path">The contract file to check.</param>
    /// <param name="exported">The text of the contract the application exports.</param>
    /// <param name="bag">Takes the errors of the exported contract, never those of the file: a file with errors is out of date.</param>
    /// <returns>Null when the exported contract is none this version reads, as from an application with the packages of another version.</returns>
    public static ContractCheckResult? Compare(string path, string exported, DiagnosticBag bag)
    {
        // the warnings are the export's own, which has reported them
        var found = new DiagnosticBag();
        if (ContractLoader.Load(exported, found) is not { } fresh || SemanticValidator.Validate(fresh, found) is null)
        {
            bag.AddRange(found.Items);
            return null;
        }

        if (!File.Exists(path))
        {
            return OutOfDate("there is no contract at this path");
        }

        found = new DiagnosticBag();
        if (ContractLoader.LoadFile(path, found) is not { } committed || SemanticValidator.Validate(committed, found) is null)
        {
            var error = found.Items.First(d => d.Severity == DiagnosticSeverity.Error);
            return OutOfDate(error.Rule is null ? error.Message : $"{error.Rule}: {error.Message}");
        }

        var rebuilt = TakeAssemblies(fresh.Root, committed.Root);
        if (Remainder.Same(committed.Root, fresh.Root))
        {
            return new ContractCheckResult(true, null, null, [], rebuilt);
        }

        // read again: the typed contract has to name the assemblies the record names by now
        var differences = ContractDiff.Compare(committed, ContractLoader.Load(fresh.Root.ToJsonString(), found)!, found)!;
        var other = Documentation(committed.Root, fresh.Root).ToList();
        if (other.Count == 0 && differences is { Breaking.Count: 0, Compatible.Count: 0, ReviewRequired.Count: 0 })
        {
            other.Add("the same operations, types and codecs, under other ids or in another order");
        }

        return new ContractCheckResult(false, null, differences, other, rebuilt);
    }

    private static ContractCheckResult OutOfDate(string problem) => new(false, problem, null, [], []);

    /// <summary>Gives each module of <paramref name="fresh"/> the paths and digests <paramref name="committed"/> has for its .NET assemblies; returns the modules that had others.</summary>
    private static List<string> TakeAssemblies(JsonObject fresh, JsonObject committed)
    {
        var named = Modules(committed).ToDictionary(Id, Assemblies, StringComparer.Ordinal);
        var rebuilt = new List<string>();
        foreach (var module in Modules(fresh))
        {
            // a module with more or fewer assemblies is another module, not a rebuilt one
            var assemblies = Assemblies(module);
            if (!named.TryGetValue(Id(module), out var others) || others.Count != assemblies.Count || assemblies.Zip(others).All(pair => Remainder.Same(pair.First, pair.Second)))
            {
                continue;
            }

            rebuilt.Add(Id(module));
            foreach (var (assembly, other) in assemblies.Zip(others))
            {
                assembly["path"] = other["path"]!.DeepClone();
                assembly["digest"] = other["digest"]!.DeepClone();
            }
        }

        return rebuilt;

        static IEnumerable<JsonObject> Modules(JsonObject contract) => contract["modules"]!.AsArray().OfType<JsonObject>();
        static List<JsonObject> Assemblies(JsonObject module) => module["artifacts"]!.AsArray().OfType<JsonObject>().Where(file => file["target"]!.GetValue<string>() == "dotnet").ToList();
    }

    private static string Id(JsonObject record) => record["id"]!.GetValue<string>();

    /// <summary>
    /// The documentation that was added, removed or changed, one line for each target. A changed one names its members alone: the
    /// texts are long, and what differs is usually beyond the part of them a line has room for.
    /// </summary>
    private static IEnumerable<string> Documentation(JsonObject committed, JsonObject fresh)
    {
        var before = Entries(committed);
        var after = Entries(fresh);
        foreach (var target in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            var (a, b) = (before.GetValueOrDefault(target), after.GetValueOrDefault(target));
            if (a is null || b is null)
            {
                yield return $"documentation of '{target}' {(a is null ? "added" : "removed")}";
            }
            else if (!Remainder.Same(a, b))
            {
                yield return $"documentation of '{target}' changed: {string.Join(", ", Remainder.Names(a, b).Where(name => !Remainder.Same(a[name], b[name])))}";
            }
        }

        static Dictionary<string, JsonObject> Entries(JsonObject contract)
            => contract["documentation"]!.AsArray().OfType<JsonObject>().GroupBy(entry => entry["targetId"]!.GetValue<string>(), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
    }
}
