using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tisilia.Contract;
using Tisilia.Documents;
using Tisilia.Generator;
using Tisilia.Generator.Canonical;
using Tisilia.Generator.Closure;
using Tisilia.Generator.Conformance;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Validation;

namespace Tisilia.Tool;

public static partial class Commands
{
    /// <summary>
    /// <c>conformance --config file --project dir [--configuration c] [--client dir] --allow-execute-adapters [--output evidence.json]</c>:
    /// builds and starts the application in runner mode and the generated client in the Node runner, executes the
    /// standard suite and writes a <c>tisilia.conformance-evidence</c> record. Generated TypeScript that is not compiled is compiled
    /// for the run, and the output gets no JavaScript.
    /// Exit 5 when an operation of the run is not shown to conform, 6 when the client does not compile or a runner could not be started,
    /// 7 without the explicit permission.
    /// </summary>
    public static async Task<int> ConformanceAsync(CommandLine cli, bool json)
    {
        cli.Accept("conformance", "config", "project", "allow-execute-adapters", "client", "output", "report", "suite-output", "issuer", "seed", "cases", "operation", "configuration", "environment", "no-build");
        var configPath = cli.Require("config");
        // the folder of the application or its project file, as export takes it
        var project = Path.GetFullPath(cli.Require("project"));
        if (!Path.Exists(project))
        {
            throw new UsageException($"--project '{cli.Require("project")}' does not exist");
        }

        var projectDirectory = Directory.Exists(project) ? project : Path.GetDirectoryName(project)!;
        // as export has it: the evidence names the assemblies the contract names, which are those of the configuration it was exported from
        var configuration = cli.Option("configuration") ?? "Debug";
        var seed = cli.WholeNumber("seed", 1UL);
        var cases = Math.Max(2, cli.WholeNumber("cases", 12));
        if (!cli.Flag("allow-execute-adapters"))
        {
            Console.Error.WriteLine("conformance starts the application in runner mode and executes the generated client's codec modules; pass --allow-execute-adapters explicitly");
            return ExitCodes.SafetyPolicyViolation;
        }

        var bag = new DiagnosticBag { File = configPath };
        var config = Pipeline.LoadConfig(configPath, bag);
        if (config is null)
        {
            Output.Report(bag, json, null);
            return ExitCodes.ConfigOrSchema;
        }

        var loaded = ContractLoader.LoadFile(config.ContractPath, bag);
        var index = loaded is null ? null : SemanticValidator.Validate(loaded, bag);
        if (index is null)
        {
            Output.Report(bag, json, null);
            return loaded is null ? ExitCodes.ConfigOrSchema : ExitCodes.SemanticOrUnsupported;
        }

        var operationIds = (cli.Option("operation") ?? string.Join(",", index.Operations.Keys)).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var unknown = operationIds.Where(id => !index.Operations.ContainsKey(id)).ToList();
        if (unknown.Count > 0)
        {
            bag.Error(TisiliaCodes.UnresolvedReference, "SV03", "/operations", "unknown operation id(s): " + string.Join(", ", unknown));
            Output.Report(bag, json, null);
            return ExitCodes.SemanticOrUnsupported;
        }

        var closure = ContractClosure.Compute(index, operationIds);
        var contractDir = Path.GetDirectoryName(config.ContractPath)!;
        var moduleArtifacts = closure.DeclaredModuleArtifacts();
        foreach (var artifact in moduleArtifacts)
        {
            // the path of an assembly names one build of the application, such as bin/Release
            const string SameConfiguration = "the --configuration this path belongs to (Debug by default)";
            var assembly = artifact.Artifact.Target == ArtifactTarget.Dotnet;
            var full = Path.GetFullPath(Path.Combine(contractDir, artifact.Artifact.Path.Replace('/', Path.DirectorySeparatorChar)));
            if (!File.Exists(full))
            {
                bag.Error(TisiliaCodes.ModuleArtifact, "SV44", "/modules", $"module '{artifact.ModuleId}': artifact '{artifact.Artifact.Path}' is not installed at {full}", [artifact.ModuleId],
                    assembly ? "build the application, and give export and conformance " + SameConfiguration : null);
                continue;
            }

            var bytes = File.ReadAllBytes(full);
            var actual = TisiliaHash.Sha256OfBytes(bytes);
            if (actual != artifact.Artifact.Digest)
            {
                bag.Error(TisiliaCodes.ModuleArtifact, "SV44", "/modules", $"module '{artifact.ModuleId}': artifact '{artifact.Artifact.Path}' digest {actual} does not match the contract ({artifact.Artifact.Digest}); " + (LineEndings.ArtifactHint(bytes, artifact.Artifact.Digest, full) ?? "re-run export after rebuilding" + (assembly ? ", with " + SameConfiguration : "")), [artifact.ModuleId]);
            }
        }

        var client = ConformanceClient.Find(cli.Option("client"), config, index.Document.SemanticHash, bag);
        if (client is null || bag.HasErrors)
        {
            Output.Report(bag, json, null);
            return ExitCodes.SemanticOrUnsupported;
        }

        var log = Console.Error;
        var timeout = TimeSpan.FromMilliseconds(config.Config.Limits.TimeoutMs);
        var suiteOptions = new SuiteOptions { Seed = seed, CasesPerCodec = cases, KeyCasesPerCodec = Math.Max(1, cases / 2) };

        // 1. the client, then the application (dotnet run would mix MSBuild output into the protocol stream)
        using var scratch = new ScratchFolder("tisilia-conformance-");
        string? typescript = null;
        if (client.Sources is not null)
        {
            (typescript, var exitCode) = await client.CompileAsync(scratch.Path, config.Config.Target.TypescriptMinimumMajor, bag, log).ConfigureAwait(false);
            if (typescript is null)
            {
                if (bag.HasErrors)
                {
                    Output.Report(bag, json, null);
                }

                return exitCode;
            }
        }

        if (!cli.Flag("no-build"))
        {
            var build = await RunProcessAsync("dotnet", ["build", project, "--configuration", configuration, "-nologo", "-v", "q"], projectDirectory, log).ConfigureAwait(false);
            if (build != 0)
            {
                log.WriteLine($"dotnet build failed with exit code {build}");
                return ExitCodes.ExternalProcessFailed;
            }
        }

        var (targetPath, unresolved) = await FindApplicationAsync(project, configuration, projectDirectory).ConfigureAwait(false);
        if (targetPath is null)
        {
            log.WriteLine(unresolved);
            return ExitCodes.ExternalProcessFailed;
        }

        // 2. start both runners with a fresh session
        var sessionId = RunnerProtocol.NewSessionId();
        var dotnetEnvPath = Path.Combine(scratch.Path, "dotnet.env.json");
        var nodeEnvPath = Path.Combine(scratch.Path, "node.env.json");
        var maxRecordBytes = config.Config.Limits.MaxBodyBytes;
        var dotnetLaunch = new RunnerLaunch("dotnet", "dotnet", [targetPath], projectDirectory, new Dictionary<string, string>
        {
            [RunnerProtocol.ModeVariable] = "1",
            [RunnerProtocol.EnvironmentFileVariable] = dotnetEnvPath,
            ["ASPNETCORE_ENVIRONMENT"] = cli.Option("environment") ?? "Development",
            ["ASPNETCORE_URLS"] = "http://127.0.0.1:0",
            ["DOTNET_CLI_UI_LANGUAGE"] = "en",
        });
        var nodeLaunch = client.Launch(scratch.Path, config.ContractPath, nodeEnvPath);

        log.WriteLine($"tisilia conformance: session {sessionId}, {closure.OperationIds.Count()} operation(s), seed {seed}");
        RunnerClient? dotnet = null;
        RunnerClient? node = null;
        try
        {
            try
            {
                dotnet = RunnerClient.Start(dotnetLaunch, sessionId, maxRecordBytes, log);
                node = RunnerClient.Start(nodeLaunch, sessionId, maxRecordBytes, log);
            }
            catch (Exception e) when (e is RunnerProtocolException or System.ComponentModel.Win32Exception)
            {
                log.WriteLine("failed to start a runner: " + e.Message);
                return ExitCodes.ExternalProcessFailed;
            }

            JsonObject dotnetEnv;
            JsonObject nodeEnv;
            try
            {
                dotnetEnv = await dotnet.WaitForEnvironmentAsync(dotnetEnvPath, TimeSpan.FromSeconds(120), CancellationToken.None).ConfigureAwait(false);
                nodeEnv = await node.WaitForEnvironmentAsync(nodeEnvPath, TimeSpan.FromSeconds(60), CancellationToken.None).ConfigureAwait(false);
            }
            catch (RunnerProtocolException e)
            {
                log.WriteLine(e.Message);
                return ExitCodes.ExternalProcessFailed;
            }

            if (dotnetEnv["semanticHash"]?.GetValue<string>() is { } exportedHash && exportedHash != index.Document.SemanticHash)
            {
                bag.Error(TisiliaCodes.HashMismatch, "SV43", "/semanticHash", $"the application exports semanticHash {exportedHash} but the contract file has {index.Document.SemanticHash}; re-run export so that the suite tests the contract the client was generated from");
                Output.Report(bag, json, null);
                return ExitCodes.SemanticOrUnsupported;
            }

            CheckRunningModules(closure, dotnetEnv["moduleArtifacts"], bag);
            if (bag.HasErrors)
            {
                Output.Report(bag, json, null);
                return ExitCodes.SemanticOrUnsupported;
            }

            var matrix = BuildMatrix(dotnetEnv, nodeEnv, typescript, bag);
            if (matrix is null)
            {
                Output.Report(bag, json, null);
                return ExitCodes.ConfigOrSchema;
            }

            var context = ReadNameValues(dotnetEnv["context"]).Concat(ReadNameValues(nodeEnv["context"])).ToList();
            // datetime-local-wire is certified under the .NET runner's fixed zone: the suite computes those
            // expectations for the zone the runner reported, and the evidence context records it as dotnet.timeZone
            var dotnetZone = context.FirstOrDefault(e => e.Name == "dotnet.timeZone")?.Value;
            if (dotnetZone is null)
            {
                bag.Error(TisiliaCodes.ConfigInvalid, "SV45", "", "the .NET runner did not report its time zone (dotnet.timeZone); datetime-local-wire cannot be certified without the fixed context");
                Output.Report(bag, json, null);
                return ExitCodes.ConfigOrSchema;
            }

            try
            {
                SuiteBuilder.ResolveTimeZone(dotnetZone);
            }
            catch (ArgumentException e)
            {
                bag.Error(TisiliaCodes.ConfigInvalid, "SV45", "", e.Message);
                Output.Report(bag, json, null);
                return ExitCodes.ConfigOrSchema;
            }

            suiteOptions = suiteOptions with { TimeZoneId = dotnetZone };
            log.WriteLine($"tisilia conformance: datetime-local-wire expectations computed for the runner's zone '{dotnetZone}'");
            var applicationArtifacts = ReadArtifacts(dotnetEnv["applicationArtifacts"]).Concat(client.Files).ToList();
            var runnerDigest = TisiliaHash.Sha256OfBytes(Jcs.Serialize(new JsonObject
            {
                ["dotnet"] = dotnetEnv["runnerDigest"]?.GetValue<string>() ?? "",
                ["node"] = nodeEnv["runnerDigest"]?.GetValue<string>() ?? "",
            }));

            // 3. the suite: candidates from the closure, without those the domain rules of the module codecs or the types of the server do not have
            var executor = new ConformanceExecutor(dotnet, node, index, timeout, log);
            var candidate = SuiteBuilder.Build(index, closure, suiteOptions);
            var suite = await executor.FilterAsync(candidate, CancellationToken.None).ConfigureAwait(false);
            var leftOut = suite.LeftOut ?? [];
            var refused = leftOut.Sum(entry => entry.Cases);
            log.WriteLine($"tisilia conformance: {suite.Cases.Count} cases ({candidate.Cases.Count - suite.Cases.Count - refused} candidates outside the module domain rules, {refused} that the server's types leave out), {suite.RequiredTests.Count} required categories, {suite.NotApplicable.Count} round trip(s) not claimed (G1)");
            foreach (var entry in suite.NotApplicable)
            {
                log.WriteLine($"  not applicable: {entry.CodecId} / {entry.EquivalenceId} ({entry.Reason})");
            }

            foreach (var entry in leftOut)
            {
                log.WriteLine($"  left out: {entry.CodecId}, {entry.Cases} case(s) ({entry.Reason})");
            }

            if (cli.Option("suite-output") is { } suiteOutput)
            {
                File.WriteAllText(suiteOutput, JsonSerializer.Serialize(suite, TisiliaJson.IndentedOptions) + "\n");
            }

            // 4. execute
            var results = await executor.ExecuteAllAsync(suite, CancellationToken.None).ConfigureAwait(false);

            // 5. evidence
            var built = EvidenceBuilder.Build(index, closure, suite, results, new EvidenceInputs
            {
                IssuerId = cli.Option("issuer") ?? "local",
                Matrix = matrix,
                Context = context,
                ModuleArtifacts = moduleArtifacts,
                ApplicationArtifacts = applicationArtifacts,
                Limits = config.Config.Limits,
                RunnerDigest = runnerDigest,
                IssuedAt = DateTimeOffset.UtcNow,
            }, bag);
            if (built is null)
            {
                Output.Report(bag, json, null);
                return ExitCodes.ConformanceFailed;
            }

            var output = Path.GetFullPath(cli.Option("output") ?? Path.Combine(config.ConfigDirectory, "tisilia.evidence.json"));
            File.WriteAllText(output, built.Node.ToJsonString(TisiliaJson.IndentedOptions) + "\n");
            if (cli.Option("report") is { } reportPath)
            {
                var report = new
                {
                    evidenceId = built.Evidence.Id,
                    verdict = built.Evidence.Verdict.ToString().ToLowerInvariant(),
                    counts = built.Evidence.Counts,
                    suite = new { suite.Id, suite.Version, Digest = built.Evidence.Suite.Digest, suite.Seed, cases = suite.Cases.Count, notApplicable = suite.NotApplicable, leftOut },
                    results = results.Select(r => new { r.Id, r.Category, status = r.Status.ToString().ToLowerInvariant(), r.Message }),
                };
                File.WriteAllText(reportPath, JsonSerializer.Serialize(report, TisiliaJson.IndentedOptions) + "\n");
            }

            // 6. whether it qualifies the client: the verdict is about the files as the run read them, and generate looks at them again
            SuiteFailures.Report(index, suite, results, bag);
            var refusals = new DiagnosticBag();
            var accepted = EvidenceValidator.Check(output, index, new HashSet<string>(StringComparer.Ordinal) { built.Evidence.IssuerId }, refusals, config.ConfigDirectory, config.OutputRoot);
            if (built.Evidence.Verdict == Verdict.Passed)
            {
                // a client named with --client can be another one than generate looks at: of that one the verdict is all there is
                bag.AddRange(cli.Option("client") is null ? refusals.Items.Select(refusal => refusal with { Severity = DiagnosticSeverity.Error }) : refusals.Items);
            }

            var coverage = EvidenceValidator.Coverage(index, [accepted]).Where(entry => suite.OperationIds.Contains(entry.OperationId, StringComparer.Ordinal)).ToList();
            var counts = built.Evidence.Counts;
            var summary = new
            {
                evidence = output,
                evidenceId = built.Evidence.Id,
                verdict = built.Evidence.Verdict.ToString().ToLowerInvariant(),
                passed = counts.Passed,
                failed = counts.Failed,
                skipped = counts.Skipped,
                requiredTests = suite.RequiredTests.Count,
                closureDigest = built.Evidence.ClosureDigest,
                client = new { folder = client.Directory, executed = client.Sources is null ? "compiled" : "typescript", typescript = matrix.Typescript },
                operations = coverage,
                failures = results.Where(r => r.Status != CaseStatus.Passed).Take(25).Select(r => r.Id + ": " + r.Message),
            };
            Output.Report(bag, json, summary, ConformanceText(built.Evidence, output, client, typescript, coverage));
            return bag.HasErrors ? ExitCodes.ConformanceFailed : ExitCodes.Success;
        }
        finally
        {
            if (node is not null)
            {
                await node.DisposeAsync().ConfigureAwait(false);
            }

            if (dotnet is not null)
            {
                await dotnet.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>The result for people: what agrees, what was executed, and what a run never observes. What failed is in the diagnostics.</summary>
    private static string ConformanceText(ConformanceEvidence evidence, string path, ConformanceClient client, string? typescript, IReadOnlyList<CoverageEntry> coverage)
    {
        var withoutCodec = coverage.Where(entry => entry.ReasonCodes.Contains("codec-not-applicable", StringComparer.Ordinal)).Select(entry => entry.OperationId).ToList();
        string[] lines =
        [
            evidence.Verdict == Verdict.Passed
                ? $"the codecs of {coverage.Count - withoutCodec.Count} operation(s) agree with the server: {evidence.Counts.Passed} case(s) passed"
                : $"the codecs do not agree with the server: {evidence.Counts.Failed} of {evidence.Counts.Passed + evidence.Counts.Failed} case(s) failed (--report <file> writes every case)",
            .. withoutCodec.Count == 0 ? [] : new[] { "without a codec, so with nothing to observe here: " + string.Join(", ", withoutCodec) },
            "not observed: HTTP (routes, parameter binding, binary transport, authentication, CORS)",
            client.Sources is null ? $"executed: the compiled client in {client.Directory}" : $"executed: the generated TypeScript in {client.Directory}, compiled for this run by TypeScript {typescript}",
            "evidence: " + path,
        ];
        return string.Join(Environment.NewLine, lines);
    }

    /// <param name="compiledBy">The TypeScript that compiled the client in this run; otherwise the one the runner finds is taken for it.</param>
    private static RuntimeMatrix? BuildMatrix(JsonObject dotnetEnv, JsonObject nodeEnv, string? compiledBy, DiagnosticBag bag)
    {
        var d = dotnetEnv["matrix"] as JsonObject;
        var n = nodeEnv["matrix"] as JsonObject;
        string? Get(JsonObject? o, string name) => o?[name]?.GetValue<string>();
        var typescript = compiledBy ?? Get(n, "typescript");
        if (typescript is null)
        {
            bag.Error(TisiliaCodes.ConfigInvalid, "SV39", "/target", "the Node runner could not resolve the TypeScript version (typescript must be installed next to the generated client); the evidence matrix requires it");
            return null;
        }

        var dotnet = Get(d, "dotnet");
        var aspnetcore = Get(d, "aspnetcore");
        var stj = Get(d, "stj");
        var os = Get(d, "os");
        var arch = Get(d, "architecture");
        if (dotnet is null || aspnetcore is null || stj is null || os is null || arch is null)
        {
            bag.Error(TisiliaCodes.ConfigInvalid, "SV45", "", "the .NET runner did not report its full runtime matrix");
            return null;
        }

        return new RuntimeMatrix
        {
            Dotnet = dotnet,
            Aspnetcore = aspnetcore,
            Stj = stj,
            Typescript = typescript,
            Node = Get(n, "node"),
            Os = os,
            Architecture = arch,
        };
    }

    private static IEnumerable<NameValue> ReadNameValues(JsonNode? node)
    {
        if (node is not JsonArray array)
        {
            yield break;
        }

        foreach (var item in array.OfType<JsonObject>())
        {
            var name = item["name"]?.GetValue<string>();
            var value = item["value"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(name) && value is not null)
            {
                yield return new NameValue { Name = name, Value = value };
            }
        }
    }

    private static IEnumerable<Artifact> ReadArtifacts(JsonNode? node)
        => (node as JsonArray ?? []).OfType<JsonObject>().Select(ReadArtifact).OfType<Artifact>();

    /// <summary>
    /// The contract's hash leaves out the files of the modules, and the evidence names the ones the contract declares: the application
    /// has to run these. That they lie at their paths, as checked before the runners start, is not enough: the build in between can have
    /// replaced them.
    /// </summary>
    /// <param name="reported">The <c>moduleArtifacts</c> of the application's environment report.</param>
    internal static void CheckRunningModules(ContractClosure closure, JsonNode? reported, DiagnosticBag bag)
    {
        var declaredFiles = closure.DeclaredModuleArtifacts();
        var runningFiles = ReadModuleArtifacts(reported).ToList();
        foreach (var moduleId in closure.ModulesWithOtherFiles(runningFiles))
        {
            var declared = Files(declaredFiles, moduleId);
            var running = Files(runningFiles, moduleId);
            bag.Error(TisiliaCodes.ModuleArtifact, "SV44", "/modules", $"module '{moduleId}': the application runs {Named(running.Except(declared))} where the contract declares {Named(declared.Except(running))}", [moduleId],
                "give conformance the --configuration the contract was exported from (Debug by default), or re-run export after rebuilding, so that the evidence names the code the suite runs");
        }

        // a module's files, each told by its target and digest, the way ModulesWithOtherFiles compares them
        static List<string> Files(IEnumerable<IdentifiedArtifact> files, string moduleId)
            => files.Where(f => f.ModuleId == moduleId).Select(f => $"{f.Artifact.Target.ToString().ToLowerInvariant()} {f.Artifact.Digest}").ToList();

        static string Named(IEnumerable<string> files) => string.Join(", ", files) is { Length: > 0 } text ? text : "no file";
    }

    private static IEnumerable<IdentifiedArtifact> ReadModuleArtifacts(JsonNode? node)
    {
        foreach (var item in (node as JsonArray ?? []).OfType<JsonObject>())
        {
            if (item["moduleId"]?.GetValue<string>() is { } moduleId && ReadArtifact(item) is { } artifact)
            {
                yield return new IdentifiedArtifact { ModuleId = moduleId, Artifact = artifact };
            }
        }
    }

    private static Artifact? ReadArtifact(JsonObject item)
    {
        var target = item["target"]?.GetValue<string>();
        var path = item["path"]?.GetValue<string>();
        var digest = item["digest"]?.GetValue<string>();
        return target is not null && path is not null && digest is not null && Enum.TryParse<ArtifactTarget>(target, ignoreCase: true, out var t)
            ? new Artifact { Target = t, Path = path, Digest = digest }
            : null;
    }

    /// <summary>
    /// The assembly of the application in a configuration, or why there is none. A project that names its framework in TargetFrameworks has a TargetPath for that framework
    /// only: with one there, the framework is chosen as <c>dotnet run</c> does, and with it export; which of several to run, neither says.
    /// </summary>
    private static async Task<(string? Path, string Problem)> FindApplicationAsync(string project, string configuration, string workingDirectory)
    {
        string? framework = null;
        while (true)
        {
            var (exit, output, error) = await CaptureProcessAsync("dotnet",
                ["msbuild", project, "-getProperty:TargetPath,TargetFrameworks", "-property:Configuration=" + configuration, .. framework is null ? [] : new[] { "-property:TargetFramework=" + framework }, "-nologo"], workingDirectory).ConfigureAwait(false);
            if (exit != 0)
            {
                return (null, $"could not resolve the application's TargetPath (exit {exit}): {output}{error}");
            }

            // of several properties msbuild answers with JSON
            var properties = JsonNode.Parse(output)!["Properties"]!;
            var path = properties["TargetPath"]!.GetValue<string>();
            var frameworks = properties["TargetFrameworks"]!.GetValue<string>().Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (path.Length == 0 && framework is null && frameworks.Length == 1)
            {
                framework = frameworks[0];
                continue;
            }

            return File.Exists(path) ? (path, "")
                : (null, path.Length > 0 ? $"the application is not built in configuration '{configuration}': there is no {path}"
                    : frameworks.Length > 1 ? $"the project has several target frameworks ({string.Join(", ", frameworks)}): conformance starts one application, as export does, and takes a project with one"
                    : "could not resolve the application's TargetPath: the project has none");
        }
    }

    private static async Task<int> RunProcessAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory, TextWriter log)
    {
        var psi = new ProcessStartInfo(fileName) { UseShellExecute = false, WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = ChildOutput.Bytes, StandardErrorEncoding = ChildOutput.Bytes };
        // reused MSBuild nodes would inherit the redirected pipes and keep ReadToEnd waiting until their idle timeout
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        foreach (var a in arguments)
        {
            psi.ArgumentList.Add(a);
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("failed to start " + fileName);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        var text = ChildOutput.Text(await stdout.ConfigureAwait(false)) + ChildOutput.Text(await stderr.ConfigureAwait(false));
        if (text.Trim().Length > 0)
        {
            log.WriteLine(text.TrimEnd());
        }

        return process.ExitCode;
    }

    internal static async Task<(int ExitCode, string Output, string Error)> CaptureProcessAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
    {
        var psi = new ProcessStartInfo(fileName) { UseShellExecute = false, WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = ChildOutput.Bytes, StandardErrorEncoding = ChildOutput.Bytes };
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        foreach (var a in arguments)
        {
            psi.ArgumentList.Add(a);
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("failed to start " + fileName);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        return (process.ExitCode, ChildOutput.Text(await stdout.ConfigureAwait(false)), ChildOutput.Text(await stderr.ConfigureAwait(false)));
    }
}
