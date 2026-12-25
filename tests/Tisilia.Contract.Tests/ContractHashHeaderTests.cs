using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Bindings;
using Tisilia.AspNetCore.Codecs;
using Tisilia.AspNetCore.Export;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Validation;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// The response header that names the contract, in the application that serves: the hash is computed once after the start, without the
/// files of the codec modules, or read from the contract that was exported, and an export that fails costs the header and nothing else.
/// </summary>
public sealed class ContractHashHeaderTests : IDisposable
{
    private const string Header = "x-tisilia-contract";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    // the content root of the applications
    private readonly string _dir = Directory.CreateTempSubdirectory("tisilia-hash-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task The_hash_is_computed_after_the_start_and_no_request_computes_it()
    {
        var descriptions = new Descriptions();
        await using var app = await StartAsync(descriptions: descriptions);
        await WaitForAsync(() => descriptions.Reads == 1);

        using var client = Client(app);
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < 3; i++)
        {
            using var response = await client.GetAsync("/items", TestContext.Current.CancellationToken);
            hashes.Add(response.Headers.GetValues(Header).Single());
        }

        Assert.Equal(1, descriptions.Reads);
        Assert.Equal(ContractHash(app), Assert.Single(hashes));
    }

    [Fact]
    public async Task A_response_that_is_ready_before_the_hash_waits_for_it_and_other_endpoints_do_not()
    {
        using var release = new ManualResetEventSlim();
        await using var app = await StartAsync(descriptions: new Descriptions { OnRead = () => release.Wait(Patience) });
        using var client = Client(app);
        var pending = client.GetAsync("/items", TestContext.Current.CancellationToken);
        using (var health = await client.GetAsync("/health", TestContext.Current.CancellationToken))
        {
            Assert.True(health.IsSuccessStatusCode);
        }

        Assert.NotSame(pending, await Task.WhenAny(pending, Task.Delay(300, TestContext.Current.CancellationToken)));
        release.Set();
        using var response = await pending;
        Assert.Equal(ContractHash(app), response.Headers.GetValues(Header).Single());
    }

    [Theory]
    [InlineData("codec")]
    [InlineData("behavior")]
    [InlineData("resolver")]
    public async Task A_published_application_without_the_module_files_answers_with_the_hash_of_the_contract(string module)
    {
        await using var project = await StartAsync(module: module, file: () => [1, 2, 3]);
        await using var published = await StartAsync(module: module, file: () => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "modules", "missing", "codec.js")));
        using var client = Client(published);
        using var response = await client.GetAsync("/items", TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}");
        Assert.Equal(ContractHash(project), response.Headers.GetValues(Header).Single());

        // the contract itself pins the files, so its export says which one is missing: once, although two targets share it
        var export = published.Services.GetRequiredService<TisiliaContractExporter>().Export();
        Assert.Null(export.Text);
        var error = Assert.Single(export.Diagnostics.Items, d => d.Severity == Generator.Diagnostics.DiagnosticSeverity.Error);
        Assert.Equal("SV44", error.Rule);
        Assert.Contains("module 'test.module' artifact 'modules/missing/codec.js' cannot be read (DirectoryNotFoundException: ", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_artifact_with_neither_a_digest_nor_bytes_is_an_error_in_every_registration()
    {
        foreach (var module in new[] { "codec", "behavior", "resolver" })
        {
            await using var app = await StartAsync(module: module, file: null);
            var export = app.Services.GetRequiredService<TisiliaContractExporter>().Export();
            Assert.Contains(export.Diagnostics.Items, d => d.Rule == "SV44" && d.Message.Contains("has neither a digest nor bytes", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_contract_that_cannot_be_exported_costs_the_header_and_is_logged_once()
    {
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        await using var app = await StartAsync(logs: logs, twice: true);
        await AssertServedWithoutHeaderAsync(app);
        var (level, message) = Assert.Single(logs);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains($"the responses of 'hash-header' do not carry '{Header}'", message, StringComparison.Ordinal);
        Assert.Contains("SV02", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_exception_in_the_export_costs_the_header_and_is_logged_once()
    {
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        var descriptions = new Descriptions { OnRead = () => throw new FormatException("broken provider") };
        await using var app = await StartAsync(logs: logs, descriptions: descriptions);
        await AssertServedWithoutHeaderAsync(app);
        Assert.Equal(1, descriptions.Reads);
        var (level, message) = Assert.Single(logs);
        Assert.Equal(LogLevel.Error, level);
        Assert.Contains($"the responses of 'hash-header' do not carry '{Header}'", message, StringComparison.Ordinal);
        Assert.Contains("broken provider", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_application_that_stops_during_the_computation_logs_no_error()
    {
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        using var release = new ManualResetEventSlim();
        using var left = new ManualResetEventSlim();
        var descriptions = new Descriptions
        {
            OnRead = () =>
            {
                release.Wait(Patience);
                left.Set();
                throw new ObjectDisposedException("services");
            },
        };
        await using var app = await StartAsync(logs: logs, descriptions: descriptions);
        await WaitForAsync(() => descriptions.Reads == 1);
        await app.StopAsync(TestContext.Current.CancellationToken);
        release.Set();
        Assert.True(left.Wait(Patience, TestContext.Current.CancellationToken));
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Empty(logs);
    }

    [Fact]
    public async Task A_group_that_cannot_be_exported_leaves_the_other_groups_their_header()
    {
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        await using var app = await StartAsync(logs: logs, groups: true);
        using var client = Client(app);
        using var items = await client.GetAsync("/items", TestContext.Current.CancellationToken);
        Assert.Equal(Hash(app.Services.GetRequiredService<TisiliaContractExporter>().ExportGroup("public")), items.Headers.GetValues("x-group").Single());
        using var opaque = await client.GetAsync("/opaque", TestContext.Current.CancellationToken);
        Assert.True(opaque.IsSuccessStatusCode);
        Assert.False(opaque.Headers.Contains("x-group"));
        var (level, message) = Assert.Single(logs);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains("the responses of 'staff-api' do not carry 'x-group'", message, StringComparison.Ordinal);
    }

    /// <summary>The hash is computed without writing the contract, and still only for one that export would write: an operation id is checked by the schema, a documentation entry by the rules.</summary>
    [Theory]
    [InlineData("items again", "items.get")]
    [InlineData("again.get", "nothing")]
    public async Task A_contract_that_only_the_last_checks_refuse_costs_the_header(string operationId, string documented)
    {
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        await using var app = await StartAsync(logs: logs, map: app => app.MapGet("/again", () => TypedResults.Ok(1)).WithTisiliaOperation(operationId), configure: o => o.Documentation[documented] = ("a", "b"));
        var errors = app.Services.GetRequiredService<TisiliaContractExporter>().Export().Diagnostics.Items.Count(d => d.Severity == DiagnosticSeverity.Error);
        Assert.NotEqual(0, errors);
        await AssertServedWithoutHeaderAsync(app);
        Assert.Contains($"because its contract cannot be exported ({errors} errors", Assert.Single(logs).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_hash_of_an_exported_contract_is_read_and_not_computed()
    {
        var hash = await WriteContractAsync("tisilia.contract.json");
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        var descriptions = new Descriptions();
        await using var app = await StartAsync(logs: logs, descriptions: descriptions, configure: o => o.ExportedContracts.Add("tisilia.contract.json"));
        Assert.Equal(hash, await HeaderAsync(app, "/items"));
        Assert.Equal(0, descriptions.Reads);
        Assert.Empty(logs);
    }

    /// <summary>The application of this test cannot export its staff group (SV05), nor the contract of all operations: it answers from the files alone.</summary>
    [Fact]
    public async Task Each_header_takes_the_exported_contract_of_its_api()
    {
        string[] files = [Write("all.json", "hash-header", 'a', "items.get", "opaque.get"), Write("public.json", "public-api", 'b', "items.get"), Path.Combine(_dir, Write("staff.json", "staff-api", 'c', "opaque.get"))];
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        await using var app = await StartAsync(logs: logs, groups: true, configure: o =>
        {
            o.EmitSemanticHashHeader = true;
            o.ExportedContracts.AddRange(files);
        });
        Assert.Equal([HashOf('a'), HashOf('b')], [await HeaderAsync(app, "/items"), await HeaderAsync(app, "/items", "x-group")]);
        Assert.Equal([HashOf('a'), HashOf('c')], [await HeaderAsync(app, "/opaque"), await HeaderAsync(app, "/opaque", "x-group")]);
        Assert.Empty(logs);
    }

    [Fact]
    public async Task An_exported_contract_with_other_operations_is_reported_at_the_start()
    {
        var hash = await WriteContractAsync("old.json", app => app.MapGet("/old", () => TypedResults.Ok(1)).WithTisiliaOperation("old.get"));
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        await using var app = await StartAsync(logs: logs, map: app => app.MapGet("/new", () => TypedResults.Ok(1)).WithTisiliaOperation("new.get"), configure: o => o.ExportedContracts.Add("old.json"));
        Assert.Equal(hash, await HeaderAsync(app, "/items"));
        Assert.Null(await HeaderAsync(app, "/new"));
        var (level, message) = Assert.Single(logs);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains("'old.json' is not the contract of this application: the application does not have 'old.get'; the responses carry no hash for 'new.get'.", message, StringComparison.Ordinal);
    }

    /// <summary>The header of one group: that the application has operations of other groups is no difference.</summary>
    [Fact]
    public async Task The_exported_contract_of_one_group_is_compared_with_that_group()
    {
        Write("public.json", "public-api", 'b', "items.get");
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        await using var app = await StartAsync(logs: logs, groups: true, configure: o =>
        {
            (o.EmitSemanticHashHeader, o.ContractGroup, o.GroupSemanticHashHeader) = (true, "public", null);
            o.ExportedContracts.Add("public.json");
        });
        Assert.Equal(HashOf('b'), await HeaderAsync(app, "/items"));
        Assert.Null(await HeaderAsync(app, "/opaque"));
        Assert.Empty(logs);
    }

    [Fact]
    public async Task Development_computes_the_hash_too_and_answers_with_it_where_the_file_has_another()
    {
        var old = await WriteContractAsync("old.json", app => app.MapGet("/old", () => TypedResults.Ok(1)).WithTisiliaOperation("old.get"));
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        using var release = new ManualResetEventSlim();
        await using var app = await StartAsync(logs: logs, environment: "Development", descriptions: new Descriptions { OnRead = () => release.Wait(Patience) }, configure: o => o.ExportedContracts.Add("old.json"));
        // no response waits for the comparison
        Assert.Equal(old, await HeaderAsync(app, "/items"));
        release.Set();
        await WaitForAsync(() => !logs.IsEmpty);
        var own = ContractHash(app);
        Assert.NotEqual(old, own);
        Assert.Equal(own, await HeaderAsync(app, "/items"));
        var (level, message) = Assert.Single(logs);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains($"'old.json' is not the contract of this application: its hash is {old}, and '{Header}' carries that of the application from now on, {own}.", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Development_keeps_the_hash_of_the_file_while_the_application_cannot_be_exported()
    {
        var hash = await WriteContractAsync("tisilia.contract.json");
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        await using var app = await StartAsync(logs: logs, environment: "Development", twice: true, configure: o => o.ExportedContracts.Add("tisilia.contract.json"));
        await WaitForAsync(() => !logs.IsEmpty);
        Assert.Equal(hash, await HeaderAsync(app, "/items"));
        var message = Assert.Single(logs).Message;
        Assert.Contains("'tisilia.contract.json' is not compared with the application, because its contract cannot be exported (1 errors", message, StringComparison.Ordinal);
        Assert.Contains("SV02", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "'file.json': Could not find file")]
    [InlineData("{", "'file.json': ")]
    [InlineData("""{"format":"tisilia.contract","version":"0.0","apiId":"hash-header","semanticHash":"HASH","operations":[{"id":"items.get"}]}""", "'file.json': it is not a contract of version 0.1")]
    [InlineData("""{"format":"tisilia.contract","version":"0.1","apiId":"hash-header","semanticHash":"HASH\r\nx-other: 1","operations":[{"id":"items.get"}]}""", "'file.json': it is not a contract of version 0.1")]
    [InlineData("""{"format":"tisilia.contract","version":"0.1","apiId":"other-api","semanticHash":"HASH","operations":[{"id":"items.get"}]}""", "'file.json': the contract of 'other-api'")]
    public async Task The_hash_is_computed_when_no_file_is_the_contract_of_the_api_and_the_log_says_so(string? text, string reason)
    {
        if (text is not null) { File.WriteAllText(Path.Combine(_dir, "file.json"), text.Replace("HASH", HashOf('a'), StringComparison.Ordinal)); }
        await ComputesAsync(reason, "file.json");
    }

    [Fact]
    public async Task The_hash_is_computed_when_two_files_are_the_contract_of_the_api()
        => await ComputesAsync("'one.json': the contract of 'hash-header'; 'two.json': the contract of 'hash-header'", Write("one.json", "hash-header", 'a', "items.get"), Write("two.json", "hash-header", 'b', "items.get"));

    private async Task ComputesAsync(string reason, params string[] files)
    {
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        await using var app = await StartAsync(logs: logs, configure: o => o.ExportedContracts.AddRange(files));
        Assert.Equal(ContractHash(app), await HeaderAsync(app, "/items"));
        var (level, message) = Assert.Single(logs);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains("the application exports the contract of 'hash-header' itself for its hash, because there is not one exported contract of it: " + reason, message, StringComparison.Ordinal);
    }

    private static string HashOf(char digit) => "sha256:" + new string(digit, 64);

    /// <summary>Writes the members of a contract that a server reads, among others that it skips, and returns the name of the file.</summary>
    private string Write(string file, string apiId, char digit, params string[] operations)
    {
        File.WriteAllText(Path.Combine(_dir, file), JsonSerializer.Serialize(new
        {
            format = TisiliaJson.Formats.Contract,
            version = TisiliaJson.ContractVersion,
            apiId,
            types = new[] { new { id = "a", shape = new { members = new[] { 1, 2 } } } },
            operations = operations.Select(id => new { id, method = "GET", parameters = Array.Empty<string>() }),
            semanticHash = HashOf(digit),
        }));
        return file;
    }

    /// <summary>Writes the contract of an application that has more operations, as <c>tisilia export</c> does, and returns its hash.</summary>
    private async Task<string> WriteContractAsync(string file, Action<WebApplication>? map = null)
    {
        await using var app = await StartAsync(map: map);
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().Export();
        File.WriteAllText(Path.Combine(_dir, file), export.Text);
        return Hash(export);
    }

    private static async Task<string?> HeaderAsync(WebApplication app, string path, string header = Header)
    {
        using var client = Client(app);
        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}");
        return response.Headers.TryGetValues(header, out var values) ? values.Single() : null;
    }

    /// <summary>
    /// An application published as a single file loads its assemblies from memory. Registering the codecs reads the assembly's path, so
    /// without one the application did not even start.
    /// </summary>
    [Fact]
    public void An_assembly_without_a_file_still_has_an_artifact_path()
    {
        var context = new System.Runtime.Loader.AssemblyLoadContext("single-file", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(File.ReadAllBytes(typeof(AdditionalCodecs).Assembly.Location)));
            Assert.Equal("", assembly.Location);
            Assert.Equal("bin/Tisilia.AspNetCore.dll", AdditionalCodecs.AssemblyArtifactPath(AppContext.BaseDirectory, assembly));
        }
        finally
        {
            context.Unload();
        }
    }

    private static async Task AssertServedWithoutHeaderAsync(WebApplication app)
    {
        using var client = Client(app);
        for (var i = 0; i < 3; i++)
        {
            using var response = await client.GetAsync("/items", TestContext.Current.CancellationToken);
            Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}");
            Assert.False(response.Headers.Contains(Header));
        }
    }

    private static HttpClient Client(WebApplication app) => new() { BaseAddress = new Uri(app.Urls.Single()), Timeout = Patience };

    private static string ContractHash(WebApplication app) => Hash(app.Services.GetRequiredService<TisiliaContractExporter>().Export());

    private static string Hash(ExportResult export)
    {
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        return export.Root!["semanticHash"]!.GetValue<string>();
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            Assert.True(Stopwatch.GetElapsedTime(started) < Patience, "the condition did not come true");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private async Task<WebApplication> StartAsync(string? module = null, Func<byte[]>? file = null, Descriptions? descriptions = null, ConcurrentQueue<(LogLevel, string)>? logs = null, bool twice = false, bool groups = false,
        string environment = "Production", Action<WebApplication>? map = null, Action<TisiliaOptions>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment, ContentRootPath = _dir }); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        if (logs is not null) { builder.Logging.AddProvider(new Recording(logs)); }
        if (descriptions is not null)
        {
            builder.Services.AddSingleton<IApiDescriptionGroupCollectionProvider>(services =>
            {
                descriptions.Inner = ActivatorUtilities.CreateInstance<ApiDescriptionGroupCollectionProvider>(services);
                return descriptions;
            });
        }

        ModuleArtifactSpec[] artifacts =
        [
            new(ArtifactTarget.Dotnet, "bin/Test.dll", "sha256:" + new string('d', 64)),
            new(ArtifactTarget.Browser, "modules/missing/codec.js", Bytes: file),
            new(ArtifactTarget.Node, "modules/missing/codec.js", Bytes: file),
        ];
        IJsonTypeInfoResolver? resolver = null;
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            if (module == "codec") { o.SerializerOptions.Converters.Add(new CodeConverter()); }
            if (module == "resolver")
            {
                resolver = (o.SerializerOptions.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver()).WithAddedModifier(static _ => { });
                o.SerializerOptions.TypeInfoResolver = resolver;
            }
        });
        builder.Services.AddTisilia(o =>
        {
            o.ApiId = "hash-header";
            o.EmitSemanticHashHeader = !groups;
            if (groups)
            {
                o.ContractGroups.Add("staff", "staff-api");
                o.ContractGroups.Add("public", "public-api");
                o.GroupSemanticHashHeader = "x-group";
            }

            if (module == "codec") { o.Codecs.AddPaired(Codec(artifacts)); }
            if (module == "behavior")
            {
                o.Behaviors.Add(new BehaviorRegistration
                {
                    ClrType = typeof(Item),
                    Kind = BehaviorKind.Constructor,
                    Effect = BehaviorEffect.Identity,
                    ModuleId = "test.module",
                    Artifacts = artifacts,
                    DotnetBehaviorExport = nameof(Item),
                    SettingsText = "keeps every value",
                });
            }

            if (module == "resolver")
            {
                o.Resolvers.Add(new ResolverRegistration
                {
                    Matches = r => ReferenceEquals(r, resolver),
                    Id = "test.resolver",
                    ModuleId = "test.module",
                    Artifacts = artifacts,
                    DotnetExport = "Modifier",
                    SettingsText = "changes nothing",
                });
            }

            configure?.Invoke(o);
        });
        var app = builder.Build();
        app.MapGet("/health", () => "up");
        var items = app.MapGet("/items", () => TypedResults.Ok(new Item(new Code(Guid.Empty)))).WithTisiliaOperation("items.get");
        if (twice) { app.MapGet("/again", () => TypedResults.Ok(1)).WithTisiliaOperation("items.get"); }
        if (groups)
        {
            items.WithGroupName("public");
            app.MapGet("/opaque", () => TypedResults.Ok(new Opaque())).WithGroupName("staff").WithTisiliaOperation("opaque.get");
        }

        map?.Invoke(app);
        await app.StartAsync();
        return app;
    }

    private static PairedCodecRegistration Codec(IReadOnlyList<ModuleArtifactSpec> artifacts) => new()
    {
        ClrType = typeof(Code),
        ConverterType = typeof(CodeConverter),
        ModelId = "test.Code",
        TsName = "Code",
        Shape = f => new BrandShape { BrandId = "test.Code", Base = f.Builder.Scalar("guid") },
        ModuleId = "test.module",
        ModuleVersion = "1.0.0",
        License = "MIT",
        Artifacts = artifacts,
        DotnetConverterExport = nameof(CodeConverter),
        DomainRuleExport = "codeDomainRule",
        DotnetOracleExport = "CodeOracle",
        TypescriptOracleExport = "codeOracle",
        Response = new PairedDirection(f => f.StringWire("test.Code.write", WireDirection.ServerWrite, Builtins.Grammar("guid")), "codeResponseDecode", "codeValidate"),
        ConverterContext = [],
        SettingsText = "CodeConverter: the Guid in its D form",
    };

    public sealed record Item(Code Code);

    public readonly record struct Code(Guid Value);

    /// <summary>A type whose converter no registration binds: the application serves it, and the export refuses it (SV05).</summary>
    [JsonConverter(typeof(OpaqueConverter))]
    public sealed class Opaque;

    private sealed class CodeConverter : JsonConverter<Code>
    {
        public override Code Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => new(reader.GetGuid());

        public override void Write(Utf8JsonWriter writer, Code value, JsonSerializerOptions options) => writer.WriteStringValue(value.Value);
    }

    private sealed class OpaqueConverter : JsonConverter<Opaque>
    {
        public override Opaque Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new JsonException();

        public override void Write(Utf8JsonWriter writer, Opaque value, JsonSerializerOptions options) => writer.WriteStringValue("opaque");
    }

    /// <summary>ApiExplorer's descriptions, which every export reads exactly once.</summary>
    private sealed class Descriptions : IApiDescriptionGroupCollectionProvider
    {
        private int _reads;

        public IApiDescriptionGroupCollectionProvider? Inner { get; set; }

        public Action? OnRead { get; init; }

        public int Reads => Volatile.Read(ref _reads);

        public ApiDescriptionGroupCollection ApiDescriptionGroups
        {
            get
            {
                Interlocked.Increment(ref _reads);
                OnRead?.Invoke();
                return Inner!.ApiDescriptionGroups;
            }
        }
    }

    private sealed class Recording(ConcurrentQueue<(LogLevel, string)> logs) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                logs.Enqueue((logLevel, formatter(state, exception) + (exception is null ? "" : "\n" + exception)));
            }
        }
    }
}
