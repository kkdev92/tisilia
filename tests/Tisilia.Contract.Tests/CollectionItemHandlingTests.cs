using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Serialization;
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
using Tisilia.Contract;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// What a member says of its values also holds for the items of its collection: <c>[JsonNumberHandling]</c> on the member, on the type
/// that is written or on the collection's own class, and the DateTime wire that TisiliaOptions.DateTimes declares. System.Text.Json
/// (v11.0.0, JsonPropertyInfo.DetermineNumberHandlingForProperty and ReadStack.Push) applies a number handling to the items of a collection
/// of numbers and to nothing deeper.
/// </summary>
public sealed class CollectionItemHandlingTests : IDisposable
{
    private const JsonNumberHandling AsText = JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-items-" + Guid.NewGuid().ToString("N"));

    public CollectionItemHandlingTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_number_handling_of_a_member_holds_for_the_items_of_its_collection(bool textFirst)
    {
        await using var app = await StartAsync(app =>
        {
            void Numbers() => app.MapPost("/numbers", (Numbers value) => TypedResults.Ok(value)).WithTisiliaOperation("numbers");
            void Texts() => app.MapPost("/texts", (Texts value) => TypedResults.Ok(value)).WithTisiliaOperation("texts");
            // the first position an export maps must not decide how the others are written
            if (textFirst) { Texts(); Numbers(); } else { Numbers(); Texts(); }
        });
        var numbers = """{"items":[1,2],"byName":{"a":3,"b":null},"open":[1.5],"own":["7"],"strict":[8],"exact":[10]}""";
        var texts = """{"items":["1","2"],"byName":{"a":"3","b":null},"open":["NaN",1.5],"own":["7"],"strict":["8"],"nested":[[9]]}""";
        Assert.Equal(numbers, await PostAsync(app, "/numbers", numbers));
        Assert.Equal(texts, await PostAsync(app, "/texts", texts));

        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var byName = new Dictionary<string, object> { ["$entries"] = new object[] { new object?[] { "a", 3 }, new object?[] { "b", null } } };
        await RoundTripsAsync(app, export,
            ("numbers", new { items = new[] { 1, 2 }, byName, open = new[] { 1.5 }, own = new[] { 7 }, strict = new[] { 8 }, exact = new[] { 10 } }),
            ("texts", new { items = new[] { 1, 2 }, byName, open = new[] { 0.5, 1.5 }, own = new[] { 7 }, strict = new[] { 8 }, nested = new[] { new[] { 9 } } }));
        Assert.Empty(await SuiteRun.FailuresAsync(_dir, export));
        // the server also reads the items of a List<int> from text; a member that refuses text is a model of its own
        var members = Properties(export, "numbers");
        Assert.Equal(("std.int32.codec.r", "std.int32.codec"), (Item(export, members["items"]).CodecId, Item(export, members["exact"]).CodecId));
    }

    [Fact]
    public async Task The_number_handling_of_a_type_holds_for_the_members_it_inherits_and_not_for_the_types_derived_from_it()
    {
        await using var app = await StartAsync(app =>
        {
            app.MapPost("/derived", (TextOfNumbers value) => TypedResults.Ok(value)).WithTisiliaOperation("derived");
            app.MapPost("/plain", (NumbersOfText value) => TypedResults.Ok(value)).WithTisiliaOperation("plain");
        });
        // System.Text.Json asks the type that is written, whichever class declares the member; the handling does not reach another object
        var derived = """{"own":["3"],"nested":[[4]],"inner":{"count":5,"items":[6]},"count":"1","items":["2"]}""";
        var plain = """{"own":[3],"count":1,"items":[2]}""";
        Assert.Equal(derived, await PostAsync(app, "/derived", derived));
        Assert.Equal(plain, await PostAsync(app, "/plain", plain));

        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await RoundTripsAsync(app, export,
            ("derived", new { own = new[] { 3 }, nested = new[] { new[] { 4 } }, inner = new { count = 5, items = new[] { 6 } }, count = 1, items = new[] { 2 } }),
            ("plain", new { own = new[] { 3 }, count = 1, items = new[] { 2 } }));
        Assert.Empty(await SuiteRun.FailuresAsync(_dir, export));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(DateTimeWire.Unspecified)]
    public async Task A_declared_DateTime_wire_holds_for_the_items_of_the_members_collection(DateTimeWire? byDefault)
    {
        await using var app = await StartAsync(app =>
        {
            app.MapPost("/shifts", (Shift value) => TypedResults.Ok(value)).WithTisiliaOperation("shifts");
            app.MapPost("/night-shifts", (NightShift value) => TypedResults.Ok(value)).WithTisiliaOperation("night-shifts");
        }, o =>
        {
            o.DateTimes.Default = byDefault;
            foreach (var member in new[] { nameof(Shift.Starts), nameof(Shift.ByName), nameof(Shift.ByTime), nameof(Shift.Weeks) })
            {
                o.DateTimes.Add(typeof(Shift), member, DateTimeWire.Utc);
            }

            // a member that the type inherits, declared on the type an operation names
            o.DateTimes.Add(typeof(NightShift), nameof(NightShift.At), DateTimeWire.Utc);
        });
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));

        var other = byDefault is null ? "datetime" : "datetime-unspecified";
        var shift = Properties(export, "shifts");
        Assert.Equal("datetime-utc", ItemScalar(export, shift["starts"]));
        Assert.Equal("datetime-utc", ItemScalar(export, shift["byName"]));
        Assert.Equal("datetime-utc", KeyScalar(export, shift["byTime"]));
        Assert.Equal("datetime-utc", ItemScalar(export, ((ArrayShape)export.Index!.Types[shift["weeks"].TypeId].Shape).Element));
        Assert.Equal(other, ItemScalar(export, shift["others"]));
        Assert.Equal(other, Scalar(export, Properties(export, shift["breaks"].TypeId)["at"]));
        Assert.Equal("datetime-utc", Scalar(export, Properties(export, "night-shifts")["at"]));
        Assert.Empty(await SuiteRun.FailuresAsync(_dir, export));
    }

    [Fact]
    public async Task A_declared_DateTime_wire_holds_for_the_items_of_a_collection_in_XML()
    {
        await using var app = await StartAsync(app => app.MapPost("/log", (XmlLog value) => TypedResults.Ok()).WithTisiliaOperation("json"),
            o =>
            {
                o.DateTimes.Add(typeof(XmlLog), nameof(XmlLog.Starts), DateTimeWire.Utc);
                o.DateTimes.Add(typeof(XmlLog), nameof(XmlLog.At), DateTimeWire.Utc);
            }, mvc: true);
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var log = Properties(export, "xml");
        Assert.Equal("datetime-utc", ItemScalar(export, log["Starts"]));
        Assert.Equal("datetime", ItemScalar(export, log["Others"]));
        // a member that the type inherits, declared on the type
        Assert.Equal("datetime-utc", Scalar(export, log["At"]));
        Assert.Equal("datetime-utc", ItemScalar(export, Properties(export, "json")["starts"]));
    }

    private static IReadOnlyDictionary<string, TypeUse> Properties(ExportResult export, string operationOrType)
    {
        var index = export.Index!;
        var id = index.Operations.TryGetValue(operationOrType, out var operation) ? BodyUse(operation.RequestBody).TypeId : operationOrType;
        var use = index.Types[id].Shape;
        while (use is ArrayShape array)
        {
            use = index.Types[array.Element.TypeId].Shape;
        }

        return ((ObjectShape)use).Properties.ToDictionary(p => p.Name, p => p.Use, StringComparer.Ordinal);
    }

    private static TypeUse BodyUse(RequestBody? body) => body switch
    {
        JsonRequestBody json => json.Use,
        XmlRequestBody xml => xml.Use,
        _ => throw new InvalidOperationException(body?.Kind),
    };

    private static string ItemScalar(ExportResult export, TypeUse use) => Scalar(export, Item(export, use));

    private static TypeUse Item(ExportResult export, TypeUse use) => export.Index!.Types[use.TypeId].Shape switch
    {
        ArrayShape array => array.Element,
        MapShape map => map.Value,
        var shape => throw new InvalidOperationException(shape.ToString()),
    };

    private static string KeyScalar(ExportResult export, TypeUse use) => Scalar(export, ((MapShape)export.Index!.Types[use.TypeId].Shape).Key);

    private static string Scalar(ExportResult export, TypeUse use) => use.TypeId[(use.TypeId.LastIndexOf('.') + 1)..];

    /// <summary>Sends each value and expects the server's answer to decode to what was sent.</summary>
    private async Task RoundTripsAsync(WebApplication app, ExportResult export, params (string Operation, object Body)[] cases)
    {
        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [.. cases.Select(c => (c.Operation, (object)new { body = c.Body }))], execute: true);
        for (var i = 0; i < results.Count; i++)
        {
            using var result = JsonDocument.Parse(results[i]);
            Assert.True(result.RootElement.GetProperty("kind").GetString() == "response", results[i]);
            Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(cases[i].Body), result.RootElement.GetProperty("data")), results[i]);
        }
    }

    private static async Task<string> PostAsync(WebApplication app, string path, string json)
    {
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var response = await client.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));
        Assert.Equal(200, (int)response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<WebApplication> StartAsync(Action<WebApplication> map, Action<TisiliaOptions>? configure = null, bool mvc = false)
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        if (mvc)
        {
            builder.Services.AddControllers().AddXmlSerializerFormatters().ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new OneController(typeof(LogController))));
        }

        builder.Services.AddTisilia(o => { o.ApiId = "items"; configure?.Invoke(o); });
        var app = builder.Build();
        map(app);
        if (mvc)
        {
            app.MapControllers();
        }

        await app.StartAsync();
        return app;
    }

    private static ExportResult Export(WebApplication app) => app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();

    private sealed class OneController(Type controller) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            feature.Controllers.Add(controller.GetTypeInfo());
        }
    }

    [JsonNumberHandling(AsText)]
    public sealed class TextList : List<int>;

    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public sealed class StrictList : List<int>;

    public sealed record Numbers(List<int> Items, Dictionary<string, int?> ByName, double[] Open, TextList Own, StrictList Strict, [property: JsonNumberHandling(JsonNumberHandling.Strict)] List<int> Exact);

    public sealed record Texts(
        [property: JsonNumberHandling(AsText)] List<int> Items,
        [property: JsonNumberHandling(AsText)] Dictionary<string, int?> ByName,
        [property: JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)] double[] Open,
        TextList Own,
        [property: JsonNumberHandling(AsText)] StrictList Strict,
        List<List<int>> Nested);

    public class Counted
    {
        public int Count { get; set; }

        public List<int> Items { get; set; } = [];
    }

    [JsonNumberHandling(AsText)]
    public sealed class TextOfNumbers : Counted
    {
        [JsonPropertyOrder(-3)]
        public List<int> Own { get; set; } = [];

        [JsonPropertyOrder(-2)]
        public List<List<int>> Nested { get; set; } = [];

        [JsonPropertyOrder(-1)]
        public Counted Inner { get; set; } = new();
    }

    [JsonNumberHandling(AsText)]
    public class TextCounted
    {
        public int Count { get; set; }

        public List<int> Items { get; set; } = [];
    }

    public sealed class NumbersOfText : TextCounted
    {
        [JsonPropertyOrder(-1)]
        public List<int> Own { get; set; } = [];
    }

    public sealed record Break(DateTime At);

    public record Shift(List<DateTime> Starts, Dictionary<string, DateTime?> ByName, Dictionary<DateTime, int> ByTime, List<DateTime[]> Weeks, List<DateTime> Others, List<Break> Breaks);

    public class AtTime
    {
        public DateTime At { get; set; }
    }

    public sealed class NightShift : AtTime;

    [XmlRoot("log")]
    public sealed class XmlLog : AtTime
    {
        public List<DateTime> Starts { get; set; } = [];

        public List<DateTime> Others { get; set; } = [];
    }
}

[ApiController]
[NonController]
[Route("xml-log")]
public sealed class LogController : ControllerBase
{
    [HttpPost]
    [Consumes("application/xml")]
    [ProducesResponseType(204)]
    [TisiliaOperation("xml")]
    public IActionResult Post([FromBody] CollectionItemHandlingTests.XmlLog log) => log is null ? BadRequest() : NoContent();
}
