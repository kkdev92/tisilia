using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Export;
using Tisilia.Generator.Canonical;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Diff;
using Tisilia.Generator.Validation;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// The diff reports every difference. Each value of a contract is changed on its own, in every way tried that leaves a contract
/// the loader and the validation accept, and each of those contracts must be reported in at least one of the three lists,
/// whichever of the two contracts is the old one.
/// </summary>
public class ContractDiffEveryChangeTests(ITestOutputHelper output)
{
    /// <summary>One change: where (the path from the root), and what it does there.</summary>
    private sealed record Change(IReadOnlyList<object> Path, string What, Action<JsonNode, object> Apply)
    {
        public string Name => "/" + string.Join("/", Path) + " " + What;
    }

    /// <summary>
    /// The changes the diff says nothing about, on purpose: the two contracts say the same to a client and to a server, in other words.
    /// A change that is not here and is not reported fails the test.
    /// </summary>
    private static readonly (string Pattern, string Why)[] SameInOtherWords =
    [
    ];

    /// <summary>One change in ten of the sample contract, with every run of the suite.</summary>
    [Fact]
    public void A_change_to_one_value_that_leaves_a_valid_contract_is_reported()
        => Sweep(SampleContracts.UsersApiJson(), part: 0, of: 10, atLeast: 80);

    /// <summary>
    /// Every change of the sample contract, which takes a minute: for a change to the comparison, or to what a contract can say.
    /// <c>dotnet test --filter "FullyQualifiedName~ContractDiffEveryChangeTests" -- xUnit.Explicit=only</c> runs it and the next one,
    /// as the workflow contract-diff does every week.
    /// </summary>
    [Fact(Explicit = true)]
    public void Every_change_to_one_value_of_the_sample_contract_is_reported()
        => Sweep(SampleContracts.UsersApiJson(), part: 0, of: 1, atLeast: 1000);

    /// <summary>
    /// The same for the contract exported from the minimal API fixture, which has the kinds of types the sample has not (lists,
    /// dictionaries, enums, unions, brands). It is several times the sample: in four parts, a few minutes each.
    /// </summary>
    [Theory(Explicit = true)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Every_change_to_one_value_of_an_exported_contract_is_reported(int part)
        => Sweep(JsonNode.Parse(File.ReadAllText(Path.Combine(FixtureTests.RepoRoot(), "tests", "fixtures", "minimal-api.contract.json")))!.AsObject(), part, of: 4, atLeast: 500);

    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public union NumberOrText(int, string?);

    public union NameOrFlag(Name, bool);

    public sealed record Name(string First);

    public sealed record Held(NumberOrText Value, List<NameOrFlag> Items);

    /// <summary>The same for a contract with C# unions, whose cases the diff tells apart by the kind of their JSON: one change in ten, with every run of the suite.</summary>
    [Fact]
    public async Task A_change_to_one_value_of_a_contract_with_unions_is_reported() => Sweep(await UnionsAsync(), part: 0, of: 10, atLeast: 20);

    [Fact(Explicit = true)]
    public async Task Every_change_to_one_value_of_a_contract_with_unions_is_reported() => Sweep(await UnionsAsync(), part: 0, of: 1, atLeast: 200);

    private static async Task<JsonObject> UnionsAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddTisilia(o => o.ApiId = "unions");
        await using var app = builder.Build();
        app.MapPost("/held", (Held held) => TypedResults.Ok(held)).WithTisiliaOperation("held");
        await app.StartAsync(TestContext.Current.CancellationToken);
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        return JsonNode.Parse(export.Text!)!.AsObject();
    }

    /// <summary>Tries the changes whose place in the list of all of them is <paramref name="part"/> modulo <paramref name="of"/>.</summary>
    private void Sweep(JsonObject original, int part, int of, int atLeast)
    {
        var originalText = original.ToJsonString();
        var originalHash = TisiliaHash.SemanticHash(original);
        var changes = Changes(original).Where((_, place) => place % of == part).ToList();
        var valid = 0;
        var unreported = new ConcurrentBag<string>();
        // Each worker keeps a separate contract. Bound the number of copies and concurrent validations on large sweeps.
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4 };
        Parallel.ForEach(changes, options, () => Side(originalText) ?? throw new InvalidOperationException("the contract to change is not a valid one"), (change, _, before) =>
        {
            var changed = JsonNode.Parse(originalText)!.AsObject();
            var parent = (JsonNode)changed;
            foreach (var step in change.Path.Take(change.Path.Count - 1))
            {
                parent = step is int index ? parent[index]! : parent[(string)step]!;
            }

            change.Apply(parent, change.Path[^1]);
            try
            {
                // a contract carries the hash of what it says, and each profile the fingerprint of its options: a changed one is hashed again
                foreach (var profile in (changed["profiles"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if (change.Path is not [.., "fingerprint"])
                    {
                        profile["fingerprint"] = TisiliaHash.ProfileFingerprint(profile);
                    }
                }

                changed["semanticHash"] = TisiliaHash.SemanticHash(changed);
            }
            catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException or NullReferenceException or FormatException or JsonException or InvalidCastException)
            {
                // the change left a document that has no hash (a registry that is not a list, a record without an id): not a contract
                return before;
            }

            if (changed["semanticHash"]!.GetValue<string>() == originalHash || Side(changed.ToJsonString()) is not { } after)
            {
                return before;
            }

            Interlocked.Increment(ref valid);
            if (Count(new ContractComparison(before, after).Run()) == 0 || Count(new ContractComparison(after, before).Run()) == 0)
            {
                unreported.Add(change.Name);
            }

            return before;
        }, _ => { });

        output.WriteLine($"{changes.Count} changes tried, {valid} left a valid contract with another hash");
        var unexpected = unreported.Where(name => !SameInOtherWords.Any(known => Regex.IsMatch(name, known.Pattern))).Order(StringComparer.Ordinal).ToList();
        foreach (var name in unexpected)
        {
            output.WriteLine("not reported: " + name);
        }

        Assert.Empty(unexpected);
        // the changes tried are of little use when few of them leave a contract the validation accepts
        Assert.True(valid >= atLeast, $"only {valid} changes left a valid contract");

        static int Count(DiffResult result) => result.Breaking.Count + result.Compatible.Count + result.ReviewRequired.Count;

        // one side of a comparison; null for a text the loader or the validation refuses
        static ContractSide? Side(string text)
        {
            var bag = new DiagnosticBag();
            try
            {
                var loaded = ContractLoader.Load(text, bag);
                // The test must fail if a timeout would skip a comparison.
                Assert.DoesNotContain(bag.Items, item => item.Message.Contains("pattern matching timed out", StringComparison.Ordinal));
                return loaded is not null && SemanticValidator.Validate(loaded, bag) is { } index && !bag.HasErrors ? new ContractSide(loaded.Root, index) : null;
            }
            catch (ArgumentException)
            {
                // two members of one name in a list the validation indexes by name: not a contract it accepts
                return null;
            }
        }
    }

    /// <summary>
    /// For every value: another value (a flipped boolean, the next number, another text and the texts the same member has elsewhere),
    /// and the contract without it (a member of an object, an item of a list).
    /// </summary>
    private static IEnumerable<Change> Changes(JsonObject root)
    {
        var elsewhere = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        Collect(root, "", elsewhere);
        return Walk(root, [], "", elsewhere);

        static void Collect(JsonNode? node, string member, Dictionary<string, List<string>> into)
        {
            switch (node)
            {
                case JsonObject o:
                    foreach (var (name, value) in o)
                    {
                        Collect(value, name, into);
                    }

                    break;
                case JsonArray a:
                    foreach (var item in a)
                    {
                        Collect(item, member, into);
                    }

                    break;
                case not null when node.GetValueKind() == JsonValueKind.String:
                    if (!into.TryGetValue(member, out var values))
                    {
                        into[member] = values = [];
                    }

                    if (!values.Contains(node.GetValue<string>()))
                    {
                        values.Add(node.GetValue<string>());
                    }

                    break;
            }
        }

        static IEnumerable<Change> Walk(JsonNode? node, List<object> path, string member, Dictionary<string, List<string>> elsewhere)
        {
            // the hash does not hash itself, nor the documentation
            if (path is ["semanticHash"] or ["documentation"])
            {
                yield break;
            }

            if (path.Count > 0)
            {
                yield return new Change([.. path], "removed", (parent, key) =>
                {
                    if (key is int index)
                    {
                        parent.AsArray().RemoveAt(index);
                    }
                    else
                    {
                        parent.AsObject().Remove((string)key);
                    }
                });
            }

            switch (node)
            {
                case JsonObject o:
                    foreach (var (name, value) in o.ToList())
                    {
                        foreach (var change in Walk(value, [.. path, name], name, elsewhere))
                        {
                            yield return change;
                        }
                    }

                    break;
                case JsonArray a:
                    for (var i = 0; i < a.Count; i++)
                    {
                        foreach (var change in Walk(a[i], [.. path, i], member, elsewhere))
                        {
                            yield return change;
                        }
                    }

                    break;
                case not null when node.GetValueKind() is JsonValueKind.True or JsonValueKind.False:
                {
                    var flipped = !node.GetValue<bool>();
                    yield return new Change([.. path], "→ " + (flipped ? "true" : "false"), (parent, key) => Set(parent, key, flipped));
                    break;
                }

                case not null when node.GetValueKind() == JsonValueKind.Number:
                {
                    var next = decimal.Parse(node.ToJsonString(), CultureInfo.InvariantCulture) + 1;
                    yield return new Change([.. path], "→ " + next.ToString(CultureInfo.InvariantCulture), (parent, key) => Set(parent, key, next));
                    break;
                }

                case not null when node.GetValueKind() == JsonValueKind.String:
                {
                    var text = node.GetValue<string>();
                    foreach (var other in elsewhere[member].Where(v => v != text).Take(3).Prepend(text + "x"))
                    {
                        yield return new Change([.. path], "→ " + other, (parent, key) => Set(parent, key, other));
                    }

                    break;
                }
            }
        }

        static void Set(JsonNode parent, object key, JsonNode value)
        {
            if (key is int index)
            {
                parent[index] = value;
            }
            else
            {
                parent[(string)key] = value;
            }
        }
    }
}
