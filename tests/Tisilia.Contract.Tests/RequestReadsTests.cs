using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Bindings;
using Tisilia.AspNetCore.Export;
using Tisilia.Documents;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Validation;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// What the request pipeline reads outside an endpoint's parameters — a middleware or filter that reads an idempotency key — is declared
/// on the endpoint or its group (<c>WithTisiliaRequestReads</c>) and becomes typed parameters; headers a caller passes through without a
/// type are allowed the same way (<c>WithTisiliaRequestHeaders</c>).
/// </summary>
public sealed class RequestReadsTests : IDisposable
{
    private const string Key = "550e8400-e29b-41d4-a716-446655440000";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-request-reads-" + Guid.NewGuid().ToString("N"));

    public RequestReadsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task Pipeline_reads_are_typed_parameters_and_passed_headers_are_allowed()
    {
        await using var app = await StartAsync(group => group
            .WithTisiliaRequestReads(reads => reads.Header<Guid>("Idempotency-Key").Header<string>("If-Match", optional: true))
            .WithTisiliaRequestHeaders("Accept-Language", "X-Request-Id"));
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var index = export.Index!;

        foreach (var operation in new[] { "orders.create", "orders.list" })
        {
            var op = index.Operations[operation];
            var key = Assert.Single(op.Parameters, p => p.Name == "Idempotency-Key");
            Assert.Equal((ParameterLocation.Header, Presence.Required, "std.guid"), (key.Location, key.Presence, key.Use.TypeId));
            Assert.Equal(Presence.Optional, Assert.Single(op.Parameters, p => p.Name == "If-Match").Presence);
            Assert.Equal(Builtins.AcceptServerParsed, index.Binders[key.BinderId].ServerAcceptanceId);
            Assert.Equal(["accept-language", "x-request-id"], op.Security.RequestHeaderAllowlist);
        }

        // an endpoint outside the group declares nothing
        Assert.Empty(index.Operations["health"].Parameters);
        Assert.Empty(index.Operations["health"].Security.RequestHeaderAllowlist);
    }

    [Fact]
    public async Task The_builder_MapControllers_returns_declares_them_for_every_action()
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.AddControllers().ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new OnlyReadsController()));
        builder.Services.AddTisilia(o => o.ApiId = "request-reads-mvc");
        await using var app = builder.Build();
        app.MapControllers()
            .WithTisiliaRequestReads(reads => reads.Header<Guid>("Idempotency-Key"))
            .WithTisiliaRequestHeaders("Accept-Language");
        await app.StartAsync();
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var op = export.Index!.Operations["mvc.orders.create"];
        var key = Assert.Single(op.Parameters, p => p.Name == "Idempotency-Key");
        Assert.Equal((ParameterLocation.Header, Presence.Required, "std.guid"), (key.Location, key.Presence, key.Use.TypeId));
        Assert.Equal(["accept-language"], op.Security.RequestHeaderAllowlist);
    }

    [Fact]
    public async Task A_declared_header_travels_with_its_type_and_a_required_one_is_asked_for()
    {
        await using var app = await StartAsync(group => group.WithTisiliaRequestReads(reads => reads.Header<Guid>("Idempotency-Key")));
        var export = Export(app);
        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(),
            [("orders.create", new Dictionary<string, object> { ["Idempotency-Key"] = Key }), ("orders.create", new Dictionary<string, object>())], execute: true);

        using var sent = JsonDocument.Parse(results[0]);
        Assert.Equal(Key, sent.RootElement.GetProperty("data").GetString());
        using var missing = JsonDocument.Parse(results[1]);
        Assert.Equal(("transport-failure", "request-encoding"), (missing.RootElement.GetProperty("kind").GetString(), missing.RootElement.GetProperty("reason").GetString()));
        Assert.Contains("Idempotency-Key", missing.RootElement.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_that_is_not_a_scalar_or_is_another_parameter_is_reported()
    {
        // orders.list binds page itself: an int of the query string
        await using var app = await StartAsync(group => group.WithTisiliaRequestReads(reads => reads.Header<Uri[][]>("X-Links").Query<Guid>("page").Header<int>("page", optional: true)));
        var export = Export(app);
        (string Message, string Fix)[] expected =
        [
            ("'X-Links' of the request pipeline (WithTisiliaRequestReads) is a ", "declare a builtin scalar"),
            ("'page' of the request pipeline (WithTisiliaRequestReads) is also another parameter of the operation, of another type", "or as a string"),
            ("'page' of the request pipeline (WithTisiliaRequestReads) is also another parameter of the operation, a query parameter", "another name"),
        ];
        Assert.All(expected, e => Assert.Contains(export.Diagnostics.Items, d => d.Rule == "SV30" && d.Message.Contains(e.Message, StringComparison.Ordinal) && d.Fix!.Contains(e.Fix, StringComparison.Ordinal)));
        Assert.Throws<ArgumentException>(() => new RouteGroupBuilderStub().WithTisiliaRequestReads(reads => reads.NotFromRequest()));
        Assert.Throws<ArgumentException>(() => new RouteGroupBuilderStub().WithTisiliaRequestReads(reads => reads.Query<string>(RequestReads.ModelName)));
    }

    [Fact]
    public async Task A_value_that_a_middleware_and_the_handler_read_is_one_parameter()
    {
        await using var app = await StartAsync(_ => { }, map =>
        {
            map.MapGet("/needed", (int? page) => page).WithTisiliaRequestReads(reads => reads.Query<int>("page")).WithTisiliaOperation("needed");
            map.MapGet("/needed-text", (int page = 3) => page).WithTisiliaRequestReads(reads => reads.Query<string>("page")).WithTisiliaOperation("neededText");
            map.MapGet("/left-out", (int page = 3) => page).WithTisiliaRequestReads(reads => reads.Query<string>("Page", optional: true)).WithTisiliaOperation("leftOut");
            map.MapGet("/text", (string? page) => page).WithTisiliaRequestReads(reads => reads.Query<int?>("page")).WithTisiliaOperation("text");
            map.MapGet("/both", (string page) => page).WithTisiliaRequestReads(reads => reads.Query<int>("page", optional: true)).WithTisiliaOperation("both");
            map.MapGet("/list", (string[] tag) => tag.Length).WithTisiliaRequestReads(reads => reads.Query<int[]>("tag")).WithTisiliaOperation("list");
            map.MapGet("/tenants/{tenant}", (string tenant) => tenant).WithTisiliaRequestReads(reads => reads.Route<int>("tenant")).WithTisiliaOperation("tenant");
            map.MapGet("/twice", () => 1).WithTisiliaRequestReads(reads => reads.Header<string>("X-Key", optional: true)).WithTisiliaRequestReads(reads => reads.Header<Guid>("x-key")).WithTisiliaOperation("twice");
            map.MapGet("/passed", ([FromHeader(Name = "X-Request-Id")] string id) => id).WithTisiliaRequestHeaders("X-Request-Id", "Accept-Language").WithTisiliaOperation("passed");
        });
        var export = Export(app);
        Assert.Empty(export.Diagnostics.Items);
        string Read(string operation)
        {
            var parameter = Assert.Single(export.Index!.Operations[operation].Parameters);
            return $"{parameter.Name} {parameter.Location} {parameter.Presence} {parameter.Use.TypeId} {export.Index.Binders[parameter.BinderId].Cardinality}";
        }

        Assert.Equal("page Query Required std.int32 Single", Read("needed"));
        // the middleware needs the text, so the default of the handler is never reached
        Assert.Equal("page Query Required std.int32 Single", Read("neededText"));
        Assert.Equal("page Query Optional std.int32 Single", Read("leftOut"));
        Assert.Equal("page Query Optional std.int32 Single", Read("text"));
        Assert.Equal("page Query Required std.int32 Single", Read("both"));
        Assert.Equal("tag Query Optional std.int32 Repeated", Read("list"));
        Assert.Equal("tenant Path Required std.int32 Single", Read("tenant"));
        Assert.Equal("X-Key Header Required std.guid Single", Read("twice"));
        Assert.Equal("X-Request-Id Header Required std.string Single", Read("passed"));
        Assert.Equal(["accept-language"], export.Index!.Operations["passed"].Security.RequestHeaderAllowlist);

        var sent = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(),
            [("needed", new { page = 2 }), ("leftOut", new { }), ("text", new { page = 2 }), ("list", new { tag = new[] { 1, 2 } }), ("tenant", new { tenant = 7 }), ("passed", new Dictionary<string, object> { ["X-Request-Id"] = "a" })]);
        Assert.Equal(["200 2", "200 3", "200 2", "200 2", "200 7", "200 a"], sent);
    }

    [Theory]
    [InlineData("Authorization", "a credential")]
    [InlineData("Cookie", "a credential")]
    [InlineData("Connection", "hop-by-hop")]
    [InlineData("Idempotency-Key", "also a header parameter")]
    public async Task A_header_the_client_cannot_pass_through_is_refused(string header, string message)
    {
        await using var app = await StartAsync(group => group.WithTisiliaRequestReads(reads => reads.Header<Guid>("Idempotency-Key")));
        var root = JsonNode.Parse(Export(app).Text!)!.AsObject();
        var operation = root["operations"]!.AsArray().Select(o => o!.AsObject()).Single(o => o["id"]!.GetValue<string>() == "orders.create");
        operation["security"]!["requestHeaderAllowlist"] = new JsonArray(header.ToLowerInvariant());

        var bag = new DiagnosticBag();
        var loaded = ContractLoader.Load(root.ToJsonString(TisiliaJson.Options), bag);
        Assert.NotNull(loaded);
        SemanticValidator.Validate(loaded!, bag, verifyHashes: false);
        Assert.Contains(bag.Items, d => d.Rule == "SV32" && d.Severity == DiagnosticSeverity.Error && d.Message.Contains(message, StringComparison.Ordinal));
    }

    internal static async Task<WebApplication> StartAsync(Action<RouteGroupBuilder> declare, Action<WebApplication>? map = null)
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.AddTisilia(o => o.ApiId = "request-reads");
        var app = builder.Build();
        var orders = app.MapGroup("/orders");
        declare(orders);
        // the handler echoes what the pipeline would read
        orders.MapPost("/", (HttpContext context) => TypedResults.Ok(context.Request.Headers["Idempotency-Key"].ToString())).WithTisiliaOperation("orders.create");
        orders.MapGet("/", (int? page) => TypedResults.Ok(page ?? 0)).WithTisiliaOperation("orders.list");
        app.MapGet("/health", () => TypedResults.Ok("ok")).WithTisiliaOperation("health");
        map?.Invoke(app);
        await app.StartAsync();
        return app;
    }

    private static ExportResult Export(WebApplication app) => app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();

    private sealed class OnlyReadsController : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear(); feature.Controllers.Add(System.Reflection.IntrospectionExtensions.GetTypeInfo(typeof(RequestReadsOrdersController)));
        }
    }

    private sealed class RouteGroupBuilderStub : IEndpointConventionBuilder
    {
        public void Add(Action<EndpointBuilder> convention) { }
    }
}

[ApiController]
[NonController]
[Route("/mvc/orders")]
public sealed class RequestReadsOrdersController : ControllerBase
{
    [HttpPost]
    [TisiliaOperation("mvc.orders.create")]
    public ActionResult<string> Create() => Request.Headers["Idempotency-Key"].ToString();
}
