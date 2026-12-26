using System.Collections.Immutable;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Export;
using Tisilia.Generator.Diagnostics;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// Settings of an application's <see cref="JsonSerializerOptions"/> that apply to every type: the encoder, a naming policy of its own and
/// <see cref="JsonSerializerOptions.PreferredObjectCreationHandling"/>. Oracle: what Kestrel answers and the client reads, and what
/// System.Text.Json reads into a value that has members already.
/// </summary>
public sealed class SerializerSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-serializer-settings-" + Guid.NewGuid().ToString("N"));

    public SerializerSettingsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task An_encoder_decides_what_is_escaped_and_not_what_the_client_reads()
    {
        static void Map(WebApplication app) => app.MapGet("/text", () => new Settings("日本 <b>", [])).WithTisiliaOperation("text.get");
        await using var plain = await StartAsync(o => o.Encoder = JavaScriptEncoder.Default, Map);
        await using var app = await StartAsync(o => o.Encoder = JavaScriptEncoder.Create(UnicodeRanges.All), Map);
        var export = Export(app);
        Assert.Empty(export.Diagnostics.Items);
        Assert.Equal(Export(plain).Text, export.Text);

        using var client = new HttpClient();
        Assert.Contains("日本 \\u003Cb\\u003E", await client.GetStringAsync(app.Urls.Single() + "/text"), StringComparison.Ordinal);
        var result = Assert.Single(await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [("text.get", new { })], execute: true));
        using var read = JsonDocument.Parse(result);
        Assert.Equal("日本 <b>", read.RootElement.GetProperty("data").GetProperty("title").GetString());

        await using var own = await StartAsync(o => o.Encoder = new OwnEncoder(), Map);
        var error = Assert.Single(Export(own).Diagnostics.Items);
        Assert.Equal((DiagnosticSeverity.Error, "SV16"), (error.Severity, error.Rule));
        Assert.Contains("'OwnEncoder'", error.Message, StringComparison.Ordinal);
        Assert.Contains("JavaScriptEncoder.Create(...)", error.Fix, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_naming_policy_of_the_application_is_the_names_it_gives()
    {
        await using var app = await StartAsync(o => { o.PropertyNamingPolicy = new Prefixed("p_"); o.DictionaryKeyPolicy = new Prefixed("k_"); }, map =>
            map.MapPost("/echo", (Settings settings) => settings).WithTisiliaOperation("settings.echo"));
        var export = Export(app);
        Assert.Empty(export.Diagnostics.Items);
        Assert.All(export.Index!.Types.Values.Where(t => t.ClrIdentity.EndsWith("+Settings", StringComparison.Ordinal)),
            t => Assert.Equal(["p_counts", "p_title"], Assert.IsType<ObjectShape>(t.Shape).Properties.Select(p => p.Name).Order(StringComparer.Ordinal)));
        var policy = Assert.Single(export.Index.Bindings.Values, b => b.Kind == BindingKind.NamingPolicy);
        Assert.Equal("Tisilia.Contract.Tests.SerializerSettingsTests+Prefixed", Assert.Single(policy.Context).Value);

        var result = Assert.Single(await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(),
            [("settings.echo", new { body = new Dictionary<string, object> { ["p_title"] = "a", ["p_counts"] = new Dictionary<string, object[]> { ["$entries"] = [new object[] { "x", 1 }] } } })], execute: true));
        using var read = JsonDocument.Parse(result);
        // System.Text.Json applies the key policy where it writes, so the client gets the keys that the server sends
        Assert.True(read.RootElement.TryGetProperty("data", out var data), result);
        Assert.Equal("""{"p_title":"a","p_counts":{"$entries":[["k_x",1]]}}""", data.GetRawText());
    }

    [Fact]
    public async Task Populate_for_every_type_concerns_the_members_it_applies_to()
    {
        await using var app = await StartAsync(o => o.PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate, map =>
        {
            map.MapPost("/filled", (Filled value) => value.List.Count).WithTisiliaOperation("filled.post");
            map.MapPost("/built", (BuiltFilled value) => value.List.Count).WithTisiliaOperation("built.post");
            map.MapPost("/replaced", (ReplacedFilled value) => value.List.Count).WithTisiliaOperation("replaced.post");
            map.MapPost("/tagged", (TaggedFilled value) => value.List.Count).WithTisiliaOperation("tagged.post");
        });
        var options = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
        List<string> kept = [];
        void Observe<T>(string member, string json, Func<T, bool> keeps)
        {
            if (keeps(JsonSerializer.Deserialize<T>($$"""{"{{member}}":{{json}}}""", options)!))
            {
                kept.Add($"{typeof(T).Name}.{member}");
            }
        }

        Observe<Filled>("array", """["b"]""", v => v.Array.Contains("a"));
        Observe<Filled>("list", """["b"]""", v => v.List.Contains("a"));
        Observe<Filled>("only", """["b"]""", v => v.Only.Contains("a"));
        Observe<Filled>("set", """["b"]""", v => v.Set.Contains("a"));
        Observe<Filled>("readOnly", """["b"]""", v => v.ReadOnly.Contains("a"));
        Observe<Filled>("sequence", """["b"]""", v => v.Sequence.Contains("a"));
        Observe<Filled>("immutable", """["b"]""", v => v.Immutable.Contains("a"));
        Observe<Filled>("map", """{"b":2}""", v => v.Map.ContainsKey("a"));
        Observe<Filled>("readOnlyMap", """{"b":2}""", v => v.ReadOnlyMap.ContainsKey("a"));
        Observe<Filled>("inner", """{"other":"b"}""", v => v.Inner.Kept == "a");
        Observe<Filled>("record", """{"other":"b"}""", v => v.Record.Kept == "a");
        Observe<Filled>("text", "\"b\"", v => v.Text == "a");
        Observe<BuiltFilled>("list", """["b"]""", v => v.List.Contains("a"));
        Observe<ReplacedFilled>("list", """["b"]""", v => v.List.Contains("a"));
        Observe<TaggedFilled>("list", """["b"]""", v => v.List.Contains("a"));
        Assert.Equal(["Filled.list", "Filled.only", "Filled.set", "Filled.map", "Filled.inner", "Filled.record"], kept);

        var errors = Export(app).Diagnostics.Items.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.All(errors, e => Assert.Equal("SV19", e.Rule));
        Assert.Equal(kept.Order(StringComparer.Ordinal), errors.Select(e => e.Message.Split('\'')[1]).Order(StringComparer.Ordinal));
    }

    private static ExportResult Export(WebApplication app) => app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();

    private static async Task<WebApplication> StartAsync(Action<JsonSerializerOptions> json, Action<WebApplication> map)
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(o => json(o.SerializerOptions));
        builder.Services.AddTisilia(o => o.ApiId = "serializer-settings");
        var app = builder.Build();
        map(app);
        await app.StartAsync();
        return app;
    }

    public sealed record Settings(string Title, Dictionary<string, int> Counts);

    private sealed class Prefixed(string prefix) : JsonNamingPolicy
    {
        public override string ConvertName(string name) => prefix + name.ToLowerInvariant();
    }

    public sealed class Inner
    {
        public string Kept { get; set; } = "";
        public string Other { get; set; } = "";
    }

    public sealed record InnerRecord(string Other)
    {
        public string Kept { get; set; } = "";
    }

    public sealed class Filled
    {
        public string[] Array { get; set; } = ["a"];
        public List<string> List { get; set; } = ["a"];
        public List<string> Only { get; } = ["a"];
        public ISet<string> Set { get; set; } = new HashSet<string> { "a" };
        public IReadOnlyList<string> ReadOnly { get; set; } = ["a"];
        public IEnumerable<string> Sequence { get; set; } = ["a"];
        public ImmutableArray<string> Immutable { get; set; } = ["a"];
        public Dictionary<string, int> Map { get; set; } = new() { ["a"] = 1 };
        public IReadOnlyDictionary<string, int> ReadOnlyMap { get; set; } = new Dictionary<string, int> { ["a"] = 1 };
        public Inner Inner { get; set; } = new() { Kept = "a" };
        public InnerRecord Record { get; set; } = new("") { Kept = "a" };
        public string Text { get; set; } = "a";
    }

    // built through the parameters of its constructor
    public sealed class BuiltFilled(string name)
    {
        public string Name { get; } = name;
        public List<string> List { get; set; } = ["a"];
    }

    [JsonObjectCreationHandling(JsonObjectCreationHandling.Replace)]
    public sealed class ReplacedFilled
    {
        public List<string> List { get; set; } = ["a"];
    }

    [JsonDerivedType(typeof(TaggedFilled), "tagged")]
    public class TaggedFilled
    {
        public List<string> List { get; set; } = ["a"];
    }

    private sealed unsafe class OwnEncoder : JavaScriptEncoder
    {
        public override int MaxOutputCharactersPerInputCharacter => Default.MaxOutputCharactersPerInputCharacter;
        public override int FindFirstCharacterToEncode(char* text, int textLength) => Default.FindFirstCharacterToEncode(text, textLength);
        public override bool TryEncodeUnicodeScalar(int unicodeScalar, char* buffer, int bufferLength, out int numberOfCharactersWritten) => Default.TryEncodeUnicodeScalar(unicodeScalar, buffer, bufferLength, out numberOfCharactersWritten);
        public override bool WillEncode(int unicodeScalar) => Default.WillEncode(unicodeScalar);
    }
}
