using System.Net;
using System.Net.Sockets;
using System.Text;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Bindings;
using Tisilia.AspNetCore.Conformance;
using Tisilia.AspNetCore.Export;
using Tisilia.Contract;
using Tisilia.Documents;
using Tisilia.Generator.Additional;
using Tisilia.Generator.Closure;
using Tisilia.Generator.Conformance;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// Runs the conformance suite of an exported contract with both sides at work, as <c>tisilia conformance</c> does: the C# side is this
/// process's runner, which a small relay connects, and the Node.js side is the runtime's own runner (its built dist) over the contract
/// interpreter. An application whose requests and responses agree with its contract passes every case; a failing case is
/// <c>"id: message"</c>.
/// </summary>
internal static class SuiteRun
{
    // the orchestrator talks to processes: this one passes its lines on to the listener below
    private const string Relay = """
        import { connect } from "node:net";
        const socket = connect(Number(process.argv[2]), "127.0.0.1", () => { process.stdin.pipe(socket); socket.pipe(process.stdout); });
        socket.on("close", () => process.exit(0));
        """;

    private const string Interpreter = """
        import { readFileSync } from "node:fs";
        import { pathToFileURL } from "node:url";
        const [runtime, runner, contractPath, scripts] = process.argv.slice(2);
        const { createContractRegistry } = await import(pathToFileURL(runtime).href);
        const { runRunner } = await import(pathToFileURL(runner).href);
        const modules = new Map();
        for (const [id, path] of Object.entries(JSON.parse(readFileSync(scripts, "utf8")))) { modules.set(id, await import(pathToFileURL(path).href)); }
        const { registry } = createContractRegistry(JSON.parse(readFileSync(contractPath, "utf8")), { modules });
        await runRunner({ registry, contractPath, moduleExport: (id, name) => modules.get(id)?.[name] });
        """;

    /// <summary>Every case of the operations' suite passes; the first failing ones are the message.</summary>
    public static async Task PassesAsync(string directory, ExportResult export, TisiliaOptions? application = null, params string[] operations)
    {
        var failures = await FailuresAsync(directory, export, application, operations);
        Assert.True(failures.Count == 0, $"{failures.Count} failing:\n" + string.Join("\n", failures.Take(4)));
    }

    /// <summary>The failing cases of the operations' suite (all operations without a name). <paramref name="application"/> is where the paired registrations and behaviors come from.</summary>
    public static async Task<IReadOnlyList<string>> FailuresAsync(string directory, ExportResult export, TisiliaOptions? application = null, params string[] operations)
        => [.. (await RunAsync(directory, export, application, operations)).Results.Where(r => r.Status != CaseStatus.Passed).Select(r => r.Id + ": " + r.Message)];

    /// <summary>The cases of the operations' suite that the run asked, with what it left out, and their results.</summary>
    public static async Task<(ConformanceSuite Suite, IReadOnlyList<CaseResult> Results)> RunAsync(string directory, ExportResult export, TisiliaOptions? application = null, params string[] operations)
    {
        var index = export.Index!;
        var core = new DotnetRunnerCore(index, export.Adapters!, application?.Codecs.Paired ?? [], application?.Behaviors.All);
        var session = RunnerProtocol.NewSessionId();
        var dist = Path.Combine(FixtureTests.RepoRoot(), "src", "frontend", "runtime", "dist");
        Assert.True(File.Exists(Path.Combine(dist, "index.js")), "build the runtime first (npm run build): " + dist);
        string Write(string name, string text)
        {
            var path = Path.Combine(directory, name);
            File.WriteAllText(path, text);
            return path;
        }

        var contract = Write("suite.contract.json", export.Text!);
        // the additional codecs' module, and those the application registered with a script of their own
        var scripts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (moduleId, script) in (application?.Codecs.Paired ?? []).Select(p => (p.ModuleId, p.Artifacts.FirstOrDefault(a => a.Target == ArtifactTarget.Node)?.Bytes)).Append((AdditionalModule.ModuleId, AdditionalModule.Script)))
        {
            if (script is not null && !scripts.ContainsKey(moduleId))
            {
                scripts[moduleId] = Path.Combine(directory, $"suite.module{scripts.Count}.mjs");
                await File.WriteAllBytesAsync(scripts[moduleId], script());
            }
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serving = ServeAsync();
        var log = new StringWriter();
        var none = new Dictionary<string, string>();
        ConformanceSuite suite;
        IReadOnlyList<CaseResult> results;
        await using (var dotnet = RunnerClient.Start(new RunnerLaunch("dotnet", "node", [Write("relay.mjs", Relay), ((IPEndPoint)listener.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture)], directory, none),
            session, RunnerProtocol.DefaultMaxRecordBytes, log))
        await using (var node = RunnerClient.Start(new RunnerLaunch("node", "node",
            [Write("interpreter.mjs", Interpreter), Path.Combine(dist, "index.js"), Path.Combine(dist, "conformance", "runner.js"), contract, Write("suite.modules.json", System.Text.Json.JsonSerializer.Serialize(scripts))], directory, none),
            session, RunnerProtocol.DefaultMaxRecordBytes, log))
        {
            var closure = ContractClosure.Compute(index, operations.Length == 0 ? index.Operations.Keys : operations);
            var executor = new ConformanceExecutor(dotnet, node, index, TimeSpan.FromSeconds(60), log);
            suite = await executor.FilterAsync(SuiteBuilder.Build(index, closure, new SuiteOptions { Seed = 11, CasesPerCodec = 14, TimeZoneId = TimeZoneInfo.Local.Id }), CancellationToken.None);
            Assert.NotEmpty(suite.Cases);
            results = await executor.ExecuteAllAsync(suite, CancellationToken.None);
        }

        listener.Stop();
        await serving;
        return (suite, results);

        async Task ServeAsync()
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var reader = new StreamReader(client.GetStream(), new UTF8Encoding(false));
            await using var writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
            while (await reader.ReadLineAsync() is { } line)
            {
                await writer.WriteLineAsync(RunnerProtocol.Serialize(TisiliaRunnerHostedService.HandleLine(line, session, RunnerProtocol.DefaultMaxRecordBytes, core)));
            }
        }
    }
}
