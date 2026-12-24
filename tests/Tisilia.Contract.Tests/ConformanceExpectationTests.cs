using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Bindings;
using Tisilia.AspNetCore.Export;
using Tisilia.Generator.Closure;
using Tisilia.Generator.Conformance;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// The suite expects of the server what System.Text.Json (v11.0.0) does: under <c>WhenWritingDefault</c> a member is left out when it equals
/// <c>default(T)</c> of its own type, so an empty string and the 0 of an <c>int?</c> are written; a number key has the same value on both sides
/// though not the same text on the wire (1E+300 and 1e+300); and a union may tell its types apart by integers. A failing case here is a
/// wrong expectation, which would take the evidence of an application that agrees with its contract away.
/// </summary>
public sealed class ConformanceExpectationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-expectations-" + Guid.NewGuid().ToString("N"));

    public ConformanceExpectationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    /// <summary>
    /// The server reads a nullable member left out as null, unless the application registers what it constructs: for the type, or for the member. The suite then
    /// leaves the member to the behavior's projection.
    /// </summary>
    [Theory]
    [InlineData(null, null, true)]
    [InlineData(BehaviorKind.Constructor, null, false)]
    [InlineData(BehaviorKind.Initializer, nameof(Built.Note), false)]
    [InlineData(BehaviorKind.Initializer, nameof(Built.Other), true)]
    public async Task A_member_left_out_is_expected_as_null_unless_the_server_constructs_it(BehaviorKind? kind, string? member, bool isNull)
    {
        await using var app = await StartAsync(app => app.MapPost("/built", (Built value) => TypedResults.NoContent()).WithTisiliaOperation("built"), configure: o =>
        {
            if (kind is not null)
            {
                o.Behaviors.Add(new BehaviorRegistration { ClrType = typeof(Built), MemberName = member, Kind = kind.Value, Effect = BehaviorEffect.Identity, SettingsText = "constructs a note" });
            }
        });
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var expected = SuiteBuilder.Build(export.Index!, ContractClosure.Compute(export.Index!, ["built"]), new SuiteOptions { Seed = 3, CasesPerCodec = 20 }).Cases
            .OfType<RequestRoundTripCase>().Where(c => c.Domain is JsonObjectValue value && DomainAst.Entry(value, "note") is null).Select(c => DomainAst.Entry((JsonObjectValue)c.Expected, "note")).ToList();
        Assert.NotEmpty(expected);
        Assert.All(expected, note => Assert.Equal(isNull, note is JsonNullValue));
    }

    public sealed class Built
    {
        public string? Note { get; set; }

        public string? Other { get; set; }
    }

    [Theory]
    [InlineData(EnumDomain.Values)]
    [InlineData(EnumDomain.Names)]
    public async Task Members_left_out_at_their_default_are_expected_as_the_server_leaves_them_out(EnumDomain domain)
    {
        await using var app = await StartAsync(app => app.MapPost("/marked", (Marked value) => TypedResults.Ok(value)).WithTisiliaOperation("marked"),
            json: o =>
            {
                o.Converters.Add(new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false));
                // a string that is never null in a response is not the default when it is empty either
                o.RespectNullableAnnotations = true;
            }, configure: o => o.Enums.Default = domain);

        // what the expectations have to say: 0, "0001-01-01T00:00:00" and the first member are left out; "", an empty array and int? 0 are not
        Assert.Equal("""{"text":"","name":"","bytes":"","countOrNull":0,"onOrNull":false,"levelOrNull":"Low","items":[]}""", await PostAsync(app, "/marked",
            """{"at":"0001-01-01T00:00:00","text":"","name":"","bytes":"","count":0,"countOrNull":0,"onOrNull":false,"offset":"0001-01-01T00:00:00+00:00","level":"Low","levelOrNull":"Low","only":"Only","flag":{"on":false},"items":[],"letter":"\u0000"}"""));

        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await SuiteRun.PassesAsync(_dir, export);
        // the suite has to try the values that are written although they look like a default
        var tried = SuiteBuilder.Build(export.Index!, ContractClosure.Compute(export.Index!, ["marked"]), new SuiteOptions { Seed = 11, CasesPerCodec = 40 }).Cases
            .OfType<ResponseRoundTripCase>().Select(c => c.Domain).OfType<JsonObjectValue>().ToList();
        Assert.All(new[] { "text", "name" }, member => Assert.Contains(tried, value => DomainAst.Entry(value, member) is JsonStringValue { Value: "" }));
        Assert.Contains(tried, value => DomainAst.Entry(value, "countOrNull") is JsonNumberValue { Text: "0" });
        Assert.Contains(tried, value => DomainAst.Entry(value, "onOrNull") is JsonBooleanValue { Value: false });
    }

    [Fact]
    public async Task An_application_that_leaves_every_default_out_passes_the_suite()
    {
        await using var app = await StartAsync(app => app.MapPost("/plain", (Plain value) => TypedResults.Ok(value)).WithTisiliaOperation("plain"),
            json: o => o.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault);
        Assert.Equal("""{"text":"","countOrNull":0,"levelOrNull":0}""", await PostAsync(app, "/plain",
            """{"text":"","count":0,"countOrNull":0,"at":"0001-01-01T00:00:00Z","offset":"0001-01-01T00:00:00Z","id":"00000000-0000-0000-0000-000000000000","level":0,"levelOrNull":0,"on":false,"span":"00:00:00","day":"0001-01-01","ratio":-0.0}"""));
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await SuiteRun.PassesAsync(_dir, export);
    }

    [Fact]
    public async Task A_JSON_null_in_a_JsonElement_is_written_where_other_nulls_are_left_out()
    {
        await using var app = await StartAsync(app => app.MapPost("/raw", (Raw value) => TypedResults.Ok(value)).WithTisiliaOperation("raw"),
            json: o => o.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull);
        Assert.Equal("""{"a":null,"b":null,"c":null,"d":1}""", await PostAsync(app, "/raw", """{"a":null,"b":null,"c":null,"d":1,"node":null,"text":null}"""));
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await SuiteRun.PassesAsync(_dir, export);
    }

    [Fact]
    public async Task Number_keys_agree_by_value()
    {
        await using var app = await StartAsync(app => app.MapPost("/keys", (NumberKeys value) => TypedResults.Ok(value)).WithTisiliaOperation("keys"));
        Assert.Equal("""{"byDouble":{"1E+300":1},"byFloat":{"1E+20":2},"byDecimal":{"1.50":3}}""", await PostAsync(app, "/keys", """{"byDouble":{"1e+300":1},"byFloat":{"1e+20":2},"byDecimal":{"1.50":3}}"""));
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await SuiteRun.PassesAsync(_dir, export);
    }

    [Fact]
    public async Task A_union_with_integer_discriminators_passes_the_suite()
    {
        await using var app = await StartAsync(app => app.MapPost("/shapes", (List<Figure> value) => TypedResults.Ok(value)).WithTisiliaOperation("shapes"));
        const string shapes = """[{"$type":1,"radius":2},{"$type":2,"side":3}]""";
        Assert.Equal(shapes, await PostAsync(app, "/shapes", shapes));
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await SuiteRun.PassesAsync(_dir, export);
    }

    private static async Task<string> PostAsync(WebApplication app, string path, string json)
    {
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var response = await client.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));
        Assert.Equal(200, (int)response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<WebApplication> StartAsync(Action<WebApplication> map, Action<JsonSerializerOptions>? json = null, Action<TisiliaOptions>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(o => json?.Invoke(o.SerializerOptions));
        builder.Services.AddTisilia(o => { o.ApiId = "expectations"; configure?.Invoke(o); });
        var app = builder.Build();
        map(app);
        await app.StartAsync();
        return app;
    }

    private static ExportResult Export(WebApplication app) => app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();

    public enum Level
    {
        Low,
        High,
    }

    public enum Single
    {
        Only,
    }

    public record struct Flag(bool On);

    public sealed record Marked
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public DateTime At { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public string? Text { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public string Name { get; init; } = "";

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public byte[]? Bytes { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Count { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int? CountOrNull { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool? OnOrNull { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public DateTimeOffset Offset { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public Level Level { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public Level? LevelOrNull { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public Single Only { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public Flag Flag { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public List<int>? Items { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public char Letter { get; init; }
    }

    public sealed record Plain(DateTime At, string? Text, int Count, int? CountOrNull, DateTimeOffset Offset, Guid Id, Level Level, Level? LevelOrNull, bool On, TimeSpan Span, DateOnly Day, double Ratio);

    public sealed record Raw(JsonElement A, JsonElement B, JsonElement C, JsonElement D, System.Text.Json.Nodes.JsonNode? Node, string? Text);

    public sealed record NumberKeys(Dictionary<double, int> ByDouble, Dictionary<float, int> ByFloat, Dictionary<decimal, int> ByDecimal);

    [JsonDerivedType(typeof(Circle), 1)]
    [JsonDerivedType(typeof(Square), 2)]
    public abstract record Figure;

    public sealed record Circle(int Radius) : Figure;

    public sealed record Square(int Side) : Figure;
}
