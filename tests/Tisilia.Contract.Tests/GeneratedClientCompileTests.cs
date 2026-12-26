using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Bindings;
using Tisilia.AspNetCore.Codecs;
using Tisilia.AspNetCore.Export;
using Tisilia.Documents;
using Tisilia.Generator.Additional;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.TypeScript;
using Tisilia.Generator.Validation;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// The generated client compiles with the TypeScript compiler (the repository's typescript package and the runtime's built types),
/// not only through a bundler: index.ts re-exports models/index.ts, which TypeScript accepts only from a module (TS2306). A usage
/// file compiled with it checks that the generated signatures accept the request the test writes.
/// </summary>
public sealed partial class GeneratedClientCompileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-compile-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task A_contract_of_builtin_scalars_only_generates_a_client_that_compiles()
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.AddTisilia(o => o.ApiId = "scalars-only");
        await using var app = builder.Build();
        app.MapGet("/count", () => TypedResults.Ok(1L)).WithTisiliaOperation("count");
        app.MapPost("/echo", ([FromBody] string text) => TypedResults.Ok(text)).WithTisiliaOperation("echo");
        await app.StartAsync();
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        Assert.All(export.Index!.Types.Values, t => Assert.IsType<Tisilia.Contract.PrimitiveShape>(t.Shape)); // no model of its own
        await CompileAsync(export.Index!);
    }

    [Theory]
    [InlineData("demo/money")]
    [InlineData("demo:money")]
    public async Task Module_ids_with_different_separators_generate_distinct_imports(string id)
    {
        // Both ids are valid next to demo.money. The first numbered alias is already a module's own name.
        var contract = SampleContracts.UsersApiJson();
        var modules = contract["modules"]!.AsArray();
        foreach (var other in new[] { id, "demo.money2" })
        {
            var module = modules[0]!.DeepClone();
            module["id"] = other;
            modules.Insert(0, module);
        }

        contract["semanticHash"] = Generator.Canonical.TisiliaHash.SemanticHash(contract);
        var bag = new DiagnosticBag();
        var loaded = ContractLoader.Load(contract.ToJsonString(), bag);
        Assert.NotNull(loaded);
        var index = SemanticValidator.Validate(loaded, bag);
        Assert.NotNull(index);
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(Path.Combine(_dir, "money.d.ts"), "export {};\n");
        await CompileAsync(index, moduleImport: "../money.js");
        var registry = await File.ReadAllTextAsync(Path.Combine(_dir, "generated", "registry.ts"));
        Assert.Contains("import * as modDemoMoney from ", registry, StringComparison.Ordinal);
        Assert.Contains("import * as modDemoMoney2 from ", registry, StringComparison.Ordinal);
        Assert.Contains("import * as modDemoMoney3 from ", registry, StringComparison.Ordinal);
        var entry = Assert.Single(registry.Split('\n'), line => line.TrimStart().StartsWith($"\"{id}\": ", StringComparison.Ordinal));
        Assert.EndsWith("exports: modDemoMoney3 },", entry, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_declared_server_time_zone_reaches_the_generated_DateTime_codecs()
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.AddTisilia(o => { o.ApiId = "server-zone-client"; o.DateTimes.ServerTimeZone = TimeZoneInfo.Utc; });
        await using var app = builder.Build();
        app.MapPost("/keys", (Dictionary<DateTime, int> keys) => TypedResults.Ok(keys.Count)).WithTisiliaOperation("keys");
        await app.StartAsync();
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await CompileAsync(export.Index!);
        // the binding's context is declared once and handed to the builtin codec
        var generated = string.Concat(Directory.EnumerateFiles(Path.Combine(_dir, "generated"), "*.ts", SearchOption.AllDirectories).Select(File.ReadAllText));
        Assert.Matches("""scalarCodec<DateTime>\("datetime", \{ id: "std\.datetime\.codec", .*, context: boundContext\d+ \}\);""", generated);
        Assert.Contains("\"serverTimeZone\": ", generated, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reference_preservation_reaches_the_generated_codecs_of_both_directions()
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.Preserve);
        builder.Services.AddTisilia(o => o.ApiId = "preserve-client");
        await using var app = builder.Build();
        app.MapPost("/nodes", (List<PreservedTreeNode> nodes) => TypedResults.Ok(nodes)).WithTisiliaOperation("nodes");
        await app.StartAsync();
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await CompileAsync(export.Index!);
        var generated = string.Concat(Directory.EnumerateFiles(Path.Combine(_dir, "generated"), "*.ts", SearchOption.AllDirectories).Select(File.ReadAllText));
        // the server reads references in the request's object and list, and writes them in the response's
        var codecs = generated.Split("export const ");
        Assert.Contains(codecs, c => c.Contains(" objectCodec<", StringComparison.Ordinal) && c.Contains("request: true,", StringComparison.Ordinal) && c.Contains("requestReferenceMetadata: true,", StringComparison.Ordinal));
        Assert.Contains(codecs, c => c.Contains(" objectCodec<", StringComparison.Ordinal) && c.Contains("response: true,", StringComparison.Ordinal) && c.Contains("referenceMetadata: true,", StringComparison.Ordinal));
        Assert.Contains(codecs, c => c.Contains(" arrayCodec<", StringComparison.Ordinal) && c.Contains("requestReferenceMetadata: true", StringComparison.Ordinal));
    }

    public sealed class PreservedTreeNode
    {
        public string Name { get; set; } = "";
        public PreservedTreeNode? Parent { get; set; }
    }

    [Fact]
    public async Task Form_member_names_with_path_or_index_delimiters_generate_a_client_that_compiles()
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.AddTisilia(o => o.ApiId = "form-names");
        await using var app = builder.Build();
        app.MapPost("/names", ([FromForm] FormMemberNameTests.DelimitedNames value) => TypedResults.NoContent()).DisableAntiforgery().WithTisiliaOperation("names");
        await app.StartAsync();
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await CompileAsync(export.Index!, """
            import { createFormNamesClient } from "./generated/index.js";
            const client = createFormNamesClient({ baseUrl: "http://localhost" });
            export const sent = client.names({ body: { "a.b": "1", "x[y]": "2", "p]q": "3", "q[": "4", "Inner.a.b": "5", Items: [{ "a.b": "6" }] } });
            """);
    }

    [Fact]
    public async Task Form_values_of_additional_codec_types_generate_a_client_that_compiles()
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.AddTisilia(o => { o.ApiId = "form-codecs"; o.Codecs.AddAdditionalCodecs(_dir); });
        await using var app = builder.Build();
        app.MapPost("/codecs", ([FromForm] FormCodecValueTests.CodecModel model, [FromForm] Version version) => TypedResults.NoContent()).DisableAntiforgery().WithTisiliaOperation("codecs");
        await app.StartAsync();
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var modules = Path.Combine(_dir, "modules", "tisilia-additional");
        Directory.CreateDirectory(modules);
        await File.WriteAllBytesAsync(Path.Combine(modules, AdditionalModule.ScriptFile), AdditionalModule.Script());
        await File.WriteAllBytesAsync(Path.Combine(modules, AdditionalModule.TypesFile), AdditionalModule.Types());
        // the values are brands in the generated models, written with a cast as Explorer's client snippets write them
        await CompileAsync(export.Index!, """
            import { createFormCodecsClient, type Int128, type UInt128, type BigInteger, type Half, type Uri, type IPAddress, type IPNetwork, type Version } from "./generated/index.js";
            const client = createFormCodecsClient({ baseUrl: "http://localhost" });
            export const sent = client.codecs({ body: {
              Signed: "1" as Int128, Unsigned: "2" as UInt128, Big: "-3" as BigInteger, Half: 1.5 as Half, Link: "https://example.test/" as Uri,
              Address: "::1" as IPAddress, Network: "10.0.0.0/8" as IPNetwork, Many: ["4" as Int128], Items: [{ Address: "10.0.0.1" as IPAddress }],
              version: "1.2" as Version,
            } });
            """, "../modules/tisilia-additional/tisilia-additional.js");
        // each value is written as its request codec's canonical text, as its parameter binder writes it
        var operations = await File.ReadAllTextAsync(Path.Combine(_dir, "generated", "operations", "index.ts"));
        foreach (var name in new[] { "Signed", "Half", "Link", "Many", "version" })
        {
            Assert.Matches($"name: \"{name}\", kind: \"value\",[^}}]*format: /\\* @__PURE__ \\*/ \\(\\(\\) => codecBinder<unknown>\\(\\(\\) => codecs\\.\\w+, \"query\"\\)\\.format\\)\\(\\)", operations);
        }
    }

    [Fact]
    public async Task Form_dictionaries_generate_a_client_that_compiles()
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.AddTisilia(o => o.ApiId = "form-maps");
        await using var app = builder.Build();
        app.MapPost("/maps", ([FromForm] FormDictionaryTests.MapModel model) => TypedResults.NoContent()).DisableAntiforgery().WithTisiliaOperation("maps");
        app.MapPost("/root", ([FromForm] Dictionary<string, string> values) => TypedResults.NoContent()).DisableAntiforgery().WithTisiliaOperation("root");
        await app.StartAsync();
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await CompileAsync(export.Index!, """
            import { int64, guid } from "@kkdev92/tisilia-runtime";
            import { createFormMapsClient } from "./generated/index.js";
            const client = createFormMapsClient({ baseUrl: "http://localhost" });
            export const sent = client.maps({ body: {
              Labels: new Map([["first", "one"]]), Counts: new Map([[int64(-1n), int64(2n)]]),
              Ids: new Map([[guid("0f8fad5b-d9cb-469f-a165-70867728950e"), true]]), Modes: new Map([[1, 1]]),
            } });
            export const root = client.root({ body: { values: new Map([["a", "b"]]) } });
            """);
        var operations = await File.ReadAllTextAsync(Path.Combine(_dir, "generated", "operations", "index.ts"));
        Assert.Contains("{ name: \"Counts\", kind: \"map\", presence: \"optional\", repeated: false, key: \"int64\", scalar: \"int64\" }", operations, StringComparison.Ordinal);
        Assert.Contains("{ name: \"values\", kind: \"map\", presence: \"required\", repeated: false, wireName: \"\", key: \"string\", scalar: \"string\" }", operations, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Preserve_responses_generate_codecs_that_read_reference_metadata()
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.Preserve);
        builder.Services.AddTisilia(o => o.ApiId = "preserved");
        await using var app = builder.Build();
        app.MapGet("/order", () => PreservedOrder.Sample()).WithTisiliaOperation("order");
        await app.StartAsync();
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var index = export.Index!;
        await CompileAsync(index);
        var codecs = await File.ReadAllTextAsync(Path.Combine(_dir, "generated", "codecs", "index.ts"));
        static string Base(string codecId) => codecId.EndsWith(".nullable", StringComparison.Ordinal) ? codecId[..^".nullable".Length] : codecId;
        bool Marked(string codecId)
        {
            var at = codecs.IndexOf("id: \"" + codecId + "\",", StringComparison.Ordinal);
            Assert.True(at >= 0, codecId);
            var end = codecs.IndexOf("export const", at, StringComparison.Ordinal);
            return codecs[at..(end < 0 ? codecs.Length : end)].Contains("referenceMetadata: true", StringComparison.Ordinal);
        }
        var root = ((JsonResponseBody)index.Operations["order"].Responses.Single(r => r.Status == 200).Body!).Use;
        var order = (ObjectShape)index.Types[root.TypeId].Shape;
        string Member(string name) => Base(order.Properties.Single(p => p.Name == name).Use.CodecId);
        // marked where System.Text.Json writes metadata: objects, List<T>, IReadOnlyList<T>, Dictionary<K,V>, the union and its variant
        Assert.True(Marked(Base(root.CodecId)));
        foreach (var name in new[] { "customer", "lines", "readOnly", "tags", "shape" })
        {
            Assert.True(Marked(Member(name)), name);
        }
        var union = (UnionShape)index.Types[index.Codecs[Member("shape")].TypeId].Shape;
        Assert.True(Marked(Base(union.Variants.Single().Use.CodecId)));
        // arrays, immutable collections, structs and JSON nodes carry none
        foreach (var name in new[] { "numbers", "fixed", "point", "dollar", "node" })
        {
            Assert.False(Marked(Member(name)), name);
        }
    }

    [Fact]
    public async Task Resuming_events_generate_a_client_that_reconnects_on_request()
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.AddTisilia(o => o.ApiId = "resuming");
        await using var app = builder.Build();
        app.MapGet("/ticks", () => TypedResults.ServerSentEvents(SseTests.Values(1, 2))).WithTisiliaEventResume().WithTisiliaOperation("ticks");
        await app.StartAsync();
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await CompileAsync(export.Index!, """
            import { createResumingClient } from "./generated/index.js";
            const client = createResumingClient({ baseUrl: "http://localhost" });
            export const ticks = client.ticksSubscribe(event => { void event.data; }, {}, { reconnect: { maxAttempts: 3, delayMs: 1000 } });
            """);
        var operations = await File.ReadAllTextAsync(Path.Combine(_dir, "generated", "operations", "index.ts"));
        Assert.Contains("kind: \"sse\", mediaType: \"text/event-stream\", dataFormat: \"json\"", operations, StringComparison.Ordinal);
        Assert.Contains(", resume: \"last-event-id\", decode: decodeEventsResponse }", operations, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_descriptor_carries_the_types_of_its_operation_and_a_file_has_a_download_method()
    {
        var export = await ExportAsync("typed-operations", app =>
        {
            app.MapGet("/lots/{id:int}", (int id) => TypedResults.Ok(new Lot(id, 2))).WithTisiliaOperation("lots.get");
            app.MapGet("/reports/{id:int}", (int id) => Results.File(new byte[] { 1 }, "application/pdf")).Produces<FileContentResult>(200, "application/pdf").Produces<Lot>(409).Produces(404).WithTisiliaOperation("reports.get");
            app.MapGet("/ticks", () => TypedResults.ServerSentEvents(SseTests.Values(1L, 2L))).Produces<Lot>(409).WithTisiliaOperation("ticks");
        });
        await CompileAsync(export.Index!, """
            import { download, execute, subscribe } from "@kkdev92/tisilia-runtime";
            import type { OperationDescriptor } from "@kkdev92/tisilia-runtime";
            import * as api from "./generated/index.js";

            const options = { baseUrl: "http://localhost" };
            const client = api.createTypedOperationsClient(options);
            const sink = (chunk: Uint8Array): void => { void chunk; };

            export async function byDescriptor(): Promise<void> {
              const lot: api.LotsGetResult = await execute(api.lotsGetOperation, { id: 1 }, options);
              if (lot.kind === "response") { const size: number = lot.data.size; void size; }
              await download(api.reportsGetOperation, { id: 1 }, options, sink);
              await subscribe(api.ticksOperation, {}, options, event => { const tick: bigint = event.data; void tick; });
              // @ts-expect-error the id is missing
              await execute(api.lotsGetOperation, {}, options);
              // @ts-expect-error the id is a number
              await download(api.reportsGetOperation, { id: "1" }, options, sink);
              // @ts-expect-error a tick is an integer
              await subscribe(api.ticksOperation, {}, options, event => { const tick: string = event.data; void tick; });
            }

            export async function byMethod(): Promise<string | number> {
              const saved = await client.reportsGetDownload(sink, { id: 1 }, { limits: { maxBodyBytes: 1024 } });
              switch (saved.kind) {
                case "download": { const status: 200 = saved.status; void status; return saved.file.bytesWritten; }
                case "response": return saved.status === 409 ? saved.data.size : saved.status satisfies 404;
                default: return saved.kind;
              }
            }

            export async function events(): Promise<string | number> {
              const ended = await client.ticksSubscribe(event => { const tick: bigint = event.data; void tick; });
              return ended.kind === "subscription" ? ended.eventsReceived : ended.kind === "response" ? ended.data.size : ended.kind;
            }

            // @ts-expect-error a report needs its id
            export const missing = client.reportsGetDownload(sink);
            // @ts-expect-error a lot is no file
            export const lot = client.lotsGetDownload(sink, { id: 1 });
            export const descriptors: readonly OperationDescriptor[] = [api.lotsGetOperation, api.reportsGetOperation, api.ticksOperation];
            """);
    }

    [Fact]
    public async Task An_operation_named_like_a_type_of_the_runtime_generates_a_client_that_compiles()
    {
        // the results of these are named ResponseCaseResult, BodylessCaseResult, DownloadCaseResult and SubscriptionCaseResult
        var export = await ExportAsync("runtime-names", app =>
        {
            app.MapGet("/response", () => TypedResults.Ok(new Lot(1, 2))).WithTisiliaOperation("response.case");
            app.MapGet("/bodyless", () => TypedResults.NoContent()).WithTisiliaOperation("bodyless.case");
            app.MapGet("/download", () => Results.File(new byte[] { 1 }, "application/pdf")).Produces<FileContentResult>(200, "application/pdf").WithTisiliaOperation("download.case");
            app.MapGet("/subscription", () => TypedResults.ServerSentEvents(SseTests.Values(1, 2))).WithTisiliaOperation("subscription.case");
        });
        await CompileAsync(export.Index!, """
            import { createRuntimeNamesClient } from "./generated/index.js";
            const client = createRuntimeNamesClient({ baseUrl: "http://localhost" });
            export const size = client.responseCase().then(result => result.kind === "response" ? result.data.size : 0);
            export const written = client.downloadCaseDownload(() => {}).then(result => result.kind === "download" ? result.file.bytesWritten : 0);
            """);
    }

    [Theory]
    [InlineData("reports.get", "reports-get", "reportsGet")]
    [InlineData("file", "file.download", "fileDownload")]
    [InlineData("ticks", "ticks.subscribe", "ticksSubscribe")]
    public async Task Two_operations_that_need_the_same_client_method_are_named(string first, string second, string method)
    {
        var export = await ExportAsync("same-method", app =>
        {
            app.MapGet("/a", () => Results.File(new byte[] { 1 }, "application/pdf")).Produces<FileContentResult>(200, "application/pdf").WithTisiliaOperation(first == "file" ? first : "other.file");
            app.MapGet("/b", () => TypedResults.ServerSentEvents(SseTests.Values(1, 2))).WithTisiliaOperation(first == "ticks" ? first : "other.ticks");
            app.MapGet("/c", () => TypedResults.Ok(1)).WithTisiliaOperation(first == "reports.get" ? first : "other");
            app.MapGet("/d", () => TypedResults.Ok(2)).WithTisiliaOperation(second);
        });
        var bag = new DiagnosticBag();
        Assert.Null(TsGenerator.Generate(export.Index!, new TsGenerationOptions { GeneratorVersion = "0.1.0-alpha", ModuleMode = ModuleMode.Bundler, ModuleImportResolver = (_, _) => null }, bag, out _));
        var clash = Assert.Single(bag.Items);
        Assert.Equal("SV52", clash.Rule);
        Assert.Contains($"two methods named '{method}'", clash.Message, StringComparison.Ordinal);
        Assert.Contains($"operation '{first}'", clash.Message, StringComparison.Ordinal);
        Assert.Contains($"operation '{second}'", clash.Message, StringComparison.Ordinal);
    }

    public sealed record Lot(int Id, int Size);

    /// <summary>A C# union is the union of its cases in the client: the value of a case is given as it is, and TypeScript itself tells which one a value is.</summary>
    [Fact]
    public async Task A_union_is_the_union_of_its_cases_in_the_client()
    {
        var export = await ExportAsync("unions", app =>
        {
            app.MapPost("/notes", (List<Note> value) => TypedResults.Ok(value)).WithTisiliaOperation("notes");
            app.MapPost("/size", (Size value) => TypedResults.Ok(value)).WithTisiliaOperation("size");
            // the codec of this enum would have the name of the function that makes the codecs above
            app.MapGet("/untagged", () => TypedResults.Ok(UntaggedUnion.First)).WithTisiliaOperation("untagged");
        });
        await CompileAsync(export.Index!, """
            import { createUnionsClient } from "./generated/index.js";
            const client = createUnionsClient({ baseUrl: "http://localhost" });

            export async function sizes(): Promise<number[]> {
              const result = await client.notes({ body: [42, "text", { id: 1, size: 2 }, null] });
              return result.kind !== "response" ? [] : result.data.map(note => {
                switch (typeof note) {
                  case "number": return note;
                  case "string": return note.length;
                  default: return note === null ? 0 : note.size;
                }
              });
            }

            export const small = [client.size({ body: 1.5 }), client.size({ body: [1, 2] })];
            // @ts-expect-error no case is a boolean
            export const flag = client.notes({ body: [true] });
            // @ts-expect-error the size of a lot is a number
            export const unsized = client.notes({ body: [{ id: 1, size: "2" }] });
            // @ts-expect-error no case of a size may be null
            export const nothing = client.size({ body: null });
            """);
    }

    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public union Note(int, string?, Lot);

    public union Size(double, int[]);

    public enum UntaggedUnion
    {
        First,
    }

    [Fact]
    public async Task Items_of_a_collection_are_typed_as_the_code_annotates_them_where_the_application_says_so()
    {
        static void Map(WebApplication app)
        {
            app.MapPost("/lots", (LotFilter filter) => TypedResults.Ok(new List<Lot>())).WithTisiliaOperation("lots.find");
            app.MapGet("/slots", Ok<List<Lot?>> () => TypedResults.Ok(new List<Lot?>())).WithTisiliaOperation("slots.list");
            app.MapGet("/lots", () => TypedResults.Ok(new LotsOrCount(3))).WithTisiliaOperation("lots.count");
        }

        const string Sizes = "export const sizes: readonly number[] = found.kind === \"response\" ? found.data.map(lot => lot.size) : [];";
        const string Find = """
            import { createItemTypesClient } from "./generated/index.js";
            const client = createItemTypesClient({ baseUrl: "http://localhost" });
            const found = await client.lotsFind({ body: { names: ["a"] } });

            """;
        await CompileAsync((await ExportAsync("item-types", Map, o => o.Collections.RespectNullableAnnotations = true)).Index!, Find + Sizes + """

            const slots = await client.slotsList();
            // @ts-expect-error an item of a List<Lot?> may be null
            export const slotSizes = slots.kind === "response" ? slots.data.map(slot => slot.size) : [];
            // @ts-expect-error an item of a List<string> takes no null
            export const refused = client.lotsFind({ body: { names: [null] } });
            const counted = await client.lotsCount();
            // @ts-expect-error an item of a List<Lot?> may be null, in the case of a union as well
            export const countedSizes = counted.kind !== "response" || typeof counted.data === "number" ? [] : counted.data.map(lot => lot.size);
            """);

        // what the server can do, when the application says nothing
        await CompileAsync((await ExportAsync("item-types", Map)).Index!, Find + "// @ts-expect-error an item may be null\n" + Sizes + """

            export const sent = client.lotsFind({ body: { names: [null] } });
            """);
    }

    public sealed record LotFilter(List<string> Names);

    public union LotsOrCount(List<Lot?>, int);

    [Theory]
    [InlineData("JSON")]
    [InlineData("form", "encodeFormRequest")]
    [InlineData("events", "decodeEventsResponse")]
    [InlineData("file", "decodeFileResponse")]
    public async Task A_client_imports_the_functions_for_the_bodies_of_its_operations_and_no_others(string body, params string[] functions)
    {
        var export = await ExportAsync("body-functions", app =>
        {
            app.MapPost("/lots/{id:int}", (int id, Lot lot) => TypedResults.Ok(lot)).ProducesProblem(409).WithTisiliaOperation("lots.set");
            _ = body switch
            {
                "form" => app.MapPost("/names", ([FromForm] string name) => TypedResults.Ok(name)).DisableAntiforgery().WithTisiliaOperation("names.add"),
                "events" => app.MapGet("/ticks", () => TypedResults.ServerSentEvents(SseTests.Values(1, 2))).WithTisiliaOperation("ticks"),
                "file" => app.MapGet("/report", () => Results.File(new byte[] { 1 }, "application/pdf")).Produces<FileContentResult>(200, "application/pdf").WithTisiliaOperation("report"),
                _ => null,
            };
        });
        var operations = Generate(export.Index!).Single(f => f.Path == "operations/index.ts").Content;
        Assert.Contains($"import {{ {string.Join(", ", functions.Prepend("standardBinder"))} }} from \"@kkdev92/tisilia-runtime\";", operations, StringComparison.Ordinal);
        Assert.All(functions, function => Assert.Contains($", {function[..6]}: {function} }}", operations, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_body_that_several_responses_declare_is_written_once()
    {
        var export = await ExportAsync("shared-bodies", app =>
        {
            app.MapGet("/lots/{id:int}", (int id) => TypedResults.Ok(new Lot(id, 2))).Produces<Lot>(202, "text/json").ProducesProblem(404).ProducesProblem(409).WithTisiliaOperation("lots.get");
            app.MapPost("/lots", (Lot lot) => TypedResults.Ok(lot)).Produces<Lot>(202, "text/json").ProducesProblem(409).WithTisiliaOperation("lots.add");
            app.MapGet("/lots/count", () => TypedResults.Ok(1L)).WithTisiliaOperation("lots.count");
            app.MapControllers();
        }, services: s => s.AddControllers().AddXmlSerializerFormatters().ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new OnlyController(typeof(XmlLotsController)))));
        await CompileAsync(export.Index!);
        var operations = await File.ReadAllTextAsync(Path.Combine(_dir, "generated", "operations", "index.ts"));
        var shared = Regex.Matches(operations, "^const (\\w+): ResponseBodyDescriptor = (.*);$", RegexOptions.Multiline).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        Assert.All(shared.Values, body => Assert.Equal(1, Occurrences(body)));
        // the lot has a body for each of its media types, and the XML of a lot is another codec's
        Assert.Equal(new Dictionary<string, int> { ["lotResponseBody"] = 2, ["lotResponseBody2"] = 2, ["problemDetailsResponseBody"] = 3, ["xmlLotXmlResponseBody"] = 2 }, shared.Keys.ToDictionary(name => name, name => Occurrences($"body: {name},")));
        // the count is the body of one response, and stays there
        Assert.Contains("status: 200, body: { kind: \"json\", ", operations, StringComparison.Ordinal);
        Assert.Contains("codecs.int64Codec", operations, StringComparison.Ordinal);

        int Occurrences(string text) => operations.Split(text).Length - 1;
    }

    private static async Task<ExportResult> ExportAsync(string apiId, Action<WebApplication> map, Action<TisiliaOptions>? configure = null, Action<IServiceCollection>? services = null)
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        services?.Invoke(builder.Services);
        builder.Services.AddTisilia(o => { o.ApiId = apiId; configure?.Invoke(o); });
        await using var app = builder.Build();
        map(app);
        await app.StartAsync();
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        return export;
    }

    [Fact]
    public async Task XML_bodies_generate_a_client_that_compiles()
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.AddControllers().AddXmlSerializerFormatters().ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new OnlyController(typeof(XmlOrdersController))));
        builder.Services.AddTisilia(o => o.ApiId = "xml-client");
        await using var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await CompileAsync(export.Index!, """
            import { createXmlClientClient } from "./generated/index.js";
            const client = createXmlClientClient({ baseUrl: "http://localhost" });
            export const sent = client.xmlOrdersEcho({ body: { id: 7, Note: null, Lines: [{ Sku: "a", Quantity: 1 }, null], tag: ["x"], Color: 2, Access: 3 } });
            export const lines = client.xmlLines().then(result => result.kind === "response" ? result.data.map(line => line?.Quantity) : []);
            """);
        var generated = string.Concat(Directory.EnumerateFiles(Path.Combine(_dir, "generated"), "*.ts", SearchOption.AllDirectories).Select(File.ReadAllText));
        Assert.Contains(" xmlElementCodec<", generated, StringComparison.Ordinal);
        Assert.Contains(" xmlItemsCodec<", generated, StringComparison.Ordinal);
        Assert.Contains(" xmlEnumCodec(", generated, StringComparison.Ordinal);
        Assert.Contains("kind: \"xml\", mediaType: \"application/xml\"", generated, StringComparison.Ordinal);
        Assert.Contains("root: { name: \"order\", ns: \"urn:shop\" }", generated, StringComparison.Ordinal);
        Assert.Contains(", encodeXmlRequest, decodeXmlResponse } from", generated, StringComparison.Ordinal);
        Assert.Contains("encode: encodeXmlRequest },", generated, StringComparison.Ordinal);
        Assert.Contains("decode: decodeXmlResponse }", generated, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_enum_held_by_name_generates_a_union_of_its_names_that_compiles()
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false)));
        builder.Services.AddTisilia(o => { o.ApiId = "enum-names"; o.Enums.Default = EnumDomain.Names; });
        await using var app = builder.Build();
        app.MapPost("/picks/{kind}", (EnumNameDomainTests.Kind kind, Pick pick) => TypedResults.Ok(pick.Many)).WithTisiliaOperation("picks.create");
        await app.StartAsync();
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await CompileAsync(export.Index!, """
            import { createEnumNamesClient, Kind } from "./generated/index.js";
            const client = createEnumNamesClient({ baseUrl: "http://localhost" });
            export const sent = client.picksCreate({ kind: Kind.Fancy, body: { kind: "stock", spare: null, many: [Kind.Usage, "fancy-name"] } });
            export const names = client.picksCreate({ kind: "usage", body: { kind: "usage", spare: "stock", many: [] } })
                .then(result => result.kind === "response" ? result.data.map((k): "usage" | "stock" | "fancy-name" => k) : []);
            // @ts-expect-error the client holds names, not the integers behind them
            export const integer = client.picksCreate({ kind: 1, body: { kind: "usage", spare: null, many: [] } });
            // @ts-expect-error the C# member name is not the name the server reads
            export const clrName = client.picksCreate({ kind: "Fancy", body: { kind: "usage", spare: null, many: [] } });
            """);
        var generated = string.Concat(Directory.EnumerateFiles(Path.Combine(_dir, "generated"), "*.ts", SearchOption.AllDirectories).Select(File.ReadAllText));
        Assert.Contains(" enumNameCodec({", generated, StringComparison.Ordinal);
        Assert.Contains("[\"Fancy\", 2n, \"fancy-name\"]", generated, StringComparison.Ordinal);
    }

    public sealed record Pick(EnumNameDomainTests.Kind Kind, EnumNameDomainTests.Kind? Spare, IReadOnlyList<EnumNameDomainTests.Kind> Many);

    [Fact]
    public async Task Names_of_the_application_that_the_generated_code_uses_itself_compile()
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.AddTisilia(o => o.ApiId = "shared-names");
        await using var app = builder.Build();
        app.MapPost("/named", (SharedNames.All value) => TypedResults.Ok(value)).WithTisiliaOperation("names.send");
        app.MapPost("/extra", (ExtensionDataTests.WithNamedMember value) => TypedResults.Ok(value)).WithTisiliaOperation("extra.send");
        app.MapPost("/orders", (NamedTypes.CreateOrder.Request value) => TypedResults.Ok(new NamedTypes.CreateOrder.Response(value.Sku.Length))).WithTisiliaOperation("orders.create");
        app.MapGet("/orders", () => TypedResults.Ok(new NamedTypes.GetOrder.Response([1]))).WithTisiliaOperation("orders.get");
        await app.StartAsync();
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        // the codec of an enum Map would be mapCodec, which the codecs import from the runtime
        await CompileAsync(export.Index!, """
            import { TisiliaMap } from "@kkdev92/tisilia-runtime";
            import { createSharedNamesClient, type CreateOrderResponse, type GetOrderResponse, type Request } from "./generated/index.js";
            const client = createSharedNamesClient({ baseUrl: "http://localhost" });
            export const sent = client.namesSend({ body: { map: 1, brand: 0, scalar: 1, nullable: 0, enumName: 1, taggedUnion: 0, xmlText: null, map2: 1, maps: TisiliaMap.of([["a", 1]]) } });
            export const extra = client.extraSend({ body: { extensions: "declared", extensions2: TisiliaMap.of([["x", { kind: "number", text: "1" }]]) } });
            // @ts-expect-error the declared member keeps its name and its type
            export const taken = client.extraSend({ body: { extensions: TisiliaMap.of([["x", { kind: "number", text: "1" }]]) } });
            // two records Response, each nested in the class of its feature, and one Request
            const request: Request = { sku: "a" };
            export const created: Promise<CreateOrderResponse | undefined> = client.ordersCreate({ body: request }).then(result => result.kind === "response" ? result.data : undefined);
            export const found: Promise<GetOrderResponse | undefined> = client.ordersGet().then(result => result.kind === "response" ? result.data : undefined);
            """);
    }

    [Fact]
    public async Task What_the_server_reads_an_empty_text_as_reaches_the_generated_binders()
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.AddControllers().ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new OnlyController(typeof(EmptyTextController))));
        builder.Services.AddTisilia(o => o.ApiId = "empty-texts");
        await using var app = builder.Build();
        app.MapControllers();
        app.MapGet("/minimal", (string q, char letter) => q + letter).WithTisiliaOperation("minimal");
        await app.StartAsync();
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        // the literals are the runtime's EmptyPolicy
        await CompileAsync(export.Index!);
        var operations = await File.ReadAllTextAsync(Path.Combine(_dir, "generated", "operations", "index.ts"));
        foreach (var binder in new[] { "std.binder.string.query.allow-empty", "std.binder.char.query", "std.binder.string.query.reject-blank" })
        {
            var policy = binder.EndsWith("allow-empty", StringComparison.Ordinal) ? "allow" : binder.EndsWith("reject-blank", StringComparison.Ordinal) ? "reject-blank" : "reject";
            Assert.Contains($"{{ id: \"{binder}\", cardinality: \"single\", nullPolicy: \"reject\", emptyPolicy: \"{policy}\" }}", operations, StringComparison.Ordinal);
        }
    }

    public static class SharedNames
    {
        public enum Map { A, B }

        public enum Brand { A, B }

        public enum Scalar { A, B }

        public enum Nullable { A, B }

        public enum EnumName { A, B }

        public enum TaggedUnion { A, B }

        public enum XmlText { A, B }

        // the name that a numbered constant would take
        public enum Map2 { A, B }

        public sealed record All(Map Map, Brand Brand, Scalar Scalar, Nullable Nullable, EnumName EnumName, TaggedUnion TaggedUnion, XmlText? XmlText, Map2 Map2, Dictionary<string, Map> Maps);
    }

    [Fact]
    public async Task Members_of_a_presence_wrapper_are_optional_members_that_compile()
    {
        await using var app = await PresenceWrapperTests.StartAsync();
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await CompileAsync(export.Index!, """
            import { createPresenceClient } from "./generated/index.js";
            const client = createPresenceClient({ baseUrl: "http://localhost" });
            export const leftOut = client.itemsPatch({ id: 1, body: {} });
            export const sent = client.itemsPatch({ id: 1, body: { name: null, count: 2, title: "t", limit: null, since: 3 } });
            export const names = client.itemsPatch({ id: 1, body: {} }).then(result => result.kind === "response" ? result.data.name : undefined);
            // @ts-expect-error a member whose converter refuses null takes no null
            export const nullTitle = client.itemsPatch({ id: 1, body: { title: null } });
            // @ts-expect-error a member left out is not a member set to undefined
            export const undefinedName = client.itemsPatch({ id: 1, body: { name: undefined } });
            """);
    }

    [Fact]
    public async Task Pipeline_reads_are_typed_arguments_and_passed_headers_an_option()
    {
        await using var app = await RequestReadsTests.StartAsync(group => group
            .WithTisiliaRequestReads(reads => reads.Header<Guid>("Idempotency-Key").Header<string>("If-Match", optional: true))
            .WithTisiliaRequestHeaders("Accept-Language"));
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await CompileAsync(export.Index!, """
            import { guid } from "@kkdev92/tisilia-runtime";
            import { createRequestReadsClient } from "./generated/index.js";
            const client = createRequestReadsClient({ baseUrl: "http://localhost" });
            export const created = client.ordersCreate({ "Idempotency-Key": guid("550e8400-e29b-41d4-a716-446655440000"), "If-Match": "\"v1\"" });
            export const listed = client.ordersList({ "Idempotency-Key": guid("550e8400-e29b-41d4-a716-446655440000") }, { headers: [["accept-language", "ja"]] });
            // @ts-expect-error the key is required
            export const missing = client.ordersCreate({});
            """);
    }

    private sealed class OnlyController(Type controller) : Microsoft.AspNetCore.Mvc.ApplicationParts.IApplicationFeatureProvider<Microsoft.AspNetCore.Mvc.Controllers.ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<Microsoft.AspNetCore.Mvc.ApplicationParts.ApplicationPart> parts, Microsoft.AspNetCore.Mvc.Controllers.ControllerFeature feature)
        {
            feature.Controllers.Clear(); feature.Controllers.Add(System.Reflection.IntrospectionExtensions.GetTypeInfo(controller));
        }
    }

    private static IReadOnlyList<Tisilia.Generator.TypeScript.GeneratedFile> Generate(ContractIndex index, string? moduleImport = null) => Generate(index, _ => moduleImport);

    /// <summary>The generated client, whose registry imports each codec module by the specifier that <paramref name="moduleImport"/> gives for its artifact.</summary>
    internal static IReadOnlyList<Tisilia.Generator.TypeScript.GeneratedFile> Generate(ContractIndex index, Func<Artifact, string?> moduleImport)
    {
        var bag = new DiagnosticBag();
        var files = TsGenerator.Generate(index, new TsGenerationOptions { GeneratorVersion = "0.1.0-alpha", ModuleMode = ModuleMode.Bundler, ModuleImportResolver = (_, artifact) => moduleImport(artifact) }, bag, out _);
        Assert.NotNull(files); Assert.False(bag.HasErrors, string.Join("\n", bag.Items));
        return files;
    }

    // a call that makes a codec or a binder, unless it is marked or inside a marked function
    [GeneratedRegex("""(?<!/\* @__PURE__ \*/ |/\* @__PURE__ \*/ \(\(\) => )\b\w+(?:Codec|Binder)(?:<[^\n]*?>)?\(""")]
    private static partial Regex UnmarkedCall();

    private async Task CompileAsync(ContractIndex index, string? usage = null, string? moduleImport = null)
    {
        var files = Generate(index, moduleImport);
        // a bundler drops the codecs and operations that an application does not use only where the calls that make them are marked
        Assert.All(files, file => Assert.DoesNotMatch(UnmarkedCall(), file.Content));
        foreach (var file in files)
        {
            var path = Path.Combine(_dir, "generated", file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, file.Content);
        }
        if (usage is not null) { await File.WriteAllTextAsync(Path.Combine(_dir, "usage.ts"), usage); }

        await TypeCheckAsync(_dir, ["generated/**/*.ts", "usage.ts"]);
    }

    /// <summary>The TypeScript files of a folder compile under the strict options, with the types of the built runtime.</summary>
    internal static async Task TypeCheckAsync(string directory, string[] include, bool skipLibCheck = true)
    {
        var root = FixtureTests.RepoRoot();
        var runtimeTypes = Path.Combine(root, "src", "frontend", "runtime", "dist", "index.d.ts");
        Assert.True(File.Exists(runtimeTypes), "build the runtime first (npm run build): " + runtimeTypes);
        var tsconfig = new
        {
            compilerOptions = new
            {
                target = "ES2022",
                module = "ESNext",
                moduleResolution = "Bundler",
                strict = true,
                exactOptionalPropertyTypes = true,
                noUncheckedIndexedAccess = true,
                noEmit = true,
                skipLibCheck,
                paths = new Dictionary<string, string[]> { ["@kkdev92/tisilia-runtime"] = [runtimeTypes.Replace('\\', '/')] },
            },
            include,
        };
        await File.WriteAllTextAsync(Path.Combine(directory, "tsconfig.json"), JsonSerializer.Serialize(tsconfig));

        var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory };
        start.ArgumentList.Add(Path.Combine(root, "node_modules", "typescript", "bin", "tsc"));
        start.ArgumentList.Add("-p");
        start.ArgumentList.Add(Path.Combine(directory, "tsconfig.json"));
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await output + await error);
    }
}

/// <summary>Two actions that answer with the XML of the same type.</summary>
[ApiController]
public sealed class XmlLotsController : ControllerBase
{
    [HttpGet("/xml/lots/first")]
    [TisiliaOperation("lots.xml.first")]
    [Produces("application/xml")]
    public ActionResult<XmlLot> First() => new XmlLot { Id = 1 };

    [HttpGet("/xml/lots/last")]
    [TisiliaOperation("lots.xml.last")]
    [Produces("application/xml")]
    public ActionResult<XmlLot> Last() => new XmlLot { Id = 2 };
}

public sealed class XmlLot
{
    public int Id { get; set; }
}

[ApiController]
[NonController]
public sealed class EmptyTextController : ControllerBase
{
    [HttpGet("/mvc")]
    [TisiliaOperation("mvc")]
    public ActionResult<string> Get([FromQuery] string q) => q;
}
