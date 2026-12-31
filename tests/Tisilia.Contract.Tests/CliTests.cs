using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Tisilia.Generator.Canonical;
using Tisilia.Tool;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>The CLI as a process: exit codes for the commands a script runs, including its mistakes.</summary>
public sealed class CliTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-cli-" + Guid.NewGuid().ToString("N"));

    public CliTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        // on the Windows runners, the directory was still in use for a moment after a watch process the test had killed
        // had exited: removing it is retried for up to ten seconds before that fails the test
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(_dir, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 100)
            {
                Thread.Sleep(100);
            }
        }
    }

    private (int ExitCode, string Stdout, string Stderr) Run(params string[] args)
    {
        // the tool's assembly is copied next to the tests (project reference); what it writes to a pipe is UTF-8.
        // On Windows it gets a console of its own, which starts in the system's code page as a user's shell does:
        // the console `dotnet test` runs in is UTF-8 for as long as the tests run
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _dir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Tisilia.Tool.dll"));
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr.Result);
    }

    [Fact]
    public void Help_succeeds_and_an_unknown_command_fails()
    {
        Assert.Equal(ExitCodes.Success, Run().ExitCode);
        Assert.Equal(ExitCodes.Success, Run("help").ExitCode);
        var mistyped = Run("genrate", "--config", "tisilia.json");
        Assert.Equal(ExitCodes.ConfigOrSchema, mistyped.ExitCode);
        Assert.Contains("unknown command 'genrate'", mistyped.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void A_closure_of_an_unknown_operation_fails()
    {
        var contract = Path.Combine(FixtureTests.RepoRoot(), "tests", "fixtures", "minimal-api.contract.json");
        Assert.Equal(ExitCodes.Success, Run("closure", "--contract", contract, "--operation", "users.get").ExitCode);
        var unknown = Run("closure", "--contract", contract, "--operation", "users.get,nope.nope");
        Assert.Equal(ExitCodes.SemanticOrUnsupported, unknown.ExitCode);
        Assert.Contains("unknown operation id(s): nope.nope", unknown.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void Init_refuses_a_directory_as_the_config()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "web"));
        var result = Run("init", "--config", "web", "--contract", "api/tisilia.contract.json", "--output", "web/api", "--api-id", "probe");
        Assert.Equal(ExitCodes.ConfigOrSchema, result.ExitCode);
        Assert.Contains("--config names a directory", result.Stdout, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.ConfigOrSchema, Run("init", "--config", "other/", "--contract", "api/tisilia.contract.json", "--output", "web/api", "--api-id", "probe").ExitCode);
        Assert.False(File.Exists(Path.Combine(_dir, "other")));
    }

    [Fact]
    public void Init_writes_only_settings_that_generate_reads()
    {
        InitFixtureProject();
        var config = JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "tisilia.json")))!.AsObject();
        Assert.Equal(["format", "version", "apiId", "contract", "output", "target", "coveragePolicy", "limits"], config.Select(setting => setting.Key));
    }

    [Theory]
    [InlineData("""{ "apiId": "one", "apiId": "two" }""")]
    [InlineData("""{ "apiId": "one", "types": [], "types": [] }""")]
    [InlineData("""[]""")]
    [InlineData("""{ "apiId": 1 }""")]
    [InlineData("""{ "apiId": "one" """)]
    public void Init_reports_a_file_that_is_no_contract(string text)
    {
        File.WriteAllText(Path.Combine(_dir, "tisilia.contract.json"), text);
        var result = Run("init", "--contract", "tisilia.contract.json", "--output", "generated");
        Assert.Equal(ExitCodes.ConfigOrSchema, result.ExitCode);
        Assert.Contains("is not a contract with a string apiId", result.Stdout, StringComparison.Ordinal);
        Assert.Empty(result.Stderr);
        Assert.False(File.Exists(Path.Combine(_dir, "tisilia.json")));
    }

    [Fact]
    public void What_a_contract_says_is_shown_and_not_carried_out()
    {
        // a contract from a pull request: the name of a property clears the line it is printed on, begins a line that a CI service
        // takes for a command, recolors what follows, and turns the order in which its end is read
        var name = $"note{(char)0x1B}[2K\n::error::from the contract\r{(char)0x9B}31m{(char)0x202E}txt";
        var shown = $"note{Escape(0x1B)}[2K\\n::error::from the contract\\r{Escape(0x9B)}31m{Escape(0x202E)}txt";
        var fixture = File.ReadAllText(Path.Combine(FixtureTests.RepoRoot(), "tests", "fixtures", "minimal-api.contract.json"));
        File.WriteAllText(Path.Combine(_dir, "old.json"), fixture);
        var contract = JsonNode.Parse(fixture)!.AsObject();
        var shape = contract["wires"]!.AsArray().Select(wire => wire!["shape"]).First(shape => shape?["kind"]?.GetValue<string>() == "object" && shape["properties"]!.AsArray().Count > 0)!;
        shape["properties"]![0]!["name"] = name;
        File.WriteAllText(Path.Combine(_dir, "new.json"), contract.ToJsonString());
        Assert.Equal(ExitCodes.Success, Run("hash", "--contract", "new.json", "--write").ExitCode);
        ShowsTheName(Run("diff", "--old", "old.json", "--new", "new.json"), ExitCodes.DiffMismatch);

        // a script gets the name itself
        var json = Run("diff", "--old", "old.json", "--new", "new.json", "--format", "json");
        Assert.Contains(JsonNode.Parse(json.Stdout)!["result"]!["breaking"]!.AsArray(), entry => entry!["cause"]!.GetValue<string>().Contains(name, StringComparison.Ordinal));

        contract["format"] = name;
        File.WriteAllText(Path.Combine(_dir, "new.json"), contract.ToJsonString());
        ShowsTheName(Run("validate", "--contract", "new.json"), ExitCodes.ConfigOrSchema);

        void ShowsTheName((int ExitCode, string Stdout, string Stderr) result, int exitCode)
        {
            Assert.Equal(exitCode, result.ExitCode);
            Assert.Contains(shown, result.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain(result.Stdout.ReplaceLineEndings("").AsEnumerable(), c => char.IsControl(c) || c == 0x202E);
            Assert.DoesNotContain(result.Stdout.Split('\n'), line => line.StartsWith("::", StringComparison.Ordinal));
        }

        static string Escape(int c) => "\\u" + c.ToString("x4", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The fixture contract next to the modules it was exported against, and a config generating into web/generated.</summary>
    private void InitFixtureProject()
    {
        var fixtures = Path.Combine(FixtureTests.RepoRoot(), "tests", "fixtures");
        Directory.CreateDirectory(Path.Combine(_dir, "api"));
        File.Copy(Path.Combine(fixtures, "minimal-api.contract.json"), Path.Combine(_dir, "api", "tisilia.contract.json"));
        foreach (var file in Directory.GetFiles(Path.Combine(fixtures, "modules"), "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(_dir, "api", "modules", Path.GetRelativePath(Path.Combine(fixtures, "modules"), file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        Assert.Equal(ExitCodes.Success, Run("init", "--contract", "api/tisilia.contract.json", "--output", "web/generated").ExitCode);
    }

    [Fact]
    public async Task Watch_reports_a_run_that_cannot_write_instead_of_crashing()
    {
        InitFixtureProject();
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = _dir };
        foreach (var a in new[] { Path.Combine(AppContext.BaseDirectory, "Tisilia.Tool.dll"), "watch", "--config", "tisilia.json", "--runs", "2", "--debounce-ms", "100" })
        {
            psi.ArgumentList.Add(a);
        }

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        string? line;
        while ((line = await process.StandardError.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(1))) is not null && !line.Contains("watching", StringComparison.Ordinal))
        {
        }

        Assert.NotNull(line);
        // the second run cannot create its output (a file where its folder belongs), the way a file held by an editor fails a run
        Directory.Delete(Path.Combine(_dir, "web"), recursive: true);
        File.WriteAllText(Path.Combine(_dir, "web"), "not a folder");
        File.SetLastWriteTimeUtc(Path.Combine(_dir, "api", "tisilia.contract.json"), DateTime.UtcNow);
        var rest = await process.StandardError.ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await stdout;
        Assert.Contains("tisilia watch: run 2 failed: ", rest, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception", rest, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.ConfigOrSchema, process.ExitCode);
    }

    [Fact]
    public async Task Watch_follows_the_inputs_a_later_run_names()
    {
        InitFixtureProject();
        // a config that cannot be read when watching starts: the only input the first run can name is the config itself
        var configPath = Path.Combine(_dir, "tisilia.json");
        var config = File.ReadAllText(configPath);
        File.WriteAllText(configPath, "{ not json");
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = _dir };
        foreach (var a in new[] { Path.Combine(AppContext.BaseDirectory, "Tisilia.Tool.dll"), "watch", "--config", "tisilia.json", "--runs", "50", "--debounce-ms", "100" })
        {
            psi.ArgumentList.Add(a);
        }

        using var process = Process.Start(psi)!;
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync();
            Assert.NotNull(await ReadUntil(process.StandardError, "watching 1 file(s)", TimeSpan.FromMinutes(1)));

            // repaired, the config names the contract, which lies in another directory: watch says that it follows it
            File.WriteAllText(configPath, config);
            Assert.True(await ReadUntil(process.StandardError, "now watching 2 file(s)", TimeSpan.FromSeconds(30)) is not null,
                "after the config was repaired, watch did not start watching the contract it names");

            // a change to the contract now runs generate: the client removed here comes back
            await Task.Delay(TimeSpan.FromSeconds(1));
            var client = Path.Combine(_dir, "web", "generated", "client.ts");
            Assert.True(File.Exists(client));
            File.Delete(client);
            File.SetLastWriteTimeUtc(Path.Combine(_dir, "api", "tisilia.contract.json"), DateTime.UtcNow);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (!File.Exists(client) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(100);
            }

            Assert.True(File.Exists(client), "a change to the contract did not run generate");
        }
        finally
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
        }
    }

    [Fact]
    public async Task Watch_goes_on_when_the_directory_of_the_contract_is_made_only_later_and_made_again()
    {
        InitFixtureProject();
        var api = Path.Combine(_dir, "api");
        var away = Path.Combine(_dir, "away");
        var client = Path.Combine(_dir, "web", "generated", "client.ts");
        Directory.Move(api, away);
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = _dir };
        foreach (var a in new[] { Path.Combine(AppContext.BaseDirectory, "Tisilia.Tool.dll"), "watch", "--config", "tisilia.json", "--runs", "50", "--debounce-ms", "100" })
        {
            psi.ArgumentList.Add(a);
        }

        using var process = Process.Start(psi)!;
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync();
            Assert.NotNull(await ReadUntil(process.StandardError, "watching 2 file(s)", TimeSpan.FromMinutes(1)));
            var stderr = process.StandardError.ReadToEndAsync();

            // an application that has not been exported yet: the config names a contract in a directory that is not there
            CopyDirectory(away, api);
            Assert.True(await Appears(client), "the contract was written after watch had started, and generate did not run");

            // a clean build, or a switch to another branch, removes the directory and makes it again
            Directory.Delete(api, recursive: true);
            await Task.Delay(TimeSpan.FromSeconds(1));
            File.Delete(client);
            CopyDirectory(away, api);
            Assert.True(await Appears(client), "the directory of the contract was made again, and generate did not run");
        }
        finally
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
        }

        static async Task<bool> Appears(string file)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (!File.Exists(file) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(100);
            }

            return File.Exists(file);
        }

        // written anew, so with the time of now
        static void CopyDirectory(string from, string to)
        {
            foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var target = Path.Combine(to, Path.GetRelativePath(from, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, File.ReadAllBytes(file));
            }
        }
    }

    [Fact]
    public void Watch_notices_what_is_written_after_a_run_was_about_to_read_it()
    {
        var contract = Path.Combine(_dir, "contract.json");
        var evidence = Path.Combine(_dir, "later", "evidence.json");
        File.WriteAllText(contract, "one");
        var inputs = new WatchedInputs();
        inputs.Add([contract, evidence]);
        Assert.Equal(2, inputs.Count);
        Assert.False(inputs.Changed());

        // the run is told again of a file it has: what it was before the first look counts
        File.WriteAllText(contract, "another");
        inputs.Add([contract]);
        Assert.True(inputs.Changed());

        // a file that is gone is on its way to being replaced; one that came is a change
        inputs = new WatchedInputs();
        inputs.Add([contract, evidence]);
        File.Delete(contract);
        Assert.False(inputs.Changed());
        Directory.CreateDirectory(Path.GetDirectoryName(evidence)!);
        File.WriteAllText(evidence, "{}");
        Assert.True(inputs.Changed());

        var other = new WatchedInputs();
        other.Add([evidence, contract]);
        Assert.True(inputs.SameFilesAs(other));
        other.Add([Path.Combine(_dir, "tisilia.json")]);
        Assert.False(inputs.SameFilesAs(other));
        Assert.False(other.SameFilesAs(inputs));
    }

    /// <summary>The first line that contains <paramref name="text"/>, or null when none arrives in time (or the stream ends).</summary>
    private static async Task<string?> ReadUntil(StreamReader reader, string text, TimeSpan timeout)
    {
        using var cancel = new CancellationTokenSource(timeout);
        try
        {
            while (await reader.ReadLineAsync(cancel.Token) is { } line)
            {
                if (line.Contains(text, StringComparison.Ordinal))
                {
                    return line;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // nothing more arrived in time
        }

        return null;
    }

    [Theory]
    [InlineData("check", "--config", "tisilia.json", "--ouput", "elsewhere")]
    [InlineData("generate", "--config", "tisilia.json", "--forse")]
    [InlineData("export", "--project", ".", "--allow-execute-project", "--timout", "5")]
    // doctor's permission: export has no use for it
    [InlineData("export", "--project", ".", "--allow-execute-project", "--allow-execute-binders")]
    // doctor writes a report, and has no contract to compare one with
    [InlineData("doctor", "--project", ".", "--allow-execute-project", "--check")]
    [InlineData("validate", "--contract", "c.json", "--verbose")]
    [InlineData("codec", "generate", "--project", "p.json", "--config", "tisilia.json")]
    public void An_option_the_command_does_not_take_is_a_usage_error_not_ignored(params string[] args)
    {
        var result = Run(args);
        Assert.Equal(ExitCodes.ConfigOrSchema, result.ExitCode);
        Assert.Contains("usage: '", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("' does not take --", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void A_mistyped_option_stops_the_command_before_it_does_anything()
    {
        InitFixtureProject();
        // without the check, this generated without the evidence: an unqualified client, and nothing to notice it by
        var mistyped = Run("generate", "--config", "tisilia.json", "--evidnce", "api/tisilia.evidence.json");
        Assert.Equal(ExitCodes.ConfigOrSchema, mistyped.ExitCode);
        Assert.Contains("usage: 'generate' does not take --evidnce (did you mean --evidence?); its options are --config --evidence --force --format --trusted-issuer", mistyped.Stderr, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_dir, "web", "generated")));
        // likewise a list written with a space, whose second value was dropped
        var list = Run("generate", "--config", "tisilia.json", "--evidence", "a.json,", "b.json");
        Assert.Equal(ExitCodes.ConfigOrSchema, list.ExitCode);
        Assert.Contains("usage: 'generate' does not take 'b.json'; write the values of --evidence as one list, with commas and without spaces", list.Stderr, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_dir, "web", "generated")));
        Assert.Equal(ExitCodes.Success, Run("generate", "--config", "tisilia.json").ExitCode);
        Assert.True(File.Exists(Path.Combine(_dir, "web", "generated", "client.ts")));
    }

    [Theory]
    // a script whose variable is empty
    [InlineData("init", "--contract", "api/tisilia.contract.json", "--output", "")]
    [InlineData("generate", "--config", "")]
    [InlineData("export", "--project", ".", "--allow-execute-project", "--output", "")]
    public void An_empty_value_is_a_usage_error_not_a_crash(params string[] args)
    {
        var result = Run(args);
        Assert.Equal(ExitCodes.ConfigOrSchema, result.ExitCode);
        Assert.Contains($"usage: {args[^2]} needs a value", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Conformance_names_a_project_that_does_not_exist()
    {
        var result = Run("conformance", "--config", "tisilia.json", "--project", "no/such", "--allow-execute-adapters");
        Assert.Equal(ExitCodes.ConfigOrSchema, result.ExitCode);
        Assert.Contains("usage: --project 'no/such' does not exist", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Help_and_version_are_answered_wherever_they_stand()
    {
        InitFixtureProject();
        // `generate --help` asks for help, not for a generation
        var help = Run("generate", "--config", "tisilia.json", "--help");
        Assert.Equal(ExitCodes.Success, help.ExitCode);
        Assert.Contains("commands:", help.Stdout, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_dir, "web", "generated")));

        var version = Run("--version");
        Assert.Equal(ExitCodes.Success, version.ExitCode);
        Assert.Equal(Run("version").Stdout, version.Stdout);
        Assert.DoesNotContain("commands:", version.Stdout, StringComparison.Ordinal);
    }

    /// <summary>A fixture contract with a change, hashed again, under <paramref name="name"/> in the test's directory.</summary>
    private string ChangedContract(string contract, string name, Action<JsonObject> change)
    {
        var root = JsonNode.Parse(File.ReadAllText(contract))!.AsObject();
        change(root);
        root["semanticHash"] = TisiliaHash.SemanticHash(root);
        File.WriteAllText(Path.Combine(_dir, name), root.ToJsonString());
        return name;
    }

    [Fact]
    public void Diff_says_a_change_once_and_then_the_places_it_was_found_in()
    {
        var fixtures = Path.Combine(FixtureTests.RepoRoot(), "tests", "fixtures");
        var sample = Path.Combine(fixtures, "sample-api.contract.json");
        static string[] Lines(string text) => [.. text.Split('\n').Select(line => line.TrimEnd('\r'))];

        // one response case loses a header and gains another
        var replaced = ChangedContract(sample, "replaced.json", root => root["operations"]![0]!["responses"]![0]!["exposedHeaders"] = new JsonArray("retry-after"));
        var text = Run("diff", "--old", sample, "--new", replaced);
        Assert.Equal(ExitCodes.DiffMismatch, text.ExitCode);
        var lines = Lines(text.Stdout);
        Assert.StartsWith("old: sha256:", lines[0], StringComparison.Ordinal);
        Assert.StartsWith("new: sha256:", lines[1], StringComparison.Ordinal);
        Assert.NotEqual(lines[0][5..], lines[1][5..]);
        Assert.Equal(
            [
                "breaking:",
                "  no longer exposes header 'etag'",
                "    users.get: response case 'users.get.ok'",
                "review required:",
                "  exposes header 'retry-after'; review its data and browser-safe hydration policy",
                "    users.get: response case 'users.get.ok'",
                "BREAKING: 1 breaking change(s), 1 to review",
                "",
            ],
            lines[2..]);

        // every response case of an exported contract gains a header: one change, and the places beyond the first five are counted
        var exported = Path.Combine(fixtures, "minimal-api.contract.json");
        var places = 0;
        var everywhere = ChangedContract(exported, "everywhere.json", root =>
        {
            foreach (var response in root["operations"]!.AsArray().SelectMany(operation => operation!["responses"]!.AsArray()))
            {
                var headers = (response!["exposedHeaders"] as JsonArray ?? []).Select(header => header!.GetValue<string>()).Append("x-request-id").Order(StringComparer.Ordinal);
                response["exposedHeaders"] = new JsonArray([.. headers.Select(header => (JsonNode)header)]);
                places++;
            }
        });
        Assert.True(places > 5, $"the contract has {places} response cases");
        var many = Run("diff", "--old", exported, "--new", everywhere);
        Assert.Equal(ExitCodes.Success, many.ExitCode);
        lines = Lines(many.Stdout);
        Assert.Equal("review required:", lines[2]);
        Assert.Equal("  exposes header 'x-request-id'; review its data and browser-safe hydration policy", lines[3]);
        Assert.All(lines[4..9], line => Assert.Matches("^    [^ ]+: response case '[^']+'$", line));
        Assert.Equal([$"    and {places - 5} more (--format json lists every one)", "REVIEW REQUIRED: 1 change(s) to review", ""], lines[9..]);

        // as JSON every place is an entry, and the entries of one change say the same cause
        var json = Run("diff", "--old", exported, "--new", everywhere, "--format", "json");
        Assert.Equal(ExitCodes.Success, json.ExitCode);
        var entries = JsonNode.Parse(json.Stdout)!["result"]!["reviewRequired"]!.AsArray();
        Assert.Equal(places, entries.Count);
        Assert.All(entries, entry =>
        {
            Assert.Equal("exposes header 'x-request-id'; review its data and browser-safe hydration policy", entry!["cause"]!.GetValue<string>());
            Assert.Matches("^response case '[^']+'$", entry["place"]!.GetValue<string>());
            Assert.Equal($"{entry["place"]!.GetValue<string>()} {entry["cause"]!.GetValue<string>()}", entry["message"]!.GetValue<string>());
        });
        Assert.Equal(places, entries.Select(entry => (entry!["id"]!.GetValue<string>(), entry["place"]!.GetValue<string>())).Distinct().Count());
    }

    [Fact]
    public void Diff_ends_with_what_the_comparison_found_and_exits_by_it()
    {
        var contract = Path.Combine(FixtureTests.RepoRoot(), "tests", "fixtures", "sample-api.contract.json");
        string Changed(string name, Action<JsonObject> change) => ChangedContract(contract, name, change);

        var same = Run("diff", "--old", contract, "--new", contract);
        Assert.Equal(ExitCodes.Success, same.ExitCode);
        Assert.EndsWith("OK", same.Stdout.TrimEnd(), StringComparison.Ordinal);

        // a change no rule classifies is for a reader to judge: the command succeeds, and does not call it OK
        var review = Run("diff", "--old", contract, "--new", Changed("review.json", root => root["operations"]![0]!["tags"] = new JsonArray("accounts")));
        Assert.Equal(ExitCodes.Success, review.ExitCode);
        Assert.EndsWith("REVIEW REQUIRED: 1 change(s) to review", review.Stdout.TrimEnd(), StringComparison.Ordinal);

        var breaking = Changed("breaking.json", root =>
        {
            root["operations"]![0]!["tags"] = new JsonArray("accounts");
            root["operations"]![0]!["responses"]![0]!["exposedHeaders"] = new JsonArray();
        });
        var text = Run("diff", "--old", contract, "--new", breaking);
        Assert.Equal(ExitCodes.DiffMismatch, text.ExitCode);
        Assert.EndsWith("BREAKING: 1 breaking change(s), 1 to review", text.Stdout.TrimEnd(), StringComparison.Ordinal);

        // as JSON the output is the one document, with the same three lists
        var json = Run("diff", "--old", contract, "--new", breaking, "--format", "json");
        Assert.Equal(ExitCodes.DiffMismatch, json.ExitCode);
        var result = JsonNode.Parse(json.Stdout)!["result"]!;
        Assert.Equal("response-header-removed", Assert.Single(result["breaking"]!.AsArray())!["kind"]!.GetValue<string>());
        Assert.Equal("operation-changed", Assert.Single(result["reviewRequired"]!.AsArray())!["kind"]!.GetValue<string>());
        Assert.Empty(result["compatible"]!.AsArray());
    }

    [Fact]
    public void Export_does_not_point_at_the_diagnostics_of_an_earlier_run()
    {
        // a project that was never built: `dotnet run --no-build` ends before the application starts, so this run writes no
        // diagnostics, and the file of an earlier run lies under the name this run would use
        var app = Path.Combine(_dir, "app");
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "app.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net$(BundledNETCoreAppTargetFrameworkVersion)</TargetFramework></PropertyGroup></Project>");
        var earlier = Path.Combine(app, "tisilia.contract.json.diagnostics.json");
        File.WriteAllText(earlier, """[{"code":"TIS1001","severity":"error","message":"an error of an earlier run","path":"/format"}]""");

        var result = Run("export", "--project", "app", "--allow-execute-project", "--no-build");
        Assert.Equal(ExitCodes.ExternalProcessFailed, result.ExitCode);
        Assert.False(File.Exists(earlier), "the diagnostics of an earlier run are still there, under the name of this run's");
        Assert.DoesNotContain(earlier, result.Stderr, StringComparison.Ordinal);
        Assert.Contains("before it wrote diagnostics", result.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// An application as far as <c>dotnet run --no-build</c> sees one, in the folder app: a project with a command to run. Node plays the application, and does what
    /// <paramref name="script"/> says.
    /// </summary>
    private void PlaceApplication(string script)
    {
        var app = Path.Combine(_dir, "app");
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "app.proj"), """
            <Project>
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <RunCommand>node</RunCommand>
                <RunArguments>"$(MSBuildProjectDirectory)/app.mjs"</RunArguments>
              </PropertyGroup>
              <Target Name="ComputeRunArguments" />
            </Project>
            """);
        File.WriteAllText(Path.Combine(app, "app.mjs"), "import { writeFileSync } from 'node:fs';\n" + script);
    }

    /// <summary>The export host sets the exit code 3, and a Main that ends with <c>return 0</c> replaces it.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void Export_reports_the_errors_of_the_application_whatever_its_Main_returns(int returned)
    {
        PlaceApplication($$"""
            writeFileSync(process.env.TISILIA_EXPORT_DIAGNOSTICS, '[{"code":"TIS3005","severity":"warning","message":"w"},{"code":"TIS3005","severity":"error","message":"e"}]');
            process.exit({{returned}});
            """);
        var contract = Path.Combine(_dir, "app", "tisilia.contract.json");
        File.WriteAllText(contract, "{}");
        var result = Run("export", "--project", "app", "--allow-execute-project", "--no-build");
        Assert.Equal(ExitCodes.SemanticOrUnsupported, result.ExitCode);
        Assert.Contains("the application was not exported: 1 error(s), see ", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("tisilia.contract.json.diagnostics.json", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("AddTisilia", result.Stderr, StringComparison.Ordinal);
        Assert.Equal("{}", File.ReadAllText(contract));
    }

    [Theory]
    // what fails as the application stops, or a Main with an exit code of its own, says nothing about the contract
    [InlineData("""writeFileSync(process.env.TISILIA_EXPORT_DIAGNOSTICS, '[]'); writeFileSync(process.env.TISILIA_EXPORT_OUTPUT, '{"format":"x"}'); process.exit(1);""", ExitCodes.Success, "after that the application exited with 1")]
    // a write that ended early, such as on a full disk: the export host sets 6, and Main returns 0
    [InlineData("""writeFileSync(process.env.TISILIA_EXPORT_DIAGNOSTICS, '[]'); writeFileSync(process.env.TISILIA_EXPORT_OUTPUT, '{"format":'); process.exit(0);""", ExitCodes.ExternalProcessFailed, "did not write the contract, in which it found no error")]
    // a Main that catches what ends it, or an application without Tisilia that ends by itself
    [InlineData("process.exit(0);", ExitCodes.ExternalProcessFailed, "It ended before it had started, or it does not call AddTisilia")]
    [InlineData("process.exit(1);", ExitCodes.ExternalProcessFailed, "export host exited with 1 before it wrote diagnostics; the application's output above says why")]
    public void Export_ends_by_what_the_application_wrote(string script, int exitCode, string said)
    {
        PlaceApplication(script);
        var result = Run("export", "--project", "app", "--allow-execute-project", "--no-build");
        Assert.Equal(exitCode, result.ExitCode);
        Assert.Contains(said, result.Stderr, StringComparison.Ordinal);
        Assert.Equal(exitCode == ExitCodes.Success, File.Exists(Path.Combine(_dir, "app", "tisilia.contract.json")));
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "app"), "*.exporting"));
    }

    [Theory]
    [InlineData(0, ExitCodes.SemanticOrUnsupported)]
    [InlineData(1, ExitCodes.Success)]
    public void Doctor_exits_by_its_report_whatever_the_Main_of_the_application_returns(int returned, int reported)
    {
        PlaceApplication($$"""
            writeFileSync(process.env.TISILIA_DOCTOR_OUTPUT, JSON.stringify({ format: 'tisilia.doctor-report', version: '{{TisiliaJson.DraftVersion}}', exitCode: {{reported}} }));
            process.exit({{returned}});
            """);
        var result = Run("doctor", "--project", "app", "--allow-execute-project", "--no-build", "--format", "json");
        Assert.Equal(reported, result.ExitCode);
        Assert.Equal(reported, JsonNode.Parse(result.Stdout)!["exitCode"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(0xF8)]
    [InlineData(0x8A2D, 0x5B9A)]
    public void Export_forwards_what_the_build_says_outside_ASCII_as_it_is(params int[] codePoints)
    {
        // a build that fails with a message outside ASCII, in a folder named likewise. The .NET CLI writes both as UTF-8 whatever
        // the console's code page is, and on Windows .NET reads a child's output in that code page unless it is told otherwise
        var word = string.Concat(codePoints.Select(char.ConvertFromUtf32));
        var app = Path.Combine(_dir, word);
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "app.proj"),
            $"<Project DefaultTargets=\"Build\"><Target Name=\"Restore\" /><Target Name=\"Build\"><Error Text=\"no {word} here\" /></Target></Project>");

        var result = Run("export", "--project", word, "--allow-execute-project");
        Assert.Equal(ExitCodes.ExternalProcessFailed, result.ExitCode);
        Assert.Contains($"error : no {word} here", result.Stderr, StringComparison.Ordinal);
        // the separator after the name as well: read in a double-byte code page, the name's last byte and the separator are one character
        Assert.Contains(Path.DirectorySeparatorChar + word + Path.DirectorySeparatorChar + "app.proj", result.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Conformance_finds_an_application_under_a_folder_named_outside_ASCII(bool byProjectFile)
    {
        PlaceCompiledClient();
        // an application as far as this goes: a project whose TargetPath is a file that exists
        var word = string.Concat(new[] { 0x8A2D, 0x5B9A }.Select(char.ConvertFromUtf32));
        var app = Path.Combine(_dir, word);
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "app.proj"),
            "<Project><PropertyGroup><TargetPath>$([System.IO.Path]::Combine($(MSBuildProjectDirectory), 'app.dll'))</TargetPath></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(app, "app.dll"), "not an assembly");

        // `dotnet msbuild -getProperty:TargetPath` answers in UTF-8 as well. Neither runner starts, as nothing here is an
        // application: the command gets that far only once it has found the file the path names
        var result = Run("conformance", "--config", "tisilia.json", "--project", byProjectFile ? Path.Combine(word, "app.proj") : word, "--allow-execute-adapters", "--no-build", "--operation", "users.get");
        Assert.DoesNotContain("Unhandled exception", result.Stderr, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.ExternalProcessFailed, result.ExitCode);
        Assert.DoesNotContain("could not resolve the application's TargetPath", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("tisilia conformance: session ", result.Stderr, StringComparison.Ordinal);
    }

    /// <summary>The evidence names the assemblies the contract names: conformance has to run the configuration that export ran, and both take Debug by default.</summary>
    [Theory]
    [InlineData(null, "Debug")]
    [InlineData("Release", "Release")]
    public void Conformance_builds_and_starts_the_application_in_the_configuration_it_is_given(string? given, string used)
    {
        PlaceCompiledClient();
        Directory.CreateDirectory(Path.Combine(_dir, "app"));
        File.WriteAllText(Path.Combine(_dir, "app", "app.proj"), """
            <Project DefaultTargets="Build">
              <PropertyGroup><TargetPath>$([System.IO.Path]::Combine($(MSBuildProjectDirectory), 'bin', $(Configuration), 'app.dll'))</TargetPath></PropertyGroup>
              <Target Name="Restore" />
              <Target Name="Build"><WriteLinesToFile File="$(TargetPath)" Lines="not an assembly" /></Target>
            </Project>
            """);
        (int ExitCode, string Stdout, string Stderr) Conformance(params string[] more)
            => Run(["conformance", "--config", "tisilia.json", "--project", "app", "--allow-execute-adapters", "--operation", "users.get", .. given is null ? [] : new[] { "--configuration", given }, .. more]);
        var before = Conformance("--no-build");
        Assert.Equal(ExitCodes.ExternalProcessFailed, before.ExitCode);
        Assert.Contains($"the application is not built in configuration '{used}': there is no ", before.Stderr, StringComparison.Ordinal);

        // nothing here is an application, so neither runner starts: the command gets to them once it has found the file
        var result = Conformance();
        Assert.Contains("tisilia conformance: session ", result.Stderr, StringComparison.Ordinal);
        Assert.Equal([used], Directory.GetDirectories(Path.Combine(_dir, "app", "bin")).Select(Path.GetFileName));
    }

    /// <summary><c>dotnet run</c>, and with it export, starts a project that lists one framework, whose TargetPath MSBuild gives for that framework only.</summary>
    [Theory]
    [InlineData(" net11.0 ", "tisilia conformance: session ")]
    [InlineData("net10.0;net11.0", "the project has several target frameworks (net10.0, net11.0)")]
    [InlineData("", "could not resolve the application's TargetPath: the project has none")]
    public void Conformance_takes_a_project_that_lists_one_target_framework(string frameworks, string said)
    {
        PlaceCompiledClient();
        var app = Path.Combine(_dir, "app");
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "app.proj"), $$"""
            <Project>
              <PropertyGroup><TargetFrameworks>{{frameworks}}</TargetFrameworks></PropertyGroup>
              <PropertyGroup Condition="'$(TargetFramework)' != ''"><TargetPath>$([System.IO.Path]::Combine($(MSBuildProjectDirectory), '$(TargetFramework).dll'))</TargetPath></PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(app, "net11.0.dll"), "not an assembly");
        var result = Run("conformance", "--config", "tisilia.json", "--project", "app", "--allow-execute-adapters", "--no-build", "--operation", "users.get");
        Assert.Equal(ExitCodes.ExternalProcessFailed, result.ExitCode);
        Assert.Contains(said, result.Stderr, StringComparison.Ordinal);
    }

    /// <summary>The fixture project with the files of a compiled client, which conformance only starts.</summary>
    private void PlaceCompiledClient()
    {
        InitFixtureProject();
        PlaceModuleAssemblies();
        Directory.CreateDirectory(Path.Combine(_dir, "web", "generated"));
        File.WriteAllText(Path.Combine(_dir, "web", "generated", "index.js"), "");
        File.WriteAllText(Path.Combine(_dir, "web", "generated", "registry.js"), "");
    }

    /// <summary>The assemblies the contract's modules name are not here: a file stands at each one's path, with its digest in the contract.</summary>
    private void PlaceModuleAssemblies()
    {
        var contractPath = Path.Combine(_dir, "api", "tisilia.contract.json");
        var contract = JsonNode.Parse(File.ReadAllText(contractPath))!;
        var placeholder = "not an assembly"u8.ToArray();
        foreach (var artifact in contract["modules"]!.AsArray().SelectMany(module => module!["artifacts"]!.AsArray()).Where(artifact => artifact!["target"]!.GetValue<string>() == "dotnet"))
        {
            var file = Path.Combine(_dir, "api", artifact!["path"]!.GetValue<string>());
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, placeholder);
            artifact["digest"] = TisiliaHash.Sha256OfBytes(placeholder);
        }

        File.WriteAllText(contractPath, contract.ToJsonString(TisiliaJson.IndentedOptions) + "\n");
        Assert.Equal(ExitCodes.Success, Run("hash", "--contract", contractPath, "--write").ExitCode);
    }

    [Fact]
    public void Conformance_takes_generated_TypeScript_that_nothing_compiled()
    {
        InitFixtureProject();
        PlaceModuleAssemblies();
        File.WriteAllText(Path.Combine(_dir, "app.proj"), "<Project />");
        (int ExitCode, string Stdout, string Stderr) Conformance() => Run("conformance", "--config", "tisilia.json", "--project", "app.proj", "--allow-execute-adapters", "--no-build");
        var before = Conformance();
        Assert.Equal(ExitCodes.SemanticOrUnsupported, before.ExitCode);
        Assert.Contains("no generated client under", before.Stdout + before.Stderr, StringComparison.Ordinal);

        // compiling it is part of the run, and takes the TypeScript of the project; here is none
        Assert.Equal(ExitCodes.Success, Run("generate", "--config", "tisilia.json").ExitCode);
        var generated = Conformance();
        Assert.Equal(ExitCodes.ConfigOrSchema, generated.ExitCode);
        Assert.Contains("install typescript in the project", generated.Stdout + generated.Stderr, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "web"), "*.js", SearchOption.AllDirectories));
    }

    [Fact]
    public void A_file_the_command_cannot_write_is_a_diagnostic_not_a_crash()
    {
        InitFixtureProject();
        // a file where the output's parent folder belongs: creating the output fails on every platform
        File.WriteAllText(Path.Combine(_dir, "web"), "not a folder");
        var result = Run("generate", "--config", "tisilia.json", "--format", "json");
        Assert.Equal(ExitCodes.ConfigOrSchema, result.ExitCode);
        var report = System.Text.Json.Nodes.JsonNode.Parse(result.Stdout)!;
        Assert.False(report["ok"]!.GetValue<bool>());
        Assert.Equal(Generator.Diagnostics.TisiliaCodes.OutputPath, report["diagnostics"]![0]!["code"]!.GetValue<string>());
        Assert.DoesNotContain("Unhandled exception", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Hash_preview_matches_write_with_stale_profile_fingerprints()
    {
        InitFixtureProject();
        var path = Path.Combine(_dir, "api", "tisilia.contract.json");
        var contract = JsonNode.Parse(File.ReadAllText(path))!;
        contract["profiles"]![0]!["fingerprint"] = contract["profiles"]![1]!["fingerprint"]!.DeepClone();
        var stale = contract.ToJsonString();
        File.WriteAllText(path, stale);
        var preview = Run("hash", "--contract", path, "--format", "json");
        Assert.Equal(ExitCodes.Success, preview.ExitCode);
        Assert.Equal(stale, File.ReadAllText(path));
        var written = Run("hash", "--contract", path, "--write", "--format", "json");
        Assert.Equal(ExitCodes.Success, written.ExitCode);
        var expected = JsonNode.Parse(File.ReadAllText(path))!["semanticHash"]!.GetValue<string>();
        Assert.Contains(expected, written.Stdout, StringComparison.Ordinal);
        Assert.Contains(expected, preview.Stdout, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("registry")]
    public void Non_object_documents_report_schema_errors(string document)
    {
        var path = Path.Combine(_dir, "array.json");
        File.WriteAllText(path, "[]");
        var result = document == "hash"
            ? Run("hash", "--contract", path, "--format", "json")
            : Run("explorer", "build", "--registry", path, "--allow-execute-build", "--format", "json");
        Assert.Equal(ExitCodes.ConfigOrSchema, result.ExitCode);
        var payload = JsonNode.Parse(result.Stdout)!;
        Assert.False(payload["ok"]!.GetValue<bool>());
        Assert.NotEmpty(payload["diagnostics"]!.AsArray());
    }

    [Theory]
    [InlineData("demo/../../../outside", ExitCodes.SemanticOrUnsupported)]
    [InlineData("demo/../..", ExitCodes.SemanticOrUnsupported)]
    [InlineData("demo/..", ExitCodes.SemanticOrUnsupported)]
    [InlineData("demo/money", ExitCodes.SafetyPolicyViolation)]
    public void Explorer_build_refuses_a_module_id_that_leaves_the_bundle(string id, int exitCode)
    {
        const string script = "export {};\n";
        File.WriteAllText(Path.Combine(_dir, "browser.js"), script);
        Directory.CreateDirectory(Path.Combine(_dir, "explorer"));
        File.WriteAllText(Path.Combine(_dir, "explorer", "package.json"), """{"name":"explorer","version":"1.0.0","scripts":{"build":"exit 1"}}""");
        var manifest = new JsonObject
        {
            ["format"] = "tisilia.codec-manifest",
            ["version"] = "0.1",
            ["module"] = new JsonObject
            {
                ["id"] = id,
                ["version"] = "1.0.0",
                ["abi"] = "0.1",
                ["artifacts"] = new JsonArray(new JsonObject { ["target"] = "browser", ["path"] = "browser.js", ["digest"] = TisiliaHash.Sha256OfBytes(Encoding.UTF8.GetBytes(script)) }),
                ["exports"] = new JsonArray(new JsonObject { ["name"] = "marker", ["role"] = "codec", ["targets"] = new JsonArray("browser") }),
                ["dependencyIds"] = new JsonArray(),
                ["license"] = "MIT",
                ["noticeFiles"] = new JsonArray(),
            },
        };
        foreach (var name in new[] { "bindings", "codecs", "types", "wires", "equivalences", "projections", "comparers", "binders", "resultAdapters" })
        {
            manifest[name] = new JsonArray();
        }

        File.WriteAllText(Path.Combine(_dir, "manifest.json"), manifest.ToJsonString());
        File.WriteAllText(Path.Combine(_dir, "registry.json"), new JsonObject
        {
            ["format"] = "tisilia.explorer-registry",
            ["version"] = "0.1",
            ["explorer"] = "explorer",
            ["modules"] = new JsonArray(new JsonObject { ["manifest"] = "manifest.json", ["digest"] = TisiliaHash.Sha256OfFile(Path.Combine(_dir, "manifest.json")), ["root"] = "." }),
        }.ToJsonString());

        // refused before the build script would run; an id that names a folder of the bundle gets as far as the flag that allows the build
        var result = Run("explorer", "build", "--registry", "registry.json", "--format", "json");
        Assert.True(exitCode == result.ExitCode, result.Stdout + result.Stderr);
        Assert.Equal(exitCode == ExitCodes.SemanticOrUnsupported, result.Stdout.Contains("names a folder outside the bundle", StringComparison.Ordinal));
    }

    [Fact]
    public void Generate_rejects_duplicate_manifest_paths_without_modifying_output()
    {
        InitFixtureProject();
        Assert.Equal(ExitCodes.Success, Run("generate", "--config", "tisilia.json").ExitCode);
        var path = Path.Combine(_dir, "web", "generated", "tisilia.generation-manifest.json");
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        var files = manifest["files"]!.AsArray();
        files.Add(files[0]!.DeepClone());
        var text = manifest.ToJsonString();
        File.WriteAllText(path, text);
        foreach (var force in new[] { false, true })
        {
            var result = Run(["generate", "--config", "tisilia.json", "--format", "json", .. force ? new[] { "--force" } : []]);
            Assert.Equal(ExitCodes.ConfigOrSchema, result.ExitCode);
            Assert.Contains(Generator.Diagnostics.TisiliaCodes.GenerationManifest, result.Stdout, StringComparison.Ordinal);
            Assert.Equal(text, File.ReadAllText(path));
        }
    }

    [Fact]
    public void Generate_names_a_manifest_it_cannot_read_with_or_without_force()
    {
        InitFixtureProject();
        Assert.Equal(ExitCodes.Success, Run("generate", "--config", "tisilia.json").ExitCode);
        // what an earlier Tisilia leaves in the output directory: a manifest of another format version
        var manifestPath = Path.Combine(_dir, "web", "generated", "tisilia.generation-manifest.json");
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest["version"] = "0.3";
        File.WriteAllText(manifestPath, manifest.ToJsonString());

        // without the manifest, generated files cannot be told from the user's: --force does not get past it
        foreach (var force in new[] { false, true })
        {
            var result = Run(["generate", "--config", "tisilia.json", "--format", "json", .. force ? new[] { "--force" } : []]);
            Assert.Equal(ExitCodes.ConfigOrSchema, result.ExitCode);
            var diagnostics = System.Text.Json.Nodes.JsonNode.Parse(result.Stdout)!["diagnostics"]!.AsArray();
            Assert.All(diagnostics, d => Assert.EndsWith(Path.Combine("web", "generated", "tisilia.generation-manifest.json"), d!["file"]!.GetValue<string>(), StringComparison.Ordinal));
            Assert.Contains(diagnostics, d => d!["code"]!.GetValue<string>() == Generator.Diagnostics.TisiliaCodes.GenerationManifest);
        }
    }

    [Theory]
    [InlineData("no-such.evidence.json")]
    [InlineData("broken.evidence.json")]
    public void Evidence_that_cannot_be_read_fails_check_as_it_fails_generate(string evidence)
    {
        InitFixtureProject();
        File.WriteAllText(Path.Combine(_dir, "broken.evidence.json"), "{");
        Assert.Equal(ExitCodes.Success, Run("generate", "--config", "tisilia.json").ExitCode);
        foreach (var command in new[] { "generate", "check" })
        {
            var result = Run(command, "--config", "tisilia.json", "--evidence", evidence, "--trusted-issuer", "ci");
            Assert.Equal(ExitCodes.ConfigOrSchema, result.ExitCode);
            Assert.Contains(evidence, result.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("up to date", result.Stdout, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Check_without_the_evidence_of_a_qualified_output_says_to_pass_it_rather_than_generate()
    {
        InitFixtureProject();
        // evidence that qualifies users.get, as conformance writes it, and an output generated with it
        var bag = new Generator.Diagnostics.DiagnosticBag();
        var loaded = Generator.Validation.ContractLoader.Load(File.ReadAllText(Path.Combine(_dir, "api", "tisilia.contract.json")), bag)!;
        var index = Generator.Validation.SemanticValidator.Validate(loaded, bag)!;
        var (node, evidence) = ConformanceTests.SyntheticEvidence(index, Generator.Closure.ContractClosure.Compute(index, ["users.get"]));
        File.WriteAllText(Path.Combine(_dir, "api", "tisilia.evidence.json"), node.ToJsonString(TisiliaJson.Options));
        string[] withEvidence = ["--evidence", "api/tisilia.evidence.json", "--trusted-issuer", "ci"];
        Assert.Equal(ExitCodes.Success, Run(["generate", "--config", "tisilia.json", .. withEvidence]).ExitCode);
        Assert.Equal(ExitCodes.Success, Run(["check", "--config", "tisilia.json", .. withEvidence]).ExitCode);

        // without it, check plans users.get unqualified and the manifest differs; generating, the usual advice, would drop the
        // qualification, so check names the evidence instead
        var text = Run("check", "--config", "tisilia.json");
        Assert.Equal(ExitCodes.DiffMismatch, text.ExitCode);
        Assert.Contains("warning TIS1604 [SV46]: the manifest records 1 operation as qualified by conformance evidence, but check got no --evidence, so it plans it unqualified", text.Stdout, StringComparison.Ordinal);
        Assert.Contains("; check with that evidence before you generate:", text.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("run generate", text.Stdout, StringComparison.Ordinal);
        var report = System.Text.Json.Nodes.JsonNode.Parse(Run("check", "--config", "tisilia.json", "--format", "json").Stdout)!;
        var warning = Assert.Single(report["diagnostics"]!.AsArray(), d => d!["code"]!.GetValue<string>() == Generator.Diagnostics.TisiliaCodes.CoverageNotQualified)!;
        Assert.EndsWith(Path.Combine("web", "generated", "tisilia.generation-manifest.json"), warning["file"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(evidence.Id, Assert.Single(warning["relatedIds"]!.AsArray())!.GetValue<string>());

        // an output generated without evidence has no qualification to lose: a difference there is still "run generate"
        Assert.Equal(ExitCodes.Success, Run("generate", "--config", "tisilia.json").ExitCode);
        File.AppendAllText(Path.Combine(_dir, "web", "generated", "index.ts"), "// edited\n");
        var plain = Run("check", "--config", "tisilia.json");
        Assert.Equal(ExitCodes.DiffMismatch, plain.ExitCode);
        Assert.Contains("run generate:", plain.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("TIS1604", plain.Stdout, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("watch", "--config", "tisilia.json", "--runs", "two")]
    [InlineData("watch", "--config", "tisilia.json", "--debounce-ms", "-5")]
    [InlineData("conformance", "--config", "tisilia.json", "--project", ".", "--allow-execute-adapters", "--cases", "1e3")]
    [InlineData("export", "--project", ".", "--allow-execute-project", "--timeout", "0")]
    [InlineData("validate", "--contract", "c.json", "--format", "jsn")]
    public void A_mistyped_option_value_is_a_usage_error_not_a_default(params string[] args)
    {
        var result = Run(args);
        Assert.Equal(ExitCodes.ConfigOrSchema, result.ExitCode);
        Assert.Contains("usage: ", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception", result.Stderr, StringComparison.Ordinal);
    }
}
