using System.Net;
using System.Reflection;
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
using Tisilia.Generator.Diagnostics;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// The media type a form is sent as. Oracle: Kestrel answers what the endpoint read from the body the runtime's encoder wrote. A minimal
/// API answers a request without a body with 400 (RequestDelegateFactory), and routing answers a media type the endpoint does not accept
/// with 415 (AcceptsMatcherPolicy, aspnetcore v11.0.0).
/// </summary>
public sealed class FormMediaTests : IDisposable
{
    private const string Urlencoded = "application/x-www-form-urlencoded", Multipart = "multipart/form-data";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-form-media-" + Guid.NewGuid().ToString("N"));

    public FormMediaTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task A_form_without_a_field_reaches_a_minimal_API_that_needs_none()
    {
        await using var app = await StartAsync(a =>
        {
            a.MapPost("/values", ([FromForm] string? title, [FromForm] int? count) => $"{title ?? "none"}|{count}").DisableAntiforgery().WithTisiliaOperation("values");
            a.MapPost("/model", ([FromForm] OptionalForm? form) => form is null ? "none" : $"{form.Title}|{form.Count}").DisableAntiforgery().WithTisiliaOperation("model");
            a.MapPost("/needed", ([FromForm] OptionalForm form) => $"{form.Title}|{form.Count}").DisableAntiforgery().WithTisiliaOperation("needed");
            a.MapPost("/one", ([FromForm] string title, [FromForm] int? count) => $"{title}|{count}").DisableAntiforgery().WithTisiliaOperation("one");
            a.MapPost("/accepts", ([FromForm] string? title) => title ?? "none").DisableAntiforgery().Accepts<OptionalForm>(Urlencoded).WithTisiliaOperation("accepts");
            a.MapPost("/wildcard", ([FromForm] string title) => title).DisableAntiforgery().Accepts<OptionalForm>("multipart/*").WithTisiliaOperation("wildcard");
        });
        var sent = await SendAsync(app,
        [
            ("values", new { body = new { } }), ("values", new { body = new { count = 2 } }),
            ("model", new { body = new { } }), ("model", new { body = new { Title = "t" } }),
            ("needed", new { body = new { Title = "t" } }),
            ("one", new { body = new { title = "t" } }),
            ("accepts", new { body = new { title = "t" } }), ("wildcard", new { body = new { title = "t" } }),
        ]);
        Assert.Equal(["200 none|", "200 none|2", "200 none", "200 t|", "200 t|", "200 t|", "200 t", "200 t"], sent);

        // a model that must not be null would be null, and the handler's own code would fail: the server refuses the form of no fields
        Assert.Equal(["values " + Multipart, "model " + Multipart, "needed " + Urlencoded, "one " + Urlencoded, "accepts " + Urlencoded, "wildcard " + Multipart], Media(app));
        Assert.StartsWith("400", Assert.Single(await SendAsync(app, [("needed", new { body = new { } })])), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_controllers_form_is_sent_as_its_Consumes_says()
    {
        await using var app = await StartAsync(_ => { }, typeof(FormMediaController));
        Assert.Equal(["urlencoded " + Urlencoded, "multipart " + Multipart, "either " + Multipart, "undeclared " + Multipart], Media(app));
        Assert.Equal(Enumerable.Repeat("200 t", 4), await SendAsync(app, [.. new[] { "urlencoded", "multipart", "either", "undeclared" }.Select(o => (o, (object)new { body = new { title = "t" } }))]));
    }

    [Theory]
    [InlineData(typeof(UrlencodedFileController), "accepts application/x-www-form-urlencoded, which cannot carry the form's files")]
    [InlineData(typeof(JsonFormController), "accepts application/json, which is not a form")]
    public async Task A_form_that_the_endpoint_does_not_accept_is_an_error(Type controller, string message)
    {
        await using var app = await StartAsync(_ => { }, controller);
        var error = Assert.Single(app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh().Diagnostics.Items, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal("SV29", error.Rule);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var form = new MultipartFormDataContent { { new ByteArrayContent([1]), "file", "a.txt" } };
        using var response = await client.PostAsync("/form", form);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task A_text_whose_first_character_the_server_would_drop_is_refused()
    {
        await using var app = await StartAsync(a =>
        {
            a.MapPost("/urlencoded", ([FromForm] string text) => Codes(text)).DisableAntiforgery().Accepts<OptionalForm>(Urlencoded).WithTisiliaOperation("urlencoded");
            a.MapPost("/multipart", ([FromForm] string text) => Codes(text)).DisableAntiforgery().Accepts<OptionalForm>(Multipart).WithTisiliaOperation("multipart");
            a.MapPost("/labels", ([FromForm] Dictionary<string, string> labels) => Codes(labels["a"])).DisableAntiforgery().Accepts<OptionalForm>(Multipart).WithTisiliaOperation("labels");
            a.MapPost("/file", (IFormFile file) => file.Length).DisableAntiforgery().WithTisiliaOperation("file");
        });
        const string refused = "grammar: a multipart form value cannot begin with U+FEFF, which the server reads as a byte order mark and drops";
        Assert.Equal(["200 feff 0061", refused, "200 0061 feff", refused, "200 0061 feff", "200 4"], await SendAsync(app,
        [
            ("urlencoded", new { body = new { text = "﻿a" } }), ("multipart", new { body = new { text = "﻿a" } }), ("multipart", new { body = new { text = "a﻿" } }),
            ("labels", new { body = new Dictionary<string, object> { ["labels"] = Map("a", "﻿a") } }), ("labels", new { body = new Dictionary<string, object> { ["labels"] = Map("a", "a﻿") } }),
            ("file", new { body = new Dictionary<string, object> { ["file"] = new Dictionary<string, object> { ["$file"] = new { name = "a.txt", text = "﻿a" } } } }),
        ]));

        // Kestrel: a field is read with a StreamReader that looks for a byte order mark (MultipartSectionStreamExtensions, aspnetcore v11.0.0)
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var form = new MultipartFormDataContent { { new ByteArrayContent([0xef, 0xbb, 0xbf, 0x61]), "text" } };
        using var response = await client.PostAsync("/multipart", form);
        Assert.Equal("0061", await response.Content.ReadAsStringAsync());

        static string Codes(string text) => string.Join(' ', text.Select(c => ((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture)));
        static object Map(string key, string value) => new Dictionary<string, object> { ["$map"] = new[] { new[] { key, value } } };
    }

    private static IEnumerable<string> Media(WebApplication app) =>
        Export(app).Index!.Operations.Values.Select(o => o.Id + " " + ((FormRequestBody)o.RequestBody).MediaType);

    private async Task<IReadOnlyList<string>> SendAsync(WebApplication app, IReadOnlyList<(string Operation, object Args)> cases) =>
        await InterpreterRequests.SendAsync(_dir, Export(app).Text!, app.Urls.Single(), cases);

    private static ExportResult Export(WebApplication app)
    {
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        return export;
    }

    private static async Task<WebApplication> StartAsync(Action<WebApplication> map, Type? controller = null)
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        if (controller is not null) { builder.Services.AddControllers().ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new OneController(controller))); }
        builder.Services.AddTisilia(o => o.ApiId = "form-media");
        var app = builder.Build();
        map(app);
        if (controller is not null) { app.MapControllers(); }
        await app.StartAsync();
        return app;
    }

    private sealed class OneController(Type controller) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear(); feature.Controllers.Add(controller.GetTypeInfo());
        }
    }
}

public sealed class OptionalForm
{
    public string? Title { get; set; }

    public int? Count { get; set; }
}

[ApiController]
[NonController]
public sealed class FormMediaController : ControllerBase
{
    [HttpPost("/urlencoded")]
    [Consumes("application/x-www-form-urlencoded")]
    [TisiliaOperation("urlencoded")]
    public ActionResult<string> Urlencoded([FromForm] string title) => title;

    [HttpPost("/multipart")]
    [Consumes("multipart/form-data")]
    [TisiliaOperation("multipart")]
    public ActionResult<string> Multipart([FromForm] string title) => title;

    [HttpPost("/either")]
    [Consumes("application/x-www-form-urlencoded", "multipart/form-data")]
    [TisiliaOperation("either")]
    public ActionResult<string> Either([FromForm] string title) => title;

    [HttpPost("/undeclared")]
    [TisiliaOperation("undeclared")]
    public ActionResult<string> Undeclared([FromForm] string title) => title;
}

[ApiController]
[NonController]
public sealed class UrlencodedFileController : ControllerBase
{
    [HttpPost("/form")]
    [Consumes("application/x-www-form-urlencoded")]
    [TisiliaOperation("form")]
    public ActionResult<long> Post(IFormFile file) => file.Length;
}

[ApiController]
[NonController]
public sealed class JsonFormController : ControllerBase
{
    [HttpPost("/form")]
    [Consumes("application/json")]
    [TisiliaOperation("form")]
    public ActionResult<string> Post([FromForm] string title) => title;
}
