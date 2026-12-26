using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Bindings;
using Tisilia.AspNetCore.Codecs;
using Tisilia.AspNetCore.Export;
using Tisilia.Documents;
using Tisilia.Generator.Canonical;
using Tisilia.Generator.Conformance;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Diff;
using Tisilia.Generator.TypeScript;
using Tisilia.Generator.Validation;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// A C# union whose cases are JSON of different kinds. System.Text.Json writes the value of the case a union holds, with nothing that names the case, and reads the
/// case that takes the JSON's kind (JsonUnionConverter and JsonTypeInfo.BuildUnionValueTypeMap, dotnet/runtime v11.0.1), so the contract, the client and the suite tell
/// the cases apart by that kind too. The JSON expected here is what the server answers. Cases that the JSON does not tell apart are refused, and named.
/// </summary>
public sealed partial class JsonUnionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-unions-" + Guid.NewGuid().ToString("N"));

    public JsonUnionTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private const string Rex = """{"name":"Rex","barks":true}""";

    // what each operation takes and answers: a list of one union
    private static readonly Dictionary<string, (Action<WebApplication> Map, string Json)> Echoes = new(StringComparer.Ordinal)
    {
        ["number-or-text"] = (Echo<StrictReading>, """[42,"hello","42",""]"""),
        ["number-or-flag"] = (Echo<NumberOrFlag>, "[1.5,true,false]"),
        ["one-or-many"] = (Echo<OneOrMany>, $"[{Rex},[{Rex},{Rex}],[]]"),
        ["text-or-none"] = (Echo<MaybeText>, """[null,"a",true]"""),
        ["number-or-none"] = (Echo<MaybeNumber>, $"[null,3,{Rex}]"),
        ["wide"] = (Echo<Wide>, $"""[9007199254740993,true,{Rex},["a"]]"""),
        ["money"] = (Echo<Money>, """[1.50,"free"]"""),
        ["moment"] = (Echo<Moment>, """["2026-12-26T09:00:00+09:00",{"x":1,"y":2}]"""),
        ["bytes"] = (Echo<Blob>, """["AAE=",7]"""),
        ["event"] = (Echo<EventOrIds>, """[{"$type":"created","id":1},{"$type":"deleted","reason":"old","id":2},[3]]"""),
        ["map"] = (Echo<Stock>, """[{"a":1},[2]]"""),
        ["named"] = (Echo<Rated>, """["High",true]"""),
        ["node"] = (Echo<Loose>, """[{"a":[1,"b",null]},false]"""),
        ["tree"] = (Echo<Branch>, """["leaf",{"name":"a","next":{"name":"b","next":"leaf"}}]"""),
        ["any-json"] = (Echo<Json>, """[true,1.5,"a",null,[1,["b",null]],{"a":{"b":[false]}}]"""),
        ["only"] = (Echo<Only>, "[1,2]"),
        ["class"] = (Echo<Handmade>, """[5,"text"]"""),
        ["link"] = (Echo<Link>, """["https://example.com/a",true]"""),
        ["generic"] = (Echo<Either<int, string>>, """[1,"a"]"""),
    };

    public static TheoryData<string> Shapes() => [.. Echoes.Keys];

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task A_union_of_different_json_kinds_goes_both_ways(string shape)
    {
        var (map, json) = Echoes[shape];
        await using var app = await StartAsync(map);
        Assert.Equal(json, await PostAsync(app, "/echo", json)); // the server's own reading and writing, which the contract has to agree with
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var sent = Assert.Single(await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [("echo", new { body = new Dictionary<string, string> { ["$json"] = json } })]));
        Assert.Equal("200 " + json, sent);
        await SuiteRun.PassesAsync(_dir, export, Options(app));
    }

    /// <summary>The web defaults read a number from a string as well, and write it as a number alone: the kinds of JSON of a case are those of the direction.</summary>
    [Fact]
    public async Task A_number_that_is_read_from_a_string_as_well_is_one_case()
    {
        await using var app = await StartAsync(Echo<NumberOrFlag>);
        const string json = """["1.5",true]""";
        Assert.Equal("[1.5,true]", await PostAsync(app, "/echo", json));
        var sent = Assert.Single(await InterpreterRequests.SendAsync(_dir, Export(app).Text!, app.Urls.Single(), [("echo", new { body = new Dictionary<string, string> { ["$json"] = json } })]));
        Assert.Equal("200 [1.5,true]", sent);
    }

    [Fact]
    public async Task A_union_is_a_member_an_item_and_a_value_of_a_map()
    {
        const string json = """{"one":42,"other":"x","maybe":null,"many":["a",1],"byName":{"n":2,"t":"b"},"note":"text"}""";
        await using var app = await StartAsync(a => a.MapPost("/holders", (Holder value) => TypedResults.Ok(value)).WithTisiliaOperation("holders"));
        Assert.Equal(json, await PostAsync(app, "/holders", json));
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var result = Assert.Single(await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [("holders", new { body = new Dictionary<string, string> { ["$json"] = json } })], execute: true));
        using var document = JsonDocument.Parse(result);
        Assert.True(document.RootElement.GetProperty("kind").GetString() == "response", result);
        // the value of the case itself: a number is a number and a text a string, and the one that may be null is null
        Assert.Equal("""{"one":42,"other":"x","maybe":null,"many":["a",1],"byName":{"$entries":[["n",2],["t","b"]]},"note":"text"}""", document.RootElement.GetProperty("data").GetRawText());
        await SuiteRun.PassesAsync(_dir, export);
    }

    /// <summary>The server reads a null as the case that takes one: a union that is a class is then no null itself, which a member may not take.</summary>
    [Fact]
    public async Task A_null_case_of_a_class_is_no_null_of_the_member()
    {
        const string json = """{"value":null}""";
        await using var app = await StartAsync(a => a.MapPost("/noted", (Noted value) => TypedResults.Ok(value)).WithTisiliaOperation("noted"), o => o.RespectNullableAnnotations = true);
        Assert.Equal(json, await PostAsync(app, "/noted", json));
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await SuiteRun.PassesAsync(_dir, export);
    }

    [Fact]
    public async Task The_comment_on_a_union_is_in_the_contract()
    {
        await using var app = await StartAsync(a => a.MapGet("/x", () => new Handmade(1)).WithTisiliaOperation("x"));
        var index = Export(app).Index!;
        var union = Assert.Single(index.Types.Values, t => t.Shape is UnionShape);
        Assert.StartsWith("A union written by hand", Assert.Single(index.Document.Documentation, d => d.TargetId == union.Id).Summary, StringComparison.Ordinal);
    }

    /// <summary>A member that is left out where it is null is written as null by a union that holds the null of its case.</summary>
    [Fact]
    public async Task A_null_case_is_written_where_a_null_value_is_left_out()
    {
        await using var app = await StartAsync(a => a.MapGet("/sparse", () => new List<Sparse> { new(null), new(new MaybeText((string?)null)), new(new MaybeText("a")) }).WithTisiliaOperation("sparse"));
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var result = Assert.Single(await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [("sparse", new { })], execute: true));
        using var document = JsonDocument.Parse(result);
        Assert.True(document.RootElement.GetProperty("kind").GetString() == "response", result);
        Assert.Equal("""[{},{"note":null},{"note":"a"}]""", document.RootElement.GetProperty("data").GetRawText());
        await SuiteRun.PassesAsync(_dir, export);
    }

    /// <summary>A union claims no more than its cases. One of these has a member with a setter alone, so that nothing shows what the server made of it.</summary>
    [Fact]
    public async Task A_case_that_hides_a_value_lowers_the_claim_of_the_union()
    {
        await using var app = await StartAsync(app => app.MapPost("/keys", (KeyOrFlag value) => TypedResults.Ok()).WithTisiliaOperation("keys"));
        var export = Export(app);
        var union = Assert.Single(export.Index!.Types.Values, t => t.Shape is UnionShape);
        var claim = Assert.Single(export.Index.Equivalences.Values, e => e.Scope == EquivalenceScope.Request && e.DomainTypeId == union.Id);
        Assert.Equal((Grade.G1, true), (claim.Grade, claim.NotPreserved.Contains("member-value:secret")));
        await SuiteRun.PassesAsync(_dir, export, Options(app));
    }

    /// <summary>The metadata that the source generator writes for a union says what the reflected one does.</summary>
    [Fact]
    public async Task A_source_generated_context_gives_the_same_unions()
    {
        static void Map(WebApplication app) => app.MapPost("/report", (Report value) => TypedResults.Ok(value)).WithTisiliaOperation("report");
        await using var reflected = await StartAsync(Map);
        await using var generated = await StartAsync(Map, o => o.TypeInfoResolver = UnionContext.Default);
        var (expected, actual) = (Export(reflected), Export(generated));
        Assert.False(actual.Diagnostics.HasErrors, string.Join("\n", actual.Diagnostics.Items));
        foreach (var part in new[] { "types", "wires", "codecs" })
        {
            Assert.Equal(JsonNode.Parse(expected.Text!)![part]!.ToJsonString(), JsonNode.Parse(actual.Text!)![part]!.ToJsonString());
        }

        await SuiteRun.PassesAsync(_dir, actual);
    }

    /// <summary>The web defaults read a number from a JSON string as well. Without a text beside it, that is a number for the union too.</summary>
    [Fact]
    public async Task A_number_case_follows_the_number_handling_of_its_union()
    {
        await using var app = await StartAsync(a =>
        {
            Echo<NumberOrFlag>(a);
            a.MapPost("/quoted", (Quoted value) => TypedResults.Ok(value)).WithTisiliaOperation("quoted");
        });
        Assert.Equal("[2]", await PostAsync(app, "/echo", """["2"]"""));
        Assert.Equal("\"3\"", await PostAsync(app, "/quoted", "3"));
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await SuiteRun.PassesAsync(_dir, export);
    }

    /// <summary>
    /// The JSON of a NaN is a string where the options allow it, and System.Text.Json reads a union's string as the case of a string: its number case is never asked
    /// (JsonConverter.GetSupportedJsonValueTypes of a number has a string only with AllowReadingFromString).
    /// </summary>
    [Theory]
    [InlineData("options", true)]
    [InlineData("options", false)]
    [InlineData("union", false)]
    public async Task A_named_number_is_not_sent_to_a_union_that_does_not_read_it(string allowedBy, bool strings)
    {
        await using var app = allowedBy == "union" ? await StartAsync(Echo<NamedNumberOrFlag>)
            : await StartAsync(Echo<NumberOrFlag>, o => o.NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals | (strings ? JsonNumberHandling.AllowReadingFromString : 0));
        using var http = new HttpClient();
        using var content = new StringContent("""["NaN"]""", Encoding.UTF8, "application/json");
        using var answer = await http.PostAsync(new Uri(new Uri(app.Urls.Single()), "/echo"), content);
        Assert.Equal(strings ? 200 : 400, (int)answer.StatusCode);
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        using var infinity = JsonDocument.Parse("[1e999]"); // what JavaScript reads as Infinity
        var sent = Assert.Single(await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [("echo", new { body = infinity.RootElement })]));
        Assert.True(strings ? sent == """200 ["Infinity"]""" : sent.StartsWith("range: ", StringComparison.Ordinal), sent);
        await SuiteRun.PassesAsync(_dir, export);
    }

    /// <summary>A DateTime case has the wire that the member which holds the union declares, so one union is a model for each.</summary>
    [Fact]
    public async Task A_date_and_time_case_has_the_wire_its_member_declares()
    {
        await using var app = await StartAsync(a => a.MapPost("/visits", (Visit value) => TypedResults.Ok(value)).WithTisiliaOperation("visits"),
            configure: o => o.DateTimes.Add(typeof(Visit), nameof(Visit.Utc), DateTimeWire.Utc));
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var visit = Assert.Single(export.Index!.Types.Values, t => t.ClrIdentity.EndsWith("+Visit", StringComparison.Ordinal) && t.Id.EndsWith(".request", StringComparison.Ordinal));
        string[] Scalars(string member) => [.. ((UnionShape)export.Index.Types[((ObjectShape)visit.Shape).Properties.Single(p => p.Name == member).Use.TypeId].Shape).Variants.Select(v => v.Use.TypeId)];
        Assert.Contains(Scalars("utc"), id => id.Contains("datetime-utc", StringComparison.Ordinal));
        Assert.DoesNotContain(Scalars("other"), id => id.Contains("datetime-utc", StringComparison.Ordinal));
        await SuiteRun.PassesAsync(_dir, export);
    }

    // what is refused, with the words that say why and what to do instead
    private static readonly Dictionary<string, (Action<WebApplication> Map, string[] Message, string Fix)> Refusals = new(StringComparer.Ordinal)
    {
        // a server with the web defaults answers 400 to every text here: both cases take a JSON string
        ["number-from-text"] = (Echo<Reading>, ["Int32", "String", "read from a JSON string"], "[JsonNumberHandling(JsonNumberHandling.Strict)]"),
        ["number-as-text"] = (a => a.MapGet("/x", () => new QuotedOrText("a")).WithTisiliaOperation("x"), ["Int32", "String", "written as a JSON string"], "[JsonNumberHandling(JsonNumberHandling.Strict)]"),
        // the converter of the names reads the integers as well
        ["name-and-number"] = (Echo<LevelOrNumber>, ["Level", "Double", "read from a JSON number"], "[JsonDerivedType]"),
        ["two-objects"] = (a => a.MapGet("/x", () => new Pet(new Dog("Rex", true))).WithTisiliaOperation("x"), ["Dog", "Cat", "written as a JSON object"], "[JsonDerivedType]"),
        ["object-and-map"] = (a => a.MapGet("/x", () => new DogOrMap(new Dog("Rex", true))).WithTisiliaOperation("x"), ["Dog", "Dictionary", "written as a JSON object"], "[JsonDerivedType]"),
        ["date-and-text"] = (a => a.MapGet("/x", () => new DayOrText("a")).WithTisiliaOperation("x"), ["DateOnly", "String", "written as a JSON string"], "[JsonDerivedType]"),
        ["union-in-union"] = (a => a.MapGet("/x", () => new Nested(new NumberOrFlag(true))).WithTisiliaOperation("x"), ["NumberOrFlag", "a union itself"], "[JsonDerivedType]"),
        ["any-value"] = (a => a.MapGet("/x", () => new Anything(true)).WithTisiliaOperation("x"), ["JsonElement", "any JSON value"], "[JsonDerivedType]"),
        ["classifier"] = (Echo<Sorted>, ["type classifier"], "remove the type classifier"),
        ["one-form-in-the-client"] = (a => a.MapGet("/x", () => new Amount("a")).WithTisiliaOperation("x"), ["Int128", "String", "a string in the client"], "[JsonDerivedType]"),
        ["kind-member"] = (a => a.MapGet("/x", () => new DayOrKinded(new Kinded("a"))).WithTisiliaOperation("x"), ["DateOnly", "Kinded", "'kind'"], "[JsonDerivedType]"),
        // System.Text.Json asks a converter of the application for JSON of any kind, so the case beside it is never told apart
        ["own-converter"] = (Echo<Host>, ["IPAddress", "a converter of its own"], "[JsonDerivedType]"),
        ["several-kinds"] = (a => a.MapGet("/x", () => new ReadingOrFlag(true)).WithTisiliaOperation("x"), ["PairedReading", "of more than one kind"], "[JsonDerivedType]"),
        ["one-case-that-holds-it"] = (Echo<Loop>, ["Step", "alone, which holds the union itself"], "in place of the union"),
    };

    public static TheoryData<string> RefusedShapes() => [.. Refusals.Keys];

    [Theory]
    [MemberData(nameof(RefusedShapes))]
    public async Task Cases_that_the_json_does_not_tell_apart_are_named(string shape)
    {
        var (map, message, fix) = Refusals[shape];
        await using var app = await StartAsync(map, o => { if (shape is "own-converter") { o.AddTisiliaAdditionalConverters(); } },
            o => { if (shape is "several-kinds") { o.Codecs.AddPaired(PairedReadingRegistration()); } });
        var export = Export(app);
        Assert.Null(export.Text);
        var errors = export.Diagnostics.Items.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.Contains(errors, e => e.Rule == "SV03" && message.All(m => e.Message.Contains(m, StringComparison.Ordinal)) && e.Fix?.Contains(fix, StringComparison.Ordinal) == true);
        Assert.All(errors, e => Assert.False(string.IsNullOrEmpty(e.Fix), e.ToString()));
    }

    /// <summary>What the server cannot read apart it still writes: the same unions in a response alone.</summary>
    [Fact]
    public async Task A_response_takes_the_unions_that_only_a_request_cannot()
    {
        await using var app = await StartAsync(a =>
        {
            a.MapGet("/reading", () => new Reading("a")).WithTisiliaOperation("reading");
            a.MapGet("/sorted", () => new Sorted(new Dog("Rex", true))).WithTisiliaOperation("sorted");
            a.MapGet("/host", () => new Host(IPAddress.Loopback)).WithTisiliaOperation("host");
        }, o => o.AddTisiliaAdditionalConverters());
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [("reading", new { }), ("sorted", new { }), ("host", new { })], execute: true);
        Assert.Equal(["\"a\"", Rex, "\"127.0.0.1\""], results.Select(r => { using var document = JsonDocument.Parse(r); return document.RootElement.GetProperty("data").GetRawText(); }));
        await SuiteRun.PassesAsync(_dir, export, Options(app));
    }

    [Fact]
    public async Task References_that_the_server_keeps_are_refused_in_a_union()
    {
        await using var app = await StartAsync(a => a.MapGet("/x", () => new OneOrMany(new Dog("Rex", true))).WithTisiliaOperation("x"), o => o.ReferenceHandler = ReferenceHandler.Preserve);
        var export = Export(app);
        Assert.Null(export.Text);
        Assert.Contains(export.Diagnostics.Items, d => d.Rule == "SV20" && d.Message.Contains("OneOrMany", StringComparison.Ordinal) && !string.IsNullOrEmpty(d.Fix));

        // a union of scalars has no references to keep
        await using var scalars = await StartAsync(a => a.MapGet("/x", () => new NumberOrFlag(true)).WithTisiliaOperation("x"), o => o.ReferenceHandler = ReferenceHandler.Preserve);
        Assert.False(Export(scalars).Diagnostics.HasErrors);
    }

    /// <summary>
    /// A union with a converter of the application and a paired codec: the suite projects the cases that are no objects as well. It ended these cases with
    /// projection.not-an-object.
    /// </summary>
    [Fact]
    public async Task A_paired_union_of_scalars_passes_the_suite()
    {
        const string json = """{"name":"n","value":"x","history":[1,"b"]}""";
        await using var app = await StartAsync(a =>
        {
            a.MapPost("/samples", (Sample value) => TypedResults.Ok(value)).WithTisiliaOperation("samples");
            a.MapPost("/paired", (PairedReading value) => TypedResults.Ok(value)).WithTisiliaOperation("paired");
        }, configure: o => o.Codecs.AddPaired(PairedReadingRegistration()));
        Assert.Equal(json, await PostAsync(app, "/samples", json));
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await SuiteRun.PassesAsync(_dir, export, Options(app));
    }

    /// <summary>The exporter writes no such contract: neither the JSON nor the client tells two cases of one kind apart.</summary>
    [Fact]
    public async Task No_client_is_made_of_a_union_with_two_cases_of_one_kind()
    {
        await using var app = await StartAsync(Echo<NumberOrFlag>);
        var contract = JsonNode.Parse(Export(app).Text!)!.AsObject();
        foreach (var union in contract["types"]!.AsArray().Where(t => (string?)t!["shape"]!["kind"] == "union"))
        {
            var cases = union!["shape"]!["variants"]!;
            cases[1]!["use"] = cases[0]!["use"]!.DeepClone();
        }

        contract["semanticHash"] = TisiliaHash.SemanticHash(contract);
        var bag = new DiagnosticBag();
        var index = SemanticValidator.Validate(ContractLoader.Load(contract.ToJsonString(TisiliaJson.Options), bag)!, bag);
        Assert.False(bag.HasErrors, string.Join("\n", bag.Items));
        Assert.Null(TsGenerator.Generate(index!, new TsGenerationOptions { GeneratorVersion = "test", ModuleMode = ModuleMode.Bundler, ModuleImportResolver = (_, artifact) => artifact.Path }, bag, out _));
        Assert.All(bag.Items, d => Assert.True(d.Rule == "SV13" && d.Message.Contains("nothing tells which one a value is", StringComparison.Ordinal), d.ToString()));
    }

    /// <summary>What a converter of the application writes for a union, its cases do not say: to the diff, a value that became such a union is of another type.</summary>
    [Fact]
    public async Task A_paired_union_is_not_compared_case_by_case()
    {
        await using var before = await StartAsync(Echo<int>);
        await using var after = await StartAsync(Echo<PairedReading>, configure: o => o.Codecs.AddPaired(PairedReadingRegistration()));
        var (old, @new) = (Path.Combine(_dir, "before.json"), Path.Combine(_dir, "after.json"));
        await File.WriteAllTextAsync(old, Export(before).Text!);
        await File.WriteAllTextAsync(@new, Export(after).Text!);
        var bag = new DiagnosticBag();
        var difference = ContractDiff.Compare(old, @new, bag);
        Assert.False(bag.HasErrors, string.Join("\n", bag.Items));
        Assert.Contains(difference!.Breaking, e => e.Id == "echo" && e.Message.Contains("(primitive std.int32 → union test.PairedReading)", StringComparison.Ordinal));
    }

    private static void Echo<T>(WebApplication app) => app.MapPost("/echo", (List<T> value) => TypedResults.Ok(value)).WithTisiliaOperation("echo");

    private static TisiliaOptions Options(WebApplication app) => app.Services.GetRequiredService<IOptions<TisiliaOptions>>().Value;

    private static ExportResult Export(WebApplication app) => app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();

    private static async Task<string> PostAsync(WebApplication app, string path, string json)
    {
        using var http = new HttpClient();
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(new Uri(new Uri(app.Urls.Single()), path), content);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<WebApplication> StartAsync(Action<WebApplication> map, Action<JsonSerializerOptions>? json = null, Action<TisiliaOptions>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(o => { o.SerializerOptions.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping; json?.Invoke(o.SerializerOptions); });
        builder.Services.AddTisilia(o => { o.ApiId = "unions"; o.Codecs.AddAdditionalCodecs(_dir); configure?.Invoke(o); });
        var app = builder.Build();
        map(app);
        await app.StartAsync();
        return app;
    }

    public union Reading(int, string);

    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public union StrictReading(int, string);

    public union NumberOrFlag(double, bool);

    /// <summary>In the place of the web defaults, which read a number from a JSON string.</summary>
    [JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)]
    public union NamedNumberOrFlag(double, bool);

    public union OneOrMany(Dog, List<Dog>);

    public union MaybeText(string?, bool);

    public union MaybeNumber(int?, Dog);

    public union Wide(long, bool, Dog, List<string>);

    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public union Money(decimal, string);

    public union Moment(DateTimeOffset, Spot);

    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public union Blob(byte[], int);

    public union EventOrIds(Event, int[]);

    public union Stock(Dictionary<string, int>, List<int>);

    public union Rated(Level, bool);

    public union LevelOrNumber(Level, double);

    public union Loose(JsonObject, bool);

    public union Branch(Node, string);

    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public union Json(bool, double, string?, List<Json>, Dictionary<string, Json>);

    public union Only(int);

    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    public union Quoted(int, bool);

    [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
    public union QuotedOrText(int, string);

    public union Pet(Dog, Cat);

    public union DogOrMap(Dog, Dictionary<string, int>);

    public union DayOrText(DateOnly, string);

    public union Nested(NumberOrFlag, Dog);

    public union Anything(JsonElement, bool);

    [JsonUnion(TypeClassifier = typeof(JsonUnionTypeStructuralClassifier))]
    public union Sorted(Dog, List<Dog>);

    public union Amount(Int128, string);

    public union DayOrKinded(DateOnly, Kinded);

    public union Link(Uri, bool);

    public union Host(IPAddress, bool);

    public union ReadingOrFlag(PairedReading, bool);

    public union TimeOrNumber(DateTime, Dog);

    public union Loop(Step);

    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public union Either<TLeft, TRight>(TLeft, TRight);

    /// <summary>A union written by hand, as a class: what makes it one is the attribute, a constructor for each case and Value.</summary>
    [System.Runtime.CompilerServices.Union]
    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public sealed class Handmade : System.Runtime.CompilerServices.IUnion
    {
        public Handmade(int value) => Value = value;

        public Handmade(string value) => Value = value;

        public object? Value { get; }
    }

    [System.Runtime.CompilerServices.Union]
    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public sealed class HandmadeNote : System.Runtime.CompilerServices.IUnion
    {
        public HandmadeNote(int value) => Value = value;

        public HandmadeNote(string? value) => Value = value;

        public object? Value { get; }
    }

    public sealed record Noted(HandmadeNote Value);

    public sealed record Dog(string Name, bool Barks);

    public sealed record Cat(string Name, int Lives);

    public sealed record Spot(int X, int Y);

    public sealed record Kinded(string Kind);

    public sealed record Node(string Name, Branch Next);

    public sealed record Step(string Name, Loop? Next);

    public sealed record Sparse([property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MaybeText? Note);

    public sealed record Report(StrictReading One, StrictReading? Maybe, List<MaybeText> Notes, EventOrIds Last, Branch Tree);

    [JsonSerializable(typeof(Report))]
    internal sealed partial class UnionContext : JsonSerializerContext;

    [JsonConverter(typeof(JsonStringEnumConverter<Level>))]
    public enum Level
    {
        Low,
        High,
    }

    [JsonDerivedType(typeof(Created), "created")]
    [JsonDerivedType(typeof(Deleted), "deleted")]
    public abstract record Event(int Id);

    public sealed record Created(int Id) : Event(Id);

    public sealed record Deleted(int Id, string Reason) : Event(Id);

    public sealed record Holder(StrictReading One, StrictReading Other, StrictReading? Maybe, List<StrictReading> Many, Dictionary<string, StrictReading> ByName, MaybeText Note);

    public sealed class Visit
    {
        public TimeOrNumber Utc { get; set; } = new(DateTime.UnixEpoch);

        public TimeOrNumber Other { get; set; } = new(DateTime.UnixEpoch);
    }

    public union KeyOrFlag(Key, bool);

    public sealed class Key
    {
        public string Secret
        {
            set => _ = value;
        }

        public string Name { get; set; } = "";
    }

    public sealed record Sample(string Name, PairedReading Value, List<PairedReading> History);

    [JsonConverter(typeof(PairedReadingConverter))]
    public union PairedReading(int, string);

    public sealed class PairedReadingConverter : JsonConverter<PairedReading>
    {
        public override PairedReading Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
        {
            JsonTokenType.Number => new PairedReading(reader.GetInt32()),
            JsonTokenType.String => new PairedReading(reader.GetString()!),
            _ => throw new JsonException("a reading is a number or a string"),
        };

        public override void Write(Utf8JsonWriter writer, PairedReading value, JsonSerializerOptions options)
        {
            if (value.Value is int number)
            {
                writer.WriteNumberValue(number);
            }
            else
            {
                writer.WriteStringValue((string?)value.Value);
            }
        }
    }

    private static PairedCodecRegistration PairedReadingRegistration()
    {
        static WireRef Wire(ContractWireFactory f, string id, WireDirection direction) => f.TokenUnionWire(id, direction,
        [
            new TokenBranch { Token = JsonToken.Number, Wire = f.Scalar("int32", direction) },
            new TokenBranch { Token = JsonToken.String, Wire = f.Scalar("string", direction) },
        ]);
        var script = Encoding.UTF8.GetBytes("""
            function fail(context, message) { return Object.assign(new Error(message), { name: "CodecError", code: "type-mismatch", path: context.path }); }
            export function readingRule(value, context) {
              if (typeof value === "string" || (Number.isInteger(value) && value >= -2147483648 && value <= 2147483647)) { return value; }
              throw fail(context, "a reading is an int32 or a text");
            }
            export const readingValidate = { validateDomain: readingRule };
            export const readingEncode = { encodeRequest: (value, context) => typeof readingRule(value, context) === "string" ? { kind: "string", value } : { kind: "number", text: String(value) } };
            export const readingDecode = { decodeResponse(wire, context) {
              if (wire.kind === "string") { return wire.value; }
              if (wire.kind === "number") { return readingRule(Number(wire.text), context); }
              throw fail(context, "a reading is a JSON number or a JSON string");
            } };
            export const readingInput = { parseRequestInput: (input, context) => typeof input === "string" ? input : readingDecode.decodeResponse(input, context) };
            export const readingOracle = (a, b) => a === b;
            """);
        return new PairedCodecRegistration
        {
            ClrType = typeof(PairedReading),
            ConverterType = typeof(PairedReadingConverter),
            ModelId = "test.PairedReading",
            TsName = "PairedReading",
            Shape = f => new UnionShape { Variants = [new UnionVariant { Tag = "number", Use = f.Builder.Scalar("int32") }, new UnionVariant { Tag = "text", Use = f.Builder.Scalar("string") }] },
            ModuleId = "test.reading",
            ModuleVersion = "1.0.0",
            License = "MIT",
            Artifacts =
            [
                new(ArtifactTarget.Dotnet, "test.reading.dll", Bytes: () => File.ReadAllBytes(typeof(PairedReadingConverter).Assembly.Location)),
                new(ArtifactTarget.Browser, "test.reading.js", Bytes: () => script),
                new(ArtifactTarget.Node, "test.reading.js", Bytes: () => script),
            ],
            DotnetConverterExport = nameof(PairedReadingConverter),
            DomainRuleExport = "readingRule",
            DotnetOracleExport = "ReadingOracle",
            TypescriptOracleExport = "readingOracle",
            Request = new PairedDirection(f => Wire(f, "test.PairedReading.read", WireDirection.ServerRead), "readingEncode", "readingValidate", "readingInput"),
            Response = new PairedDirection(f => Wire(f, "test.PairedReading.write", WireDirection.ServerWrite), "readingDecode", "readingValidate"),
            ConverterContext = [],
            SettingsText = "an int32 as a number, a text as a string",
            Project = value => ((PairedReading)value).Value is int number ? DomainAst.Number(number.ToString(CultureInfo.InvariantCulture)) : DomainAst.String((string)((PairedReading)value).Value!),
            Construct = ast => ast is JsonNumberValue number ? new PairedReading(int.Parse(number.Text, CultureInfo.InvariantCulture)) : new PairedReading(((JsonStringValue)ast).Value),
            Oracle = (a, b) => Equals(((PairedReading)a).Value, ((PairedReading)b).Value),
        };
    }
}
