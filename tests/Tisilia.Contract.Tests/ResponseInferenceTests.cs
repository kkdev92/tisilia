using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Export;
using Tisilia.Documents;
using Tisilia.InferenceFixture;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// An endpoint that declares no response types — a minimal API handler returning <c>Results.Ok(value)</c>, an MVC action returning
/// <c>IActionResult</c> — is described by what Tisilia's source generator read from its return paths, compiled into the handler's
/// assembly (Tisilia.InferenceFixture is compiled with it). Each inferred operation has a twin in the fixture that declares the same
/// responses the typed way; the contract describes both alike. Oracle: Kestrel answers each case the contract describes.
/// </summary>
public sealed class ResponseInferenceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-response-inference-" + Guid.NewGuid().ToString("N"));

    public ResponseInferenceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private static async Task<WebApplication> StartAsync(Action<WebApplication> map, Action<TisiliaOptions>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.AddTisilia(o => { o.ApiId = "response-inference"; configure?.Invoke(o); });
        var app = builder.Build();
        map(app);
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task Minimal_api_handlers_returning_Results_are_described_as_their_typed_twins()
    {
        await using var app = await StartAsync(MinimalEndpoints.Map);
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));

        var contract = JsonNode.Parse(export.Text!)!;
        foreach (var name in new[] { "todo", "create", "summary", "local", "attributed", "problem", "text", "json", "empty", "events" })
        {
            Assert.Equal(Responses(contract, "declared." + name), Responses(contract, "inferred." + name).Replace("inferred." + name, "declared." + name, StringComparison.Ordinal));
        }

        // status codes without a body, read from Unauthorized(), StatusCode(202) and NoContent() and listed by status code as ApiExplorer
        // lists declared ones; the arm that throws writes no response of its own
        var status = contract["operations"]!.AsArray().Single(o => (string?)o!["id"] == "inferred.status")!["responses"]!.AsArray();
        Assert.Equal([202, 204, 401], status.Select(r => (int)r!["status"]!));
        Assert.All(status, r => Assert.Equal("none", (string?)r!["body"]!["kind"]));
    }

    [Fact]
    public async Task Status_codes_without_a_body_decode_what_Kestrel_answers()
    {
        await using var app = await StartAsync(MinimalEndpoints.Map);
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(),
            [("inferred.status", new { code = 1 }), ("inferred.status", new { code = 2 }), ("inferred.status", new { code = 0 }), ("inferred.text", new { }), ("inferred.empty", new { })], execute: true);
        Assert.Equal([401, 202, 204, 200, 200], results.Select(r => { using var d = JsonDocument.Parse(r); Assert.Equal("response", d.RootElement.GetProperty("kind").GetString()); return d.RootElement.GetProperty("status").GetInt32(); }));
        using var text = JsonDocument.Parse(results[3]);
        Assert.Equal("hello", text.RootElement.GetProperty("data").GetString());
    }

    [Theory]
    [InlineData("local", "it returns result, which is not a call to a Results, TypedResults or ControllerBase helper (MinimalEndpoints.cs(")]
    [InlineData("options", "writes the value with JsonSerializerOptions chosen at run time")]
    [InlineData("object", "passes the value as an object: its type at run time decides what is written")]
    [InlineData("anonymous", "passes an anonymous type, which the contract cannot name")]
    [InlineData("status", "passes a status code that is not a constant")]
    [InlineData("conflict", "status 200 is written with InferredTodo on one path and InferredSummary on another")]
    [InlineData("file", "writes a file")]
    [InlineData("helper", "it returns Helper(), which is not a call to a Results, TypedResults or ControllerBase helper")]
    [InlineData("builder", "the endpoint builder it is called on does not come from a Map call in the same expression (MinimalEndpoints.cs(")]
    public async Task A_return_path_the_source_does_not_fix_is_reported_where_it_is(string name, string reason)
    {
        Assert.Contains(name, UnreadableEndpoints.Names);
        await using var app = await StartAsync(a => UnreadableEndpoints.Map(a, name));
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        var error = Assert.Single(export.Diagnostics.Items, d => d.Rule == "SV34");
        Assert.Contains("declares no response types (it returns IResult)", error.Message, StringComparison.Ordinal);
        Assert.Contains("Tisilia could not read them from the source: ", error.Message, StringComparison.Ordinal);
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inferred_cases_decode_what_Kestrel_answers()
    {
        await using var app = await StartAsync(MinimalEndpoints.Map);
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));

        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(),
            [("inferred.todo", new { id = 7 }), ("inferred.todo", new { id = 0 }), ("inferred.create", new { body = new { id = 3, title = "plan" } }),
             ("inferred.create", new { body = new { id = 4, title = "" } }), ("inferred.summary", new { })], execute: true);
        using var found = JsonDocument.Parse(results[0]);
        Assert.Equal(("response", 200), (found.RootElement.GetProperty("kind").GetString(), found.RootElement.GetProperty("status").GetInt32()));
        Assert.Equal("write", found.RootElement.GetProperty("data").GetProperty("title").GetString());
        using var missing = JsonDocument.Parse(results[1]);
        Assert.Equal(("response", 404), (missing.RootElement.GetProperty("kind").GetString(), missing.RootElement.GetProperty("status").GetInt32()));
        using var created = JsonDocument.Parse(results[2]);
        Assert.Equal(("response", 201), (created.RootElement.GetProperty("kind").GetString(), created.RootElement.GetProperty("status").GetInt32()));
        Assert.Equal("plan", created.RootElement.GetProperty("data").GetProperty("title").GetString());
        using var refused = JsonDocument.Parse(results[3]);
        Assert.Equal(("response", 400), (refused.RootElement.GetProperty("kind").GetString(), refused.RootElement.GetProperty("status").GetInt32()));
        Assert.Equal(0, refused.RootElement.GetProperty("data").GetProperty("count").GetInt32());
        using var summary = JsonDocument.Parse(results[4]);
        Assert.Equal(2, summary.RootElement.GetProperty("data").GetProperty("count").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_lambda_is_described_by_the_nulls_the_compiler_infers_for_its_value(bool respectAnnotations)
    {
        await using var app = await StartAsync(NullEndpoints.Map, o => o.Collections.RespectNullableAnnotations = respectAnnotations);
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));

        var contract = JsonNode.Parse(export.Text!)!;
        foreach (var name in NullEndpoints.Names)
        {
            Assert.Equal(Responses(contract, "declared." + name), Responses(contract, "inferred." + name).Replace("inferred." + name, "declared." + name, StringComparison.Ordinal));
        }

        bool Nullable(string operationId) => export.Index!.Operations[operationId].Responses.Single() is { Body: JsonResponseBody { Use.SemanticNullable: var nullable } } && nullable;
        Assert.Equal(["found", "either", "async", "task", "either-list", "number", "private"], NullEndpoints.Names.Where(n => Nullable("inferred." + n)));

        // the members of an anonymous type: the names cannot be null, and the notes can
        var anonymous = (ObjectShape)export.Index!.Types[((JsonResponseBody)export.Index.Operations["inferred.anonymous"].Responses.Single().Body).Use.TypeId].Shape;
        Assert.Equal([!respectAnnotations, true], anonymous.Properties.Select(p => ((ArrayShape)export.Index.Types[p.Use.TypeId].Shape).Element.SemanticNullable));

        // the null itself, a value, and nulls inside a value
        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(),
            [("inferred.found", new { id = 1 }), ("inferred.found", new { id = 2 }), ("inferred.either", new { id = 2 }), ("inferred.async", new { id = 2 }), ("inferred.task", new { id = 2 }),
             ("inferred.either-list", new { all = false }), ("inferred.either-list", new { all = true }), ("inferred.tags", new { }), ("inferred.anonymous", new { })], execute: true);
        Assert.Equal(["{\"id\":1,\"title\":\"write\"}", "null", "null", "null", "null", "null", "[null]", "[\"a\",null]", "{\"names\":[\"a\"],\"notes\":[null]}"], results.Select(r =>
        {
            using var result = JsonDocument.Parse(r);
            Assert.True(result.RootElement.GetProperty("kind").GetString() == "response", r);
            return result.RootElement.GetProperty("data").GetRawText();
        }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_value_may_be_null_when_one_of_two_lambdas_for_the_operation_may_return_null(bool missing)
    {
        // which of them runs is not known from the source alone
        await using var app = await StartAsync(a => NullEndpoints.MapEither(a, missing));
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        Assert.True(((JsonResponseBody)export.Index!.Operations["either"].Responses.Single().Body).Use.SemanticNullable);
    }

    [Theory]
    [InlineData("anonymous", false)]
    [InlineData("result", false)]
    [InlineData("list", false)]
    [InlineData("named task", true)]
    [InlineData("named", false)]
    public async Task A_handler_is_told_by_its_type_from_the_others_that_the_source_declares_the_operation_for(string handler, bool nullable)
    {
        await using var app = await StartAsync(a => NullEndpoints.MapOneOfTypes(a, handler));
        Assert.Equal((200, nullable), Written(app, "one-of"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_value_may_be_null_when_one_of_two_lambdas_for_the_operation_says_so_in_its_type(bool named)
    {
        await using var app = await StartAsync(a => NullEndpoints.MapEitherLambda(a, named));
        Assert.Equal((200, true), Written(app, "either-lambda"));
    }

    [Theory]
    [InlineData("lambda", false)]
    [InlineData("method", true)]
    [InlineData("local function", true)]
    public async Task What_a_lambda_never_returns_is_not_said_of_a_method_that_the_source_declares_the_operation_for(string handler, bool nullable)
    {
        await using var app = await StartAsync(a => NullEndpoints.MapLambdaOrMethod(a, handler));
        Assert.Equal((200, nullable), Written(app, "lambda-or-method"));
    }

    private static (int Status, bool Nullable) Written(WebApplication app, string operationId)
    {
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var response = export.Index!.Operations[operationId].Responses.Single();
        return (response.Status, ((JsonResponseBody)response.Body).Use.SemanticNullable);
    }

    [Fact]
    public async Task A_lambda_in_code_without_annotations_may_return_null_as_a_method_there()
    {
        await using var app = await StartAsync(UnannotatedEndpoints.Map);
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        TypeUse Body(string operationId) => ((JsonResponseBody)export.Index!.Operations[operationId].Responses.Single().Body).Use;
        Assert.Equal((true, true, true, false), (Body("unannotated.lambda").SemanticNullable, Body("unannotated.typed").SemanticNullable, Body("unannotated.method").SemanticNullable, Body("unannotated.number").SemanticNullable));

        // a string is written as text, which has no null: ASP.NET Core fails the request (HttpResponseWritingExtensions.WriteAsync)
        Assert.IsType<TextResponseBody>(export.Index!.Operations["unannotated.text"].Responses.Single().Body);
        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(),
            [("unannotated.lambda", new { id = 1 }), ("unannotated.lambda", new { id = 2 }), ("unannotated.typed", new { id = 2 }), ("unannotated.method", new { id = 2 }), ("unannotated.text", new { id = 1 }), ("unannotated.text", new { id = 2 })], execute: true);
        Assert.Equal(["{\"id\":1,\"title\":\"write\"}", "null", "null", "null", "\"write\"", "500"], results.Select(r =>
        {
            using var result = JsonDocument.Parse(r);
            return result.RootElement.GetProperty("kind").GetString() == "response" ? result.RootElement.GetProperty("data").GetRawText() : result.RootElement.GetProperty("metadata").GetProperty("status").GetRawText();
        }));
    }

    [Fact]
    public async Task Mvc_actions_returning_IActionResult_are_described_as_their_declared_twins()
    {
        await using var app = await StartMvcAsync([typeof(InferredMvcController), typeof(DeclaredMvcController)]);
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));

        var contract = JsonNode.Parse(export.Text!)!;
        foreach (var name in new[] { "todo", "create", "problem", "text", "delete" })
        {
            Assert.Equal(Responses(contract, "mvc.declared." + name), Responses(contract, "mvc.inferred." + name).Replace("mvc.inferred." + name, "mvc.declared." + name, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Mvc_inferred_cases_decode_what_Kestrel_answers()
    {
        await using var app = await StartMvcAsync([typeof(InferredMvcController)]);
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(),
            [("mvc.inferred.todo", new { id = 5 }), ("mvc.inferred.todo", new { id = 0 }), ("mvc.inferred.create", new { body = new { id = 3, title = "plan" } }),
             ("mvc.inferred.problem", new { fail = true }), ("mvc.inferred.problem", new { fail = false }), ("mvc.inferred.text", new { }),
             ("mvc.inferred.delete", new { id = 1 }), ("mvc.inferred.delete", new { id = 0 })], execute: true);
        var parsed = results.Select(r => JsonDocument.Parse(r).RootElement).ToList();
        Assert.All(parsed, r => Assert.Equal("response", r.GetProperty("kind").GetString()));
        Assert.Equal([200, 404, 201, 503, 400, 200, 204, 409], parsed.Select(r => r.GetProperty("status").GetInt32()));
        Assert.Equal("read", parsed[0].GetProperty("data").GetProperty("title").GetString());
        // NotFound() and StatusCode(409) under [ApiController] are written as ProblemDetails
        Assert.Equal(404, parsed[1].GetProperty("data").GetProperty("status").GetInt32());
        Assert.Equal("plan", parsed[2].GetProperty("data").GetProperty("title").GetString());
        Assert.Equal(503, parsed[3].GetProperty("data").GetProperty("status").GetInt32());
        Assert.Equal(400, parsed[4].GetProperty("data").GetProperty("status").GetInt32());
        Assert.Equal("hello", parsed[5].GetProperty("data").GetString());
        Assert.Equal(409, parsed[7].GetProperty("data").GetProperty("status").GetInt32());
    }

    [Theory]
    [InlineData(typeof(NullValueController), "Ok(null) is written as 204 No Content")]
    [InlineData(typeof(FileController), "writes a file")]
    [InlineData(typeof(ModelStateController), "writes the ModelStateDictionary as a SerializableError")]
    [InlineData(typeof(OverridingController), "OverridingController overrides ControllerBase.Ok, which the action calls")]
    [InlineData(typeof(PolymorphicController), "status 200 is written by Ok(value), which MVC writes with the value's own type, so a value of a type derived from InferredShape has no discriminator")]
    public async Task An_action_whose_responses_the_source_does_not_fix_is_reported(Type controller, string reason)
    {
        await using var app = await StartMvcAsync([controller]);
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.Contains(export.Diagnostics.Items, d => d.Rule == "SV34" && d.Message.Contains(reason, StringComparison.Ordinal));
        Assert.Null(export.Text);
    }

    [Fact]
    public async Task A_polymorphic_type_written_through_Ok_is_refused_where_the_source_shows_it()
    {
        // MVC writes `return value;` from ActionResult<Shape> with the declared type, and Ok(value) with the value's own type
        await using var app = await StartMvcAsync([typeof(DeclaredShapeController)]);
        using var client = new HttpClient();
        Assert.Equal("""{"$type":"circle","radius":1}""", await client.GetStringAsync(app.Urls.Single() + "/declared-shapes/value"));
        Assert.Equal("""{"radius":1}""", await client.GetStringAsync(app.Urls.Single() + "/declared-shapes/ok"));

        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        var errors = export.Diagnostics.Items.Where(d => d.Rule == "SV34").ToList();
        Assert.Equal(["mvc.shape.declared", "mvc.shape.ok"], errors.SelectMany(e => e.RelatedIds).Order(StringComparer.Ordinal));
        Assert.All(errors, e => Assert.Contains("status 200 is written by Ok(value), which MVC writes with the value's own type, so a value of a type derived from InferredShape has no discriminator", e.Message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_polymorphic_value_returned_itself_decodes_with_its_discriminator()
    {
        await using var app = await StartMvcAsync([typeof(ShapeValueController)]);
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [("mvc.shape.only-value", new { })], execute: true);
        using var result = JsonDocument.Parse(results[0]);
        Assert.Equal(("circle", 2.0), (result.RootElement.GetProperty("data").GetProperty("$type").GetString(), result.RootElement.GetProperty("data").GetProperty("radius").GetDouble()));
    }

    [Fact]
    public async Task Problem_responses_are_not_inferred_under_an_application_ProblemDetailsFactory()
    {
        // ControllerBase.Problem() and ValidationProblem() take the status code from ProblemDetailsFactory, which the application may replace
        await using var app = await StartMvcAsync([typeof(InferredMvcController)], s => s.AddSingleton<ProblemDetailsFactory, OwnProblemDetailsFactory>());
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        var error = Assert.Single(export.Diagnostics.Items, d => d.Rule == "SV34");
        Assert.Contains("operation 'mvc.inferred.problem'", error.Message, StringComparison.Ordinal);
        Assert.Contains("Problem() and ValidationProblem() take their status code from the application's own ProblemDetailsFactory", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_id_the_source_declares_for_another_handler_is_not_inferred()
    {
        // the source records 'mismatched' for a lambda without parameters; at run time a lambda that takes 'other' has the id
        await using var app = await StartAsync(a => MismatchedEndpoints.Map(a, asDeclared: false));
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        var error = Assert.Single(export.Diagnostics.Items, d => d.Rule == "SV34");
        Assert.Contains("the source declares 'mismatched' at MinimalEndpoints.cs(", error.Message, StringComparison.Ordinal);
        Assert.Contains("for another handler", error.Message, StringComparison.Ordinal);

        await using var declared = await StartAsync(a => MismatchedEndpoints.Map(a, asDeclared: true));
        Assert.False(declared.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh().Diagnostics.HasErrors);
    }

    [Fact]
    public async Task A_handler_compiled_without_the_generator_says_so()
    {
        // this test project does not run the generator: its handlers have no responses recorded
        await using var app = await StartAsync(a => a.MapGet("/plain", () => Microsoft.AspNetCore.Http.Results.Ok(1)).WithTisiliaOperation("plain"));
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        var error = Assert.Single(export.Diagnostics.Items, d => d.Rule == "SV34");
        Assert.Contains("Tisilia's source generator did not run for Tisilia.Contract.Tests: the project that defines the handler reads the responses only when it references Kkdev92.Tisilia.AspNetCore itself", error.Message, StringComparison.Ordinal);
    }

    private sealed class OwnProblemDetailsFactory : ProblemDetailsFactory
    {
        public override ProblemDetails CreateProblemDetails(Microsoft.AspNetCore.Http.HttpContext httpContext, int? statusCode = null, string? title = null, string? type = null, string? detail = null, string? instance = null) =>
            new() { Status = 418 };

        public override ValidationProblemDetails CreateValidationProblemDetails(Microsoft.AspNetCore.Http.HttpContext httpContext, ModelStateDictionary modelStateDictionary, int? statusCode = null, string? title = null, string? type = null, string? detail = null, string? instance = null) =>
            new(modelStateDictionary) { Status = 418 };
    }

    private static async Task<WebApplication> StartMvcAsync(Type[] controllers, Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.AddControllers().ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new Controllers(controllers)));
        configure?.Invoke(builder.Services);
        builder.Services.AddTisilia(o => o.ApiId = "response-inference");
        var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    private sealed class Controllers(Type[] types) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            foreach (var type in types)
            {
                feature.Controllers.Add(type.GetTypeInfo());
            }
        }
    }

    private static string Responses(JsonNode contract, string operationId) =>
        contract["operations"]!.AsArray().Single(o => (string?)o!["id"] == operationId)!["responses"]!.ToJsonString();
}
