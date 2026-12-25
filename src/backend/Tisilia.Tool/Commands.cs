using System.Diagnostics;
using Tisilia.Generator;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Ownership;

namespace Tisilia.Tool;

public static partial class Commands
{
    /// <summary><c>generate --config file [--force]</c>: validate → generate → own. No network, no C# build, no module execution.</summary>
    public static Task<int> GenerateAsync(CommandLine cli, bool json)
    {
        cli.Accept("generate", "config", "evidence", "trusted-issuer", "force");
        return Task.FromResult(Generate(cli.Require("config"), EvidencePaths(cli), TrustedIssuers(cli), cli.Flag("force"), json, out _));
    }

    /// <summary>One generation run; <paramref name="inputs"/> receives the files the run depended on (config, contract, evidence) so that <c>watch</c> can observe them.</summary>
    internal static int Generate(string configPath, IReadOnlyList<string> evidencePaths, IReadOnlySet<string> trustedIssuers, bool force, bool json, out IReadOnlyList<string> inputs)
    {
        inputs = [Path.GetFullPath(configPath)];
        var bag = new DiagnosticBag { File = configPath };
        var config = Pipeline.LoadConfig(configPath, bag);
        if (config is null)
        {
            Output.Report(bag, json, null);
            return ExitCodes.ConfigOrSchema;
        }

        inputs = [Path.GetFullPath(configPath), Path.GetFullPath(config.ContractPath), .. evidencePaths.Select(Path.GetFullPath)];
        var plan = Pipeline.BuildPlan(config, bag, evidencePaths, trustedIssuers);
        if (plan is null)
        {
            Output.Report(bag, json, null);
            return PlanFailureExit(bag);
        }

        var previous = OwnedOutput.ReadManifest(config.OutputRoot, bag);
        if (bag.HasErrors)
        {
            Output.Report(bag, json, null);
            return ExitCodes.ConfigOrSchema;
        }

        if (!OwnedOutput.Write(config.OutputRoot, plan.Output, previous, force, bag))
        {
            Output.Report(bag, json, null);
            return ExitCodes.SafetyPolicyViolation;
        }

        Output.Report(bag, json, new { output = config.OutputRoot, files = plan.Output.Files.Count, operations = plan.Index.Operations.Count, semanticHash = plan.Contract.Document.SemanticHash, targetMode = config.Config.Target.ModuleMode.ToString().ToLowerInvariant(), coverage = plan.Output.Manifest.Coverage },
            $"generated {plan.Output.Files.Count} files in {config.OutputRoot} ({config.Config.Target.ModuleMode.ToString().ToLowerInvariant()}): {CoverageSummary(plan.Index.Operations.Count, plan.Output.Manifest.Coverage)}");
        return ExitCodes.Success;
    }

    /// <summary>The first failing stage decides the exit code: a document or config error is 2, a contract the generator cannot serve is 3.</summary>
    private static int PlanFailureExit(DiagnosticBag bag)
        => bag.Items.Any(d => d.Severity == DiagnosticSeverity.Error && d.Code is TisiliaCodes.SchemaViolation or TisiliaCodes.FormatOrVersion or TisiliaCodes.ConfigInvalid) ? ExitCodes.ConfigOrSchema : ExitCodes.SemanticOrUnsupported;

    /// <summary>"3 operations, 2 qualified (1 unqualified: no-evidence)" — the human line of a coverage list.</summary>
    private static string CoverageSummary(int operations, IReadOnlyList<Documents.CoverageEntry> coverage)
    {
        var qualified = coverage.Count(c => c.Status == Documents.CoverageStatus.Qualified);
        var reasons = coverage.Where(c => c.Status != Documents.CoverageStatus.Qualified).SelectMany(c => c.ReasonCodes).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return $"{operations} operation{(operations == 1 ? "" : "s")}, {qualified} qualified (codec scope; HTTP unobserved)" + (operations - qualified > 0 ? $" ({operations - qualified} unqualified: {string.Join(", ", reasons)})" : "");
    }

    /// <summary><c>check --config file</c>: diff planned output against owned files; never writes. Exit 4 on differences.</summary>
    public static Task<int> CheckAsync(CommandLine cli, bool json)
    {
        cli.Accept("check", "config", "evidence", "trusted-issuer");
        var configPath = cli.Require("config");
        var bag = new DiagnosticBag { File = configPath };
        var config = Pipeline.LoadConfig(configPath, bag);
        var evidencePaths = EvidencePaths(cli);
        var plan = config is null ? null : Pipeline.BuildPlan(config, bag, evidencePaths, TrustedIssuers(cli));
        if (config is null || plan is null || bag.HasErrors)
        {
            // with evidence that cannot be read there is a plan, but not the one to compare the output with: an error, as for generate
            Output.Report(bag, json, null);
            return Task.FromResult(config is not null && plan is null ? PlanFailureExit(bag) : ExitCodes.ConfigOrSchema);
        }

        var differences = OwnedOutput.Check(config.OutputRoot, plan.Output);
        var qualifiedWithoutEvidence = differences.Count > 0 && evidencePaths.Count == 0 && WarnQualifiedWithoutEvidence(config.OutputRoot, plan.Output.Manifest, bag);
        Output.Report(bag, json, new { upToDate = differences.Count == 0, differences, coverage = plan.Output.Manifest.Coverage },
            differences.Count == 0
                ? $"up to date: {config.OutputRoot}; {CoverageSummary(plan.Index.Operations.Count, plan.Output.Manifest.Coverage)}"
                : $"{differences.Count} difference(s) in {config.OutputRoot}; {(qualifiedWithoutEvidence ? "check with that evidence before you generate" : "run generate")}:" + Environment.NewLine + string.Join(Environment.NewLine, differences.Take(20).Select(d => "  " + d)) + (differences.Count > 20 ? Environment.NewLine + $"  … {differences.Count - 20} more" : ""),
            differences.Count == 0 ? null : "OUT OF DATE");
        return Task.FromResult(differences.Count == 0 ? ExitCodes.Success : ExitCodes.DiffMismatch);
    }

    /// <summary>
    /// Without evidence, <c>check</c> plans every operation unqualified, so an owned manifest that records operations as
    /// qualified by conformance evidence differs from the plan, and the usual advice, run generate, would drop the
    /// qualification. Warns with the evidence ids instead; true when it did.
    /// </summary>
    private static bool WarnQualifiedWithoutEvidence(string outputRoot, Documents.GenerationManifest planned, DiagnosticBag bag)
    {
        // a manifest that cannot be read is already among the differences and says nothing about coverage
        var owned = OwnedOutput.ReadManifest(outputRoot, new DiagnosticBag());
        var operations = planned.Coverage.Select(c => c.OperationId).ToHashSet(StringComparer.Ordinal);
        var qualified = owned?.Coverage.Where(c => c.Status == Documents.CoverageStatus.Qualified && operations.Contains(c.OperationId)).ToList() ?? [];
        if (qualified.Count == 0)
        {
            return false;
        }

        var them = qualified.Count == 1 ? "it" : "them";
        bag.Add(new Diagnostic
        {
            Code = TisiliaCodes.CoverageNotQualified,
            Severity = DiagnosticSeverity.Warning,
            Rule = "SV46",
            File = Path.Combine(outputRoot, OutputPlan.ManifestFileName),
            Path = "/coverage",
            RelatedIds = qualified.SelectMany(c => c.EvidenceIds).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            Message = $"the manifest records {qualified.Count} operation{(qualified.Count == 1 ? "" : "s")} as qualified by conformance evidence, but check got no --evidence, so it plans {them} unqualified",
            Fix = $"pass the evidence that generate used, with its issuer (--evidence <file> --trusted-issuer <id>); generate without it marks {them} unqualified",
        });
        return true;
    }

    /// <summary><c>diff --old file --new file</c>: what differs between two contracts, per direction; never writes. Exit 4 on a breaking difference.</summary>
    public static int Diff(CommandLine cli, bool json)
    {
        cli.Accept("diff", "old", "new");
        var oldPath = cli.Require("old");
        var newPath = cli.Require("new");
        var bag = new DiagnosticBag();
        var result = Generator.Diff.ContractDiff.Compare(oldPath, newPath, bag);
        // the last line says what the exit code says: a breaking change is not OK, and one to review is not nothing.
        // A change is counted once, however many operations it was found in
        Output.Report(bag, json, result, result is null ? null : DiffText(result), result switch
        {
            { Breaking.Count: > 0 } => $"BREAKING: {Changes(result.Breaking)} breaking change(s)" + (result.ReviewRequired.Count > 0 ? $", {Changes(result.ReviewRequired)} to review" : ""),
            { ReviewRequired.Count: > 0 } => $"REVIEW REQUIRED: {Changes(result.ReviewRequired)} change(s) to review",
            _ => null,
        });
        if (bag.HasErrors)
        {
            return ExitCodes.ConfigOrSchema;
        }

        return result is { Breaking.Count: > 0 } ? ExitCodes.DiffMismatch : ExitCodes.Success;

        static int Changes(IReadOnlyList<Generator.Diff.DiffEntry> entries) => entries.Select(e => e.Cause).Distinct(StringComparer.Ordinal).Count();
    }

    /// <summary>How many of the places a change was found in the text names; the others are counted.</summary>
    private const int DiffPlacesShown = 5;

    /// <summary>
    /// A comparison as text. One change to a type is an entry for every operation that reads or writes the type: each list
    /// says a change once, then the places it was found in, and counts the places beyond the first few.
    /// </summary>
    private static string DiffText(Generator.Diff.DiffResult result)
    {
        var text = new System.Text.StringBuilder();
        text.Append("old: ").AppendLine(result.OldHash);
        text.Append("new: ").Append(result.NewHash);
        foreach (var (title, entries) in new[] { ("breaking", result.Breaking), ("review required", result.ReviewRequired), ("compatible", result.Compatible) })
        {
            if (entries.Count == 0)
            {
                continue;
            }

            text.AppendLine().Append(title).Append(':');
            foreach (var change in entries.GroupBy(e => e.Cause, StringComparer.Ordinal))
            {
                text.AppendLine().Append("  ").Append(change.Key);
                var places = change.Select(e => e.Place.Length == 0 ? e.Id : $"{e.Id}: {e.Place}").Distinct(StringComparer.Ordinal).ToList();
                foreach (var place in places.Take(DiffPlacesShown))
                {
                    text.AppendLine().Append("    ").Append(place);
                }

                if (places.Count > DiffPlacesShown)
                {
                    text.AppendLine().Append("    and ").Append(places.Count - DiffPlacesShown).Append(" more (--format json lists every one)");
                }
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// <c>export --project dir --output file --allow-execute-project [--configuration c] [--environment e] [--no-build] [--timeout s]</c>:
    /// builds the application, then runs its export host (<c>dotnet run --no-build --no-launch-profile</c>). The run has a time limit —
    /// an application without AddTisilia would run as a server forever — and the contract is written to a staging file that replaces
    /// the output only on success, so a failed export never leaves a stale contract looking fresh. Everything the build and the
    /// application print goes to stderr: with <c>--format json</c> stdout carries the result only.
    /// <c>--check</c> compares the output with what the application exports instead and writes nothing there: exit 4 when they differ.
    /// </summary>
    public static async Task<int> ExportAsync(CommandLine cli, bool json, bool doctor = false)
    {
        // doctor is export with a report instead of a contract, and with the one permission export has no use for
        string[] shared = ["project", "allow-execute-project", "output", "configuration", "environment", "no-build", "timeout"];
        cli.Accept(doctor ? "doctor" : "export", [.. shared, doctor ? "allow-execute-binders" : "check"]);
        var check = !doctor && cli.Flag("check");
        var project = cli.Require("project");
        if (!cli.Flag("allow-execute-project"))
        {
            Console.Error.WriteLine("export/doctor runs application startup and therefore executes user code (migrations, hosted services, network); pass --allow-execute-project explicitly. This flag is not a sandbox; use isolated settings and credentials");
            return ExitCodes.SafetyPolicyViolation;
        }

        var output = Path.GetFullPath(cli.Option("output") ?? Path.Combine(Directory.Exists(project) ? project : Path.GetDirectoryName(Path.GetFullPath(project))!, doctor ? "tisilia.doctor.json" : "tisilia.contract.json"));
        // a check leaves the contract and its folder as they are: what the application writes goes to a folder of its own
        using var scratch = check ? new ScratchFolder("tisilia-export-check-") : null;
        var diagnosticsPath = scratch is null ? output + ".diagnostics.json" : Path.Combine(scratch.Path, "diagnostics.json");
        var staging = scratch is null ? output + "." + Guid.NewGuid().ToString("N") + ".exporting" : Path.Combine(scratch.Path, "contract.json");
        var configuration = cli.Option("configuration") ?? "Debug";
        var timeoutSeconds = cli.WholeNumber("timeout", 120);
        if (timeoutSeconds <= 0)
        {
            throw new UsageException("--timeout must be at least 1 second");
        }

        var timeout = TimeSpan.FromSeconds(timeoutSeconds);
        // the diagnostics file is this run's: the export host writes it once the application has started. A run that ends before
        // that (a failed build, a startup exception, the deadline) must not leave an earlier run's file under the same name
        if (!doctor) { DeleteIfPresent(diagnosticsPath); }
        if (!cli.Flag("no-build"))
        {
            Console.Error.WriteLine($"tisilia export: dotnet build {project}");
            var build = await RunForwardingAsync(["build", project, "--configuration", configuration, "-nologo"], null, null, forwardOutput: !doctor);
            if (build != 0)
            {
                if (doctor) { return WriteIncompleteDoctor(output, staging, json, json && cli.Option("output") is not null, "project build failed; application startup was not analyzed"); }
                Console.Error.WriteLine($"dotnet build failed with exit code {build}");
                return ExitCodes.ExternalProcessFailed;
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(staging)!);
        DeleteIfPresent(staging);
        var environment = new Dictionary<string, string>
        {
            ["TISILIA_EXPORT_OUTPUT"] = staging,
            ["TISILIA_EXPORT_DIAGNOSTICS"] = diagnosticsPath,
            ["ASPNETCORE_ENVIRONMENT"] = cli.Option("environment") ?? "Development",
            // no listening port is needed (Tisilia.AspNetCore replaces the server in export mode); an ephemeral loopback port otherwise
            ["ASPNETCORE_URLS"] = "http://127.0.0.1:0",
        };
        if (doctor)
        {
            environment["TISILIA_EXPORT_OUTPUT"] = "";
            environment["TISILIA_DOCTOR_OUTPUT"] = staging;
            // the declared BindAsync / model binder code runs with a recording request only on this explicit flag
            environment["TISILIA_DOCTOR_PROBE_BINDERS"] = cli.Flag("allow-execute-binders") ? "1" : "";
        }
        else { environment["TISILIA_DOCTOR_OUTPUT"] = ""; }
        // like conformance, without the launch profile: its applicationUrl would replace ASPNETCORE_URLS (a running development server
        // holds that port) and its variables would make the export depend on launchSettings.json rather than on this command line
        if (!doctor) { Console.Error.WriteLine($"tisilia export: dotnet run --project {project} (export host, {timeout.TotalSeconds:0} s at most) {(check ? "compared with" : "→")} {output}"); }
        var exit = await RunForwardingAsync(["run", "--project", project, "--configuration", configuration, "--no-build", "--no-launch-profile", "--"], environment, timeout, forwardOutput: !doctor);
        // What the run wrote says how it ended, and the files are this run's. The exit code does not: a Main that returns a value of its own, such as 0 after
        // Run(), replaces the one the export host sets
        if (doctor && ReadWritten(staging) is System.Text.Json.Nodes.JsonObject report)
        {
            if (report["format"]?.GetValue<string>() != "tisilia.doctor-report" || report["version"]?.GetValue<string>() != TisiliaJson.DraftVersion
                || report["exitCode"] is not System.Text.Json.Nodes.JsonValue reported || !reported.TryGetValue(out int exitCode))
            {
                DeleteIfPresent(staging);
                Console.Error.WriteLine("doctor host produced an incompatible report; use matching Tisilia packages");
                return ExitCodes.ExternalProcessFailed;
            }
            File.Move(staging, output, overwrite: true);
            WriteDoctorReport(report, output, json, summaryOnly: json && cli.Option("output") is not null, Console.Out);
            return exitCode;
        }
        if (doctor)
        {
            return WriteIncompleteDoctor(output, staging, json, json && cli.Option("output") is not null, exit is null ? "application startup exceeded its deadline" : "application did not produce a doctor report; startup or metadata failed");
        }

        var diagnostics = ReadExportDiagnostics(diagnosticsPath);
        var errors = diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
        if (errors > 0 || ReadWritten(staging) is null)
        {
            DeleteIfPresent(staging);
            Console.Error.WriteLine(errors > 0 ? $"the application was not exported: {errors} error(s), " + (check ? "in its output above" : $"see {diagnosticsPath}")
                : exit is null ? $"the application did not finish the export within {timeout.TotalSeconds:0} s and was stopped. Does it call AddTisilia (Tisilia.AspNetCore)? "
                    + "Export mode writes the contract once the application has started and then stops it; slow startup work counts as well (raise the limit with --timeout <seconds>)."
                : File.Exists(diagnosticsPath) ? $"export host exited with {exit} and did not write the contract, in which it found no error; the application's output above says why"
                : $"export host exited with {exit} before it wrote diagnostics; the application's output above says why"
                    + (exit == 0 ? ". It ended before it had started, or it does not call AddTisilia (Tisilia.AspNetCore)" : ""));
            return errors > 0 ? ExitCodes.SemanticOrUnsupported : ExitCodes.ExternalProcessFailed;
        }

        if (exit != 0)
        {
            Console.Error.WriteLine("tisilia export: the contract is complete; after that the application " + (exit is null ? "did not stop, and was stopped" : $"exited with {exit}"));
        }

        if (check)
        {
            return ReportCheck(output, await File.ReadAllTextAsync(staging), diagnostics, json);
        }

        File.Move(staging, output, overwrite: true);
        // the warnings of a successful export (SV44 artifact stability, the application's unsupported shapes…) are in the diagnostics
        // file the export host wrote; reported like every other command's, so that they are seen and not only filed
        var bag = new DiagnosticBag { File = output };
        bag.AddRange(diagnostics);
        Output.Report(bag, json, new { output, diagnostics = diagnosticsPath },
            summary: $"wrote {output}" + (bag.Items.Count > 0 ? $" ({bag.Items.Count} diagnostic(s) above, also in {diagnosticsPath})" : ""));
        return ExitCodes.Success;
    }

    /// <summary>What <c>export --check</c> prints about the contract at <paramref name="path"/>, and its exit code.</summary>
    private static int ReportCheck(string path, string exported, IEnumerable<Diagnostic> diagnostics, bool json)
    {
        // these are about what the application exports, which is in no file
        var bag = new DiagnosticBag();
        bag.AddRange(diagnostics);
        if (Generator.Diff.ContractCheck.Compare(path, exported, bag) is not { } result)
        {
            Output.Report(bag, json, null, "the application exports a contract this CLI does not read: use the same version of its Tisilia packages and of the CLI");
            return ExitCodes.SemanticOrUnsupported;
        }

        var rebuilt = result.RebuiltModules.Count == 0 ? ""
            : $" (the .NET assemblies of {string.Join(", ", result.RebuiltModules)} are another build than the ones it names)";
        Output.Report(bag, json, new { contract = path, result.UpToDate, result.Problem, result.Differences, result.Other, result.RebuiltModules },
            result.UpToDate ? $"up to date: {path}{rebuilt}"
                : $"{path} is not what the application exports{rebuilt}" + (result.Problem is null ? Environment.NewLine + CheckText(result) : ": " + result.Problem)
                    + Environment.NewLine + "run export without --check, then generate",
            result.UpToDate ? null : "OUT OF DATE");
        return result.UpToDate ? ExitCodes.Success : ExitCodes.DiffMismatch;
    }

    private static string CheckText(Generator.Diff.ContractCheckResult result)
    {
        var text = new System.Text.StringBuilder(DiffText(result.Differences!));
        if (result.Other.Count > 0)
        {
            text.AppendLine().Append("other:");
            foreach (var line in result.Other.Take(DiffPlacesShown))
            {
                text.AppendLine().Append("  ").Append(line);
            }

            if (result.Other.Count > DiffPlacesShown)
            {
                text.AppendLine().Append("  and ").Append(result.Other.Count - DiffPlacesShown).Append(" more (--format json lists every one)");
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// What doctor prints, once the report is in its file: as text, every converter without a binding, cause, binding probe and
    /// operation; as JSON, the report — or, when <c>--output</c> named the file (<paramref name="summaryOnly"/>), a summary of it rather
    /// than the same JSON again: the counts, the readiness of the operations, the causes by reason, the converters without a binding,
    /// and where the report is.
    /// </summary>
    public static void WriteDoctorReport(System.Text.Json.Nodes.JsonObject report, string output, bool json, bool summaryOnly, TextWriter stdout)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(stdout);
        if (json)
        {
            stdout.WriteLine((summaryOnly ? DoctorSummary(report, output) : report).ToJsonString(TisiliaJson.IndentedOptions));
            return;
        }

        stdout.WriteLine($"doctor: {report["overall"]}; selected {report["selectedCount"]}, analyzed {report["analyzedCount"]}, unanalyzed {report["unanalyzedCount"]}; HTTP unobserved");
        stdout.WriteLine($"scope: {report["executionScope"]}; DateTime: {report["dateTimeScope"]}");
        foreach (var converter in report["unboundConverters"]?.AsArray().OfType<System.Text.Json.Nodes.JsonObject>() ?? [])
        {
            var types = converter["types"]!.AsArray().Select(type => type!.GetValue<string>()).ToList();
            var kind = converter["factory"]!.GetValue<bool>() ? "converter factory" : "converter";
            stdout.WriteLine($"unbound {kind} {converter["converter"]}: {types.Count} type(s) in {converter["operationIds"]!.AsArray().Count} operation(s): {string.Join(", ", types)}; Fix: {converter["fix"]}");
        }

        foreach (var gap in report["conformanceGaps"]?.AsArray().OfType<System.Text.Json.Nodes.JsonObject>() ?? [])
        {
            var types = gap["types"]!.AsArray().Select(type => type!.GetValue<string>()).ToList();
            var missing = string.Join(", ", gap["missing"]!.AsArray().Select(name => name!.GetValue<string>()));
            stdout.WriteLine($"conformance delegates missing for {gap["converter"]} ({missing}): {types.Count} type(s) in {gap["operationIds"]!.AsArray().Count} operation(s): {string.Join(", ", types)}; Fix: {gap["fix"]}");
        }

        foreach (var gap in report["validationGaps"]?.AsArray().OfType<System.Text.Json.Nodes.JsonObject>() ?? [])
        {
            var ids = gap["operationIds"]!.AsArray().Select(id => id!.GetValue<string>()).ToList();
            stdout.WriteLine($"validation answer missing in {gap["api"]}: {ids.Count} operation(s) answer 400 when a validation rule refuses an argument, and their responses do not have it: {string.Join(", ", ids)}; Fix: {gap["fix"]}");
        }

        foreach (var cause in report["causes"]!.AsArray())
        {
            var ids = string.Join(", ", cause!["operationIds"]!.AsArray().Select(id => id!.GetValue<string>()));
            stdout.WriteLine($"cause {cause["reasonCode"]}: {cause["message"]}; {(ids.Length == 0 ? "stops the export as a whole" : "operations: " + ids)}; Fix: {cause["fix"]}");
        }

        foreach (var probe in report["bindingProbes"]?.AsArray().OfType<System.Text.Json.Nodes.JsonObject>() ?? [])
        {
            static string List(System.Text.Json.Nodes.JsonNode? values) => string.Join(", ", values!.AsArray().Select(v => v!.GetValue<string>()));
            var detail = probe["status"]!.GetValue<string>() switch { "failed" => $": {probe["failure"]}", "mismatch" => $"; reads outside the declaration: {List(probe["undeclaredReads"])}", _ => "" };
            var unread = List(probe["unreadDeclarations"]);
            stdout.WriteLine($"binding {probe["operationId"]} {probe["parameter"]} ({probe["binding"]}): {probe["status"]}{detail}" + (unread.Length > 0 ? $"; declared, not read on this call: {unread}" : ""));
        }

        foreach (var operation in report["operations"]!.AsArray().OfType<System.Text.Json.Nodes.JsonObject>())
        {
            stdout.WriteLine($"{operation["operationId"]}: {operation["readiness"]} {operation["route"]}");
            foreach (var diagnostic in operation["diagnostics"]!.AsArray()) { stdout.WriteLine($"  {diagnostic!["code"]}: {diagnostic["message"]} Fix: {diagnostic["fix"]}"); }
        }
    }

    /// <summary>
    /// A doctor report in brief (<c>tisilia.doctor-summary</c>): the counts and the exit code, how many operations have each readiness,
    /// for each reason how many causes and operations it has, most operations first, and for each converter without a binding, conformance
    /// gap and validation gap how many types and operations it has, in the report's order.
    /// </summary>
    public static System.Text.Json.Nodes.JsonObject DoctorSummary(System.Text.Json.Nodes.JsonObject report, string output)
    {
        ArgumentNullException.ThrowIfNull(report);
        var operations = report["operations"]?.AsArray().OfType<System.Text.Json.Nodes.JsonObject>().ToList() ?? [];
        var readiness = new System.Text.Json.Nodes.JsonObject();
        foreach (var group in operations.GroupBy(o => o["readiness"]!.GetValue<string>(), StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            readiness[group.Key] = group.Count();
        }

        var causes = new System.Text.Json.Nodes.JsonArray();
        var byReason = (report["causes"]?.AsArray().OfType<System.Text.Json.Nodes.JsonObject>() ?? [])
            .GroupBy(c => c["reasonCode"]!.GetValue<string>(), StringComparer.Ordinal)
            .Select(g => (Reason: g.Key, Causes: g.Count(), Operations: g.SelectMany(c => c["operationIds"]!.AsArray().Select(id => id!.GetValue<string>())).Distinct(StringComparer.Ordinal).Count()))
            .OrderByDescending(r => r.Operations).ThenBy(r => r.Reason, StringComparer.Ordinal);
        foreach (var (reason, count, operationCount) in byReason)
        {
            causes.Add(new System.Text.Json.Nodes.JsonObject { ["reasonCode"] = reason, ["causes"] = count, ["operations"] = operationCount });
        }

        var converters = new System.Text.Json.Nodes.JsonArray();
        foreach (var converter in report["unboundConverters"]?.AsArray().OfType<System.Text.Json.Nodes.JsonObject>() ?? [])
        {
            converters.Add(new System.Text.Json.Nodes.JsonObject
            {
                ["converter"] = converter["converter"]?.DeepClone(),
                ["factory"] = converter["factory"]?.DeepClone(),
                ["types"] = converter["types"]?.AsArray().Count ?? 0,
                ["operations"] = converter["operationIds"]?.AsArray().Count ?? 0,
            });
        }

        var gaps = new System.Text.Json.Nodes.JsonArray();
        foreach (var gap in report["conformanceGaps"]?.AsArray().OfType<System.Text.Json.Nodes.JsonObject>() ?? [])
        {
            gaps.Add(new System.Text.Json.Nodes.JsonObject
            {
                ["converter"] = gap["converter"]?.DeepClone(),
                ["missing"] = gap["missing"]?.DeepClone(),
                ["types"] = gap["types"]?.AsArray().Count ?? 0,
                ["operations"] = gap["operationIds"]?.AsArray().Count ?? 0,
            });
        }

        var validation = new System.Text.Json.Nodes.JsonArray();
        foreach (var gap in report["validationGaps"]?.AsArray().OfType<System.Text.Json.Nodes.JsonObject>() ?? [])
        {
            validation.Add(new System.Text.Json.Nodes.JsonObject { ["api"] = gap["api"]?.DeepClone(), ["operations"] = gap["operationIds"]?.AsArray().Count ?? 0 });
        }

        return new System.Text.Json.Nodes.JsonObject
        {
            ["format"] = "tisilia.doctor-summary",
            ["version"] = report["version"]?.DeepClone(),
            ["report"] = output,
            ["overall"] = report["overall"]?.DeepClone(),
            ["analysisComplete"] = report["analysisComplete"]?.DeepClone(),
            ["exportSucceeds"] = report["exportSucceeds"]?.DeepClone(),
            ["selectedCount"] = report["selectedCount"]?.DeepClone(),
            ["analyzedCount"] = report["analyzedCount"]?.DeepClone(),
            ["unanalyzedCount"] = report["unanalyzedCount"]?.DeepClone(),
            ["readiness"] = readiness,
            ["causes"] = causes,
            ["unboundConverters"] = converters,
            ["conformanceGaps"] = gaps,
            ["validationGaps"] = validation,
            ["exitCode"] = report["exitCode"]?.DeepClone(),
        };
    }

    private static int WriteIncompleteDoctor(string output, string staging, bool json, bool summaryOnly, string reason)
    {
        var report = new
        {
            format = "tisilia.doctor-report",
            version = TisiliaJson.DraftVersion,
            analysisComplete = false,
            overall = "analysis-incomplete",
            exportSucceeds = false,
            selectedCount = 0,
            analyzedCount = 0,
            unanalyzedCount = 0,
            selectionKnown = false,
            operations = Array.Empty<object>(),
            causes = new[] { new { reasonCode = "startup-unavailable", message = reason, fix = "inspect startup privately using isolated settings; application exception text is withheld", operationIds = Array.Empty<string>(), paths = Array.Empty<string>() } },
            unboundConverters = Array.Empty<object>(),
            conformanceGaps = Array.Empty<object>(),
            validationGaps = Array.Empty<object>(),
            executionScope = "application-startup-and-metadata; no handler probing; allow flag is not a sandbox",
            exitCode = ExitCodes.ExternalProcessFailed,
        };
        var text = System.Text.Json.JsonSerializer.Serialize(report, TisiliaJson.IndentedOptions) + "\n";
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        File.WriteAllText(staging, text);
        File.Move(staging, output, overwrite: true);
        if (json && summaryOnly) { Console.WriteLine(DoctorSummary(System.Text.Json.Nodes.JsonNode.Parse(text)!.AsObject(), output).ToJsonString(TisiliaJson.IndentedOptions)); }
        else if (json) { Console.Write(text); }
        else { Console.WriteLine("doctor: analysis-incomplete; selected set unknown; " + reason + "; HTTP unobserved; allow flag is not a sandbox"); }
        return ExitCodes.ExternalProcessFailed;
    }

    private static List<Diagnostic> ReadExportDiagnostics(string path)
        => [.. (ReadWritten(path) as System.Text.Json.Nodes.JsonArray ?? []).OfType<System.Text.Json.Nodes.JsonObject>().Select(item => new Diagnostic
        {
            Code = item["code"]?.GetValue<string>() ?? "",
            Severity = Enum.TryParse<DiagnosticSeverity>(item["severity"]?.GetValue<string>(), ignoreCase: true, out var severity) ? severity : DiagnosticSeverity.Warning,
            Rule = item["rule"]?.GetValue<string>(),
            Message = item["message"]?.GetValue<string>() ?? "",
            Path = item["path"]?.GetValue<string>() ?? "",
            RelatedIds = (item["relatedIds"] as System.Text.Json.Nodes.JsonArray)?.Select(id => id?.GetValue<string>() ?? "").ToList() ?? [],
            Fix = item["fix"]?.GetValue<string>(),
        })];

    /// <summary>The JSON that a run of the application wrote to a file, or null when it wrote none or was stopped before the end of it.</summary>
    private static System.Text.Json.Nodes.JsonNode? ReadWritten(string path)
    {
        try
        {
            return File.Exists(path) ? System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>A new folder under the system's temporary folder, removed with what is in it.</summary>
    private sealed class ScratchFolder(string prefix) : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory(prefix).FullName;

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // a file in it is still open somewhere: the temporary folder is cleaned by the system, and the result stands
            }
        }
    }

    private static void DeleteIfPresent(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Runs <c>dotnet</c> with its output and errors forwarded line by line to stderr. Returns the exit code, or null when
    /// <paramref name="timeout"/> elapsed — the whole process tree is stopped then.
    /// </summary>
    private static async Task<int?> RunForwardingAsync(IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? environment, TimeSpan? timeout, bool forwardOutput = true)
    {
        var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = ChildOutput.Bytes, StandardErrorEncoding = ChildOutput.Bytes };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        // reused MSBuild nodes would inherit the redirected handles and keep them open until their idle timeout (BuildParameters.EnableNodeReuse)
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            psi.Environment[name] = value;
        }

        using var process = new Process { StartInfo = psi };
        var stderr = Console.Error;
        var gate = new object();
        void Forward(object sender, DataReceivedEventArgs e)
        {
            if (e.Data is not null && forwardOutput)
            {
                lock (gate)
                {
                    stderr.WriteLine(ChildOutput.Text(e.Data));
                }
            }
        }

        process.OutputDataReceived += Forward;
        process.ErrorDataReceived += Forward;
        if (!process.Start())
        {
            return -1;
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var cancellation = timeout is { } limit ? new CancellationTokenSource(limit) : new CancellationTokenSource();
        try
        {
            await process.WaitForExitAsync(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            return null;
        }

        // the asynchronous readers deliver the last lines after the exit; this wait returns once they have
        process.WaitForExit();
        return process.ExitCode;
    }

    /// <summary><c>--evidence a.json,b.json</c>: conformance evidence records to check for qualified coverage (SV45/SV46).</summary>
    internal static IReadOnlyList<string> EvidencePaths(CommandLine cli)
        => (cli.Option("evidence") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Path.GetFullPath).ToList();

    /// <summary><c>--trusted-issuer id1,id2</c>: issuers whose evidence may qualify coverage; nothing is trusted implicitly.</summary>
    internal static IReadOnlySet<string> TrustedIssuers(CommandLine cli)
        => (cli.Option("trusted-issuer") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
}
