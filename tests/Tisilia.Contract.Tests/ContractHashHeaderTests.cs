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
using Tisilia.Generator.Validation;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// The response header that names the contract, in the application that serves: the hash is computed once after the start, without the
/// files of the codec modules, and an export that fails costs the header and nothing else.
/// </summary>
public sealed class ContractHashHeaderTests
{
    private const string Header = "x-tisilia-contract";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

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

    private static async Task<WebApplication> StartAsync(string? module = null, Func<byte[]>? file = null, Descriptions? descriptions = null, ConcurrentQueue<(LogLevel, string)>? logs = null, bool twice = false, bool groups = false)
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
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
