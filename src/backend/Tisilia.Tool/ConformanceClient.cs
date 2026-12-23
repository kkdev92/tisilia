using System.Text.Json.Nodes;
using Tisilia.Contract;
using Tisilia.Generator;
using Tisilia.Generator.Canonical;
using Tisilia.Generator.Conformance;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Ownership;

namespace Tisilia.Tool;

/// <summary>
/// The generated client a conformance run executes. A client that was compiled before is executed as it lies there. Without one the run
/// compiles the generated TypeScript itself, into its temporary folder: JavaScript next to the generated files is what a bundler would
/// load in their place.
/// </summary>
/// <param name="Directory">The folder of the client. The runtime, the codec modules and TypeScript are found from there in both cases.</param>
/// <param name="Files">The files the evidence names as executed: the generated <c>.ts</c>, or the <c>.js</c> compiled before.</param>
/// <param name="Sources">The generated files to compile, relative to the folder; null for a client that is compiled.</param>
internal sealed record ConformanceClient(string Directory, IReadOnlyList<Artifact> Files, IReadOnlyList<string>? Sources)
{
    /// <summary>
    /// Finds the client under <paramref name="folder"/> (<c>--client</c>), or under the output of the configuration. TypeScript has to be
    /// what generate wrote for this contract, and what a bundler would load; null, and why in the bag, when it is not.
    /// </summary>
    public static ConformanceClient? Find(string? folder, Pipeline.LoadedConfig config, string semanticHash, DiagnosticBag bag)
    {
        var directory = Path.GetFullPath(folder ?? config.OutputRoot);
        if (File.Exists(Path.Combine(directory, "index.js")) && File.Exists(Path.Combine(directory, "registry.js")))
        {
            return new ConformanceClient(directory, CompiledFiles(directory, config.ConfigDirectory), null);
        }

        if (folder is not null)
        {
            bag.Error(TisiliaCodes.ConfigInvalid, "SV39", "/output", $"no compiled client under {directory} (index.js and registry.js)",
                fix: "compile the generated client into that folder, or leave --client out: conformance compiles the generated TypeScript itself then");
            return null;
        }

        var found = new DiagnosticBag { File = bag.File };
        var manifest = OwnedOutput.ReadManifest(directory, found);
        IReadOnlyList<string> sources = [];
        if (found.HasErrors)
        {
            // there is a manifest, and it cannot be read: ReadManifest said why
        }
        else if (manifest is null)
        {
            found.Error(TisiliaCodes.ConfigInvalid, "SV39", "/output", $"no generated client under {directory}", fix: "run generate first");
        }
        else if (manifest.SemanticHash != semanticHash || manifest.GeneratorVersion != Pipeline.GeneratorVersion)
        {
            found.Error(TisiliaCodes.OwnershipConflict, "SV48", "", $"the client under {directory} is not what this generate writes for the contract: Tisilia {manifest.GeneratorVersion} wrote it for semanticHash {manifest.SemanticHash}, and this is Tisilia {Pipeline.GeneratorVersion} with {semanticHash}",
                fix: "run generate first");
        }
        else
        {
            sources = manifest.Files.Select(file => file.Path).Where(path => path.EndsWith(".ts", StringComparison.Ordinal)).ToList();
            if (OwnedOutput.Changed(directory, manifest) is { Count: > 0 } changed)
            {
                found.Error(TisiliaCodes.OwnershipConflict, "SV48", "", $"not what generate wrote, in {directory}: {string.Join(", ", changed)}", fix: "run generate first (with --force for an edited file)");
            }

            if (OwnedOutput.CompiledNextTo(directory, sources) is { Count: > 0 } compiled)
            {
                found.Error(TisiliaCodes.StaleCompiledOutput, "SV39", "", $"compiled files next to the generated ones, in {directory}: {string.Join(", ", compiled)}. A bundler loads them in place of the TypeScript this run would observe",
                    fix: "delete them, or compile the whole output there: with index.js and registry.js the run executes the compiled client");
            }
        }

        bag.AddRange(found.Items);
        return found.HasErrors ? null : new ConformanceClient(directory, manifest!.Files.Where(file => file.Path.EndsWith(".ts", StringComparison.Ordinal)).Select(file => new Artifact
        {
            Target = ArtifactTarget.Node,
            Path = Path.GetRelativePath(config.ConfigDirectory, Path.Combine(directory, file.Path)).Replace('\\', '/'),
            Digest = file.Digest,
        }).ToList(), sources);
    }

    /// <summary>Every compiled file with its digest: relative to the configuration, or to the client when it lies elsewhere.</summary>
    private static List<Artifact> CompiledFiles(string directory, string configDirectory)
        => System.IO.Directory.EnumerateFiles(directory, "*.js", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(file =>
        {
            var relative = Path.GetRelativePath(configDirectory, file).Replace('\\', '/');
            var elsewhere = relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative);
            return new Artifact { Target = ArtifactTarget.Node, Path = elsewhere ? Path.GetRelativePath(directory, file).Replace('\\', '/') : relative, Digest = TisiliaHash.Sha256OfFile(file) };
        }).ToList();

    /// <summary>
    /// Compiles the generated TypeScript into <paramref name="folder"/> with the project's TypeScript, the one Node finds from the client.
    /// It takes each file by itself, as a bundler does: nothing but the generated files is read, and checking their types stays with the
    /// project's own build.
    /// </summary>
    /// <returns>The version of that TypeScript; or null, with why in the bag or the log and the exit code for it.</returns>
    public async Task<(string? TypeScript, int ExitCode)> CompileAsync(string folder, int minimumMajor, DiagnosticBag bag, TextWriter log)
    {
        var (missing, found, reason) = await Commands.CaptureProcessAsync("node", ["-p", "require('node:module').createRequire(process.cwd() + '/').resolve('typescript/package.json')"], Directory).ConfigureAwait(false);
        if (missing != 0)
        {
            log.WriteLine(reason.TrimEnd());
            bag.Error(TisiliaCodes.ConfigInvalid, "SV39", "/target", $"no TypeScript found from {Directory}, and the generated client there is not compiled", fix: "install typescript in the project the client is generated into");
            return (null, ExitCodes.ConfigOrSchema);
        }

        var package = JsonNode.Parse(await File.ReadAllTextAsync(found.Trim()).ConfigureAwait(false))!;
        var version = package["version"]!.GetValue<string>();
        if (!int.TryParse(version.Split('.')[0], out var major) || major < minimumMajor)
        {
            bag.Error(TisiliaCodes.ConfigInvalid, "SV39", "/target/typescriptMinimumMajor", $"the project has TypeScript {version}, and the generated client needs {minimumMajor} or later");
            return (null, ExitCodes.ConfigOrSchema);
        }

        var project = Path.Combine(folder, "tsconfig.json");
        await File.WriteAllTextAsync(project, new JsonObject
        {
            ["compilerOptions"] = new JsonObject
            {
                ["target"] = "ES2022",
                ["module"] = "ESNext",
                ["types"] = new JsonArray(),
                ["isolatedModules"] = true,
                ["verbatimModuleSyntax"] = true,
                ["noResolve"] = true,
                ["noCheck"] = true,
                ["noEmitOnError"] = true,
                ["rootDir"] = Directory.Replace('\\', '/'),
                ["outDir"] = "client",
            },
            ["files"] = new JsonArray([.. Sources!.Select(path => (JsonNode)Path.Combine(Directory, path).Replace('\\', '/'))]),
        }.ToJsonString()).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(folder, "package.json"), """{"type":"module"}""").ConfigureAwait(false);
        var compiler = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(found.Trim())!, package["bin"]!["tsc"]!.GetValue<string>()));
        var (exit, output, error) = await Commands.CaptureProcessAsync("node", [compiler, "-p", project], Directory).ConfigureAwait(false);
        if (exit != 0)
        {
            log.WriteLine((output + error).TrimEnd());
            log.WriteLine($"TypeScript {version} ({compiler}) did not compile the generated client: exit code {exit}");
            return (null, ExitCodes.ExternalProcessFailed);
        }

        return (version, ExitCodes.Success);
    }

    /// <summary>
    /// How the Node runner starts, with the client as it was compiled into <paramref name="folder"/> by <see cref="CompileAsync"/> when it
    /// was not compiled before. The code is one line: <c>node -e</c> discards code that starts with a newline on Windows. It runs in the
    /// folder of the client, from where its bare specifiers resolve.
    /// </summary>
    public RunnerLaunch Launch(string folder, string contractPath, string environmentPath)
    {
        // what was compiled elsewhere imports as if it lay in the folder of the client: the runtime from the project's node_modules, and
        // the codec modules, whose files are where the generated code says. Only what is not there is one of the compiled files
        string[] fromTheClient =
        [
            "import { registerHooks } from \"node:module\";",
            "import { existsSync, realpathSync } from \"node:fs\";",
            "const compiled = pathToFileURL(realpathSync(process.env.TISILIA_RUNNER_COMPILED) + \"/\").href;",
            "const folder = pathToFileURL(process.cwd() + \"/\").href;",
            "registerHooks({ resolve(specifier, context, next) {",
            "if (!context.parentURL?.startsWith(compiled)) return next(specifier, context);",
            "const parentURL = folder + context.parentURL.slice(compiled.length);",
            "const target = specifier.startsWith(\".\") ? new URL(specifier, parentURL).href : \"\";",
            "return target.startsWith(folder) && !existsSync(new URL(target)) ? next(compiled + target.slice(folder.length), context) : next(specifier, { ...context, parentURL });",
            "} });",
        ];
        string[] run =
        [
            "import { pathToFileURL } from \"node:url\";",
            .. Sources is null ? [] : fromTheClient,
            "const runner = await import(\"@kkdev92/tisilia-runtime/conformance/runner\");",
            "const client = await import(pathToFileURL(process.env.TISILIA_RUNNER_CLIENT).href);",
            "const registry = await import(pathToFileURL(process.env.TISILIA_RUNNER_REGISTRY).href);",
            "await runner.runRunner({ registry: client.createRegistry(), moduleExport: registry.moduleExport, contractPath: process.env.TISILIA_RUNNER_CONTRACT, environmentPath: process.env.TISILIA_RUNNER_ENV });",
        ];
        var executed = Sources is null ? Directory : Path.Combine(folder, "client");
        return new RunnerLaunch("node", "node", ["--input-type=module", "-e", string.Join(" ", run)], Directory, new Dictionary<string, string>
        {
            ["TISILIA_RUNNER_CLIENT"] = Path.Combine(executed, "index.js"),
            ["TISILIA_RUNNER_REGISTRY"] = Path.Combine(executed, "registry.js"),
            ["TISILIA_RUNNER_COMPILED"] = executed,
            [RunnerProtocol.ContractVariable] = contractPath,
            [RunnerProtocol.EnvironmentFileVariable] = environmentPath,
        });
    }
}
