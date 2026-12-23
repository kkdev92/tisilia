using System.Text.Json.Nodes;
using Tisilia.Generator.Canonical;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Diff;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>What <c>export --check</c> takes for a contract file that still says what the application exports, and what it says about another.</summary>
public sealed class ContractCheckTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "tisilia-check-" + Guid.NewGuid().ToString("N") + ".json");

    public void Dispose() => File.Delete(_path);

    private static string Text(JsonObject contract, bool rehash = true)
    {
        if (rehash)
        {
            contract["semanticHash"] = TisiliaHash.SemanticHash(contract);
        }

        return contract.ToJsonString(TisiliaJson.IndentedOptions) + "\n";
    }

    /// <summary>The check of the file <paramref name="committed"/> writes against an export that <paramref name="change"/> made of the same contract.</summary>
    private ContractCheckResult Check(Action<JsonObject> change, Func<string, string>? committed = null)
    {
        var text = Text(SampleContracts.UsersApiJson());
        File.WriteAllText(_path, committed?.Invoke(text) ?? text);
        var before = File.ReadAllBytes(_path);
        var exported = SampleContracts.UsersApiJson();
        change(exported);
        var bag = new DiagnosticBag();
        var result = ContractCheck.Compare(_path, Text(exported), bag);
        Assert.Empty(bag.Items);
        Assert.NotNull(result);
        Assert.Equal(before, File.ReadAllBytes(_path));
        return result;
    }

    private static JsonObject File0(JsonObject contract, string target)
        => contract["modules"]![0]!["artifacts"]!.AsArray().OfType<JsonObject>().First(file => file["target"]!.GetValue<string>() == target);

    [Fact]
    public void The_file_the_application_exports_is_up_to_date_however_it_is_written()
    {
        foreach (var written in new Func<string, string>[]
        {
            text => text,
            text => text.Replace("\n", "\r\n", StringComparison.Ordinal),
            text => JsonNode.Parse(text)!.ToJsonString(),
        })
        {
            var result = Check(_ => { }, written);
            Assert.True(result.UpToDate, result.Problem);
            Assert.Null(result.Differences);
            Assert.Empty(result.RebuiltModules);
        }
    }

    [Fact]
    public void Another_build_of_a_modules_assembly_is_named_and_is_no_difference()
    {
        // what a build in another folder and configuration changes: where the assembly lies, and its bytes
        void Rebuild(JsonObject contract)
        {
            File0(contract, "dotnet")["path"] = "bin/Release/net11.0/Demo.Money.dll";
            File0(contract, "dotnet")["digest"] = "sha256:" + new string('a', 64);
        }

        var result = Check(Rebuild);
        Assert.True(result.UpToDate);
        Assert.Equal(["demo.money"], result.RebuiltModules);

        // next to a difference it is not listed as another one
        result = Check(contract =>
        {
            Rebuild(contract);
            contract["operations"]!.AsArray().RemoveAt(1);
        });
        Assert.False(result.UpToDate);
        Assert.Equal(["demo.money"], result.RebuiltModules);
        Assert.NotEmpty(result.Differences!.Breaking);
        Assert.DoesNotContain(result.Differences.ReviewRequired, entry => entry.Kind == "module-changed");
    }

    [Fact]
    public void Another_script_of_a_module_is_a_difference()
    {
        // a script is a file of the repository: the contract pins its bytes, and every build finds the same ones
        var result = Check(contract => File0(contract, "browser")["digest"] = "sha256:" + new string('a', 64));
        Assert.False(result.UpToDate);
        Assert.Empty(result.RebuiltModules);
        Assert.Equal("module-changed", Assert.Single(result.Differences!.ReviewRequired).Kind);
    }

    [Fact]
    public void An_assembly_more_is_a_difference()
    {
        var result = Check(contract => contract["modules"]![0]!["artifacts"]!.AsArray().Add(new JsonObject { ["target"] = "dotnet", ["path"] = "bin/Other.dll", ["digest"] = "sha256:" + new string('b', 64) }));
        Assert.False(result.UpToDate);
        Assert.Empty(result.RebuiltModules);
    }

    [Fact]
    public void A_change_of_the_API_is_reported_as_diff_reports_it()
    {
        var result = Check(contract => contract["operations"]!.AsArray().RemoveAt(1));
        Assert.False(result.UpToDate);
        Assert.Null(result.Problem);
        Assert.Equal("operation-removed", Assert.Single(result.Differences!.Breaking).Kind);
    }

    [Fact]
    public void Documentation_the_hash_does_not_cover_is_a_difference()
    {
        static JsonObject Entry(string target, string summary) => new() { ["targetId"] = target, ["summary"] = summary, ["description"] = "" };
        var operation = SampleContracts.UsersApiJson()["operations"]![0]!["id"]!.GetValue<string>();
        var other = SampleContracts.UsersApiJson()["operations"]![1]!["id"]!.GetValue<string>();
        string Committed(string text)
        {
            var contract = JsonNode.Parse(text)!.AsObject();
            contract["documentation"] = new JsonArray(Entry(operation, "Reads a user."), Entry(other, "Gone."));
            return Text(contract, rehash: false);
        }

        var result = Check(contract => contract["documentation"] = new JsonArray(Entry(operation, "Reads one user.")), Committed);
        Assert.False(result.UpToDate);
        Assert.Equal(result.Differences!.OldHash, result.Differences.NewHash);
        Assert.Equal(new[] { $"documentation of '{operation}' changed: summary", $"documentation of '{other}' removed" }.Order(StringComparer.Ordinal), result.Other.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Another_order_of_the_records_is_out_of_date_and_said_to_mean_nothing()
    {
        var result = Check(contract =>
        {
            var types = contract["types"]!.AsArray();
            var first = types[0];
            types.RemoveAt(0);
            types.Add(first);
        });
        Assert.False(result.UpToDate);
        Assert.Equal("the same operations, types and codecs, under other ids or in another order", Assert.Single(result.Other));
    }

    [Fact]
    public void A_file_that_is_no_contract_of_this_version_is_out_of_date_with_the_reason()
    {
        Assert.Equal("there is no contract at this path", ContractCheck.Compare(_path, Text(SampleContracts.UsersApiJson()), new DiagnosticBag())!.Problem);
        foreach (var (committed, reason) in new (Func<string, string> Committed, string Reason)[]
        {
            (_ => "", ""),
            (_ => "<<<<<<< HEAD", ""),
            (_ => "[]", "SV01"),
            (text => text.Replace("\"tisilia.contract\"", "\"openapi\"", StringComparison.Ordinal), "SV01"),
            // edited by hand, or exported by a version that hashed something else
            (text => text.Replace(JsonNode.Parse(text)!["semanticHash"]!.GetValue<string>(), "sha256:" + new string('0', 64), StringComparison.Ordinal), "SV43"),
        })
        {
            var result = Check(_ => { }, committed);
            Assert.False(result.UpToDate);
            Assert.NotNull(result.Problem);
            Assert.Contains(reason, result.Problem, StringComparison.Ordinal);
            Assert.Null(result.Differences);
        }
    }

    [Fact]
    public void A_contract_of_the_packages_of_another_version_is_an_error_whatever_the_file_holds()
    {
        // what an application writes whose packages hash something else than this version
        var exported = Text(SampleContracts.UsersApiJson());
        exported = exported.Replace(JsonNode.Parse(exported)!["semanticHash"]!.GetValue<string>(), "sha256:" + new string('0', 64), StringComparison.Ordinal);
        foreach (var committed in new[] { null, exported, Text(SampleContracts.UsersApiJson()) })
        {
            if (committed is not null)
            {
                File.WriteAllText(_path, committed);
            }

            var bag = new DiagnosticBag();
            Assert.Null(ContractCheck.Compare(_path, exported, bag));
            Assert.Equal("SV43", Assert.Single(bag.Items).Rule);
        }
    }
}
