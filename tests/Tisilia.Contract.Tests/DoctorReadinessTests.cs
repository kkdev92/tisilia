using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Bindings;
using Tisilia.AspNetCore.Export;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Validation;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// What doctor says about an application. It analyzes each operation on its own, but documentation, behaviors and codecs are registered
/// for the application: an application whose contract can be exported has no blocker, and what stops the export is one.
/// </summary>
public sealed class DoctorReadinessTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_application_that_exports_has_no_blocker(bool behaviorFirst)
    {
        await using var app = await StartAsync(a => MapBoth(a, behaviorFirst), RegisterBoth);
        var export = Exporter(app).Export();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        // the module is the codec's, and has the exports of both, whichever comes first
        var module = export.Index!.Modules["test.module"];
        Assert.Equal((3, "2.1.0", "ISC"), (module.Artifacts.Count, module.Version, module.License));
        Assert.Contains(module.Exports, e => e.Role == ExportRole.Behavior);
        Assert.Contains(module.Exports, e => e.Role == ExportRole.Codec);

        var report = Exporter(app).Diagnose();
        Assert.True(report.ExitCode == 0, string.Join("\n", report.Causes));
        Assert.Equal(("supported", 2, true), (report.Overall, report.AnalyzedCount, report.ExportSucceeds));
        Assert.All(report.Operations, o => Assert.Equal("supported", o.Readiness));
        Assert.Empty(report.Causes);
    }

    [Fact]
    public async Task A_group_finds_the_module_of_a_behavior_whose_codec_another_group_uses()
    {
        await using var app = await StartAsync(a =>
        {
            a.MapGet("/notes", () => TypedResults.Ok(new Note("a"))).WithGroupName("public").WithTisiliaOperation("notes.get");
            a.MapGet("/items", () => TypedResults.Ok(new Item(new Code(Guid.Empty)))).WithGroupName("staff").WithTisiliaOperation("items.get");
        }, o =>
        {
            RegisterBoth(o);
            o.ContractGroups.Add("public", "public-api");
            o.ContractGroups.Add("staff", "staff-api");
        });
        foreach (var group in new[] { "public", "staff" })
        {
            var export = Exporter(app).ExportGroup(group);
            Assert.False(export.Diagnostics.HasErrors, group + ": " + string.Join("\n", export.Diagnostics.Items));
        }

        Assert.Equal(0, Exporter(app).Diagnose().ExitCode);
    }

    [Fact]
    public async Task Documentation_for_an_id_the_contract_does_not_have_is_one_blocker()
    {
        await using var app = await StartAsync(a => MapBoth(a, behaviorFirst: false), o =>
        {
            RegisterBoth(o);
            o.Documentation.Add("notes.got", ("A typing error", ""));
        });
        Assert.Equal("SV03", Assert.Single(Exporter(app).Export().Diagnostics.Items).Rule);

        var report = Exporter(app).Diagnose();
        Assert.Equal(("blockers", 3, true, false), (report.Overall, report.ExitCode, report.AnalysisComplete, report.ExportSucceeds));
        Assert.All(report.Operations, o => Assert.Equal("supported", o.Readiness));
        var cause = Assert.Single(report.Causes);
        Assert.Equal("TIS1401/SV03", cause.ReasonCode);
        Assert.Contains("'notes.got'", cause.Message, StringComparison.Ordinal);
        Assert.Empty(cause.OperationIds);
    }

    [Fact]
    public async Task An_application_without_an_operation_is_one_blocker()
    {
        await using var app = await StartAsync(a => a.MapGet("/unmarked", () => 1));
        var report = Exporter(app).Diagnose();
        Assert.Equal(("blockers", 3, 0, false), (report.Overall, report.ExitCode, report.SelectedCount, report.ExportSucceeds));
        Assert.Equal("TIS1020/SV01", Assert.Single(report.Causes).ReasonCode);
    }

    [Theory]
    [InlineData("undeclared", "requires-declaration")]
    [InlineData("status-only", "requires-declaration")]
    [InlineData("content-type-only", "requires-declaration")]
    [InlineData("file-without-content-type", "requires-declaration")]
    [InlineData("events-without-data-type", "requires-declaration")]
    [InlineData("result-type", "requires-declaration")]
    [InlineData("header-of-no-response", "requires-declaration")]
    [InlineData("opaque-converter", "unsupported-feature")]
    // the endpoint also gets a warning about a result that publishes no response metadata, which is not what stops it
    [InlineData("opaque-converter-and-warning", "unsupported-feature")]
    [InlineData("warning", "supported")]
    public async Task The_readiness_follows_from_the_errors(string id, string readiness)
    {
        await using var app = await StartAsync(a =>
        {
            IResult Opaque() => Results.Text("");
            a.MapGet("/a", Opaque).WithTisiliaOperation("undeclared");
            a.MapGet("/b", Opaque).Produces(200).WithTisiliaOperation("status-only");
            a.MapGet("/c", () => TypedResults.Ok()).Produces(202, contentType: "application/pdf").WithTisiliaOperation("content-type-only");
            a.MapGet("/d", Opaque).Produces<IResult>(200).WithTisiliaOperation("result-type");
            a.MapGet("/d2", Opaque).WithMetadata(new ProducesResponseTypeMetadata(200, typeof(FileContentResult), [])).WithTisiliaOperation("file-without-content-type");
            a.MapGet("/d3", Opaque).Produces<string>(200, "text/event-stream").WithTisiliaOperation("events-without-data-type");
            a.MapGet("/e", () => TypedResults.Ok(1)).WithTisiliaResponseHeaders(404, "x-reason").WithTisiliaOperation("header-of-no-response");
            a.MapGet("/f", () => TypedResults.Ok(new Opaque())).WithTisiliaOperation("opaque-converter");
            a.MapGet("/g", Results<Ok<Opaque>, ProblemHttpResult> () => TypedResults.Problem()).WithTisiliaOperation("opaque-converter-and-warning");
            a.MapGet("/h", Results<Ok<int>, ProblemHttpResult> () => TypedResults.Problem()).WithTisiliaOperation("warning");
        });
        var report = Exporter(app).Diagnose();
        var operation = report.Operations.Single(o => o.OperationId == id);
        Assert.True(readiness == operation.Readiness, operation.Readiness + ": " + string.Join("\n", operation.Diagnostics));
        // the export reports the same errors for all the operations at once: they are the causes of the operations, not more of them
        Assert.All(report.Causes, c => Assert.NotEmpty(c.OperationIds));
        Assert.Equal(id.EndsWith("warning", StringComparison.Ordinal), operation.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Warning && d.Message.Contains("no response metadata", StringComparison.Ordinal)));
    }

    private static TisiliaContractExporter Exporter(WebApplication app) => app.Services.GetRequiredService<TisiliaContractExporter>();

    private static void MapBoth(WebApplication app, bool behaviorFirst)
    {
        if (behaviorFirst) { app.MapGet("/notes", () => TypedResults.Ok(new Note("a"))).WithTisiliaOperation("notes.get"); }
        app.MapGet("/items", () => TypedResults.Ok(new Item(new Code(Guid.Empty)))).WithTisiliaOperation("items.get");
        if (!behaviorFirst) { app.MapGet("/notes", () => TypedResults.Ok(new Note("a"))).WithTisiliaOperation("notes.get"); }
    }

    /// <summary>A codec that registers a module, a behavior in the same module, which names no files of its own, and documentation of an operation and of a type.</summary>
    private static void RegisterBoth(TisiliaOptions options)
    {
        options.Codecs.AddPaired(new PairedCodecRegistration
        {
            ClrType = typeof(Code),
            ConverterType = typeof(CodeConverter),
            ModelId = "test.Code",
            TsName = "Code",
            Shape = f => new BrandShape { BrandId = "test.Code", Base = f.Builder.Scalar("guid") },
            ModuleId = "test.module",
            ModuleVersion = "2.1.0",
            License = "ISC",
            Artifacts =
            [
                new ModuleArtifactSpec(ArtifactTarget.Dotnet, "bin/Test.dll", "sha256:" + new string('d', 64)),
                new ModuleArtifactSpec(ArtifactTarget.Browser, "modules/test/codec.js", "sha256:" + new string('e', 64)),
                new ModuleArtifactSpec(ArtifactTarget.Node, "modules/test/codec.js", "sha256:" + new string('e', 64)),
            ],
            DotnetConverterExport = nameof(CodeConverter),
            DomainRuleExport = "codeDomainRule",
            DotnetOracleExport = "CodeOracle",
            TypescriptOracleExport = "codeOracle",
            Response = new PairedDirection(f => f.StringWire("test.Code.write", WireDirection.ServerWrite, Builtins.Grammar("guid")), "codeResponseDecode", "codeValidate"),
            ConverterContext = [],
            SettingsText = "CodeConverter: the Guid in its D form",
            Construct = _ => new Code(Guid.Empty),
            Project = _ => new JsonStringValue { Value = "" },
            Oracle = (_, _) => true,
        });
        options.Behaviors.Add(new BehaviorRegistration
        {
            ClrType = typeof(Note),
            Kind = BehaviorKind.Constructor,
            Effect = BehaviorEffect.Opaque,
            ModuleId = "test.module",
            DotnetBehaviorExport = nameof(Note),
            SettingsText = "trims the text",
        });
        options.Documentation.Add("notes.get", ("The note", ""));
        options.Documentation.Add("test.Code", ("A code", ""));
    }

    private static async Task<WebApplication> StartAsync(Action<WebApplication> map, Action<TisiliaOptions>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new CodeConverter()));
        builder.Services.AddTisilia(o =>
        {
            o.ApiId = "doctor-readiness";
            configure?.Invoke(o);
        });
        var app = builder.Build();
        map(app);
        await app.StartAsync();
        return app;
    }

    public sealed record Item(Code Code);

    public sealed record Note(string Text);

    public readonly record struct Code(Guid Value);

    /// <summary>A type whose converter no registration binds.</summary>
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
}
