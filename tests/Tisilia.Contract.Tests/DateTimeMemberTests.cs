using System.Reflection;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Bindings;
using Tisilia.AspNetCore.Export;
using Tisilia.Generator.Diagnostics;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// TisiliaOptions.DateTimes.Add names one member of a type. It applies wherever the member is written, a query string included, and a
/// name that no member has is said instead of leaving the member at the default.
/// </summary>
public sealed class DateTimeMemberTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-datetime-members-" + Guid.NewGuid().ToString("N"));

    public DateTimeMemberTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task A_declared_member_that_the_query_string_carries_is_sent_as_declared()
    {
        await using var app = await StartAsync(o =>
        {
            o.DateTimes.Add(typeof(TimeQuery), nameof(TimeQuery.Utc), DateTimeWire.Utc);
            o.DateTimes.Add(typeof(TimeRecordQuery), nameof(TimeRecordQuery.Utc), DateTimeWire.Utc);
        });
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.Empty(export.Diagnostics.Items);
        string[] operations = ["times.model", "times.record", "times.parameters"];
        Assert.All(operations, operation => Assert.Equal(["Any std.datetime", "Utc std.datetime-utc"],
            export.Index!.Operations[operation].Parameters.Select(p => p.Name + " " + p.Use.TypeId).Order(StringComparer.Ordinal)));
        static Dictionary<string, object> Input(string text) => new() { ["$input"] = text };
        var sent = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [.. operations.SelectMany(operation => new (string, object)[]
        {
            (operation, new { Utc = Input("2026-01-02T03:04:05Z"), Any = Input("2026-01-02T03:04:05") }),
            (operation, new { Utc = Input("2026-01-02T03:04:05"), Any = Input("2026-01-02T03:04:05") }),
        })]);
        Assert.All(sent.Where((_, i) => i % 2 == 0), text => Assert.Equal("200 Utc|Unspecified", text));
        // the client sends no value of another Kind
        Assert.All(sent.Where((_, i) => i % 2 == 1), text => Assert.Equal("grammar: datetime-utc requires the Z suffix", text));
    }

    [Fact]
    public async Task A_Local_member_cannot_travel_in_the_query_string()
    {
        await using var app = await StartAsync(o => o.DateTimes.Add(typeof(TimeQuery), nameof(TimeQuery.Utc), DateTimeWire.Local));
        var errors = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh().Diagnostics.Items.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.Equal(["times.model", "times.parameters"], errors.SelectMany(e => e.RelatedIds).Order(StringComparer.Ordinal));
        Assert.All(errors, e => Assert.Contains("DateTime parameter 'Utc' is declared Local", e.Message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_name_that_no_member_has_is_reported()
    {
        await using var app = await StartAsync(o =>
        {
            o.DateTimes.Add(typeof(TimeBody), nameof(TimeBody.At), DateTimeWire.Utc);
            // by its JSON names, one of the naming policy and one of an attribute
            o.DateTimes.Add(typeof(TimeBody), "until", DateTimeWire.Utc);
            o.DateTimes.Add(typeof(TimeBody), "made_at", DateTimeWire.Utc);
            o.DateTimes.Add(typeof(TimeBody), "Untill", DateTimeWire.Utc);
        });
        var exporter = app.Services.GetRequiredService<TisiliaContractExporter>();
        var export = exporter.ExportFresh();
        var warning = Assert.Single(export.Diagnostics.Items);
        Assert.Equal((DiagnosticSeverity.Warning, "SV01"), (warning.Severity, warning.Rule));
        Assert.Contains("'TimeBody.Untill'", warning.Message, StringComparison.Ordinal);
        Assert.Equal(["std.datetime-utc", "std.datetime-utc", "std.datetime-utc"],
            export.Index!.Types.Values.Select(t => t.Shape).OfType<ObjectShape>().Single(o => o.Properties.Any(p => p.Name == "made_at")).Properties.Select(p => p.Use.TypeId));
        // an operation on its own has no body but its own: doctor, which looks at one at a time, says nothing of the other declarations
        Assert.All(exporter.Diagnose().Operations, operation => Assert.Empty(operation.Diagnostics));
    }

    private static async Task<WebApplication> StartAsync(Action<TisiliaOptions> options)
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.AddControllers().ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new OnlyController()));
        builder.Services.AddTisilia(o => { o.ApiId = "datetime-members"; options(o); });
        var app = builder.Build();
        app.MapControllers();
        app.MapGet("/times/parameters", ([AsParameters] TimeQuery query) => query.Utc.Kind + "|" + query.Any.Kind).WithTisiliaOperation("times.parameters");
        app.MapPost("/times/body", (TimeBody body) => TypedResults.NoContent()).WithTisiliaOperation("times.body");
        await app.StartAsync();
        return app;
    }

    private sealed class OnlyController : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear(); feature.Controllers.Add(typeof(TimeController).GetTypeInfo());
        }
    }
}

public sealed class TimeQuery
{
    public DateTime Utc { get; set; }

    public DateTime Any { get; set; }
}

public sealed record TimeRecordQuery(DateTime Utc, DateTime Any);

public sealed record TimeBody(DateTime At, DateTime Until, [property: JsonPropertyName("made_at")] DateTime Made);

[ApiController]
[NonController]
public sealed class TimeController : ControllerBase
{
    [HttpGet("/times/model")]
    [TisiliaOperation("times.model")]
    public ActionResult<string> Model([FromQuery] TimeQuery query) => query.Utc.Kind + "|" + query.Any.Kind;

    [HttpGet("/times/record")]
    [TisiliaOperation("times.record")]
    public ActionResult<string> Record([FromQuery] TimeRecordQuery query) => query.Utc.Kind + "|" + query.Any.Kind;
}
