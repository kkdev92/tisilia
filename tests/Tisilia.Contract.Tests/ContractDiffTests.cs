using System.Text.Json.Nodes;
using Tisilia.Generator.Canonical;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Diff;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// The per-direction compatibility diff between two contract versions. Every modified contract is
/// re-hashed so that the diff compares valid documents, never a hash mismatch.
/// </summary>
public class ContractDiffTests(ITestOutputHelper output)
{
    [Fact]
    public void Form_file_cardinality_changes_are_breaking()
    {
        var oldRoot = SampleContracts.UsersApiJson();
        oldRoot["operations"]![1]!["requestBody"] = new JsonObject
        {
            ["kind"] = "form",
            ["mediaType"] = "multipart/form-data",
            ["presence"] = "required",
            ["fields"] = new JsonArray(new JsonObject { ["name"] = "file", ["kind"] = "file", ["repeated"] = false, ["presence"] = "required" }),
        };
        var changed = oldRoot.DeepClone().AsObject();
        changed["operations"]![1]!["requestBody"]!["fields"]![0]!["repeated"] = true;
        Assert.Contains(Diff(oldRoot, changed).Breaking, d => d.Kind == "body-changed");
    }

    private static string WriteTemp(JsonObject root)
    {
        root["semanticHash"] = TisiliaHash.SemanticHash(root);
        var path = Path.Combine(Path.GetTempPath(), "tisilia-diff-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, root.ToJsonString());
        return path;
    }

    private DiffResult Diff(JsonObject oldRoot, JsonObject newRoot)
    {
        var oldPath = WriteTemp(oldRoot);
        var newPath = WriteTemp(newRoot);
        try
        {
            var bag = new DiagnosticBag();
            var result = ContractDiff.Compare(oldPath, newPath, bag);
            foreach (var d in bag.Items)
            {
                output.WriteLine(d.ToString());
            }

            Assert.False(bag.HasErrors);
            Assert.NotNull(result);
            foreach (var (kind, entries) in new[] { ("breaking", result!.Breaking), ("compatible", result.Compatible), ("review", result.ReviewRequired) })
            {
                foreach (var e in entries)
                {
                    output.WriteLine($"{kind}: {e.Kind} {e.Id} — {e.Message}");
                    // every entry says what changed apart from where: the message is the cause alone, or begins with the place
                    Assert.NotEqual("", e.Cause);
                    Assert.True(e.Place.Length == 0 ? e.Message == e.Cause : e.Message.StartsWith(e.Place, StringComparison.Ordinal), $"place '{e.Place}', cause '{e.Cause}'");
                }
            }

            return result;
        }
        finally
        {
            File.Delete(oldPath);
            File.Delete(newPath);
        }
    }

    [Fact]
    public void Other_files_of_a_module_are_to_review_although_the_hash_is_the_same()
    {
        var before = SampleContracts.UsersApiJson();
        (DiffResult Result, string Message) After(Action<JsonObject> change)
        {
            var after = before.DeepClone().AsObject();
            change(after["modules"]![0]!.AsObject());
            var result = Diff(before.DeepClone().AsObject(), after);
            var entry = Assert.Single(result.ReviewRequired);
            Assert.Equal(("module-changed", SampleContracts.MoneyModuleId), (entry.Kind, entry.Id));
            Assert.Empty(result.Breaking);
            Assert.Empty(result.Compatible);
            return (result, entry.Message);
        }

        static void Rebuild(JsonObject module) => module["artifacts"]![0]!["digest"] = "sha256:" + new string('f', 64);

        // built again under the same version: nothing but the version can tell a client that the module changed what it reads or writes
        var rebuilt = After(Rebuild);
        Assert.Equal(rebuilt.Result.OldHash, rebuilt.Result.NewHash);
        Assert.StartsWith("module files changed; evidence must be re-evaluated, and the module needs another version if", rebuilt.Message, StringComparison.Ordinal);

        var raised = After(module =>
        {
            Rebuild(module);
            module["version"] = "9.9.9";
        });
        Assert.NotEqual(raised.Result.OldHash, raised.Result.NewHash);
        Assert.StartsWith("module files changed; evidence must be re-evaluated: ", raised.Message, StringComparison.Ordinal);

        // the same bytes in another build folder: evidence of them stands
        var moved = After(module => module["artifacts"]![0]!["path"] = "bin/Release/net11.0/Demo.Money.dll");
        Assert.Equal(moved.Result.OldHash, moved.Result.NewHash);
        Assert.StartsWith("module changed: artifacts[0].path ", moved.Message, StringComparison.Ordinal);
    }

    private static JsonObject Operation(JsonObject root, string id) => root["operations"]!.AsArray().First(o => o!["id"]!.GetValue<string>() == id)!.AsObject();

    [Fact]
    public void Identical_contracts_have_no_differences_and_the_same_hash()
    {
        var result = Diff(SampleContracts.UsersApiJson(), SampleContracts.UsersApiJson());
        Assert.Equal(result.OldHash, result.NewHash);
        Assert.Empty(result.Breaking);
        Assert.Empty(result.Compatible);
        Assert.Empty(result.ReviewRequired);
    }

    [Fact]
    public void Removing_an_exposed_response_header_is_breaking()
    {
        var changed = SampleContracts.UsersApiJson();
        Operation(changed, "users.get")["responses"]![0]!["exposedHeaders"] = new JsonArray();
        var result = Diff(SampleContracts.UsersApiJson(), changed);
        var entry = Assert.Single(result.Breaking);
        Assert.Equal(("response-header-removed", "users.get"), (entry.Kind, entry.Id));
        Assert.Contains("etag", entry.Message, StringComparison.Ordinal);
        Assert.Empty(result.Compatible);
        Assert.Empty(result.ReviewRequired);
    }

    [Fact]
    public void Adding_an_exposed_response_header_requires_review_of_the_new_public_data()
    {
        var changed = SampleContracts.UsersApiJson();
        Operation(changed, "users.get")["responses"]![0]!["exposedHeaders"] = new JsonArray("etag", "x-correlation-id");
        var result = Diff(SampleContracts.UsersApiJson(), changed);
        var entry = Assert.Single(result.ReviewRequired);
        Assert.Equal(("response-header-added", "users.get"), (entry.Kind, entry.Id));
        Assert.Contains("x-correlation-id", entry.Message, StringComparison.Ordinal);
        Assert.Empty(result.Compatible);
        Assert.Empty(result.Breaking);
    }

    [Fact]
    public void Replacing_exposed_response_headers_reports_both_removal_and_addition()
    {
        var changed = SampleContracts.UsersApiJson();
        Operation(changed, "users.get")["responses"]![0]!["exposedHeaders"] = new JsonArray("retry-after");
        var result = Diff(SampleContracts.UsersApiJson(), changed);
        Assert.Equal("response-header-removed", Assert.Single(result.Breaking).Kind);
        Assert.Equal("response-header-added", Assert.Single(result.ReviewRequired).Kind);
        Assert.Empty(result.Compatible);
    }

    [Fact]
    public void Exposed_response_header_comparison_ignores_case_order_and_duplicates()
    {
        var before = SampleContracts.UsersApiJson();
        Operation(before, "users.get")["responses"]![0]!["exposedHeaders"] = new JsonArray("etag", "x-correlation-id");
        var after = before.DeepClone().AsObject();
        Operation(after, "users.get")["responses"]![0]!["exposedHeaders"] = new JsonArray("X-Correlation-ID", "ETag", "ETAG");
        var result = Diff(before, after);
        Assert.Empty(result.Breaking);
        Assert.Empty(result.Compatible);
        Assert.Empty(result.ReviewRequired);
    }

    [Theory]
    [InlineData("application/pdf", "optional")]
    [InlineData("application/octet-stream", "required")]
    public void Raw_upload_media_and_required_presence_changes_are_breaking(string media, string presence)
    {
        var oldRoot = SampleContracts.UsersApiJson();
        var newRoot = SampleContracts.UsersApiJson();
        Operation(oldRoot, "users.put")["requestBody"] = new JsonObject { ["kind"] = "binary", ["mediaType"] = "application/octet-stream", ["presence"] = "optional" };
        Operation(newRoot, "users.put")["requestBody"] = new JsonObject { ["kind"] = "binary", ["mediaType"] = media, ["presence"] = presence };
        Assert.Contains(Diff(oldRoot, newRoot).Breaking, entry => entry.Kind == "body-changed");
    }

    [Fact]
    public void Changing_JSON_to_raw_bytes_is_breaking()
    {
        var oldRoot = SampleContracts.UsersApiJson();
        var newRoot = SampleContracts.UsersApiJson();
        Operation(newRoot, "users.put")["requestBody"] = new JsonObject { ["kind"] = "binary", ["mediaType"] = "application/json", ["presence"] = "required" };
        Assert.Contains(Diff(oldRoot, newRoot).Breaking, entry => entry.Kind == "body-changed");
    }

    [Theory]
    [InlineData("/users/{*id}", "/users/{**id}")]
    [InlineData("/users/{id}", "/users/{id?}")]
    [InlineData("/users/{id=11111111-1111-1111-1111-111111111111}", "/users/{id=22222222-2222-2222-2222-222222222222}")]
    public void RT25_Route_execution_changes_invalidate_semantic_identity_and_diff(string before, string after)
    {
        var oldRoot = SampleContracts.UsersApiJson(); var newRoot = SampleContracts.UsersApiJson();
        RouteTestContracts.SetRoute(Operation(oldRoot, "users.get"), before);
        RouteTestContracts.SetRoute(Operation(newRoot, "users.get"), after);
        var result = Diff(oldRoot, newRoot);
        Assert.NotEqual(result.OldHash, result.NewHash);
        Assert.Contains(result.Breaking, e => e.Kind == "route-changed" && e.Id == "users.get");
        // Every closure record includes semanticHash; old evidence cannot qualify the changed route.
        var oldLoaded = Tisilia.Generator.Validation.ContractLoader.Load(oldRoot.ToJsonString(), new DiagnosticBag())!;
        var newLoaded = Tisilia.Generator.Validation.ContractLoader.Load(newRoot.ToJsonString(), new DiagnosticBag())!;
        var oldIndex = Tisilia.Generator.Validation.SemanticValidator.Validate(oldLoaded, new DiagnosticBag())!;
        var newIndex = Tisilia.Generator.Validation.SemanticValidator.Validate(newLoaded, new DiagnosticBag())!;
        var closure = Tisilia.Generator.Closure.ContractClosure.Compute(oldIndex, ["users.get"]);
        var (evidence, _) = ConformanceTests.SyntheticEvidence(oldIndex, closure);
        var path = Path.Combine(Path.GetTempPath(), "tisilia-route-evidence-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, evidence.ToJsonString());
        try
        {
            var checkedEvidence = Tisilia.Generator.Conformance.EvidenceValidator.Check(path, newIndex, new HashSet<string> { "ci" }, new DiagnosticBag());
            Assert.False(checkedEvidence.Valid);
            Assert.Contains(Tisilia.Generator.Conformance.EvidenceValidator.ReasonHashMismatch, checkedEvidence.ReasonCodes);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Removed_operation_and_changed_route_are_breaking()
    {
        var changed = SampleContracts.UsersApiJson();
        changed["operations"]!.AsArray().Remove(Operation(changed, "users.put"));
        RouteTestContracts.SetRoute(Operation(changed, "users.get"), "/v2/users/{id:guid}");
        var result = Diff(SampleContracts.UsersApiJson(), changed);
        Assert.NotEqual(result.OldHash, result.NewHash);
        Assert.Contains(result.Breaking, e => e.Kind == "operation-removed" && e.Id == "users.put");
        Assert.Contains(result.Breaking, e => e.Kind == "route-changed" && e.Id == "users.get");
        Assert.Empty(result.Compatible);
    }

    [Fact]
    public void Added_operation_is_compatible_and_old_clients_keep_working()
    {
        var changed = SampleContracts.UsersApiJson();
        var added = JsonNode.Parse(Operation(changed, "users.get").ToJsonString().Replace("users.get", "users.head", StringComparison.Ordinal))!.AsObject();
        RouteTestContracts.SetRoute(added, "/users/{id:guid}/head");
        changed["operations"]!.AsArray().Add(added);
        var result = Diff(SampleContracts.UsersApiJson(), changed);
        Assert.Contains(result.Compatible, e => e.Kind == "operation-added" && e.Id == "users.head");
        Assert.Empty(result.Breaking);
        Assert.Empty(result.ReviewRequired);
    }

    [Fact]
    public void Hydration_and_serializer_profile_changes_require_review_without_being_breaking()
    {
        var changed = SampleContracts.UsersApiJson();
        // the 200 case moves from browser-safe to server-only: the same wire, a different Nuxt payload policy
        Operation(changed, "users.get")["responses"]![0]!["hydration"] = "server-only";
        // a serializer option changes: the fingerprint changes with it, the TypeScript types do not
        var profile = changed["profiles"]![0]!.AsObject();
        profile["options"]!["allowTrailingCommas"] = true;
        profile["fingerprint"] = TisiliaHash.ProfileFingerprint(profile);
        var result = Diff(SampleContracts.UsersApiJson(), changed);
        Assert.Contains(result.ReviewRequired, e => e.Kind == "hydration-changed" && e.Id == "users.get");
        Assert.Contains(result.ReviewRequired, e => e.Kind == "profile-changed" && e.Id == SampleContracts.ProfileId);
        Assert.Empty(result.Breaking);
        Assert.Empty(result.Compatible);
    }

    [Fact]
    public void Removed_response_case_is_breaking_and_an_added_case_needs_review()
    {
        var changed = SampleContracts.UsersApiJson();
        var responses = Operation(changed, "users.put")["responses"]!.AsArray();
        var notFound = responses.First(r => r!["id"]!.GetValue<string>() == "users.put.not-found")!;
        responses.Remove(notFound);
        var conflict = JsonNode.Parse(notFound.ToJsonString().Replace("users.put.not-found", "users.put.conflict", StringComparison.Ordinal))!.AsObject();
        conflict["status"] = 409;
        responses.Add(conflict);
        var result = Diff(SampleContracts.UsersApiJson(), changed);
        Assert.Contains(result.Breaking, e => e.Kind == "response-removed" && e.Id == "users.put");
        Assert.Contains(result.ReviewRequired, e => e.Kind == "response-added" && e.Id == "users.put");
    }

    private static JsonObject Record(JsonObject root, string registry, string id) => root[registry]!.AsArray().First(r => r!["id"]!.GetValue<string>() == id)!.AsObject();

    private static JsonObject Named(JsonNode? list, string name) => list!.AsArray().First(p => p!["name"]!.GetValue<string>() == name)!.AsObject();

    private static JsonArray Properties(JsonObject root, string registry, string id) => Record(root, registry, id)["shape"]!["properties"]!.AsArray();

    private static JsonObject Use(string typeId, string codecId) => new() { ["typeId"] = typeId, ["codecId"] = codecId, ["semanticNullable"] = false };

    private static JsonObject WireRef(string wireId, string direction) => new() { ["wireId"] = wireId, ["direction"] = direction };

    private static void Replace(JsonNode? list, string value, string by)
    {
        var array = list!.AsArray();
        array[array.IndexOf(array.First(item => item!.GetValue<string>() == value))] = by;
    }

    private static void AssertOnly(IReadOnlyList<DiffEntry> entries, string kind, string[] ids, string message)
    {
        Assert.Equal(ids, entries.Select(e => e.Id));
        Assert.All(entries, e =>
        {
            Assert.Equal(kind, e.Kind);
            Assert.Contains(message, e.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void A_JSON_response_that_changes_its_media_type_is_breaking()
    {
        var changed = SampleContracts.UsersApiJson();
        Operation(changed, "users.get")["responses"]![0]!["body"]!["mediaType"] = "application/problem+json";
        var result = Diff(SampleContracts.UsersApiJson(), changed);
        AssertOnly(result.Breaking, "response-changed", ["users.get"], "response case 'users.get.ok': media type application/json → application/problem+json");
        Assert.Empty(result.Compatible);
        Assert.Empty(result.ReviewRequired);
    }

    [Fact]
    public void A_JSON_request_body_that_becomes_required_is_breaking_and_one_that_becomes_optional_is_compatible()
    {
        var optional = SampleContracts.UsersApiJson();
        Operation(optional, "users.put")["requestBody"]!["presence"] = "optional";
        var tightened = Diff(optional, SampleContracts.UsersApiJson());
        AssertOnly(tightened.Breaking, "body-changed", ["users.put"], "request body became required");
        Assert.Empty(tightened.Compatible);
        Assert.Empty(tightened.ReviewRequired);
        var relaxed = Diff(SampleContracts.UsersApiJson(), optional);
        AssertOnly(relaxed.Compatible, "body-changed", ["users.put"], "request body became optional");
        Assert.Empty(relaxed.Breaking);
        Assert.Empty(relaxed.ReviewRequired);
    }

    [Fact]
    public void A_number_that_a_response_now_writes_as_a_string_is_breaking()
    {
        var changed = SampleContracts.UsersApiJson();
        // the same type and the same binding through another codec, whose wire is a string
        var codec = Record(changed, "codecs", "std.int64.codec.r").DeepClone().AsObject();
        codec["id"] = "std.int64.codec.text";
        codec["capabilities"]!["response"]!["wire"]!["wireId"] = "std.int64.write.text";
        changed["codecs"]!.AsArray().Add(codec);
        changed["wires"]!.AsArray().Add(new JsonObject { ["id"] = "std.int64.write.text", ["direction"] = "server-write", ["shape"] = new JsonObject { ["kind"] = "string", ["grammarId"] = "tisilia.grammar.int64-string@0.1" } });
        Named(Properties(changed, "types", "demo.UserResponse"), "revision")["use"]!["codecId"] = "std.int64.codec.text";
        Named(Properties(changed, "wires", "demo.UserResponse.write"), "revision")["wire"]!["wireId"] = "std.int64.write.text";
        Replace(Record(changed, "codecs", "demo.UserResponse.codec")["dependencies"], "std.int64.codec.r", "std.int64.codec.text");
        var result = Diff(SampleContracts.UsersApiJson(), changed);
        // both operations answer with the type
        AssertOnly(result.Breaking, "response-changed", ["users.get", "users.put"], "type demo.UserResponse: property 'revision': written as a string (tisilia.grammar.int64-string@0.1), was a number (tisilia.grammar.int64@0.1)");
        Assert.Empty(result.Compatible);
        Assert.Empty(result.ReviewRequired);
    }

    [Fact]
    public void A_converter_that_writes_another_JSON_form_is_breaking()
    {
        var changed = SampleContracts.UsersApiJson();
        // the converter's own wire: the type, its codec and its binding stay as they are
        Record(changed, "wires", "demo.money.response.amount")["shape"] = new JsonObject { ["kind"] = "number", ["grammarId"] = "tisilia.grammar.decimal@0.1" };
        var result = Diff(SampleContracts.UsersApiJson(), changed);
        AssertOnly(result.Breaking, "response-changed", ["users.get", "users.put"], "type demo.MoneyResponse: JSON property 'amount': written as a number (tisilia.grammar.decimal@0.1), was a string (tisilia.grammar.decimal-string@0.1)");
        Assert.Empty(result.Compatible);
        Assert.Empty(result.ReviewRequired);
    }

    [Fact]
    public void A_request_value_the_server_no_longer_reads_as_null_is_breaking_also_when_its_type_does_not_say_so()
    {
        // the server read null for a property whose type never offered it
        var before = SampleContracts.UsersApiJson();
        Named(Properties(before, "types", "demo.UserPutRequest"), "nickname")["use"]!["semanticNullable"] = false;
        var after = before.DeepClone().AsObject();
        Named(Properties(after, "types", "demo.UserPutRequest"), "nickname")["use"]!["codecId"] = "std.string.codec";
        Named(Properties(after, "wires", "demo.UserPutRequest.read"), "nickname")["wire"]!["wireId"] = "std.string.read";
        Replace(Record(after, "codecs", "demo.UserPutRequest.codec")["dependencies"], "std.string.codec.nullable", "std.string.codec");
        var result = Diff(before, after);
        Assert.Contains(result.Breaking, e => e.Kind == "body-changed" && e.Id == "users.put" && e.Message.Contains("type demo.UserPutRequest: property 'nickname': no longer read as null", StringComparison.Ordinal));
        Assert.Empty(result.Compatible);
        // the other way round the server reads more than before
        var widened = Diff(after, before);
        Assert.Contains(widened.Compatible, e => e.Kind == "body-changed" && e.Id == "users.put" && e.Message.Contains("type demo.UserPutRequest: property 'nickname': now also read as null", StringComparison.Ordinal));
        Assert.Empty(widened.Breaking);
    }

    [Theory]
    [InlineData("ignore", false)]
    [InlineData("reject", true)]
    public void A_property_a_request_no_longer_has_breaks_a_server_that_refuses_what_it_does_not_read(string additional, bool breaking)
    {
        var before = SampleContracts.UsersApiJson();
        Record(before, "wires", "demo.UserPutRequest.read")["shape"]!["additional"] = new JsonObject { ["kind"] = additional };
        var after = before.DeepClone().AsObject();
        Properties(after, "types", "demo.UserPutRequest").Remove(Named(Properties(after, "types", "demo.UserPutRequest"), "nickname"));
        Properties(after, "wires", "demo.UserPutRequest.read").Remove(Named(Properties(after, "wires", "demo.UserPutRequest.read"), "nickname"));
        var dependencies = Record(after, "codecs", "demo.UserPutRequest.codec")["dependencies"]!.AsArray();
        dependencies.Remove(dependencies.First(d => d!.GetValue<string>() == "std.string.codec.nullable"));
        var result = Diff(before, after);
        AssertOnly(breaking ? result.Breaking : result.ReviewRequired, "body-changed", ["users.put"], "request body: type demo.UserPutRequest: property 'nickname' removed");
        Assert.Empty(breaking ? result.ReviewRequired : result.Breaking);
        Assert.Empty(result.Compatible);
    }

    [Theory]
    [InlineData("ignore", false)]
    [InlineData("reject", true)]
    public void A_property_a_response_gains_breaks_a_client_that_refuses_what_it_does_not_know(string additional, bool breaking)
    {
        var before = SampleContracts.UsersApiJson();
        Record(before, "wires", "demo.UserResponse.write")["shape"]!["additional"] = new JsonObject { ["kind"] = additional };
        var after = before.DeepClone().AsObject();
        Properties(after, "types", "demo.UserResponse").Add(new JsonObject { ["name"] = "updatedAt", ["use"] = Use("std.datetime-offset", "std.datetime-offset.codec"), ["presence"] = "required" });
        Properties(after, "wires", "demo.UserResponse.write").Add(new JsonObject { ["name"] = "updatedAt", ["wire"] = WireRef("std.datetime-offset.write", "server-write"), ["presence"] = "required" });
        var result = Diff(before, after);
        AssertOnly(breaking ? result.Breaking : result.Compatible, "response-changed", ["users.get", "users.put"], "type demo.UserResponse: property 'updatedAt' added");
        Assert.Empty(breaking ? result.Compatible : result.Breaking);
        Assert.Empty(result.ReviewRequired);
    }

    [Fact]
    public void A_type_that_one_property_converts_differently_is_breaking_also_when_another_property_keeps_its_converter()
    {
        var before = SampleContracts.UsersApiJson();
        // a second property of the type `balance` has, converted the same way
        Properties(before, "types", "demo.UserResponse").Add(new JsonObject { ["name"] = "fee", ["use"] = Use("demo.MoneyResponse", "demo.MoneyResponse.codec"), ["presence"] = "required" });
        Properties(before, "wires", "demo.UserResponse.write").Add(new JsonObject { ["name"] = "fee", ["wire"] = WireRef("demo.money.response.wire", "server-write"), ["presence"] = "required" });
        var after = before.DeepClone().AsObject();
        // `fee` is now written by the builtin object codec, property by property, without the converter
        var plain = Record(after, "codecs", "demo.UserResponse.codec").DeepClone().AsObject();
        plain["id"] = "demo.MoneyResponse.codec.plain";
        plain["typeId"] = "demo.MoneyResponse";
        plain["capabilities"]!["response"]!["wire"]!["wireId"] = "demo.MoneyResponse.write.plain";
        plain["capabilities"]!["response"]!["equivalenceId"] = "demo.MoneyResponse.response";
        plain["dependencies"] = new JsonArray("std.decimal.codec.r", "std.string.codec");
        after["codecs"]!.AsArray().Add(plain);
        var wire = Record(after, "wires", "demo.UserResponse.write").DeepClone().AsObject();
        wire["id"] = "demo.MoneyResponse.write.plain";
        wire["shape"]!["properties"] = new JsonArray(
            new JsonObject { ["name"] = "amount", ["wire"] = WireRef("std.decimal.write", "server-write"), ["presence"] = "required" },
            new JsonObject { ["name"] = "currency", ["wire"] = WireRef("std.string.write", "server-write"), ["presence"] = "required" });
        after["wires"]!.AsArray().Add(wire);
        Named(Properties(after, "types", "demo.UserResponse"), "fee")["use"]!["codecId"] = "demo.MoneyResponse.codec.plain";
        Named(Properties(after, "wires", "demo.UserResponse.write"), "fee")["wire"]!["wireId"] = "demo.MoneyResponse.write.plain";
        Record(after, "codecs", "demo.UserResponse.codec")["dependencies"]!.AsArray().Add("demo.MoneyResponse.codec.plain");
        var result = Diff(before, after);
        AssertOnly(result.Breaking, "response-changed", ["users.get", "users.put"], "type demo.UserResponse: property 'fee': is converted by the builtin binding tisilia.binding.object@0.1, was the paired binding demo.money.converter");
        Assert.Empty(result.Compatible);
    }

    [Theory]
    [InlineData("api id", "contract-changed", "sample-api")]
    [InlineData("tags", "operation-changed", "users.get")]
    [InlineData("security", "operation-changed", "users.get")]
    [InlineData("pipeline", "operation-changed", "users.get")]
    [InlineData("binder", "binder-changed", "std.binder.guid.path")]
    [InlineData("result adapter", "result-adapter-changed", "std.result.minimal-result.sample-api.profile.web")]
    [InlineData("equivalence", "equivalence-changed", "std.int64.response")]
    [InlineData("type name", "response-changed", "users.get")]
    [InlineData("wire policy", "response-changed", "users.get")]
    [InlineData("codec", "response-changed", "users.get")]
    public void A_change_no_rule_classifies_needs_review(string what, string kind, string id)
    {
        var changed = SampleContracts.UsersApiJson();
        switch (what)
        {
            case "api id":
                changed["apiId"] = "sample-api-next";
                break;
            case "tags":
                Operation(changed, "users.get")["tags"] = new JsonArray("accounts");
                break;
            case "security":
                Operation(changed, "users.get")["security"]!["requestHeaderAllowlist"] = new JsonArray("accept-language", "x-tenant");
                break;
            case "pipeline":
                Operation(changed, "users.get")["pipelineBindingIds"] = new JsonArray();
                break;
            case "binder":
                Record(changed, "binders", "std.binder.guid.path")["orderSensitive"] = true;
                break;
            case "result adapter":
                Record(changed, "resultAdapters", "std.result.minimal-result.sample-api.profile.web")["profileIds"] = new JsonArray();
                break;
            case "equivalence":
                Record(changed, "equivalences", "std.int64.response")["version"] = "0.2.0";
                break;
            case "type name":
                Record(changed, "types", "demo.UserResponse")["tsName"] = "User";
                break;
            case "wire policy":
                Record(changed, "wires", "demo.UserResponse.write")["shape"]!["additional"] = new JsonObject { ["kind"] = "reject" };
                break;
            case "codec":
                Record(changed, "codecs", "demo.UserResponse.codec")["profileIds"] = new JsonArray(SampleContracts.ProfileId);
                break;
        }

        var result = Diff(SampleContracts.UsersApiJson(), changed);
        Assert.NotEqual(result.OldHash, result.NewHash);
        Assert.Contains(result.ReviewRequired, e => e.Kind == kind && e.Id == id);
        Assert.Empty(result.Breaking);
        Assert.Empty(result.Compatible);
    }

    /// <summary>The sample with one more standard result adapter, and that adapter's id.</summary>
    private static (JsonObject Root, string AdapterId) SampleWith(ResultAdapterKind kind, params string[] profileIds)
    {
        var builder = SampleContracts.UsersApi();
        var adapterId = builder.StandardResultAdapter(kind, profileIds);
        return (builder.BuildJson(), adapterId);
    }

    [Fact]
    public void A_text_response_that_changes_its_media_type_is_breaking()
    {
        var (before, adapterId) = SampleWith(ResultAdapterKind.Text);
        var notFound = Operation(before, "users.get")["responses"]![1]!.AsObject();
        notFound["body"] = new JsonObject { ["kind"] = "text", ["mediaType"] = "text/plain", ["use"] = Use("std.string", "std.string.codec") };
        notFound["resultAdapterId"] = adapterId;
        var after = before.DeepClone().AsObject();
        Operation(after, "users.get")["responses"]![1]!["body"]!["mediaType"] = "text/csv";
        var result = Diff(before, after);
        AssertOnly(result.Breaking, "response-changed", ["users.get"], "response case 'users.get.not-found': media type text/plain → text/csv");
        Assert.Empty(result.Compatible);
        Assert.Empty(result.ReviewRequired);
    }

    [Fact]
    public void An_event_stream_that_no_longer_resumes_needs_review()
    {
        var (before, adapterId) = SampleWith(ResultAdapterKind.Sse, SampleContracts.ProfileId);
        var ok = Operation(before, "users.get")["responses"]![0]!.AsObject();
        ok["body"] = new JsonObject { ["kind"] = "sse", ["mediaType"] = "text/event-stream", ["dataFormat"] = "json", ["profileId"] = SampleContracts.ProfileId, ["use"] = ok["body"]!["use"]!.DeepClone(), ["resume"] = "last-event-id" };
        ok["resultAdapterId"] = adapterId;
        ok["hydration"] = "server-only";
        var after = before.DeepClone().AsObject();
        Operation(after, "users.get")["responses"]![0]!["body"]!.AsObject().Remove("resume");
        var result = Diff(before, after);
        AssertOnly(result.ReviewRequired, "response-changed", ["users.get"], "response case 'users.get.ok': resume");
        Assert.Empty(result.Breaking);
        Assert.Empty(result.Compatible);
    }

    /// <summary>The server reads an integer written as a number alone, where it read one written as a number or as a string.</summary>
    private static void ReadIntegersAsNumbersOnly(JsonObject root)
    {
        Record(root, "codecs", "std.int64.codec.r")["capabilities"]!["request"]!["wire"]!["wireId"] = "std.int64.read";
        Named(Properties(root, "wires", "demo.UserPutRequest.read"), "revision")["wire"]!["wireId"] = "std.int64.read";
    }

    [Fact]
    public void A_JSON_form_a_request_loses_is_breaking_and_one_it_gains_is_compatible()
    {
        var narrowed = SampleContracts.UsersApiJson();
        ReadIntegersAsNumbersOnly(narrowed);
        var result = Diff(SampleContracts.UsersApiJson(), narrowed);
        AssertOnly(result.Breaking, "body-changed", ["users.put"], "request body: type demo.UserPutRequest: property 'revision': no longer read as string");
        Assert.Empty(result.Compatible);
        var widened = Diff(narrowed, SampleContracts.UsersApiJson());
        AssertOnly(widened.Compatible, "body-changed", ["users.put"], "request body: type demo.UserPutRequest: property 'revision': now also read as string");
        Assert.Empty(widened.Breaking);
    }

    [Fact]
    public void A_form_field_inside_another_is_compared_as_the_others_are()
    {
        var before = SampleContracts.UsersApiJson();
        Operation(before, "users.put")["requestBody"] = new JsonObject
        {
            ["kind"] = "form",
            ["mediaType"] = "multipart/form-data",
            ["presence"] = "required",
            ["fields"] = new JsonArray(new JsonObject
            {
                ["name"] = "Rows",
                ["kind"] = "object",
                ["repeated"] = true,
                ["indexed"] = true,
                ["presence"] = "required",
                ["fields"] = new JsonArray(new JsonObject { ["name"] = "Revision", ["kind"] = "value", ["use"] = Use("std.int64", "std.int64.codec.r"), ["repeated"] = false, ["presence"] = "required" }),
            }),
        };
        // the form says the same on both sides: what differs is what the field's codec reads
        var after = before.DeepClone().AsObject();
        ReadIntegersAsNumbersOnly(after);
        var result = Diff(before, after);
        AssertOnly(result.Breaking, "body-changed", ["users.put"], "form field 'Rows' field 'Revision': no longer read as string");
        // a single value has no type of its own to say the change of: its cause names where it is, and the place is left empty
        Assert.Equal(("", "form field 'Rows' field 'Revision': no longer read as string"), (result.Breaking[0].Place, result.Breaking[0].Cause));
        Assert.Empty(result.Compatible);
        // the JSON body the operation had is still in the contract, and its wire reads the same field: no operation uses it any more
        Assert.EndsWith("that no operation uses were added, removed or changed: wires 'demo.UserPutRequest.read'", Assert.Single(result.ReviewRequired).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_change_no_rule_classifies_is_reported_next_to_one_a_rule_classifies()
    {
        var changed = SampleContracts.UsersApiJson();
        Operation(changed, "users.get")["responses"]![0]!["exposedHeaders"] = new JsonArray();
        Operation(changed, "users.get")["tags"] = new JsonArray("accounts");
        var result = Diff(SampleContracts.UsersApiJson(), changed);
        Assert.Equal("response-header-removed", Assert.Single(result.Breaking).Kind);
        var review = Assert.Single(result.ReviewRequired);
        Assert.Equal(("operation-changed", "users.get"), (review.Kind, review.Id));
        Assert.Contains("tags", review.Message, StringComparison.Ordinal);
        Assert.Empty(result.Compatible);
    }

    [Fact]
    public void A_change_no_rule_classifies_is_said_with_its_two_values_and_a_long_value_is_cut_short()
    {
        var changed = SampleContracts.UsersApiJson();
        var profile = changed["profiles"]![0]!.AsObject();
        profile["options"]!["allowTrailingCommas"] = true;
        profile["fingerprint"] = TisiliaHash.ProfileFingerprint(profile);
        var entry = Assert.Single(Diff(SampleContracts.UsersApiJson(), changed).ReviewRequired);
        // a text that is cut is still between its quotes
        Assert.Matches(
            "^serializer profile changed; wire/HTTP cases may differ: options\\.allowTrailingCommas false → true; fingerprint \"sha256:[0-9a-f]{50}…\" → \"sha256:[0-9a-f]{50}…\"$",
            entry.Message);
    }

    [Fact]
    public void A_record_no_operation_refers_to_needs_review_when_it_is_added_changed_or_removed()
    {
        var with = SampleContracts.UsersApiJson();
        with["wires"]!.AsArray().Add(new JsonObject { ["id"] = "demo.unused", ["direction"] = "server-write", ["shape"] = new JsonObject { ["kind"] = "boolean" } });
        var other = with.DeepClone().AsObject();
        Record(other, "wires", "demo.unused")["shape"] = new JsonObject { ["kind"] = "null" };
        foreach (var (before, after) in new[] { (SampleContracts.UsersApiJson(), with), (with, other), (with, SampleContracts.UsersApiJson()) })
        {
            var result = Diff(before, after);
            var entry = Assert.Single(result.ReviewRequired);
            Assert.Equal(("contract-changed", SampleContracts.ApiId, "records, or parts of them, that no operation uses were added, removed or changed: wires 'demo.unused'"), (entry.Kind, entry.Id, entry.Message));
            Assert.Empty(result.Breaking);
            Assert.Empty(result.Compatible);
        }
    }

    [Theory]
    [InlineData("request capability", "codecs 'std.datetime-offset.codec' (request)")]
    [InlineData("key capability", "codecs 'std.guid.codec' (requestKey)")]
    [InlineData("wire", "wires 'std.datetime-offset.read'")]
    public void What_no_operation_reads_or_writes_through_needs_review(string what, string listed)
    {
        var changed = SampleContracts.UsersApiJson();
        switch (what)
        {
            case "request capability":
                // the sample's operations only write a date: nothing is read through what its codec says of a request
                Record(changed, "codecs", "std.datetime-offset.codec")["capabilities"]!.AsObject().Remove("request");
                break;
            case "key capability":
                // none of them carries a dictionary: no codec is used for a key
                Record(changed, "codecs", "std.guid.codec")["capabilities"]!["requestKey"]!["grammarId"] = "tisilia.grammar.int64-string@0.1";
                break;
            default:
                // the wire that the request side of the date's codec names
                Record(changed, "wires", "std.datetime-offset.read")["shape"]!["grammarId"] = "tisilia.grammar.guid@0.1";
                break;
        }

        foreach (var (before, after) in new[] { (SampleContracts.UsersApiJson(), changed), (changed, SampleContracts.UsersApiJson()) })
        {
            var result = Diff(before, after);
            var entry = Assert.Single(result.ReviewRequired);
            Assert.Equal(("contract-changed", SampleContracts.ApiId, "records, or parts of them, that no operation uses were added, removed or changed: " + listed), (entry.Kind, entry.Id, entry.Message));
            Assert.Empty(result.Breaking);
            Assert.Empty(result.Compatible);
        }
    }

    [Fact]
    public void The_form_a_codec_declares_where_a_converter_writes_its_own_needs_review()
    {
        // the money of a response is written by its converter, the amount as a string: the codec of the amount itself declares a number
        var changed = SampleContracts.UsersApiJson();
        Record(changed, "wires", "std.decimal.write")["shape"]!["grammarId"] = "tisilia.grammar.int64@0.1";
        var result = Diff(SampleContracts.UsersApiJson(), changed);
        AssertOnly(result.ReviewRequired, "response-changed", ["users.get", "users.put"], "type demo.MoneyResponse: property 'amount': the form its codec declares changed (it is compared apart from the form around it): shape.grammarId \"tisilia.grammar.decimal@0.1\" → \"tisilia.grammar.int64@0.1\"");
        Assert.Empty(result.Breaking);
        Assert.Empty(result.Compatible);
    }

    [Fact]
    public void A_codec_that_names_another_codec_it_is_built_on_needs_review()
    {
        // the codecs of the members of its type are followed; one it names beyond them is not
        var changed = SampleContracts.UsersApiJson();
        Record(changed, "codecs", "demo.MoneyResponse.codec")["dependencies"]!.AsArray().Add("std.guid.codec");
        var result = Diff(SampleContracts.UsersApiJson(), changed);
        AssertOnly(result.ReviewRequired, "response-changed", ["users.get", "users.put"], "type demo.MoneyResponse: codec dependencies other than its members' codecs: [] → [std.guid.codec]");
        Assert.Empty(result.Breaking);
        Assert.Empty(result.Compatible);
    }

    /// <summary>The contract exported from the minimal API fixture: it has the kinds of types the sample has not.</summary>
    private static JsonObject Exported() => JsonNode.Parse(File.ReadAllText(Path.Combine(FixtureTests.RepoRoot(), "tests", "fixtures", "minimal-api.contract.json")))!.AsObject();

    [Fact]
    public void A_parameter_that_changes_its_id_needs_review()
    {
        // a parameter is found by its name and where it is sent: its id is one more member no rule reads
        var changed = Exported();
        Operation(changed, "users.tags")["parameters"]!.AsArray().First(p => p!["name"]!.GetValue<string>() == "x-tenant")!["id"] = "users.tags.tenant";
        var result = Diff(Exported(), changed);
        var entry = Assert.Single(result.ReviewRequired);
        Assert.Equal(("parameter-changed", "users.tags", "parameter 'x-tenant': id \"users.tags.x-tenant\" → \"users.tags.tenant\""), (entry.Kind, entry.Id, entry.Message));
        Assert.Empty(result.Breaking);
        Assert.Empty(result.Compatible);
    }

    private const string Visibility = "sample-api.Tisilia.Samples.MinimalApi.Visibility.number";
    private const string Tags = "sample-api.System.Collections.Generic.IReadOnlyList_System.String_.response";
    private const string Counts = "sample-api.System.Collections.Generic.Dictionary_System.String_System.Int64_.response";

    [Fact]
    public void An_enum_member_that_is_removed_is_breaking_and_one_that_is_added_is_compatible_where_any_integer_is_a_value()
    {
        var fewer = Exported();
        var members = Record(fewer, "types", Visibility)["shape"]!["members"]!.AsArray();
        members.Remove(members.First(m => m!["name"]!.GetValue<string>() == "Private"));
        var removed = Diff(Exported(), fewer);
        AssertOnly(removed.Breaking, "response-changed", ["users.tags"], $"type {Visibility}: member 'Private' removed");
        Assert.Empty(removed.Compatible);
        Assert.Empty(removed.ReviewRequired);
        var added = Diff(fewer, Exported());
        AssertOnly(added.Compatible, "response-changed", ["users.tags"], $"type {Visibility}: member 'Private' added");
        Assert.Empty(added.Breaking);
        Assert.Empty(added.ReviewRequired);
    }

    [Fact]
    public void A_union_variant_that_is_removed_or_added_is_breaking_for_requests_and_responses()
    {
        var fewer = Exported();
        var variants = Record(fewer, "types", "demo.portable.Shape")["shape"]!["variants"]!.AsArray();
        variants.Remove(variants.First(v => v!["tag"]!.GetValue<string>() == "rect"));
        foreach (var wire in new[] { "demo.portable.Shape.read", "demo.portable.Shape.write" })
        {
            var forms = Record(fewer, "wires", wire)["shape"]!["variants"]!.AsArray();
            forms.Remove(forms.First(v => v!["tag"]!["value"]!.GetValue<string>() == "rect"));
        }

        var dependencies = Record(fewer, "codecs", "demo.portable.Shape.codec")["dependencies"]!.AsArray();
        dependencies.Remove(dependencies.First(d => d!.GetValue<string>() == "demo.portable.Rect.codec"));
        foreach (var (before, after, what) in new[] { (Exported(), fewer, "removed"), (fewer, Exported(), "added") })
        {
            var result = Diff(before, after);
            // a shape is the body of one operation, and a member of the invoice of another: read and written by both
            Assert.Equal(["portable.shape", "portable.shape", "portable.invoice", "portable.invoice"], result.Breaking.Select(e => e.Id));
            Assert.All(result.Breaking, e => Assert.EndsWith($"type demo.portable.Shape: variant 'rect' {what}", e.Message, StringComparison.Ordinal));
            Assert.Empty(result.Compatible);
            Assert.Empty(result.ReviewRequired);
        }
    }

    [Fact]
    public void A_list_whose_items_may_now_be_null_is_breaking()
    {
        var changed = Exported();
        var element = Record(changed, "types", Tags)["shape"]!["element"]!;
        element["codecId"] = "std.string.codec.nullable";
        element["semanticNullable"] = true;
        foreach (var direction in new[] { "read", "write" })
        {
            Record(changed, "wires", $"{Tags}.{direction}")["shape"]!["element"]!["wireId"] = $"std.string.{direction}.or-null";
        }

        foreach (var codec in new[] { Tags + ".codec", Tags + ".codec.nullable" })
        {
            Replace(Record(changed, "codecs", codec)["dependencies"], "std.string.codec", "std.string.codec.nullable");
        }

        // two operations answer with the list
        var result = Diff(Exported(), changed);
        AssertOnly(result.Breaking, "response-changed", ["users.labels", "users.tags"], $"type {Tags}: element: may now be null");
        Assert.Empty(result.Compatible);
    }

    [Fact]
    public void A_dictionary_whose_keys_are_written_by_another_grammar_is_breaking()
    {
        // a key is the text of the key capability of its codec, not a JSON value
        var changed = Exported();
        Record(changed, "codecs", "std.string.codec")["capabilities"]!["responseKey"]!["grammarId"] = "tisilia.grammar.guid@0.1";
        var result = Diff(Exported(), changed);
        AssertOnly(result.Breaking, "response-changed", ["users.tags"], $"type {Counts}: key: written as tisilia.grammar.guid@0.1, was ");
        Assert.Empty(result.Compatible);
    }

    [Fact]
    public void One_change_found_in_two_operations_is_two_entries_with_one_cause()
    {
        // two operations answer with the user: the property it loses is one change, found in two places
        var changed = SampleContracts.UsersApiJson();
        foreach (var properties in new[] { Properties(changed, "types", "demo.UserResponse"), Properties(changed, "wires", "demo.UserResponse.write") })
        {
            properties.Remove(Named(properties, "createdAt"));
        }

        var dependencies = Record(changed, "codecs", "demo.UserResponse.codec")["dependencies"]!.AsArray();
        dependencies.Remove(dependencies.First(d => d!.GetValue<string>() == "std.datetime-offset.codec"));
        var result = Diff(SampleContracts.UsersApiJson(), changed);
        Assert.Equal(
            [
                ("users.get", "response case 'users.get.ok'", "type demo.UserResponse: property 'createdAt' removed", "response case 'users.get.ok': type demo.UserResponse: property 'createdAt' removed"),
                ("users.put", "response case 'users.put.ok'", "type demo.UserResponse: property 'createdAt' removed", "response case 'users.put.ok': type demo.UserResponse: property 'createdAt' removed"),
            ],
            result.Breaking.Select(e => (e.Id, e.Place, e.Cause, e.Message)));
        Assert.Empty(result.Compatible);
        Assert.Empty(result.ReviewRequired);
    }

    [Fact]
    public void The_entries_whose_sentences_were_there_before_keep_them_and_say_the_cause_apart()
    {
        var changed = SampleContracts.UsersApiJson();
        var responses = Operation(changed, "users.get")["responses"]!.AsArray();
        responses[0]!["exposedHeaders"] = new JsonArray("retry-after");
        var gone = responses.First(r => r!["id"]!.GetValue<string>() == "users.get.not-found")!;
        responses.Remove(gone);
        var result = Diff(SampleContracts.UsersApiJson(), changed);
        Assert.Equal(
            [
                ("response-header-removed", "response case 'users.get.ok'", "no longer exposes header 'etag'", "response case 'users.get.ok' no longer exposes header 'etag'"),
                ("response-removed", "response case 'users.get.not-found'", "response case removed", "response case 'users.get.not-found' removed"),
            ],
            result.Breaking.Select(e => (e.Kind, e.Place, e.Cause, e.Message)));
        var added = Assert.Single(result.ReviewRequired);
        Assert.Equal(
            ("response-header-added", "response case 'users.get.ok'", "exposes header 'retry-after'; review its data and browser-safe hydration policy", "response case 'users.get.ok' exposes header 'retry-after'; review its data and browser-safe hydration policy"),
            (added.Kind, added.Place, added.Cause, added.Message));
        Assert.Empty(result.Compatible);
    }

    [Fact]
    public void Another_id_for_the_same_wire_and_another_order_of_members_are_not_differences()
    {
        var before = SampleContracts.UsersApiJson();
        var after = JsonNode.Parse(before.ToJsonString().Replace("\"std.int64.write\"", "\"std.int64.written\"", StringComparison.Ordinal))!.AsObject();
        foreach (var members in new[] { Properties(after, "types", "demo.UserResponse"), Properties(after, "wires", "demo.UserResponse.write"), Operation(after, "users.get")["responses"]!.AsArray() })
        {
            var reversed = members.Reverse().ToList();
            members.Clear();
            foreach (var member in reversed)
            {
                members.Add(member);
            }
        }

        var result = Diff(before, after);
        Assert.NotEqual(result.OldHash, result.NewHash);
        Assert.Empty(result.Breaking);
        Assert.Empty(result.Compatible);
        Assert.Empty(result.ReviewRequired);
    }
}
