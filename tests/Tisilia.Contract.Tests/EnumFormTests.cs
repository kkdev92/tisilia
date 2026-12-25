using System.Numerics;
using System.Text;
using System.Text.Json;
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
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.TypeScript;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// One enum can take several forms in one contract: a member's <c>[JsonConverter]</c> writes names where the type is written as a number,
/// a converter with a naming policy writes other names, and a dictionary key is a name wherever the value is a number. System.Text.Json
/// (v11.0.0) wraps the converter of a <c>T?</c> member in a converter of its own, and applies <c>DictionaryKeyPolicy</c> to an enum key
/// when it writes one, never when it reads one. Each case travels both ways through a running server, and the suite runs with both runners.
/// </summary>
public sealed class EnumFormTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-enum-forms-" + Guid.NewGuid().ToString("N"));

    public EnumFormTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_member_has_the_form_its_own_converter_writes(bool namedFirst)
    {
        await using var app = await StartAsync(app =>
        {
            void Plain() => app.MapPost("/forms", (Forms value) => TypedResults.Ok(value)).WithTisiliaOperation("forms");
            void Named() => app.MapPost("/named", (NamedForms value) => TypedResults.Ok(value)).WithTisiliaOperation("named");
            // the first position an export maps must not decide what the enum is at the others
            if (namedFirst) { Named(); Plain(); } else { Plain(); Named(); }
        });
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));

        var forms = new { plain = 2, named = 2, namedOrNull = 1, snake = 2, snakeOrNull = 2, plainOrNull = 0, plains = new[] { 1, 2 }, number = 1 };
        var none = new { plain = 0, named = 1, namedOrNull = (int?)null, snake = 0, snakeOrNull = (int?)null, plainOrNull = (int?)null, plains = Array.Empty<int>(), number = 0 };
        Assert.Equal("""{"plain":2,"named":"InProgress","namedOrNull":"on-hold","snake":"in_progress","snakeOrNull":"in_progress","plainOrNull":0,"plains":[1,2],"number":1}""",
            await PostAsync(app, "/forms", """{"plain":2,"named":"InProgress","namedOrNull":"on-hold","snake":"in_progress","snakeOrNull":"in_progress","plainOrNull":0,"plains":[1,2],"number":1}"""));
        await RoundTripsAsync(app, export, [("forms", forms), ("forms", none), ("named", new { named = 2, plain = 2 })]);
        Assert.Empty(await SuiteRun.FailuresAsync(_dir, export));

        // one model per form and set of names, whichever position came first
        var ids = export.Index!.Types.Values.Where(t => t.Shape is EnumShape).Select(t => t.Id[(t.Id.LastIndexOf(nameof(Status), StringComparison.Ordinal) + nameof(Status).Length)..]).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(3, ids.Count);
        Assert.Equal([".number", ".string"], ids[..2]);
        Assert.StartsWith(".string.", ids[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_member_written_as_a_number_keeps_it_where_the_options_write_names()
    {
        await using var app = await StartAsync(app => app.MapPost("/forms", (Forms value) => TypedResults.Ok(value)).WithTisiliaOperation("forms"),
            json: o => o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var forms = """{"plain":"inProgress","named":"InProgress","namedOrNull":"on-hold","snake":"in_progress","snakeOrNull":"in_progress","plainOrNull":"active","plains":["on-hold","inProgress"],"number":1}""";
        Assert.Equal(forms, await PostAsync(app, "/forms", forms));
        await RoundTripsAsync(app, export, [("forms", new { plain = 2, named = 2, namedOrNull = 1, snake = 2, snakeOrNull = 2, plainOrNull = 0, plains = new[] { 1, 2 }, number = 1 })]);
        Assert.Empty(await SuiteRun.FailuresAsync(_dir, export));
    }

    [Fact]
    public async Task Enums_read_by_name_alone_and_held_as_integers_pass_the_suite()
    {
        // the server refuses the integers the client holds, so the runner cannot build its values from them through the options
        await using var app = await StartAsync(app =>
        {
            app.MapPost("/forms", (Forms value) => TypedResults.Ok(value)).WithTisiliaOperation("forms");
            app.MapPost("/keys", (Keyed value) => TypedResults.Ok(value)).WithTisiliaOperation("keys");
        }, json: o => o.Converters.Add(new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false)));
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await RoundTripsAsync(app, export, [("forms", new { plain = 2, named = 2, namedOrNull = 1, snake = 2, snakeOrNull = 2, plainOrNull = 0, plains = new[] { 1, 2 }, number = 1 })]);
        Assert.Empty(await SuiteRun.FailuresAsync(_dir, export));

        // the member whose own converter reads integers too is a model apart from the others, with the same names
        var forms = export.Index!.Types.Values.Where(t => t.ClrIdentity.EndsWith("+Status", StringComparison.Ordinal)).ToDictionary(t => t.Id[(t.Id.LastIndexOf("Status", StringComparison.Ordinal) + 6)..], t => (EnumShape)t.Shape);
        Assert.Equal([".number", ".strict", ".string"], forms.Keys.Where(k => k.Count(c => c == '.') == 1).Order(StringComparer.Ordinal));
        Assert.Equal((true, false), (forms[".string"].AllowUndefinedInteger, forms[".strict"].AllowUndefinedInteger));
    }

    [Fact]
    public async Task An_enum_read_by_name_alone_has_no_integer_and_no_value_without_a_name()
    {
        await using var app = await StartAsync(app =>
        {
            app.MapPost("/masks", (Masks value) => TypedResults.Ok(value)).WithTisiliaOperation("masks");
            app.MapGet("/undefined", () => TypedResults.Ok(new Dictionary<Status, int> { [Status.OnHold] = 1, [(Status)9] = 2 })).WithTisiliaOperation("undefined");
        }, json: o => o.Converters.Add(new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false)));
        var export = Export(app);
        Assert.Empty(export.Diagnostics.Items);
        var index = export.Index!;
        Assert.All(index.Types.Values.Where(t => t.Shape is EnumShape), t =>
        {
            Assert.False(((EnumShape)t.Shape).AllowUndefinedInteger);
            var capabilities = index.Codecs[t.Id + ".codec"].Capabilities;
            Assert.IsType<StringWire>(index.Wires[capabilities.Request!.Wire.WireId].Shape);
            Assert.IsType<StringWire>(index.Wires[capabilities.Response!.Wire.WireId].Shape);
        });

        // what the server writes for each value, or that it refuses to: a combination of flags is taken apart from the members of more bits
        var options = app.Services.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
        string? Written(int mask)
        {
            try { return JsonSerializer.Serialize(new Masks(Status.InProgress, (Mask)mask), options); }
            catch (JsonException) { return null; }
        }

        Assert.Equal([null, "Low", null, "LowPair", "High", "Low, High", null, "LowPair, High", null],
            Enumerable.Range(0, 9).Select(v => Written(v) is { } text ? JsonDocument.Parse(text).RootElement.GetProperty("mask").GetString() : null));
        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(),
            [.. Enumerable.Range(0, 9).Select(v => ("masks", (object)new { body = new { status = 2, mask = v } })), ("masks", new { body = new { status = 9, mask = 1 } })]);
        Assert.Equal([.. Enumerable.Range(0, 9).Select(v => Written(v) is { } text ? "200 " + text : "domain-rule"), "domain-rule"], results.Select(r => r.StartsWith("domain-rule: ", StringComparison.Ordinal) ? "domain-rule" : r));

        // the generated client has the codecs of the interpreter, and its enums say what they hold
        var generated = string.Concat(TsGenerator.Generate(index, new TsGenerationOptions { GeneratorVersion = "test", ModuleMode = ModuleMode.NodeNext, ModuleImportResolver = (_, artifact) => "./" + artifact.Path }, export.Diagnostics, out _)!.Select(f => f.Content));
        Assert.Equal(2, generated.Split("stringForm: true,").Length - 1);
        Assert.Equal(2, generated.Split("namesOnly: true,").Length - 1);
        Assert.Contains("Members of Mask; the server takes no value but these and their combinations.", generated, StringComparison.Ordinal);
        Assert.Contains("Members of Status; the server takes no value but these.", generated, StringComparison.Ordinal);

        // the integer of a member is refused as any other is
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        foreach (var status in new[] { "2", "\"2\"", "9" })
        {
            using var response = await client.PostAsync("/masks", new StringContent($$"""{"status":{{status}},"mask":"Low"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(400, (int)response.StatusCode);
        }

        // System.Text.Json writes the number of a key that no member defines all the same
        Assert.Equal("""{"on-hold":1,"9":2}""", await client.GetStringAsync("/undefined"));
        using var read = JsonDocument.Parse(Assert.Single(await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [("undefined", new { })], execute: true)));
        Assert.True(read.RootElement.TryGetProperty("data", out var data), read.RootElement.GetRawText());
        Assert.Equal("""{"$entries":[[1,1],[9,2]]}""", data.GetRawText());
        await SuiteRun.PassesAsync(_dir, export);
    }

    [Fact]
    public async Task The_suite_combines_only_flags_that_have_names_together()
    {
        await using var app = await StartAsync(app => app.MapPost("/overlaps", (Overlaps value) => TypedResults.Ok(value)).WithTisiliaOperation("overlaps"),
            json: o => o.Converters.Add(new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false)));
        // the two members share a bit: once one of them is taken out of a 7, what is left has no name, and System.Text.Json refuses the value
        var options = app.Services.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(Overlap.First | Overlap.Second, options));
        var export = Export(app);
        Assert.Empty(export.Diagnostics.Items);
        await SuiteRun.PassesAsync(_dir, export);
    }

    public static TheoryData<string, string, EnumDomain> KeyForms()
    {
        var data = new TheoryData<string, string, EnumDomain>();
        foreach (var policy in new[] { "none", "camel", "snake", "kebab" })
        {
            data.Add(policy, "number", EnumDomain.Values);
            data.Add(policy, "string", EnumDomain.Values);
            data.Add(policy, "names", EnumDomain.Values);
            data.Add(policy, "names", EnumDomain.Names);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(KeyForms))]
    public async Task A_dictionary_key_is_read_and_written_by_the_name_the_server_gives_it(string policy, string form, EnumDomain domain)
    {
        await using var app = await StartAsync(app => app.MapPost("/keys", (Keyed value) => TypedResults.Ok(value)).WithTisiliaOperation("keys"), json: o =>
        {
            o.DictionaryKeyPolicy = policy switch { "camel" => JsonNamingPolicy.CamelCase, "snake" => JsonNamingPolicy.SnakeCaseLower, "kebab" => JsonNamingPolicy.KebabCaseLower, _ => null };
            if (form != "number")
            {
                o.Converters.Add(new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: form == "string"));
            }
        }, configure: o => o.Enums.Default = domain);
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));

        // a name set by [JsonStringEnumMemberName] is written as it is, the others through the policy; the request reads neither
        var written = policy switch { "camel" => "inProgress", "snake" => "in_progress", "kebab" => "in-progress", _ => "InProgress" };
        var value = form == "number" ? "2" : "\"InProgress\"";
        Assert.Equal("{\"value\":" + value + ",\"counts\":{\"" + written + "\":1,\"on-hold\":2},\"access\":{\"" + (policy is "none" ? "Read, ReadWrite" : Policy("Read") + ", " + Policy("ReadWrite")) + "\":true}}",
            await PostAsync(app, "/keys", "{\"value\":" + value + ",\"counts\":{\"InProgress\":1,\"on-hold\":2},\"access\":{\"Read, ReadWrite\":true}}"));

        object Key(int number, string name) => domain == EnumDomain.Names ? name : number;
        var sent = new
        {
            value = Key(2, "InProgress"),
            counts = new Dictionary<string, object> { ["$entries"] = new object[] { new[] { Key(2, "InProgress"), 1 }, new[] { Key(1, "on-hold"), 2 } } },
            access = new Dictionary<string, object> { ["$entries"] = new object[] { new object[] { 5, true } } },
        };
        var received = new
        {
            value = Key(2, "InProgress"),
            // the client that holds names holds the ones the server writes
            counts = new Dictionary<string, object> { ["$entries"] = new object[] { new[] { Key(2, written), 1 }, new[] { Key(1, "on-hold"), 2 } } },
            access = sent.access,
        };
        await RoundTripsAsync(app, export, [("keys", sent)], [received]);
        Assert.Empty(await SuiteRun.FailuresAsync(_dir, export));

        string Policy(string name) => (policy switch { "camel" => JsonNamingPolicy.CamelCase, "snake" => JsonNamingPolicy.SnakeCaseLower, _ => JsonNamingPolicy.KebabCaseLower }).ConvertName(name);
    }

    [Fact]
    public async Task A_name_of_digits_or_with_a_comma_is_read_as_the_name_it_is()
    {
        await using var app = await StartAsync(app => app.MapPost("/labels", (Labels value) => TypedResults.Ok(value)).WithTisiliaOperation("labels"),
            json: o => o.Converters.Add(new JsonStringEnumConverter()));
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));

        // System.Text.Json looks a text up as a name before it reads it as a number or as several names: "1" is the member named 1
        var written = """{"value":"1","values":["a, b","1","Plain"],"counts":{"1":1,"a, b":2,"Plain":3}}""";
        Assert.Equal(written, await PostAsync(app, "/labels", written));
        object Counts(params (int Key, int Value)[] entries) => new Dictionary<string, object> { ["$entries"] = entries.Select(e => new[] { e.Key, e.Value }).ToArray() };
        await RoundTripsAsync(app, export,
        [
            ("labels", new { value = 7, values = new[] { 3, 7, 1 }, counts = Counts((7, 1), (3, 2), (1, 3)) }),
            // a value without a name is a number, which is not the name "8" there
            ("labels", new { value = 8, values = new[] { 8, 9 }, counts = Counts((9, 1)) }),
        ]);

        // as a key the number of a value without a name is a text, and "8" is the member named 8
        Assert.Equal("""{"value":"Plain","values":[],"counts":{"8":1}}""", await PostAsync(app, "/labels", """{"value":1,"values":[],"counts":{"8":1}}"""));
        var refused = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [("labels", new { body = new { value = 1, values = Array.Empty<int>(), counts = Counts((8, 1)) } })]);
        Assert.StartsWith("domain-rule: ", Assert.Single(refused), StringComparison.Ordinal);
        await SuiteRun.PassesAsync(_dir, export);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Keys_of_an_enum_with_two_names_for_a_value_are_the_ones_the_server_writes(bool policy)
    {
        await using var app = await StartAsync(app => app.MapPost("/levels", (Levels value) => TypedResults.Ok(value)).WithTisiliaOperation("levels"),
            json: o => o.DictionaryKeyPolicy = policy ? JsonNamingPolicy.CamelCase : null);
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var written = await PostAsync(app, "/levels", """{"value":1,"counts":{"High":1,"Least":2,"mid level":3}}""");
        Assert.Equal(policy ? """{"value":1,"counts":{"high":1,"low":2,"mid level":3}}""" : """{"value":1,"counts":{"High":1,"Low":2,"mid level":3}}""", written);
        await RoundTripsAsync(app, export, [("levels", new { value = 1, counts = new Dictionary<string, object> { ["$entries"] = new[] { new[] { 3, 1 }, [1, 2], [2, 3] } } })]);
        await SuiteRun.PassesAsync(_dir, export);
    }

    [Fact]
    public async Task A_key_policy_that_makes_no_name_of_a_member_is_reported()
    {
        await using var app = await StartAsync(app => app.MapPost("/levels", (Levels value) => TypedResults.Ok(value)).WithTisiliaOperation("levels"),
            json: o => o.DictionaryKeyPolicy = new PaddedNames());
        var errors = Export(app).Diagnostics.Items.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        // said for each direction
        Assert.Equal(["SV49", "SV49"], errors.Select(d => d.Rule));
        Assert.All(errors, d => Assert.Contains("cannot write the keys of enum", d.Message, StringComparison.Ordinal));

        // System.Text.Json refuses a name with white space around it when it writes one
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var response = await client.PostAsync("/levels", new StringContent("""{"value":1,"counts":{"High":1}}""", Encoding.UTF8, "application/json"));
        Assert.Equal(500, (int)response.StatusCode);
    }

    [Fact]
    public async Task The_converter_of_a_nullable_member_is_bound_like_that_of_any_other_member()
    {
        await using var app = await StartAsync(app => app.MapPost("/amounts", (Amounts value) => TypedResults.Ok(value)).WithTisiliaOperation("amounts"),
            configure: o => o.Codecs.AddAdditionalCodecs(_dir));
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var written = """{"sure":123456789012345678901234567890,"maybe":-1,"none":null}""";
        Assert.Equal(written, await PostAsync(app, "/amounts", written));
        await RoundTripsAsync(app, export, [("amounts", new { sure = "123456789012345678901234567890", maybe = "-1", none = (string?)null })]);
        Assert.Empty(await SuiteRun.FailuresAsync(_dir, export, app.Services.GetRequiredService<IOptions<TisiliaOptions>>().Value));
    }

    [Fact]
    public async Task A_nullable_member_with_a_converter_of_the_applications_own_is_refused_without_a_binding()
    {
        await using var app = await StartAsync(app =>
        {
            app.MapPost("/cents", (Cents value) => TypedResults.Ok(value)).WithTisiliaOperation("cents");
            app.MapPost("/codes", (Codes value) => TypedResults.Ok(value)).WithTisiliaOperation("codes");
        });
        var refused = Export(app).Diagnostics.Items.Where(d => d.Severity == DiagnosticSeverity.Error && d.Rule == "SV05").Select(d => d.Message).ToList();
        // decimal and decimal?, DateTime? and Status?: the contract would describe the standard form, which the server neither reads nor writes
        Assert.Contains(refused, m => m.Contains(nameof(CentsConverter), StringComparison.Ordinal) && m.Contains("System.Decimal", StringComparison.Ordinal));
        Assert.Contains(refused, m => m.Contains(nameof(DayConverter), StringComparison.Ordinal) && m.Contains("System.DateTime", StringComparison.Ordinal));
        Assert.Contains(refused, m => m.Contains(nameof(LetterConverter), StringComparison.Ordinal) && m.Contains(nameof(Status), StringComparison.Ordinal));
        Assert.DoesNotContain(refused, m => m.Contains("NullableConverter", StringComparison.Ordinal));
    }

    /// <summary>Sends each value and expects the server's answer to decode to what was sent (or to <paramref name="received"/>).</summary>
    private async Task RoundTripsAsync(WebApplication app, ExportResult export, IReadOnlyList<(string Operation, object Body)> cases, IReadOnlyList<object>? received = null)
    {
        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [.. cases.Select(c => (c.Operation, (object)new { body = c.Body }))], execute: true);
        for (var i = 0; i < results.Count; i++)
        {
            using var result = JsonDocument.Parse(results[i]);
            Assert.True(result.RootElement.GetProperty("kind").GetString() == "response", results[i]);
            Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(received?[i] ?? cases[i].Body), result.RootElement.GetProperty("data")), results[i]);
        }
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
        builder.Services.AddTisilia(o => { o.ApiId = "enum-forms"; configure?.Invoke(o); });
        var app = builder.Build();
        map(app);
        await app.StartAsync();
        return app;
    }

    private static ExportResult Export(WebApplication app) => app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();

    public enum Status
    {
        Active,
        [JsonStringEnumMemberName("on-hold")]
        OnHold,
        InProgress,
    }

    [Flags]
    public enum Access
    {
        None = 0,
        Read = 1,
        ReadWrite = 4,
    }

    public enum Label
    {
        Plain = 1,
        [JsonStringEnumMemberName("1")]
        Digit = 7,
        [JsonStringEnumMemberName("a, b")]
        Comma = 3,
        [JsonStringEnumMemberName("8")]
        Eight = 0,
    }

    public sealed record Labels(Label Value, Label[] Values, Dictionary<Label, int> Counts);

    // declared in another order than the values, which is the order System.Text.Json looks the names up in
    public enum Level
    {
        High = 3,
        Low = 1,
        Least = 1,
        [JsonStringEnumMemberName("mid level")]
        Middle = 2,
    }

    public sealed record Levels(Level Value, Dictionary<Level, int> Counts);

    public sealed class PaddedNames : JsonNamingPolicy
    {
        public override string ConvertName(string name) => name + " ";
    }

    /// <summary>How an application names a naming policy in an attribute.</summary>
    public sealed class SnakeCaseEnumConverter() : JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower);

    public sealed record Forms(
        Status Plain,
        [property: JsonConverter(typeof(JsonStringEnumConverter))] Status Named,
        [property: JsonConverter(typeof(JsonStringEnumConverter<Status>))] Status? NamedOrNull,
        [property: JsonConverter(typeof(SnakeCaseEnumConverter))] Status Snake,
        [property: JsonConverter(typeof(SnakeCaseEnumConverter))] Status? SnakeOrNull,
        Status? PlainOrNull,
        Status[] Plains,
        [property: JsonConverter(typeof(JsonNumberEnumConverter<Status>))] Status Number);

    public sealed record NamedForms([property: JsonConverter(typeof(JsonStringEnumConverter))] Status Named, Status Plain);

    // no member is 2, and none is 0
    [Flags]
    public enum Mask
    {
        Low = 1,
        LowPair = 3,
        High = 4,
    }

    public sealed record Masks(Status Status, Mask Mask);

    [Flags]
    public enum Overlap
    {
        First = 3,
        Second = 6,
    }

    public sealed record Overlaps(Overlap Value, Overlap[] Values);

    public sealed record Keyed(Status Value, Dictionary<Status, int> Counts, Dictionary<Access, bool> Access);

    public sealed record Amounts(
        [property: JsonConverter(typeof(BigIntegerJsonConverter))] BigInteger Sure,
        [property: JsonConverter(typeof(BigIntegerJsonConverter))] BigInteger? Maybe,
        [property: JsonConverter(typeof(BigIntegerJsonConverter))] BigInteger? None);

    public sealed record Cents([property: JsonConverter(typeof(CentsConverter))] decimal? Amount);

    public sealed record Codes([property: JsonConverter(typeof(DayConverter))] DateTime? Day, [property: JsonConverter(typeof(LetterConverter))] Status? Letter);

    public sealed class CentsConverter : JsonConverter<decimal>
    {
        public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetInt64() / 100m;

        public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) => writer.WriteNumberValue((long)(value * 100));
    }

    public sealed class DayConverter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => DateTime.UnixEpoch.AddDays(reader.GetInt32());

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) => writer.WriteNumberValue((value - DateTime.UnixEpoch).Days);
    }

    public sealed class LetterConverter : JsonConverter<Status>
    {
        public override Status Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => (Status)(reader.GetString()![0] - 'A');

        public override void Write(Utf8JsonWriter writer, Status value, JsonSerializerOptions options) => writer.WriteStringValue(((char)('A' + (int)value)).ToString());
    }
}
