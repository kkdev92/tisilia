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
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Export;
using Tisilia.Contract;
using Tisilia.Generator.Diagnostics;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// The members of a JSON body that a request leaves out, sends as null or adds to those the type has. Oracle: what Kestrel answers, under
/// each setting of the application's <see cref="JsonSerializerOptions"/> that decides over it.
/// </summary>
public sealed partial class RequestMemberTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-request-members-" + Guid.NewGuid().ToString("N"));

    public RequestMemberTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    // the client reads a nullable member it left out as null. A server that holds something else there is reported, whichever members the
    // request has to have
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_default_the_server_gives_a_member_left_out_is_reported_next_to_a_required_one(bool parameters, bool annotations)
    {
        await using var app = await StartAsync(o => { o.RespectRequiredConstructorParameters = parameters; o.RespectNullableAnnotations = annotations; }, map =>
        {
            map.MapPost("/built", (Built value) => value).WithTisiliaOperation("built.post");
            map.MapPost("/keyword", (Keyword value) => value).WithTisiliaOperation("keyword.post");
            map.MapPost("/attributed", (Attributed value) => value).WithTisiliaOperation("attributed.post");
            map.MapPost("/guarded", (Guarded value) => value).WithTisiliaOperation("guarded.post");
        });
        List<string> held = [];
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        foreach (var type in new[] { nameof(Built), nameof(Keyword), nameof(Attributed), nameof(Guarded) })
        {
            using var response = await client.PostAsync("/" + type.ToLowerInvariant(), Json("""{"name":"a"}"""));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var value = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            held.AddRange(value.Where(m => m.Key != "name" && m.Value is not null).Select(m => $"{type}.{m.Key}"));
        }

        Assert.Equal(["Built.id", "Keyword.id", "Attributed.items", "Guarded.count"], held);
        var errors = Export(app).Diagnostics.Items.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.All(errors, e => Assert.Equal("SV19", e.Rule));
        Assert.Equal(held.Order(StringComparer.Ordinal), errors.Select(Member).Order(StringComparer.Ordinal));
        Assert.Contains("the server constructs \"d\" instead of null", errors.Single(e => Member(e) == "Built.id").Message, StringComparison.Ordinal);
        Assert.Contains("the server constructs 3 instead of null", errors.Single(e => Member(e) == "Guarded.count").Message, StringComparison.Ordinal);
    }

    // no response shows the value, and the server's own code has it instead of the null of the client
    [Fact]
    public async Task A_default_of_a_member_with_a_private_getter_is_reported()
    {
        await using var app = await StartAsync(_ => { }, map => map.MapPost("/quiet", (Quiet value) => value.InUse).WithTisiliaOperation("quiet.post"));
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var response = await client.PostAsync("/quiet", Json("""{"name":"a"}"""));
        Assert.Equal("en", await response.Content.ReadAsStringAsync());

        var error = Assert.Single(Export(app).Diagnostics.Items, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(("SV19", "Quiet.locale"), (error.Rule, Member(error)));
        Assert.Contains("the server constructs \"en\" instead of null", error.Message, StringComparison.Ordinal);
    }

    // the context names the type of the member, and not that of the list the server puts there
    [Fact]
    public async Task A_default_is_reported_with_a_source_generated_context_alone()
    {
        await using var app = await StartAsync(o => o.TypeInfoResolver = ListedContext.Default, map => map.MapPost("/listed", (Listed value) => value).WithTisiliaOperation("listed.post"));
        Assert.Null(ListedContext.Default.GetTypeInfo(typeof(List<int>)));
        var error = Assert.Single(Export(app).Diagnostics.Items, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(("SV19", "Listed.items"), (error.Rule, Member(error)));
        Assert.Contains("the server constructs [1] instead of null", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(JsonUnmappedMemberHandling.Skip)]
    [InlineData(JsonUnmappedMemberHandling.Disallow)]
    public async Task A_type_decides_over_the_options_what_becomes_of_a_member_it_does_not_have(JsonUnmappedMemberHandling handling)
    {
        await using var app = await StartAsync(o => o.UnmappedMemberHandling = handling, map =>
        {
            map.MapPost("/plain", (Plain value) => value.Name).WithTisiliaOperation("plain.post");
            map.MapPost("/lenient", (Lenient value) => value.Name).WithTisiliaOperation("lenient.post");
            map.MapPost("/strict", (Strict value) => value.Name).WithTisiliaOperation("strict.post");
            map.MapPost("/open", (Open value) => value.Name).WithTisiliaOperation("open.post");
        });
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var refused = new List<string>();
        foreach (var type in new[] { nameof(Plain), nameof(Lenient), nameof(Strict), nameof(Open) })
        {
            using var response = await client.PostAsync("/" + type.ToLowerInvariant(), Json("""{"name":"a","other":1}"""));
            if (response.StatusCode == HttpStatusCode.BadRequest) { refused.Add(type); }
            var model = export.Index!.Types.Values.Single(t => t.ClrIdentity.EndsWith("+" + type, StringComparison.Ordinal));
            var wire = Assert.IsType<ObjectWire>(export.Index.Wires[export.Index.Codecs[model.Id + ".codec"].Capabilities.Request!.Wire.WireId].Shape);
            Assert.Equal((type, response.StatusCode == HttpStatusCode.BadRequest), (type, wire.Additional is RejectAdditional));
        }

        Assert.Equal(handling == JsonUnmappedMemberHandling.Disallow ? [nameof(Plain), nameof(Strict)] : [nameof(Strict)], refused);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_null_that_the_server_refuses_is_reported_where_the_client_sends_any_JSON(bool annotations)
    {
        await using var app = await StartAsync(o => o.RespectNullableAnnotations = annotations, map =>
        {
            map.MapPost("/any", (Any value) => TypedResults.Ok()).WithTisiliaOperation("any.post");
            map.MapPost("/node", (Node value) => TypedResults.Ok()).WithTisiliaOperation("node.post");
            map.MapPost("/element", (Element value) => TypedResults.Ok()).WithTisiliaOperation("element.post");
            map.MapPost("/record", (Record value) => TypedResults.Ok()).WithTisiliaOperation("record.post");
            map.MapPost("/annotated", (Annotated value) => TypedResults.Ok()).WithTisiliaOperation("annotated.post");
        });
        var export = Export(app);
        string[] types = [nameof(Any), nameof(Node), nameof(Element), nameof(Record), nameof(Annotated)];
        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(),
            // where the annotation allows no null, the null of any JSON is a value of the client: { kind: "null" }
            [.. types.Select(t => (t.ToLowerInvariant() + ".post", (object)new { body = new { value = t == nameof(Annotated) ? null : new { kind = "null" } } }))]);
        var refused = types.Where((_, i) => results[i].StartsWith("400", StringComparison.Ordinal)).ToList();
        Assert.Equal(annotations ? [nameof(Any), nameof(Node), nameof(Record)] : [], refused);
        Assert.All(results, r => Assert.Matches("^(200|400) ", r));

        Assert.All(export.Diagnostics.Items, d => Assert.Equal((DiagnosticSeverity.Warning, "SV06"), (d.Severity, d.Rule)));
        Assert.Equal(refused.Select(t => t + ".value"), export.Diagnostics.Items.Select(Member));
        if (annotations)
        {
            Assert.Contains("declare it 'object?'", export.Diagnostics.Items[0].Fix, StringComparison.Ordinal);
            Assert.Contains("declare it 'JsonNode?'", export.Diagnostics.Items[1].Fix, StringComparison.Ordinal);
        }
    }

    private static string Member(Diagnostic diagnostic) => diagnostic.Message.Split('\'')[1];

    private static StringContent Json(string text) => new(text, Encoding.UTF8, "application/json");

    private static ExportResult Export(WebApplication app) => app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();

    private static async Task<WebApplication> StartAsync(Action<JsonSerializerOptions> json, Action<WebApplication> map)
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(o => json(o.SerializerOptions));
        builder.Services.AddTisilia(o => o.ApiId = "request-members");
        var app = builder.Build();
        map(app);
        await app.StartAsync();
        return app;
    }

    public sealed record Built(string Name, string? Id = "d", string? None = null);

    public sealed class Keyword
    {
        public required string Name { get; set; }
        public string? Id { get; set; } = "d";
        public string? None { get; set; }
    }

    public sealed class Attributed
    {
        [JsonRequired]
        public string Name { get; set; } = null!;
        public List<int>? Items { get; set; } = [1];
        public List<int>? None { get; set; }
    }

    // the constructor takes no request without a name, so nothing is built from an empty object
    public sealed class Guarded(string name, int? count = 3, int? none = null)
    {
        public string Name { get; } = name ?? throw new ArgumentNullException(nameof(name));
        public int? Count { get; } = count;
        public int? None { get; } = none;
    }

    public sealed class Quiet
    {
        public required string Name { get; set; }
        public string? Locale { private get; set; } = "en";
        public string? None { private get; set; }

        internal string? InUse => None ?? Locale;
    }

    public sealed class Listed
    {
        public required string Name { get; set; }
        public IReadOnlyCollection<int>? Items { get; set; } = new List<int> { 1 };
    }

    [JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
    [JsonSerializable(typeof(Listed))]
    internal sealed partial class ListedContext : JsonSerializerContext;

    public sealed record Plain(string Name);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
    public sealed record Lenient(string Name);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record Strict(string Name);

    public sealed record Open(string Name)
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Others { get; set; }
    }

    public sealed class Any
    {
        public object Value { get; set; } = 0;
    }

    public sealed class Node
    {
        public JsonNode Value { get; set; } = new JsonObject();
    }

    public sealed class Element
    {
        public JsonElement Value { get; set; }
    }

    public sealed record Record(object Value);

    public sealed class Annotated
    {
        public object? Value { get; set; }
    }
}
