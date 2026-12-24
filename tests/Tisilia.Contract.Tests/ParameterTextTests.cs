using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Export;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// The text of a parameter arrives as the value the caller gave, or the client refuses it before sending. ASP.NET Core (v11.0.0) splits a
/// header list at the commas outside double quotes, trims each item, takes one pair of outer quotes off and drops empty items
/// (<c>ParsingHelpers.GetHeaderSplit</c>, minimal APIs and MVC). A minimal API reads a string as it is, so an empty one is a value of its
/// own; MVC reads a text without characters or of white space alone as null (<c>SimpleTypeModelBinder</c>, <c>TryParseModelBinder</c>),
/// a string only while <c>ConvertEmptyStringToNull</c> is on.
/// </summary>
public sealed class ParameterTextTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-parameter-text-" + Guid.NewGuid().ToString("N"));

    public ParameterTextTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Theory]
    [InlineData("list.minimal")]
    [InlineData("list.mvc")]
    public async Task Every_item_of_a_header_list_arrives_as_it_is_or_is_refused(string operation)
    {
        await using var app = await StartAsync();
        var export = Export(app);
        // every text of up to three of the characters the list syntax gives a meaning, before another item and as the last one
        var texts = new List<string>();
        for (var length = 0; length <= 3; length++)
        {
            for (var n = 0; n < (int)Math.Pow(5, length); n++)
            {
                texts.Add(string.Concat(Enumerable.Range(0, length).Select(i => "a,\" \t"[n / (int)Math.Pow(5, i) % 5])));
            }
        }

        string[][] lists = [.. texts.SelectMany(text => new[] { new[] { text, "z" }, ["z", text] })];
        var sent = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [.. lists.Select(list => (operation, (object)new Dictionary<string, object> { ["X-List"] = list }))]);
        for (var i = 0; i < lists.Length; i++)
        {
            var list = lists[i];
            // MVC's binder of the items reads one of white space alone as null, however it is written
            if (Travels(list) && !(operation == "list.mvc" && list.Any(string.IsNullOrWhiteSpace)))
            {
                Assert.True(sent[i].StartsWith("200 ", StringComparison.Ordinal) && JsonSerializer.Deserialize<string[]>(sent[i][4..])!.SequenceEqual(list), $"{JsonSerializer.Serialize(list)}: {sent[i]}");
            }
            else
            {
                Assert.True(sent[i].StartsWith("grammar: ", StringComparison.Ordinal), $"{JsonSerializer.Serialize(list)}: {sent[i]}");
            }
        }

        // both kinds occur: a comma travels in quotes, and an item that opens a quote it never closes takes the next one in
        Assert.Contains(lists, list => list is ["a,", "z"] && Travels(list));
        Assert.Contains(lists, list => list is ["z", "\","] && Travels(list));
        Assert.Contains(lists, list => list is ["\",", "z"] && !Travels(list));

        // the server's own list syntax, for an item written as it is or in quotes; the white space around a header value is not part of it
        static bool Travels(string[] list) => list.Aggregate((IEnumerable<string>)[""], (written, item) => written.SelectMany(w => new[] { item, "\"" + item + "\"" }, (w, i) => w.Length == 0 ? i : w + ", " + i))
            .Any(written => new HeaderDictionary { ["X-List"] = written.Trim(' ', '\t') }.GetCommaSeparatedValues("X-List").SequenceEqual(list));
    }

    [Fact]
    public async Task An_empty_string_reaches_a_minimal_API_as_an_empty_string()
    {
        await using var app = await StartAsync();
        var export = Export(app);
        var sent = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(),
        [
            ("text.minimal", new Dictionary<string, object?> { ["q"] = "", ["many"] = new[] { "", "a", "" }, ["X-Text"] = "" }),
            ("text.minimal", new Dictionary<string, object?> { ["q"] = " ", ["orNull"] = "", ["orDefault"] = "", ["many"] = new[] { " " }, ["X-Text"] = "a" }),
            ("text.minimal", new Dictionary<string, object?> { ["q"] = "a", ["X-Text"] = "a" }),
            ("list.minimal", new Dictionary<string, object?> { ["X-List"] = new[] { "a", "" } }),
            ("versions.minimal", new { versions = new[] { "1.2", "3.4" } }),
            ("versions.minimal", new { versions = new[] { "1.2", "" } }),
        ]);
        Assert.Equal("""200 {"q":"","orNull":null,"orDefault":"sort","many":["","a",""],"header":""}""", sent[0]);
        Assert.Equal("""200 {"q":" ","orNull":"","orDefault":"","many":[" "],"header":"a"}""", sent[1]);
        Assert.Equal("""200 {"q":"a","orNull":null,"orDefault":"sort","many":[],"header":"a"}""", sent[2]);
        Assert.StartsWith("grammar: ", sent[3], StringComparison.Ordinal);
        Assert.Equal(EmptyPolicy.Reject, export.Index!.Binders[Assert.Single(export.Index.Operations["list.minimal"].Parameters).BinderId].EmptyPolicy);

        // the parser of an array's items is not asked for an empty one, so the server would read it as null
        Assert.Equal("""200 ["1.2","3.4"]""", sent[4]);
        Assert.StartsWith("grammar: ", sent[5], StringComparison.Ordinal);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal("""["1.2",null]""", await client.GetStringAsync("/minimal/versions?versions=1.2&versions="));
    }

    [Fact]
    public async Task A_text_MVC_reads_as_null_is_refused_before_it_is_sent()
    {
        await using var app = await StartAsync();
        var export = Export(app);
        var valid = new Dictionary<string, object?> { ["id"] = "i", ["q"] = "q", ["Kept"] = "k" };
        Dictionary<string, object?> With(string name, object value) => new(valid) { [name] = value };
        string[] blank = ["", " ", "\t", " \u3000\u0085"];
        (string Name, object Value)[] refused =
        [
            .. blank.SelectMany(text => new (string, object)[] { ("q", text), ("orNull", text), ("many", new[] { "a", text }), ("X-Text", text), ("version", text) }),
            .. blank[1..].Select(text => ("id", (object)text)),
            ("letter", " "), ("letterOrNull", " "), ("letterOrNull", "\u3000"),
        ];
        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(),
        [
            ("text.mvc", valid),
            // a string that MVC is told to keep arrives as it is
            ("text.mvc", With("Kept", "")),
            ("text.mvc", With("Kept", " ")),
            ("text.mvc", new Dictionary<string, object?>(valid) { ["orNull"] = " a ", ["many"] = new[] { " a", "b " }, ["letterOrNull"] = "x", ["version"] = "1.2" }),
            .. refused.Select(c => ("text.mvc", (object)With(c.Name, c.Value))),
        ]);
        Assert.Equal("""200 {"id":"i","q":"q","orNull":null,"kept":"k","many":[],"letter":"d","letterOrNull":null,"version":null,"header":null}""", results[0]);
        Assert.Equal("""200 {"id":"i","q":"q","orNull":null,"kept":"","many":[],"letter":"d","letterOrNull":null,"version":null,"header":null}""", results[1]);
        Assert.Equal("""200 {"id":"i","q":"q","orNull":null,"kept":" ","many":[],"letter":"d","letterOrNull":null,"version":null,"header":null}""", results[2]);
        Assert.Equal("""200 {"id":"i","q":"q","orNull":" a ","kept":"k","many":[" a","b "],"letter":"d","letterOrNull":"x","version":"1.2","header":null}""", results[3]);
        for (var i = 0; i < refused.Length; i++)
        {
            Assert.True(results[i + 4].StartsWith("grammar: ", StringComparison.Ordinal), $"{refused[i].Name} {JsonSerializer.Serialize(refused[i].Value)}: {results[i + 4]}");
        }

        // what the server makes of them: null where the parameter allows it, a 400 where it does not
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var query = "?q=q&kept=k&orNull=%20&many=a&many=%20&letterOrNull=%20&version=%20";
        Assert.Equal("""{"id":"i","q":"q","orNull":null,"kept":"k","many":["a",null],"letter":"d","letterOrNull":null,"version":null,"header":null}""", await client.GetStringAsync("/mvc/text/i" + query));
        foreach (var bad in new[] { "/mvc/text/%20?q=q&kept=k", "/mvc/text/i?q=%20&kept=k", "/mvc/text/i?q=q&kept=k&letter=%20" })
        {
            using var response = await client.GetAsync(bad);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [Fact]
    public async Task A_form_value_MVC_reads_as_null_is_refused_before_it_is_sent()
    {
        await using var app = await StartAsync();
        var export = Export(app);
        (string Name, object Value)[] refused = [("text", " "), ("letterOrNull", " "), ("letterOrNull", "\u3000"), ("version", ""), ("version", " ")];
        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(),
        [
            ("form.mvc", new { body = new { text = "t", letterOrNull = "x", version = "1.2" } }),
            .. refused.Select(c => ("form.mvc", (object)new { body = new Dictionary<string, object> { ["text"] = "t", [c.Name] = c.Value } })),
        ]);
        Assert.Equal("""200 {"text":"t","letterOrNull":"x","version":"1.2"}""", results[0]);
        for (var i = 0; i < refused.Length; i++)
        {
            Assert.True(results[i + 1].StartsWith("grammar: ", StringComparison.Ordinal), $"{refused[i].Name} {JsonSerializer.Serialize(refused[i].Value)}: {results[i + 1]}");
        }

        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var response = await client.PostAsync("/mvc/form", new FormUrlEncodedContent([new("text", "t"), new("letterOrNull", " "), new("version", " ")]));
        Assert.Equal("""{"text":"t","letterOrNull":null,"version":null}""", await response.Content.ReadAsStringAsync());
    }

    private static async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.AddControllers().ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new OneController(typeof(ParameterTextController))));
        builder.Services.AddTisilia(o => o.ApiId = "parameter-text");
        var app = builder.Build();
        app.MapControllers();
        app.MapGet("/minimal/list", ([FromHeader(Name = "X-List")] string[] list) => TypedResults.Ok(list)).WithTisiliaOperation("list.minimal");
        app.MapGet("/minimal/text", (string q, string? orNull, string[] many, [FromHeader(Name = "X-Text")] string text, string orDefault = "sort") =>
            TypedResults.Ok(new MinimalTexts(q, orNull, orDefault, many, text))).WithTisiliaOperation("text.minimal");
        app.MapGet("/minimal/versions", (Version?[] versions) => TypedResults.Ok(versions.Select(v => v?.ToString()).ToArray())).WithTisiliaOperation("versions.minimal");
        await app.StartAsync();
        return app;
    }

    private static ExportResult Export(WebApplication app)
    {
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        return export;
    }

    private sealed class OneController(Type controller) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear(); feature.Controllers.Add(controller.GetTypeInfo());
        }
    }
}

public sealed record MinimalTexts(string Q, string? OrNull, string OrDefault, string[] Many, string Header);

public sealed record MvcTexts(string Id, string Q, string? OrNull, string? Kept, List<string> Many, char Letter, char? LetterOrNull, string? Version, string? Header);

public sealed class KeptText
{
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? Kept { get; set; }
}

public sealed record MvcFormTexts(string Text, char? LetterOrNull, string? Version);

[ApiController]
[NonController]
public sealed class ParameterTextController : ControllerBase
{
    [HttpGet("/mvc/list")]
    [TisiliaOperation("list.mvc")]
    public ActionResult<string[]> List([FromHeader(Name = "X-List")] string[] list) => list;

    [HttpGet("/mvc/text/{id}")]
    [TisiliaOperation("text.mvc")]
    public ActionResult<MvcTexts> Text(string id, [FromQuery] string q, [FromQuery] string? orNull, [FromQuery] KeptText model,
        [FromQuery] List<string> many, [FromQuery] char? letterOrNull, [FromQuery] Version? version, [FromHeader(Name = "X-Text")] string? text, [FromQuery] char letter = 'd') =>
        new MvcTexts(id, q, orNull, model.Kept, many, letter, letterOrNull, version?.ToString(), text);

    [HttpPost("/mvc/form")]
    [TisiliaOperation("form.mvc")]
    public ActionResult<MvcFormTexts> Form([FromForm] string text, [FromForm] char? letterOrNull, [FromForm] Version? version) => new MvcFormTexts(text, letterOrNull, version?.ToString());
}
