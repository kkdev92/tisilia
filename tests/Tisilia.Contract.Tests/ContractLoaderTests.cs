using System.Text.Json.Nodes;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Validation;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>The contract loader reads a file that may hold anything: whatever it holds, the answer is a diagnostic.</summary>
public sealed class ContractLoaderTests
{
    private static readonly string Sample = File.ReadAllText(Path.Combine(FixtureTests.RepoRoot(), "tests", "fixtures", "sample-api.contract.json"));

    // a value of every JSON kind: each replaces values of the other kinds
    private static readonly string[] Replacements = ["null", "true", "7", "\"text\"", "[]", "{}"];

    [Theory]
    [InlineData("format", "7", "a number / '0.1'")]
    [InlineData("format", "true", "a boolean / '0.1'")]
    [InlineData("format", "null", "null / '0.1'")]
    [InlineData("format", "[]", "an array / '0.1'")]
    [InlineData("format", "{}", "an object / '0.1'")]
    [InlineData("version", "1", "'tisilia.contract' / a number")]
    [InlineData("version", "false", "'tisilia.contract' / a boolean")]
    [InlineData("version", "[\"0.1\"]", "'tisilia.contract' / an array")]
    public void A_format_or_version_that_is_not_a_string_is_another_format_not_a_crash(string member, string value, string found)
    {
        // both are read before the schema is applied, so that an old draft is named as such: nothing has checked their kind yet
        var root = JsonNode.Parse(Sample)!.AsObject();
        Assert.Equal(("tisilia.contract", "0.1"), (root["format"]!.GetValue<string>(), root["version"]!.GetValue<string>()));
        root[member] = JsonNode.Parse(value);
        var bag = new DiagnosticBag();
        Assert.Null(ContractLoader.Load(root.ToJsonString(), bag));
        var error = Assert.Single(bag.Items);
        Assert.Equal((TisiliaCodes.FormatOrVersion, "SV01", "/format"), (error.Code, error.Rule, error.Path));
        Assert.EndsWith("but found " + found, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_format_or_version_that_is_a_string_or_absent_is_named_as_it_is()
    {
        var root = JsonNode.Parse(Sample)!.AsObject();
        root["version"] = "0.0";
        root.Remove("format");
        var bag = new DiagnosticBag();
        Assert.Null(ContractLoader.Load(root.ToJsonString(), bag));
        Assert.EndsWith("but found nothing / '0.0'", Assert.Single(bag.Items).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void No_value_of_another_kind_anywhere_in_a_contract_makes_loading_or_validation_throw()
    {
        // values of the sample contract in turn, replaced by a value of each other JSON kind: what `tisilia validate` does with
        // the result must end in diagnostics (or in a contract that is still valid), never in an exception. Every member of the
        // root is visited, and below it every 31st value, which keeps the test in seconds and spreads over the whole document.
        var places = Places(JsonNode.Parse(Sample)!).Where((place, index) => place.Count == 1 || index % 31 == 0).ToList();
        var failures = new List<string>();
        var loads = 0;
        var stillLoaded = 0;
        for (var index = 0; index < places.Count; index++)
        {
            foreach (var replacement in Replacements)
            {
                var root = JsonNode.Parse(Sample)!;
                var (parent, key) = Locate(root, places[index]);
                var current = parent is JsonObject o ? o[(string)key] : ((JsonArray)parent)[(int)key];
                if (KindOf(current) == KindOf(JsonNode.Parse(replacement)))
                {
                    continue;
                }

                if (parent is JsonObject obj) { obj[(string)key] = JsonNode.Parse(replacement); }
                else { ((JsonArray)parent)[(int)key] = JsonNode.Parse(replacement); }
                loads++;
                try
                {
                    var bag = new DiagnosticBag();
                    var loaded = ContractLoader.Load(root.ToJsonString(), bag);
                    if (loaded is null)
                    {
                        Assert.True(bag.HasErrors, $"{Pointer(places[index])} = {replacement}: not loaded, and no error says why");
                    }
                    else
                    {
                        stillLoaded++;
                        SemanticValidator.Validate(loaded, bag);
                    }
                }
                catch (Exception e) when (e is not Xunit.Sdk.XunitException)
                {
                    failures.Add($"{Pointer(places[index])} = {replacement}: {e.GetType().Name}: {e.Message}");
                }
            }
        }

        Assert.True(failures.Count == 0, $"{failures.Count} of {loads} loads threw:\n" + string.Join("\n", failures.Take(20)));
        Assert.True(loads > 300, "the walk should cover the document: " + loads);
        Assert.True(stillLoaded < loads / 2, $"the replacements should mostly break the document: {stillLoaded} of {loads} still loaded");
    }

    private static string Pointer(IReadOnlyList<object> path) => "/" + string.Join("/", path);

    private static string KindOf(JsonNode? node) => node is null ? "null" : node.GetValueKind().ToString() is "True" or "False" ? "boolean" : node.GetValueKind().ToString();

    /// <summary>The path of every value in the document, as the keys and indexes from the root.</summary>
    private static IEnumerable<IReadOnlyList<object>> Places(JsonNode root)
    {
        var pending = new Stack<(JsonNode Node, IReadOnlyList<object> Path)>();
        pending.Push((root, []));
        while (pending.Count > 0)
        {
            var (node, path) = pending.Pop();
            switch (node)
            {
                case JsonObject obj:
                    foreach (var (key, value) in obj)
                    {
                        IReadOnlyList<object> child = [.. path, key];
                        yield return child;
                        if (value is not null) { pending.Push((value, child)); }
                    }

                    break;
                case JsonArray array:
                    for (var i = 0; i < array.Count; i++)
                    {
                        IReadOnlyList<object> child = [.. path, i];
                        yield return child;
                        if (array[i] is { } value) { pending.Push((value, child)); }
                    }

                    break;
            }
        }
    }

    private static (JsonNode Parent, object Key) Locate(JsonNode root, IReadOnlyList<object> path)
    {
        var node = root;
        for (var i = 0; i < path.Count - 1; i++)
        {
            node = path[i] is string key ? node[key]! : node[(int)path[i]]!;
        }

        return (node, path[^1]);
    }
}
