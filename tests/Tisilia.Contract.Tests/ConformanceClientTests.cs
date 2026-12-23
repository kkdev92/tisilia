using System.Text.Json;
using System.Text.Json.Nodes;
using Tisilia.Documents;
using Tisilia.Generator;
using Tisilia.Generator.Canonical;
using Tisilia.Generator.Conformance;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Ownership;
using Tisilia.Generator.Validation;
using Tisilia.Tool;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>The client a conformance run executes: generated TypeScript compiled for the run, or a client compiled before.</summary>
public sealed class ConformanceClientTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tisilia-client-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _links = [];

    public ConformanceClientTests()
    {
        var fixtures = Path.Combine(FixtureTests.RepoRoot(), "tests", "fixtures");
        Directory.CreateDirectory(Path.Combine(_root, "api"));
        File.Copy(Path.Combine(fixtures, "minimal-api.contract.json"), Path.Combine(_root, "api", "tisilia.contract.json"));
        foreach (var file in Directory.GetFiles(Path.Combine(fixtures, "modules"), "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(_root, "api", "modules", Path.GetRelativePath(Path.Combine(fixtures, "modules"), file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    public void Dispose()
    {
        // each link by itself first: it leads into the repository
        foreach (var link in _links)
        {
            Directory.Delete(link);
        }

        Directory.Delete(_root, recursive: true);
    }

    private (Pipeline.LoadedConfig Config, Pipeline.Plan Plan) Generate(string output = "web/generated")
    {
        var path = Path.Combine(_root, "tisilia.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new ConfigDocument
        {
            Format = TisiliaJson.Formats.Config,
            Version = TisiliaJson.DraftVersion,
            ApiId = SampleContracts.ApiId,
            Contract = "api/tisilia.contract.json",
            Output = output,
            Target = new ConfigTarget { TypescriptMinimumMajor = 6, EcmaScript = "ES2022", ModuleMode = ModuleMode.Bundler },
            Selection = "explicit",
            CoveragePolicy = CoveragePolicy.Development,
            Modules = [],
            PortableProjects = [],
            Limits = Limits.Default,
            Nuxt = new NuxtConfig { Enabled = false, Hydration = "browser-safe-only", SharedCache = false },
        }, TisiliaJson.Options));
        var bag = new DiagnosticBag();
        var config = Pipeline.LoadConfig(path, bag)!;
        var plan = Pipeline.BuildPlan(config, bag);
        Assert.True(plan is not null && OwnedOutput.Write(config.OutputRoot, plan.Output, previous: null, force: false, bag), string.Join("\n", bag.Items));
        return (config, plan);
    }

    private static (ConformanceClient? Client, IReadOnlyList<Diagnostic> Errors) Find(Pipeline.LoadedConfig config, Pipeline.Plan plan, string? folder = null)
    {
        var bag = new DiagnosticBag();
        var client = ConformanceClient.Find(folder, config, plan.Contract.Document.SemanticHash, bag);
        Assert.Equal(client is null, bag.HasErrors);
        return (client, bag.Items);
    }

    /// <summary>A package of the repository in the project the client is generated into, as npm links a workspace.</summary>
    private void Install(string name, params string[] source)
    {
        var link = Path.Combine([_root, "node_modules", .. name.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        PipelineTests.LinkDirectory(link, Path.Combine([FixtureTests.RepoRoot(), .. source]));
        _links.Add(link);
    }

    private string Scratch()
    {
        var folder = Path.Combine(_root, "scratch");
        Directory.CreateDirectory(folder);
        return folder;
    }

    [Theory]
    [InlineData("web/generated")]
    [InlineData("api")] // the codec modules lie in the output as well, and are not among the files the run compiles
    public async Task Generated_TypeScript_is_compiled_elsewhere_and_runs_as_if_it_lay_in_the_output(string output)
    {
        var (config, plan) = Generate(output);
        Install("typescript", "node_modules", "typescript");
        Install("@kkdev92/tisilia-runtime", "src", "frontend", "runtime");
        var before = Directory.GetFiles(config.OutputRoot, "*", SearchOption.AllDirectories);
        var (client, _) = Find(config, plan);
        Assert.Equal(plan.Output.Manifest.Files.Select(f => (output + "/" + f.Path, f.Digest)), client!.Files.Select(f => (f.Path, f.Digest)));

        var log = new StringWriter();
        var scratch = Scratch();
        var (typescript, exitCode) = await client.CompileAsync(scratch, 6, new DiagnosticBag(), log);
        Assert.True(exitCode == ExitCodes.Success, log.ToString());
        Assert.Equal(JsonNode.Parse(File.ReadAllText(Path.Combine(FixtureTests.RepoRoot(), "node_modules", "typescript", "package.json")))!["version"]!.GetValue<string>(), typescript);

        var environment = Path.Combine(scratch, "node.env.json");
        await using (var runner = RunnerClient.Start(client.Launch(scratch, config.ContractPath, environment), RunnerProtocol.NewSessionId(), Limits.Default.MaxBodyBytes, log))
        {
            await runner.WaitForEnvironmentAsync(environment, TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            async Task<RunnerMessage> Validate(string currency) => await runner.SendAsync(RunnerAction.ValidateDomain, "demo.Money.codec", "sample-api.profile.minimal", [],
                [DomainAst.Object(("amount", DomainAst.Number("1.50")), ("currency", DomainAst.String(currency)))], TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            // the rule of a paired module, which only the installed file has
            Assert.True(await Validate("JPY") is RunnerSuccess { Outputs: [JsonBooleanValue { Value: true }] }, log.ToString());
            Assert.False(await Validate("USD") is RunnerSuccess { Outputs: [JsonBooleanValue { Value: true }] });
        }

        Assert.Equal(before, Directory.GetFiles(config.OutputRoot, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Only_what_generate_writes_for_the_contract_is_compiled()
    {
        var (config, plan) = Generate();
        var file = Path.Combine(config.OutputRoot, "client.ts");
        var manifestPath = Path.Combine(config.OutputRoot, OutputPlan.ManifestFileName);
        var (generated, manifest) = (File.ReadAllText(file), File.ReadAllText(manifestPath));
        Assert.NotNull(Find(config, plan).Client);

        // a CRLF checkout is what generate wrote, and the evidence names the same digests in both
        LineEndingsTests.CheckOutWithCrLf(file);
        Assert.Equal(plan.Output.Manifest.Files.Select(f => f.Digest), Find(config, plan).Client!.Files.Select(f => f.Digest));

        File.WriteAllText(file, generated + "// mine\n");
        var edited = Assert.Single(Find(config, plan).Errors);
        Assert.Equal((TisiliaCodes.OwnershipConflict, "SV48"), (edited.Code, edited.Rule));
        Assert.EndsWith(": client.ts (edited)", edited.Message, StringComparison.Ordinal);
        File.Delete(file);
        Assert.EndsWith(": client.ts (missing)", Assert.Single(Find(config, plan).Errors).Message, StringComparison.Ordinal);
        File.WriteAllText(file, generated);

        // a bundler loads client.js, whatever it holds, before client.ts
        File.WriteAllText(Path.Combine(config.OutputRoot, "client.js"), "");
        var compiled = Assert.Single(Find(config, plan).Errors);
        Assert.Equal(TisiliaCodes.StaleCompiledOutput, compiled.Code);
        Assert.Contains(": client.js.", compiled.Message, StringComparison.Ordinal);
        File.Delete(Path.Combine(config.OutputRoot, "client.js"));

        // generated from another contract, or by another version: generate would write other files
        foreach (var (member, value) in new[] { ("semanticHash", "sha256:" + new string('0', 64)), ("generatorVersion", "0.0.1") })
        {
            var other = JsonNode.Parse(manifest)!;
            other[member] = value;
            File.WriteAllText(manifestPath, other.ToJsonString());
            var stale = Assert.Single(Find(config, plan).Errors);
            Assert.Contains(value, stale.Message, StringComparison.Ordinal);
            Assert.Equal("run generate first", stale.Fix);
        }

        File.Delete(manifestPath);
        Assert.Equal("run generate first", Assert.Single(Find(config, plan).Errors).Fix);
    }

    [Fact]
    public void A_client_that_was_compiled_is_executed_as_it_lies_there()
    {
        var (config, plan) = Generate();
        var elsewhere = Path.Combine(_root, "dist");
        Assert.Contains("--client", Assert.Single(Find(config, plan, elsewhere).Errors).Fix, StringComparison.Ordinal);
        foreach (var folder in new[] { elsewhere, config.OutputRoot })
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "index.js"), "index");
            File.WriteAllText(Path.Combine(folder, "registry.js"), "registry");
        }

        var (inPlace, _) = Find(config, plan);
        Assert.Null(inPlace!.Sources);
        Assert.Equal([("web/generated/index.js", TisiliaHash.Sha256OfBytes("index"u8)), ("web/generated/registry.js", TisiliaHash.Sha256OfBytes("registry"u8))], inPlace.Files.Select(f => (f.Path, f.Digest)));
        Assert.Equal(["dist/index.js", "dist/registry.js"], Find(config, plan, elsewhere).Client!.Files.Select(f => f.Path));
    }

    [Fact]
    public async Task The_project_has_to_have_a_TypeScript_that_compiles_the_client()
    {
        var (config, plan) = Generate();
        var client = Find(config, plan).Client!;
        async Task<(int ExitCode, IReadOnlyList<Diagnostic> Errors, string Log)> CompileAsync()
        {
            var (bag, log) = (new DiagnosticBag(), new StringWriter());
            var (typescript, exitCode) = await client.CompileAsync(Scratch(), 6, bag, log);
            Assert.Null(typescript);
            return (exitCode, bag.Items, log.ToString());
        }

        var none = await CompileAsync();
        Assert.Equal(ExitCodes.ConfigOrSchema, none.ExitCode);
        Assert.Contains("install typescript", Assert.Single(none.Errors).Fix, StringComparison.Ordinal);

        var package = Path.Combine(_root, "node_modules", "typescript");
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "package.json"), """{"name":"typescript","version":"5.9.3","bin":{"tsc":"./tsc.js"}}""");
        var old = await CompileAsync();
        Assert.Equal(ExitCodes.ConfigOrSchema, old.ExitCode);
        Assert.Contains("TypeScript 5.9.3", Assert.Single(old.Errors).Message, StringComparison.Ordinal);

        File.WriteAllText(Path.Combine(package, "package.json"), """{"name":"typescript","version":"7.9.9","bin":{"tsc":"./tsc.js"}}""");
        File.WriteAllText(Path.Combine(package, "tsc.js"), "console.log('client.ts(1,1): error TS1005'); process.exitCode = 2;");
        var failed = await CompileAsync();
        Assert.Equal(ExitCodes.ExternalProcessFailed, failed.ExitCode);
        Assert.Empty(failed.Errors);
        Assert.Contains("client.ts(1,1): error TS1005", failed.Log, StringComparison.Ordinal);
        Assert.Contains("TypeScript 7.9.9", failed.Log, StringComparison.Ordinal);
    }
}
