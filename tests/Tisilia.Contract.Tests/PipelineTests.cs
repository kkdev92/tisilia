using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Tisilia.Documents;
using Tisilia.Generator;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Ownership;
using Tisilia.Tool;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>From a tisilia.config to the output plan: what generation accepts, reports and writes, and what init writes.</summary>
public sealed class PipelineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tisilia-pipeline-" + Guid.NewGuid().ToString("N"));

    public PipelineTests()
    {
        // an exported contract next to the modules it was exported against (the artifact paths are relative to the contract)
        var fixtures = Path.Combine(FixtureTests.RepoRoot(), "tests", "fixtures");
        Directory.CreateDirectory(Path.Combine(_root, "api"));
        File.Copy(Path.Combine(fixtures, "minimal-api.contract.json"), ContractPath);
        foreach (var file in Directory.GetFiles(Path.Combine(fixtures, "modules"), "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(_root, "api", "modules", Path.GetRelativePath(Path.Combine(fixtures, "modules"), file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string ContractPath => Path.Combine(_root, "api", "tisilia.contract.json");

    private string ConfigPath => Path.Combine(_root, "tisilia.json");

    [Fact]
    public void EV09_Qualified_only_keeps_its_explicit_filter_and_reports_excluded_operations()
    {
        var configPath = WriteConfig(c => c["coveragePolicy"] = "qualified-only");
        var bag = new DiagnosticBag();
        var loaded = Tisilia.Generator.Validation.ContractLoader.Load(File.ReadAllText(ContractPath), bag)!;
        var index = Tisilia.Generator.Validation.SemanticValidator.Validate(loaded, bag)!;
        var closure = Tisilia.Generator.Closure.ContractClosure.Compute(index, ["users.get"]);
        // Synthetic evidence exercises trust/filter validation only; it is never published as an observed run.
        var (evidence, _) = ConformanceTests.SyntheticEvidence(index, closure);
        var evidencePath = Path.Combine(_root, "filter-test.evidence.json");
        File.WriteAllText(evidencePath, evidence.ToJsonString(TisiliaJson.Options));
        var config = Pipeline.LoadConfig(configPath, bag)!;
        var plan = Pipeline.BuildPlan(config, bag, [evidencePath], new HashSet<string> { "ci" });
        Assert.NotNull(plan);
        Assert.False(bag.HasErrors, string.Join("\n", bag.Items));
        Assert.Contains("usersGet", ClientOf(plan), StringComparison.Ordinal);
        Assert.DoesNotContain("usersPut", ClientOf(plan), StringComparison.Ordinal);
        Assert.Contains(bag.Items, d => d.Severity == DiagnosticSeverity.Warning && d.Message.Contains("users.put", StringComparison.Ordinal) && d.Message.Contains("not published", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("maxBodyBytes")]
    [InlineData("maxDepth")]
    [InlineData("maxTokens")]
    [InlineData("maxNumberCharacters")]
    [InlineData("timeoutMs")]
    [InlineData("maxDiagnosticBytes")]
    public void Evidence_qualifies_only_under_the_observed_limits(string limit)
    {
        var (plan, _) = Plan(WriteConfig());
        var closure = Generator.Closure.ContractClosure.Compute(plan!.Index, ["users.get"]);
        var (evidence, _) = ConformanceTests.SyntheticEvidence(plan.Index, closure);
        var path = Path.Combine(_root, "limits.evidence.json");
        File.WriteAllText(path, evidence.ToJsonString(TisiliaJson.Options));

        Pipeline.Plan? WithEvidence(DiagnosticBag bag) =>
            Pipeline.BuildPlan(Pipeline.LoadConfig(ConfigPath, bag)!, bag, [path], new HashSet<string> { "ci" });

        var matched = WithEvidence(new DiagnosticBag());
        Assert.Equal(CoverageStatus.Qualified, matched!.Output.Manifest.Coverage.Single(c => c.OperationId == "users.get").Status);

        WriteConfig(c => c["limits"]![limit] = 128);
        var warnings = new DiagnosticBag();
        var changed = WithEvidence(warnings);
        var entry = changed!.Output.Manifest.Coverage.Single(c => c.OperationId == "users.get");
        Assert.Equal(CoverageStatus.Unqualified, entry.Status);
        Assert.Equal([Generator.Conformance.EvidenceValidator.ReasonClosureMismatch], entry.ReasonCodes);
        Assert.Contains(warnings.Items, d => d.Rule == "SV45" && d.File == path && d.Path == "/limits" && d.Severity == DiagnosticSeverity.Warning);

        WriteConfig(c => { c["limits"]![limit] = 128; c["coveragePolicy"] = "qualified-only"; });
        var errors = new DiagnosticBag();
        Assert.Null(WithEvidence(errors));
        Assert.Contains(errors.Items, d => d.Code == TisiliaCodes.CoverageNotQualified && d.Severity == DiagnosticSeverity.Error);
    }

    private string WriteConfig(Action<JsonObject>? change = null)
    {
        var config = JsonSerializer.SerializeToNode(new ConfigDocument
        {
            Format = TisiliaJson.Formats.Config,
            Version = TisiliaJson.DraftVersion,
            ApiId = SampleContracts.ApiId,
            Contract = "api/tisilia.contract.json",
            Output = "web/generated",
            Target = new ConfigTarget { TypescriptMinimumMajor = 6, EcmaScript = "ES2022", ModuleMode = ModuleMode.NodeNext },
            Selection = "explicit",
            CoveragePolicy = CoveragePolicy.Development,
            Modules = [],
            PortableProjects = [],
            Limits = Limits.Default,
            Nuxt = new NuxtConfig { Enabled = false, Hydration = "browser-safe-only", SharedCache = false },
        }, TisiliaJson.Options)!.AsObject();
        change?.Invoke(config);
        File.WriteAllText(ConfigPath, config.ToJsonString(TisiliaJson.IndentedOptions));
        return ConfigPath;
    }

    private static (Pipeline.Plan? Plan, DiagnosticBag Bag) Plan(string configPath)
    {
        var bag = new DiagnosticBag { File = configPath };
        var config = Pipeline.LoadConfig(configPath, bag);
        Assert.True(config is not null, string.Join("\n", bag.Items));
        return (Pipeline.BuildPlan(config!, bag), bag);
    }

    private static string ClientOf(Pipeline.Plan? plan) => plan!.Output.Files.Single(f => f.Path == "client.ts").Content;

    [Fact]
    public void Union_variants_carry_their_discriminator_as_a_literal_type()
    {
        // a variant only ever holds its own tag: `kind: "circle"` instead of `kind: string` lets a union narrow by it
        // (`if (shape.kind === "circle")`)
        var (plan, _) = Plan(WriteConfig());
        var models = plan!.Output.Files.Single(f => f.Path == "models/index.ts").Content;
        Assert.Contains("readonly kind: \"circle\";", models, StringComparison.Ordinal);
        Assert.Contains("readonly kind: \"rect\";", models, StringComparison.Ordinal);
        Assert.DoesNotContain("readonly kind: string;", models, StringComparison.Ordinal);
    }

    [Fact]
    public void Documentation_becomes_jsdoc_on_models_members_arguments_and_client_methods()
    {
        // Documentation is display text outside the semantic hash — the generated client shows it in the editor
        var contract = JsonNode.Parse(File.ReadAllText(ContractPath))!.AsObject();
        contract["documentation"] = new JsonArray(
            Doc("users.get", "Get a user by id", "Returns the user or a problem details document."),
            Doc("users.get.id", "The user's id.", "Must be a */ GUID."),
            Doc("users.get.ok", "The user.", ""),
            Doc("users.get.not-found", "No such user.", ""),
            Doc("sample-api.Tisilia.Samples.MinimalApi.UserResponse.response", "A user as the API returns it.",
                "Kept for a year.\n\n**Members**\n\n- `nickname` — Shown in lists; null when not set.\n- `revision` — 1 ≤ value ≤ 9."),
            Doc("sample-api.Tisilia.Samples.MinimalApi.Visibility.number", "Who sees it.", "**Members**\n\n- `Private` — Only the owner."));
        File.WriteAllText(ContractPath, contract.ToJsonString(TisiliaJson.IndentedOptions));

        var (plan, bag) = Plan(WriteConfig());
        Assert.False(bag.HasErrors, string.Join("\n", bag.Items));
        var models = plan!.Output.Files.Single(f => f.Path == "models/index.ts").Content;
        Assert.Contains("/**\n * A user as the API returns it.\n *\n * Kept for a year.\n *\n * sample-api.Tisilia.Samples.MinimalApi.UserResponse.response (Tisilia.Samples.MinimalApi.UserResponse)\n */\nexport interface UserResponse {", models, StringComparison.Ordinal);
        Assert.Contains("  /** Shown in lists; null when not set. */\n  readonly nickname", models, StringComparison.Ordinal);
        Assert.Contains("  /** 1 ≤ value ≤ 9. */\n  readonly revision", models, StringComparison.Ordinal);
        Assert.Contains("  /** Only the owner. */\n  Private:", models, StringComparison.Ordinal);
        Assert.DoesNotContain("**Members**", models, StringComparison.Ordinal);

        var operations = string.Concat(plan.Output.Files.Where(f => f.Path.StartsWith("operations/", StringComparison.Ordinal)).Select(f => f.Content));
        Assert.Contains("/**\n * Get a user by id\n *\n * Returns the user or a problem details document.\n *\n * GET /users/{id:guid} (users.get)\n */\nexport interface UsersGetArgs {", operations, StringComparison.Ordinal);
        // "*/" in documentation cannot end the comment early
        Assert.Contains("  /**\n   * The user's id.\n   *\n   * Must be a *\\/ GUID.\n   */\n  readonly id: Guid;", operations, StringComparison.Ordinal);

        var client = ClientOf(plan);
        Assert.Contains(" * - `users.get.ok` (200): The user.\n * - `users.get.not-found` (404): No such user.\n", client.Replace("\n  ", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        // an undocumented operation keeps a bare method signature
        Assert.Contains("\n  usersPut(args", client, StringComparison.Ordinal);

        static JsonObject Doc(string id, string summary, string description) => new() { ["targetId"] = id, ["summary"] = summary, ["description"] = description };
    }

    [Fact]
    public void Deprecated_targets_are_deprecated_in_the_client()
    {
        // [Obsolete] reaches the contract as documentation that starts with "**Deprecated.**" (OpenAPI's deprecated); the client marks
        // each such declaration @deprecated, which editors strike through where it is used
        var contract = JsonNode.Parse(File.ReadAllText(ContractPath))!.AsObject();
        contract["documentation"] = new JsonArray(
            Doc("users.put", "Replace a user", "**Deprecated.** Use PATCH."),
            Doc("users.get.id", "The user's id.", "**Deprecated.** Pass the handle instead."),
            Doc("sample-api.Tisilia.Samples.MinimalApi.UserResponse.response", "",
                "**Members**\n\n- `nickname` — **Deprecated.** Use the display name.\n- `revision` — Not deprecated."),
            Doc("sample-api.Tisilia.Samples.MinimalApi.Visibility.number", "Who sees it.", "**Deprecated.** Use roles."));
        File.WriteAllText(ContractPath, contract.ToJsonString(TisiliaJson.IndentedOptions));

        var (plan, bag) = Plan(WriteConfig());
        Assert.False(bag.HasErrors, string.Join("\n", bag.Items));
        var client = ClientOf(plan!);
        Assert.Contains("   * PUT /users/{id:guid} (users.put)\n   *\n   * @deprecated\n   */\n  usersPut(args", client, StringComparison.Ordinal);
        Assert.DoesNotContain("@deprecated\n   */\n  usersGet(args", client, StringComparison.Ordinal);

        var operations = string.Concat(plan!.Output.Files.Where(f => f.Path.StartsWith("operations/", StringComparison.Ordinal)).Select(f => f.Content));
        Assert.Contains(" * PUT /users/{id:guid} (users.put)\n *\n * @deprecated\n */\nexport interface UsersPutArgs {", operations, StringComparison.Ordinal);
        Assert.Contains("   * **Deprecated.** Pass the handle instead.\n   *\n   * @deprecated\n   */\n  readonly id: Guid;", operations, StringComparison.Ordinal);

        var models = plan.Output.Files.Single(f => f.Path == "models/index.ts").Content;
        Assert.Contains("  /**\n   * **Deprecated.** Use the display name.\n   *\n   * @deprecated\n   */\n  readonly nickname", models, StringComparison.Ordinal);
        Assert.Contains("  /** Not deprecated. */\n  readonly revision", models, StringComparison.Ordinal);
        // a numeric enum is a type and a const of known members: both are deprecated
        Assert.Contains(" *\n * @deprecated\n */\nexport type Visibility = number;", models, StringComparison.Ordinal);
        Assert.Contains("/**\n * Known members of Visibility; the value domain is the full int32 range unless allowUndefinedInteger is false.\n *\n * @deprecated\n */\nexport const Visibility = {", models, StringComparison.Ordinal);
        Assert.Equal(6, Regex.Count(client + operations + models, "@deprecated"));

        static JsonObject Doc(string id, string summary, string description) => new() { ["targetId"] = id, ["summary"] = summary, ["description"] = description };
    }

    [Fact]
    public void A_config_generates_the_contract_it_names()
    {
        var (plan, bag) = Plan(WriteConfig());
        Assert.NotNull(plan);
        Assert.Empty(bag.Items);
        var client = ClientOf(plan);
        // the client guards its own contract; a call's overrides replace the client's options, and its limits merge with the client's entry by entry
        Assert.Contains("({ expectedSemanticHash: semanticHash, ...options, ...overrides, limits: { ...options.limits, ...overrides?.limits } });", client, StringComparison.Ordinal);
        Assert.Contains("execute(operations.usersGetOperation, args, merged(overrides))", client, StringComparison.Ordinal);
        Assert.DoesNotContain("configuredLimits", client, StringComparison.Ordinal);
    }

    [Fact]
    public void Configured_limits_are_the_generated_clients_defaults()
    {
        var (plan, bag) = Plan(WriteConfig(c =>
        {
            c["limits"]!["maxBodyBytes"] = 1_048_576;
            c["limits"]!["timeoutMs"] = 5000;
        }));
        Assert.NotNull(plan);
        Assert.Empty(bag.Items);
        var client = ClientOf(plan);
        Assert.Contains("const configuredLimits = { maxBodyBytes: 1048576, maxDepth: 64, maxTokens: 1000000, maxNumberCharacters: 4096, timeoutMs: 5000, maxDiagnosticBytes: 262144 };", client, StringComparison.Ordinal);
        Assert.Contains("limits: { ...configuredLimits, ...options.limits, ...overrides?.limits } });", client, StringComparison.Ordinal);
    }

    [Fact]
    public void A_config_for_another_api_is_rejected()
    {
        var configPath = WriteConfig(c => c["apiId"] = "other-api");
        var (plan, bag) = Plan(configPath);
        Assert.Null(plan);
        var error = Assert.Single(bag.Items);
        Assert.Equal((TisiliaCodes.ConfigInvalid, DiagnosticSeverity.Error, "/apiId", configPath), (error.Code, error.Severity, error.Path, error.File));
        Assert.Contains("does not match the contract's apiId 'sample-api'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_generation_does_not_read_are_reported()
    {
        var (plan, bag) = Plan(WriteConfig(c =>
        {
            c["modules"] = new JsonArray("api/modules/demo.money");
            c["portableProjects"] = new JsonArray("api/tisilia.portable.json");
            c["nuxt"]!["enabled"] = true;
        }));
        Assert.NotNull(plan);
        Assert.Equal(["/modules", "/portableProjects", "/nuxt/enabled"], bag.Items.Select(d => d.Path));
        Assert.All(bag.Items, d => Assert.Equal((TisiliaCodes.ConfigInvalid, DiagnosticSeverity.Warning, ConfigPath), (d.Code, d.Severity, d.File)));
    }

    [Fact]
    public void A_config_can_leave_out_the_settings_generation_does_not_read()
    {
        var (complete, _) = Plan(WriteConfig());
        var (plan, bag) = Plan(WriteConfig(c => Assert.All(["selection", "modules", "portableProjects", "nuxt"], name => Assert.True(c.Remove(name), name))));
        Assert.Empty(bag.Items);
        Assert.Equal(complete!.Output.Files.Select(f => (f.Path, f.Content)), plan!.Output.Files.Select(f => (f.Path, f.Content)));
    }

    [Fact]
    public void Contract_diagnostics_name_the_contract_file_and_a_missing_module_its_place()
    {
        Directory.Delete(Path.Combine(_root, "api", "modules", "demo.portable"), recursive: true);
        var (plan, bag) = Plan(WriteConfig());
        Assert.Null(plan);
        var error = Assert.Single(bag.Items);
        Assert.Equal((TisiliaCodes.ModuleArtifact, "/modules", ContractPath), (error.Code, error.Path, error.File));
        Assert.Contains("is not installed at " + Path.Combine(_root, "api", "modules", "demo.portable", "demo.portable.portable.js"), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_module_with_another_digest_is_reported_once()
    {
        File.AppendAllText(Path.Combine(_root, "api", "modules", "demo.money", "money.js"), "// changed\n");
        var (plan, bag) = Plan(WriteConfig());
        Assert.Null(plan);
        var error = Assert.Single(bag.Items);
        Assert.Contains("does not match the contract", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("line endings", error.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ ownership

    [Fact]
    public void Regeneration_never_removes_a_current_file_listed_under_an_equivalent_path()
    {
        var (plan, bag) = Plan(WriteConfig());
        var output = Path.Combine(_root, "web", "generated");
        var expected = plan!.Output;
        Assert.True(OwnedOutput.Write(output, expected, null, false, bag));
        var path = Path.Combine(output, OutputPlan.ManifestFileName);
        foreach (var alias in OperatingSystem.IsWindows() ? new[] { "./client.ts", "CLIENT.ts" } : new[] { "./client.ts" })
        {
            var manifest = JsonNode.Parse(File.ReadAllText(path))!;
            var files = manifest["files"]!.AsArray();
            files.Single(f => f!["path"]!.GetValue<string>() == "client.ts")!["path"] = alias;
            File.WriteAllText(path, manifest.ToJsonString());
            var previous = OwnedOutput.ReadManifest(output, bag);
            Assert.NotNull(previous);
            Assert.True(OwnedOutput.Write(output, expected, previous, false, bag));
            Assert.Empty(OwnedOutput.Check(output, expected));
        }
    }

    [Theory]
    [InlineData("./client.ts")]
    [InlineData("client.ts\0")]
    public void A_manifest_cannot_claim_a_file_twice_or_use_an_invalid_path(string alias)
    {
        var (plan, bag) = Plan(WriteConfig());
        var output = Path.Combine(_root, "web", "generated");
        Assert.True(OwnedOutput.Write(output, plan!.Output, null, false, bag));
        var path = Path.Combine(output, OutputPlan.ManifestFileName);
        var manifest = JsonNode.Parse(File.ReadAllText(path))!;
        var files = manifest["files"]!.AsArray();
        var duplicate = files.Single(f => f!["path"]!.GetValue<string>() == "client.ts")!.DeepClone();
        duplicate["path"] = alias;
        files.Add(duplicate);
        File.WriteAllText(path, manifest.ToJsonString());
        Assert.Null(OwnedOutput.ReadManifest(output, bag));
        Assert.Contains(bag.Items, d => d.Code == TisiliaCodes.GenerationManifest);
        Assert.True(File.Exists(Path.Combine(output, "client.ts")));
    }

    [Fact]
    public void A_generation_manifest_of_another_version_is_reported_against_itself()
    {
        var configPath = WriteConfig();
        var output = Path.Combine(_root, "web", "generated");
        var (plan, bag) = Plan(configPath);
        Assert.True(OwnedOutput.Write(output, plan!.Output, previous: null, force: false, bag), string.Join("\n", bag.Items));
        // what an earlier Tisilia leaves in the output directory: another format version and ABI
        var manifestPath = Path.Combine(output, OutputPlan.ManifestFileName);
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest["version"] = "0.3";
        manifest["abi"] = "0.3";
        manifest["generatorVersion"] = "0.2.0-alpha";
        File.WriteAllText(manifestPath, manifest.ToJsonString(TisiliaJson.IndentedOptions));

        bag = new DiagnosticBag { File = configPath };
        Assert.Null(OwnedOutput.ReadManifest(output, bag));
        // the JSON Pointers point into the manifest, so the diagnostics name it: the config has no /abi to look for
        Assert.All(bag.Items, d => Assert.Equal((DiagnosticSeverity.Error, manifestPath), (d.Severity, d.File)));
        Assert.Equal(["/abi", "/version"], bag.Items.Where(d => d.Code == TisiliaCodes.SchemaViolation).Select(d => d.Path).Order(StringComparer.Ordinal));
        var unreadable = Assert.Single(bag.Items, d => d.Code == TisiliaCodes.GenerationManifest);
        Assert.Equal(("SV48", ""), (unreadable.Rule, unreadable.Path));
        Assert.Contains("(version 0.3, written by Tisilia 0.2.0-alpha; this Tisilia reads 0.1)", unreadable.Message, StringComparison.Ordinal);
        Assert.Contains("generate into an empty directory", unreadable.Fix, StringComparison.Ordinal);
    }

    [Fact]
    public void A_manifest_that_is_not_json_names_only_itself()
    {
        var output = Path.Combine(_root, "web", "generated");
        Directory.CreateDirectory(output);
        var manifestPath = Path.Combine(output, OutputPlan.ManifestFileName);
        File.WriteAllText(manifestPath, "{ \"version\": ");

        var bag = new DiagnosticBag { File = ConfigPath };
        Assert.Null(OwnedOutput.ReadManifest(output, bag));
        Assert.All(bag.Items, d => Assert.Equal(manifestPath, d.File));
        var unreadable = Assert.Single(bag.Items, d => d.Code == TisiliaCodes.GenerationManifest);
        // nothing in the file looks like a version, so the message claims none
        Assert.DoesNotContain("written by", unreadable.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_foreign_file_is_not_overwritten_even_with_force()
    {
        // --force overrides edits to files the manifest owns; a file generation did not write stays the user's
        var (plan, bag) = Plan(WriteConfig());
        var output = Path.Combine(_root, "web", "generated");
        Directory.CreateDirectory(output);
        var client = Path.Combine(output, "client.ts");
        File.WriteAllText(client, "// mine\n");
        Assert.False(OwnedOutput.Write(output, plan!.Output, previous: null, force: true, bag));
        Assert.Contains(bag.Items, d => d.Code == TisiliaCodes.OwnershipConflict && d.Message.Contains("'client.ts' exists but is not owned", StringComparison.Ordinal));
        Assert.Equal("// mine\n", File.ReadAllText(client));
    }

    [Fact]
    public void An_output_directory_written_with_a_trailing_separator_is_the_same_directory()
    {
        // "output": "web/generated/" is a path the config schema accepts, and names the directory "web/generated"
        var configPath = WriteConfig(c => c["output"] = "web/generated/");
        var output = Path.Combine(_root, "web", "generated");
        var bag = new DiagnosticBag { File = configPath };
        var config = Pipeline.LoadConfig(configPath, bag)!;
        Assert.Equal(output, config.OutputRoot);
        var plan = Pipeline.BuildPlan(config, bag)!;
        Assert.True(OwnedOutput.Write(config.OutputRoot, plan.Output, previous: null, force: false, bag), string.Join("\n", bag.Items));
        Assert.Empty(bag.Items);
        Assert.All(plan.Output.Files, file => Assert.True(File.Exists(Path.Combine(output, file.Path)), file.Path));

        // the writer takes the directory in either form as well: a second generation finds everything in place, and removes
        // a file the previous one owned and this one no longer writes
        var withSeparator = output + Path.DirectorySeparatorChar;
        Assert.Empty(OwnedOutput.Check(withSeparator, plan.Output));
        var stale = Path.Combine(output, "stale.ts");
        File.WriteAllText(stale, "export {};\n");
        var previous = OwnedOutput.ReadManifest(withSeparator, bag)!;
        previous = previous with { Files = [.. previous.Files, new Documents.GeneratedFile { Path = "stale.ts", Digest = Generator.Canonical.TisiliaHash.Sha256OfBytes("export {};\n"u8) }] };
        Assert.True(OwnedOutput.Write(withSeparator, plan.Output, previous, force: false, bag), string.Join("\n", bag.Items));
        Assert.Empty(bag.Items);
        Assert.False(File.Exists(stale));
    }

    [Fact]
    public void A_directory_inside_the_output_that_is_a_link_is_not_written_through()
    {
        // generation writes files into directories under the output root: with one of them linked to a directory outside, those
        // writes would land outside the output root
        var (plan, bag) = Plan(WriteConfig());
        var output = Path.Combine(_root, "web", "generated");
        var outside = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(output);
        Directory.CreateDirectory(outside);
        var nested = plan!.Output.Files.Select(file => file.Path).First(path => path.Contains('/', StringComparison.Ordinal));
        var linked = nested[..nested.IndexOf('/', StringComparison.Ordinal)];
        LinkDirectory(Path.Combine(output, linked), outside);

        Assert.False(OwnedOutput.Write(output, plan.Output, previous: null, force: true, bag));
        // one diagnostic for the link, however many files lie behind it
        var refused = Assert.Single(bag.Items);
        Assert.Equal((TisiliaCodes.OutputPath, "SV38", DiagnosticSeverity.Error), (refused.Code, refused.Rule, refused.Severity));
        Assert.Contains($"'{linked}' in the output root is a symlink or reparse point", refused.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(outside));
        // the plan is checked as a whole before the first write: nothing is written beside the link either
        Assert.False(File.Exists(Path.Combine(output, "client.ts")));

        // a file the previous generation owned behind such a link is not removed: it is not a file generation wrote
        Directory.Delete(Path.Combine(output, linked));
        Assert.True(OwnedOutput.Write(output, plan.Output, previous: null, force: false, bag = new DiagnosticBag()), string.Join("\n", bag.Items));
        Directory.Delete(Path.Combine(output, linked), recursive: true);
        LinkDirectory(Path.Combine(output, linked), outside);
        var kept = Path.Combine(outside, "kept.ts");
        File.WriteAllText(kept, "export {};\n");
        var flat = plan.Output with { Files = [.. plan.Output.Files.Where(file => !file.Path.Contains('/', StringComparison.Ordinal))] };
        var previous = OwnedOutput.ReadManifest(output, bag)!;
        previous = previous with { Files = [.. previous.Files, new Documents.GeneratedFile { Path = linked + "/kept.ts", Digest = Generator.Canonical.TisiliaHash.Sha256OfBytes("export {};\n"u8) }] };
        Assert.True(OwnedOutput.Write(output, flat, previous, force: false, bag), string.Join("\n", bag.Items));
        Assert.True(File.Exists(kept));
    }

    [Fact]
    public void A_leftover_staging_file_that_names_a_file_outside_is_replaced_and_never_written_into()
    {
        // files are staged as <name>.tisilia-tmp and then moved into place. A hard link under that name is another name of a
        // file outside the output root: writing into it would change that file
        var (plan, bag) = Plan(WriteConfig());
        var output = Path.Combine(_root, "web", "generated");
        Directory.CreateDirectory(output);
        var outside = Path.Combine(_root, "outside.txt");
        File.WriteAllText(outside, "mine\n");
        File.CreateHardLink(Path.Combine(output, "client.ts.tisilia-tmp"), outside);
        File.CreateHardLink(Path.Combine(output, OutputPlan.ManifestFileName + ".tisilia-tmp"), outside);

        Assert.True(OwnedOutput.Write(output, plan!.Output, previous: null, force: false, bag), string.Join("\n", bag.Items));
        Assert.Equal("mine\n", File.ReadAllText(outside));
        Assert.Equal(ClientOf(plan), File.ReadAllText(Path.Combine(output, "client.ts")));
        Assert.Empty(Directory.GetFiles(output, "*.tisilia-tmp", SearchOption.AllDirectories));
    }

    /// <summary>A directory link: a symbolic link where this process may create one, else (Windows without that privilege) a junction.</summary>
    internal static void LinkDirectory(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
        }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException)
        {
            var mklink = new System.Diagnostics.ProcessStartInfo("cmd.exe") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var argument in new[] { "/c", "mklink", "/J", link, target })
            {
                mklink.ArgumentList.Add(argument);
            }

            using var process = System.Diagnostics.Process.Start(mklink)!;
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, "mklink /J failed: " + error);
        }

        Assert.True(new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint));
    }

    [Fact]
    public void A_client_compiled_in_place_qualifies_while_its_compiled_files_are_unchanged()
    {
        // a bundler's client is compiled next to the generated sources for conformance, which records each compiled file:
        // generation and check leave those files alone, and the evidence qualifies only while they hold the bytes it recorded
        var configPath = WriteConfig(c => c["target"]!["moduleMode"] = "bundler");
        var output = Path.Combine(_root, "web", "generated");
        var (plan, bag) = Plan(configPath);
        Assert.True(OwnedOutput.Write(output, plan!.Output, previous: null, force: false, bag), string.Join("\n", bag.Items));
        var compiled = plan.Output.Files.Where(f => f.Path.EndsWith(".ts", StringComparison.Ordinal)).Select(f => f.Path[..^".ts".Length] + ".js")
            .ToDictionary(path => path, path => System.Text.Encoding.UTF8.GetBytes("// compiled " + path + "\n"));
        foreach (var (path, bytes) in compiled)
        {
            File.WriteAllBytes(Path.Combine(output, path), bytes);
        }

        var artifacts = compiled.Select(c => new Artifact { Target = ArtifactTarget.Node, Path = "web/generated/" + c.Key, Digest = Generator.Canonical.TisiliaHash.Sha256OfBytes(c.Value) }).ToList();
        var (evidence, _) = ConformanceTests.SyntheticEvidence(plan.Index, Generator.Closure.ContractClosure.Compute(plan.Index, ["users.get"]), clientArtifacts: artifacts);
        var evidencePath = Path.Combine(_root, "api", "tisilia.evidence.json");
        File.WriteAllText(evidencePath, evidence.ToJsonString(TisiliaJson.Options));
        Pipeline.Plan WithEvidence()
        {
            var evidenceBag = new DiagnosticBag { File = configPath };
            return Pipeline.BuildPlan(Pipeline.LoadConfig(configPath, evidenceBag)!, evidenceBag, [evidencePath], new HashSet<string> { "ci" })!;
        }

        CoverageEntry UsersGet() => WithEvidence().Output.Manifest.Coverage.Single(c => c.OperationId == "users.get");

        var qualified = WithEvidence();
        Assert.Equal(CoverageStatus.Qualified, qualified.Output.Manifest.Coverage.Single(c => c.OperationId == "users.get").Status);
        Assert.True(OwnedOutput.Write(output, qualified.Output, OwnedOutput.ReadManifest(output, bag), force: false, bag), string.Join("\n", bag.Items));
        Assert.Empty(OwnedOutput.Check(output, qualified.Output));
        Assert.All(compiled, c => Assert.Equal(c.Value, File.ReadAllBytes(Path.Combine(output, c.Key))));

        // a file compiled again to other bytes, or a missing one, is a client build the evidence did not observe
        var client = Path.Combine(output, "client.js");
        File.WriteAllText(client, "// compiled again\n");
        Assert.Equal([Generator.Conformance.EvidenceValidator.ReasonArtifactMismatch], UsersGet().ReasonCodes);
        File.WriteAllBytes(client, compiled["client.js"]);
        Assert.Equal(CoverageStatus.Qualified, UsersGet().Status);
        File.Delete(Path.Combine(output, "registry.js"));
        Assert.Equal([Generator.Conformance.EvidenceValidator.ReasonArtifactMismatch], UsersGet().ReasonCodes);
    }

    [Fact]
    public void Evidence_of_generated_TypeScript_qualifies_what_generation_writes_now()
    {
        var configPath = WriteConfig(c => c["target"]!["moduleMode"] = "bundler");
        var (plan, bag) = Plan(configPath);
        var output = Path.Combine(_root, "web", "generated");
        var evidence = TypeScriptEvidence(plan!, "users.get");

        // nothing is generated yet, as in a checkout that ignores the output: what is about to be written is what the run observed
        var (qualified, warnings) = WithEvidence(configPath, evidence);
        Assert.Equal(CoverageStatus.Qualified, UsersGet(qualified!).Status);
        Assert.Empty(warnings);
        Assert.True(OwnedOutput.Write(output, qualified!.Output, previous: null, force: false, bag), string.Join("\n", bag.Items));
        Assert.Empty(OwnedOutput.Check(output, WithEvidence(configPath, evidence).Plan!.Output));

        // the compiled file is what a bundler loads, and nothing observed it
        File.WriteAllText(Path.Combine(output, "client.js"), "");
        Assert.Equal([Generator.Conformance.EvidenceValidator.ReasonArtifactMismatch], UsersGet(WithEvidence(configPath, evidence).Plan!).ReasonCodes);
        File.Delete(Path.Combine(output, "client.js"));

        // a run on the output of an earlier generator, which is still on disk: this generation replaces what it observed
        const string earlier = "// generated before\n";
        File.WriteAllText(Path.Combine(output, "client.ts"), earlier);
        var ofEarlier = TypeScriptEvidence(plan!, "users.get", file => file.Path == "client.ts" ? Generator.Canonical.TisiliaHash.Sha256OfBytes(System.Text.Encoding.UTF8.GetBytes(earlier)) : file.Digest);
        var (replaced, refusal) = WithEvidence(configPath, ofEarlier);
        Assert.Equal([Generator.Conformance.EvidenceValidator.ReasonArtifactMismatch], UsersGet(replaced!).ReasonCodes);
        var warning = Assert.Single(refusal);
        Assert.Equal((TisiliaCodes.EvidenceInvalid, DiagnosticSeverity.Warning, ofEarlier), (warning.Code, warning.Severity, warning.File));
        Assert.Contains("not what this generate writes", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Evidence_of_every_operation_or_of_the_published_ones_keeps_a_qualified_only_output()
    {
        var (every, _) = Plan(WriteConfig());
        var published = WriteConfig(c => c["coveragePolicy"] = "qualified-only");

        // the first run is on a client with every operation, as nothing is qualified before it
        var first = TypeScriptEvidence(every!, "users.get");
        var (plan, warnings) = WithEvidence(published, first);
        Assert.Equal(["users.get"], plan!.Index.Operations.Keys);
        Assert.NotEqual(ClientOf(every), ClientOf(plan));
        Assert.DoesNotContain(warnings, d => d.Code == TisiliaCodes.EvidenceInvalid);

        // a later run is on the output there is, which has the published operations only
        var later = TypeScriptEvidence(plan, "users.get");
        Assert.Equal(ClientOf(plan), ClientOf(WithEvidence(published, later).Plan));

        // and with neither, nothing is qualified
        var (none, errors) = WithEvidence(published, TypeScriptEvidence(plan, "users.get", _ => "sha256:" + new string('0', 64)));
        Assert.Null(none);
        Assert.Contains(errors, d => d.Code == TisiliaCodes.CoverageNotQualified && d.Severity == DiagnosticSeverity.Error);
    }

    /// <summary>The evidence of a run that compiled the generated TypeScript of <paramref name="plan"/> itself.</summary>
    private string TypeScriptEvidence(Pipeline.Plan plan, string operationId, Func<Documents.GeneratedFile, string>? digest = null)
    {
        var artifacts = plan.Output.Manifest.Files.Select(f => new Artifact { Target = ArtifactTarget.Node, Path = "web/generated/" + f.Path, Digest = digest?.Invoke(f) ?? f.Digest }).ToList();
        var (evidence, _) = ConformanceTests.SyntheticEvidence(plan.Index, Generator.Closure.ContractClosure.Compute(plan.Index, [operationId]), clientArtifacts: artifacts);
        var path = Path.Combine(_root, "typescript-" + Guid.NewGuid().ToString("N") + ".evidence.json");
        File.WriteAllText(path, evidence.ToJsonString(TisiliaJson.Options));
        return path;
    }

    private static (Pipeline.Plan? Plan, IReadOnlyList<Diagnostic> Diagnostics) WithEvidence(string configPath, string evidencePath)
    {
        var bag = new DiagnosticBag { File = configPath };
        return (Pipeline.BuildPlan(Pipeline.LoadConfig(configPath, bag)!, bag, [evidencePath], new HashSet<string> { "ci" }), bag.Items);
    }

    private static CoverageEntry UsersGet(Pipeline.Plan plan) => plan.Output.Manifest.Coverage.Single(c => c.OperationId == "users.get");

    [Fact]
    public void Generation_warns_about_JavaScript_compiled_from_a_file_it_changed_or_removed()
    {
        // a bundler loads client.js before client.ts: JavaScript compiled from the previous output keeps the application on the
        // previous client while TypeScript checks it against the new one, and generation never touches a file it did not write
        var configPath = WriteConfig(c => c["target"]!["moduleMode"] = "bundler");
        var output = Path.Combine(_root, "web", "generated");
        var (plan, bag) = Plan(configPath);
        Assert.True(OwnedOutput.Write(output, plan!.Output, previous: null, force: false, bag), string.Join("\n", bag.Items));
        var sources = plan.Output.Files.Select(f => f.Path).Where(path => path.EndsWith(".ts", StringComparison.Ordinal)).ToList();
        foreach (var source in sources)
        {
            File.WriteAllText(Path.Combine(output, source[..^".ts".Length] + ".js"), "// compiled\n");
        }

        static string[] Named(Diagnostic warning) => warning.Message.Split(" w", 2)[0].Split(", ");

        // a file the previous generation owned and this one no longer writes, compiled as well: removing it leaves its .js
        const string extra = "// generated before\n";
        File.WriteAllText(Path.Combine(output, "extra.ts"), extra);
        File.WriteAllText(Path.Combine(output, "extra.js"), "// compiled\n");
        var manifestPath = Path.Combine(output, OutputPlan.ManifestFileName);
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!;
        manifest["files"]!.AsArray().Add(new JsonObject { ["path"] = "extra.ts", ["digest"] = Generator.Canonical.TisiliaHash.Sha256OfBytes(System.Text.Encoding.UTF8.GetBytes(extra)) });
        File.WriteAllText(manifestPath, manifest.ToJsonString(TisiliaJson.IndentedOptions) + "\n");
        var removing = new DiagnosticBag();
        Assert.True(OwnedOutput.Write(output, plan.Output, OwnedOutput.ReadManifest(output, removing), force: false, removing), string.Join("\n", removing.Items));
        var removed = Assert.Single(removing.Items, d => d.Code == TisiliaCodes.StaleCompiledOutput);
        Assert.Equal(DiagnosticSeverity.Warning, removed.Severity);
        Assert.Equal(["extra.js"], Named(removed));
        Assert.False(File.Exists(Path.Combine(output, "extra.ts")));
        Assert.True(File.Exists(Path.Combine(output, "extra.js")));

        // the same output again changes nothing and says nothing
        var unchanged = new DiagnosticBag();
        Assert.True(OwnedOutput.Write(output, plan.Output, OwnedOutput.ReadManifest(output, unchanged), force: false, unchanged));
        Assert.DoesNotContain(unchanged.Items, d => d.Code == TisiliaCodes.StaleCompiledOutput);

        // publishing only users.get rewrites the client: the compiled files of the sources it rewrote are named, and no others
        var (evidence, _) = ConformanceTests.SyntheticEvidence(plan.Index, Generator.Closure.ContractClosure.Compute(plan.Index, ["users.get"]));
        var evidencePath = Path.Combine(_root, "api", "tisilia.evidence.json");
        File.WriteAllText(evidencePath, evidence.ToJsonString(TisiliaJson.Options));
        var narrowedConfig = WriteConfig(c =>
        {
            c["target"]!["moduleMode"] = "bundler";
            c["coveragePolicy"] = "qualified-only";
        });
        var narrowedBag = new DiagnosticBag { File = narrowedConfig };
        var narrowed = Pipeline.BuildPlan(Pipeline.LoadConfig(narrowedConfig, narrowedBag)!, narrowedBag, [evidencePath], new HashSet<string> { "ci" })!;
        var rewritten = narrowed.Output.Files
            .Where(f => f.Path.EndsWith(".ts", StringComparison.Ordinal) && File.ReadAllText(Path.Combine(output, f.Path)) != f.Content)
            .Select(f => f.Path[..^".ts".Length] + ".js")
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Contains("client.js", rewritten);
        Assert.True(rewritten.Count < sources.Count);
        var written = new DiagnosticBag();
        Assert.True(OwnedOutput.Write(output, narrowed.Output, OwnedOutput.ReadManifest(output, written), force: false, written), string.Join("\n", written.Items));
        Assert.Equal(rewritten, Named(Assert.Single(written.Items, d => d.Code == TisiliaCodes.StaleCompiledOutput)));
        Assert.All(sources, source => Assert.Equal("// compiled\n", File.ReadAllText(Path.Combine(output, source[..^".ts".Length] + ".js"))));
    }

    // ------------------------------------------------------------------ line endings (Git for Windows checks text out with CRLF)

    [Fact]
    public void A_crlf_checkout_of_the_contract_and_the_output_is_up_to_date_and_regenerates_without_force()
    {
        var configPath = WriteConfig();
        var output = Path.Combine(_root, "web", "generated");
        var (plan, bag) = Plan(configPath);
        Assert.True(OwnedOutput.Write(output, plan!.Output, previous: null, force: false, bag), string.Join("\n", bag.Items));
        LineEndingsTests.CheckOutWithCrLf(ContractPath);
        foreach (var file in Directory.GetFiles(output, "*", SearchOption.AllDirectories))
        {
            LineEndingsTests.CheckOutWithCrLf(file);
        }

        (plan, bag) = Plan(configPath);
        Assert.Empty(OwnedOutput.Check(output, plan!.Output));
        var previous = OwnedOutput.ReadManifest(output, bag);
        Assert.NotNull(previous);
        // a file the previous generation owned and this one does not write is still removed from a CRLF checkout
        var stale = Path.Combine(output, "stale.ts");
        File.WriteAllText(stale, "export {};\r\n");
        previous = previous! with { Files = [.. previous.Files, new Documents.GeneratedFile { Path = "stale.ts", Digest = Generator.Canonical.TisiliaHash.Sha256OfBytes("export {};\n"u8) }] };
        var client = Path.Combine(output, "client.ts");
        var checkedOut = File.ReadAllBytes(client);
        Assert.True(OwnedOutput.Write(output, plan.Output, previous, force: false, bag), string.Join("\n", bag.Items));
        Assert.Empty(bag.Items);
        Assert.False(File.Exists(stale));
        // the same text is left as git wrote it: rewritten with LF, git (core.autocrlf=true) would list it as modified
        Assert.Equal(checkedOut, File.ReadAllBytes(client));

        // an edit is still an edit, whatever its line endings
        File.AppendAllText(client, "// edited\r\n");
        Assert.Equal(["client.ts"], OwnedOutput.Check(output, plan.Output));
        Assert.False(OwnedOutput.Write(output, plan.Output, OwnedOutput.ReadManifest(output, bag), force: false, bag));
        Assert.Contains(bag.Items, d => d.Message.Contains("'client.ts' was edited after generation", StringComparison.Ordinal));
    }

    [Fact]
    public void A_crlf_checkout_of_a_module_artifact_is_reported_as_line_endings()
    {
        LineEndingsTests.CheckOutWithCrLf(Path.Combine(_root, "api", "modules", "demo.money", "money.js"));
        var (plan, bag) = Plan(WriteConfig());
        Assert.Null(plan);
        var error = Assert.Single(bag.Items);
        Assert.Contains("does not match the contract", error.Message, StringComparison.Ordinal);
        Assert.Contains("it differs only in line endings: git checked it out with CRLF", error.Message, StringComparison.Ordinal);
        Assert.Contains("in " + Path.Combine(_root, "api", "modules", "demo.money"), error.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ init

    private int Init(params string[] arguments) => Commands.Init(new CommandLine(["init", "--config", ConfigPath, .. arguments]), json: true);

    [Fact]
    public void Init_writes_a_config_that_generates()
    {
        Assert.Equal(ExitCodes.Success, Init("--contract", ContractPath, "--output", Path.Combine(_root, "web", "src", "generated")));
        var config = JsonSerializer.Deserialize<ConfigDocument>(File.ReadAllText(ConfigPath), TisiliaJson.Options)!;
        Assert.Equal((SampleContracts.ApiId, "api/tisilia.contract.json", "web/src/generated", ModuleMode.Bundler), (config.ApiId, config.Contract, config.Output, config.Target.ModuleMode));
        Assert.Equal(Limits.Default, config.Limits);
        var (plan, bag) = Plan(ConfigPath);
        Assert.NotNull(plan);
        Assert.Empty(bag.Items);
    }

    [Fact]
    public void Init_stores_a_directory_given_with_a_trailing_separator_without_it()
    {
        // shell completion leaves "web/generated/": the config names the directory, and generates
        Assert.Equal(ExitCodes.Success, Init("--contract", ContractPath, "--output", Path.Combine(_root, "web", "generated") + Path.DirectorySeparatorChar));
        Assert.Equal("web/generated", JsonSerializer.Deserialize<ConfigDocument>(File.ReadAllText(ConfigPath), TisiliaJson.Options)!.Output);
        var (plan, bag) = Plan(ConfigPath);
        Assert.NotNull(plan);
        Assert.Empty(bag.Items);
    }

    [Fact]
    public void Init_replaces_a_config_only_when_forced()
    {
        File.WriteAllText(ConfigPath, "{}");
        Assert.Equal(ExitCodes.SafetyPolicyViolation, Init("--contract", ContractPath, "--output", Path.Combine(_root, "web")));
        Assert.Equal("{}", File.ReadAllText(ConfigPath));
        Assert.Equal(ExitCodes.Success, Init("--contract", ContractPath, "--output", Path.Combine(_root, "web"), "--module-mode", "nodenext", "--force"));
        Assert.Equal(ModuleMode.NodeNext, JsonSerializer.Deserialize<ConfigDocument>(File.ReadAllText(ConfigPath), TisiliaJson.Options)!.Target.ModuleMode);
    }

    [Theory]
    [InlineData("outside")]
    [InlineData("another-api-id")]
    [InlineData("unknown-api-id")]
    [InlineData("module-mode")]
    public void Init_refuses_a_config_generate_would_reject(string problem)
    {
        string[] arguments = problem switch
        {
            // config paths may not leave the config's directory (safePath has no "..")
            "outside" => ["--contract", ContractPath, "--output", Path.Combine(_root, "..", "elsewhere")],
            "another-api-id" => ["--contract", ContractPath, "--output", Path.Combine(_root, "web"), "--api-id", "other-api"],
            // nothing exported yet and no --api-id: the apiId is unknown
            "unknown-api-id" => ["--contract", Path.Combine(_root, "api", "none.json"), "--output", Path.Combine(_root, "web")],
            _ => ["--contract", ContractPath, "--output", Path.Combine(_root, "web"), "--module-mode", "esm"],
        };
        Assert.Equal(ExitCodes.ConfigOrSchema, Init(arguments));
        Assert.False(File.Exists(ConfigPath));
    }

    [Fact]
    public void Init_takes_the_api_id_of_a_contract_not_exported_yet_from_the_command_line()
    {
        Assert.Equal(ExitCodes.Success, Init("--contract", Path.Combine(_root, "api", "later.json"), "--output", Path.Combine(_root, "web"), "--api-id", "later-api"));
        Assert.Equal("later-api", JsonSerializer.Deserialize<ConfigDocument>(File.ReadAllText(ConfigPath), TisiliaJson.Options)!.ApiId);
    }
}
