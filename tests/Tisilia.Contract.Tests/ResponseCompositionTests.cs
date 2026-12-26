using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Export;
using Tisilia.Generator.Diagnostics;
using Tisilia.InferenceFixture;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// The responses of an endpoint come from its declarations, from the type its handler returns and from the source of the handler.
/// Declarations with a success are the whole answer. Without one they are the failures that a group or a controller shares, and the
/// other two say the rest. Oracle: Kestrel answers each call, and the client reads the answer as the expected case of the contract.
/// </summary>
public sealed class ResponseCompositionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-response-composition-" + Guid.NewGuid().ToString("N"));

    public ResponseCompositionTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task The_failures_of_a_group_are_added_to_what_its_handlers_answer()
    {
        await using var app = await StartAsync(SharedFailureEndpoints.Map);
        var export = Export(app);
        Assert.Empty(export.Diagnostics.Items);
        Assert.Equal(["200 json InferredTodo", "404 json ProblemDetails", "409 json ProblemDetails"], Cases(export, "shared.todo"));
        Assert.Equal(["200 json InferredTodo", "400 json InferredSummary", "404 json ProblemDetails", "404 none", "409 json ProblemDetails"], Cases(export, "shared.found"));
        foreach (var id in new[] { "shared.void", "shared.task", "shared.value-task" })
        {
            Assert.Equal(["200 none", "404 json ProblemDetails", "409 json ProblemDetails"], Cases(export, id));
        }

        await AssertReadAsync(app, export,
            ("shared.todo", new { id = 1 }, "shared.todo.ok"), ("shared.todo", new { id = 0 }, "shared.todo.not-found"),
            ("shared.found", new { id = 1 }, "shared.found.ok"), ("shared.found", new { id = 0 }, "shared.found.not-found.empty"),
            ("shared.found", new { id = -1 }, "shared.found.not-found"), ("shared.found", new { id = -2 }, "shared.found.bad-request"),
            ("shared.void", new { }, "shared.void.ok"), ("shared.task", new { }, "shared.task.ok"), ("shared.value-task", new { }, "shared.value-task.ok"));
    }

    [Theory]
    [InlineData("helper", "Tisilia could not read them from the source: it returns Helper()")]
    [InlineData("content", "(it returns ContentHttpResult): the contract would have none of the responses it succeeds with")]
    [InlineData("file", "(it returns FileContentHttpResult): the contract would have none of the responses it succeeds with")]
    public async Task A_success_that_nothing_describes_is_refused_beside_declared_failures(string name, string reason)
    {
        await using var app = await StartAsync(a => SharedFailureEndpoints.MapUnreadable(a, name));
        var error = Assert.Single(Export(app).Diagnostics.Items);
        Assert.Equal((DiagnosticSeverity.Error, "SV34"), (error.Severity, error.Rule));
        Assert.Contains("declares only 500 (it returns ", error.Message, StringComparison.Ordinal);
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
        Assert.StartsWith("declare the success too, with .Produces<T>(status)", error.Fix, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_union_whose_success_has_no_metadata_is_reported()
    {
        await using var app = await StartAsync(a => SharedFailureEndpoints.MapUnreadable(a, "union"));
        var warning = Assert.Single(Export(app).Diagnostics.Items);
        Assert.Equal((DiagnosticSeverity.Warning, "SV34"), (warning.Severity, warning.Rule));
        Assert.Contains("can return FileContentHttpResult, which add no response metadata", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_declared_success_is_the_whole_answer_and_what_only_the_source_shows_is_reported()
    {
        await using var app = await StartAsync(DeclaredSuccessEndpoints.Map);
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        Assert.Equal(["200 json InferredTodo"], Cases(export, "success.missing"));
        Assert.Equal(["200 json InferredTodo", "404 json ProblemDetails"], Cases(export, "success.problem"));
        // a status code declared without a type has the body the source shows, or none where the source shows none
        Assert.Equal(["200 json InferredTodo", "404 none"], Cases(export, "success.bare"));
        Assert.Equal(["200 none"], Cases(export, "success.empty"));

        Assert.All(export.Diagnostics.Items, d => Assert.Equal((DiagnosticSeverity.Warning, "SV34"), (d.Severity, d.Rule)));
        Assert.Equal(["success.missing", "success.problem"], export.Diagnostics.Items.SelectMany(d => d.RelatedIds).Order(StringComparer.Ordinal));
        Assert.Contains(export.Diagnostics.Items, d => d.Message.Contains("operation 'success.missing' also writes 400 (InferredSummary), 404 (no body), which it does not declare", StringComparison.Ordinal));
        Assert.Contains(export.Diagnostics.Items, d => d.Message.Contains("operation 'success.problem' also writes 404 (no body), which it does not declare", StringComparison.Ordinal));
        await AssertReadAsync(app, export, ("success.bare", new { id = 1 }, "success.bare.ok"), ("success.bare", new { id = 0 }, "success.bare.not-found"), ("success.empty", new { }, "success.empty.ok"));
    }

    [Fact]
    public async Task An_application_that_fills_empty_failures_declares_the_problem_it_writes()
    {
        await using var app = await StartAsync(a => { a.UseStatusCodePages(); DeclaredSuccessEndpoints.Map(a); }, services => services.AddProblemDetails());
        var export = Export(app);
        Assert.DoesNotContain(export.Diagnostics.Items, d => d.RelatedIds.Contains("success.problem"));
        await AssertReadAsync(app, export, ("success.problem", new { id = 0 }, "success.problem.not-found"));
    }

    [Fact]
    public async Task Actions_have_the_failures_of_their_controller_and_what_their_source_shows()
    {
        await using var app = await StartAsync([typeof(SharedFailuresController), typeof(TypedActionController)]);
        var export = Export(app);
        Assert.Empty(export.Diagnostics.Items);
        // MVC writes a null value as 204, which Ok(value) does not rule out
        Assert.Equal(["200 json InferredTodo", "204 none", "404 json ProblemDetails", "409 json ProblemDetails"], Cases(export, "mvc.shared.todo"));
        Assert.Equal(["200 json InferredTodo", "404 json ProblemDetails", "409 json ProblemDetails"], Cases(export, "mvc.shared.value"));
        Assert.Equal(["200 none", "409 json ProblemDetails"], Cases(export, "mvc.shared.void"));
        Assert.Equal(["200 none", "409 json ProblemDetails"], Cases(export, "mvc.shared.task"));

        // ActionResult<T>: T with 200 where a path returns it, and what the helpers of the other paths write
        Assert.Equal(["200 json InferredTodo", "400 json InferredSummary", "404 json ProblemDetails"], Cases(export, "mvc.typed.todo"));
        Assert.Equal(["201 json InferredTodo"], Cases(export, "mvc.typed.create"));
        Assert.Equal(["200 json InferredTodo", "404 json ProblemDetails"], Cases(export, "mvc.typed.coalesced"));
        Assert.Equal(["200 json InferredTodoArray"], Cases(export, "mvc.typed.list"));
        Assert.Equal(["200 json InferredTodo", "204 none", "404 json ProblemDetails"], Cases(export, "mvc.typed.object"));
        Assert.Equal(["200 json InferredTodo", "404 text"], Cases(export, "mvc.typed.text"));

        await AssertReadAsync(app, export,
            ("mvc.shared.todo", new { id = 1 }, "mvc.shared.todo.ok"), ("mvc.shared.todo", new { id = 0 }, "mvc.shared.todo.not-found"),
            ("mvc.shared.value", new { id = 1 }, "mvc.shared.value.ok"), ("mvc.shared.value", new { id = 0 }, "mvc.shared.value.not-found"),
            ("mvc.shared.void", new { }, "mvc.shared.void.ok"), ("mvc.shared.task", new { }, "mvc.shared.task.ok"),
            ("mvc.typed.todo", new { id = 1 }, "mvc.typed.todo.ok"), ("mvc.typed.todo", new { id = 0 }, "mvc.typed.todo.not-found"), ("mvc.typed.todo", new { id = -1 }, "mvc.typed.todo.bad-request"),
            ("mvc.typed.create", new { body = new { id = 3, title = "plan" } }, "mvc.typed.create.created"),
            ("mvc.typed.coalesced", new { id = 1 }, "mvc.typed.coalesced.ok"), ("mvc.typed.coalesced", new { id = 0 }, "mvc.typed.coalesced.not-found"),
            ("mvc.typed.list", new { }, "mvc.typed.list.ok"),
            ("mvc.typed.object", new { id = 1 }, "mvc.typed.object.ok"), ("mvc.typed.object", new { id = 0 }, "mvc.typed.object.not-found"),
            // MVC writes a string as the first media type of Accept that a string can be, and JSON is one
            ("mvc.typed.text", new { id = 1 }, "mvc.typed.text.ok"), ("mvc.typed.text", new { id = 0 }, "mvc.typed.text.not-found"));
    }

    [Fact]
    public async Task A_path_the_source_does_not_fix_is_reported_beside_the_ones_it_does()
    {
        await using var app = await StartAsync([typeof(PartlyReadController)]);
        var export = Export(app);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        Assert.Equal(["200 json InferredTodo", "404 json ProblemDetails"], Cases(export, "mvc.partly.forbidden"));
        Assert.Equal(["200 json InferredTodo", "409 json ProblemDetails"], Cases(export, "mvc.partly.other"));
        Assert.All(export.Diagnostics.Items, d => Assert.Equal((DiagnosticSeverity.Warning, "SV34"), (d.Severity, d.Rule)));
        var forbidden = Assert.Single(export.Diagnostics.Items, d => d.RelatedIds.Contains("mvc.partly.forbidden")).Message;
        Assert.Contains("returns ActionResult<InferredTodo>, and Tisilia could not read every response it writes from the source: ", forbidden, StringComparison.Ordinal);
        Assert.Contains("Forbid()", forbidden, StringComparison.Ordinal);
        Assert.Contains("the contract has 200, 404, and the client reports any other as unexpected-response", forbidden, StringComparison.Ordinal);
        Assert.Contains("passes InferredSummary, which is not the InferredTodo the action declares", Assert.Single(export.Diagnostics.Items, d => d.RelatedIds.Contains("mvc.partly.other")).Message, StringComparison.Ordinal);
        await AssertReadAsync(app, export, ("mvc.partly.forbidden", new { id = 1 }, "mvc.partly.forbidden.ok"), ("mvc.partly.forbidden", new { id = 0 }, "mvc.partly.forbidden.not-found"));
    }

    [Fact]
    public async Task A_result_that_writes_itself_has_the_JSON_options_of_minimal_APIs_in_an_action_too()
    {
        // HttpActionResult runs the IResult, past the output formatters and the client error mapping of [ApiController]
        await using var app = await StartAsync([typeof(SelfWrittenController)], services => services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.KebabCaseUpper));
        using var http = new HttpClient();
        Assert.Equal("""{"ID":1,"TITLE":"result"}""", await http.GetStringAsync(app.Urls.Single() + "/self-written/results/1"));
        Assert.Equal("""{"id":1,"title":"value"}""", await http.GetStringAsync(app.Urls.Single() + "/self-written/values/1"));

        var export = Export(app);
        Assert.Empty(export.Diagnostics.Items);
        string Profile(string operation) => Assert.IsType<JsonResponseBody>(Assert.Single(export.Index!.Operations[operation].Responses, r => r.Status == 200).Body).ProfileId;
        Assert.Equal(Profile("mvc.self.result"), Profile("mvc.self.union"));
        Assert.NotEqual(Profile("mvc.self.result"), Profile("mvc.self.value"));
        Assert.Contains("404 none", Cases(export, "mvc.self.result"));
        Assert.Contains("404 none", Cases(export, "mvc.self.union"));
        Assert.Contains("404 json ProblemDetails", Cases(export, "mvc.self.value"));
        await AssertReadAsync(app, export,
            ("mvc.self.result", new { id = 1 }, "mvc.self.result.ok"), ("mvc.self.result", new { id = 0 }, "mvc.self.result.not-found"),
            ("mvc.self.union", new { id = 1 }, "mvc.self.union.ok"), ("mvc.self.union", new { id = 0 }, "mvc.self.union.not-found"),
            ("mvc.self.value", new { id = 1 }, "mvc.self.value.ok"), ("mvc.self.value", new { id = 0 }, "mvc.self.value.not-found"));
    }

    [Fact]
    public async Task A_failure_of_the_application_stands_beside_the_validation_problem_of_its_status_code()
    {
        await using var app = await StartAsync([typeof(OwnFailureController)]);
        var export = Export(app);
        Assert.Empty(export.Diagnostics.Items);
        Assert.Equal(["200 json InferredTodo", "204 none", "400 json InferredSummary", "400 json ValidationProblemDetails"], Cases(export, "mvc.own-failure"));
        Assert.Empty(app.Services.GetRequiredService<TisiliaContractExporter>().Diagnose().ValidationGaps);
        await AssertReadAsync(app, export,
            ("mvc.own-failure", new { body = new { name = "new" } }, "mvc.own-failure.ok"), ("mvc.own-failure", new { body = new { name = "taken" } }, "mvc.own-failure.bad-request"),
            ("mvc.own-failure", new { body = new { name = "" } }, "mvc.own-failure.bad-request.problem"));
    }

    [Fact]
    public async Task The_default_response_of_an_action_is_reported_as_not_described()
    {
        await using var app = await StartAsync([typeof(DefaultResponseController)]);
        var export = Export(app);
        Assert.Equal(["200 json InferredTodo"], Cases(export, "mvc.default"));
        var warning = Assert.Single(export.Diagnostics.Items);
        Assert.Equal((DiagnosticSeverity.Warning, "SV34"), (warning.Severity, warning.Rule));
        Assert.Contains("operation 'mvc.default' declares ProblemDetails as the default response ([ProducesDefaultResponseType]), which names no status code", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Actions_compiled_without_the_generator_are_reported_once_for_their_assembly()
    {
        // the generator does not run for this project: of these actions the contract has T and what is declared
        await using var app = await StartAsync([typeof(UngeneratedController)]);
        var export = Export(app);
        Assert.Equal(["200 json InferredTodo"], Cases(export, "ungenerated.first"));
        Assert.Equal(["200 json InferredTodo", "404 json ProblemDetails"], Cases(export, "ungenerated.second"));
        var warning = Assert.Single(export.Diagnostics.Items);
        Assert.Equal((DiagnosticSeverity.Warning, "SV34", "/operations"), (warning.Severity, warning.Rule, warning.Path));
        Assert.Equal(["ungenerated.first", "ungenerated.second"], warning.RelatedIds);
        Assert.StartsWith("Tisilia.Contract.Tests has actions that return ActionResult<T> and declare no success, and Tisilia's source generator did not run for it", warning.Message, StringComparison.Ordinal);
    }

    // sends each call as the client would, and compares the case it reads the answer as
    private async Task AssertReadAsync(WebApplication app, ExportResult export, params (string Operation, object Args, string Case)[] calls)
    {
        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [.. calls.Select(c => (c.Operation, c.Args))], execute: true);
        Assert.Equal(calls.Select(c => c.Case), results.Select(r =>
        {
            using var result = JsonDocument.Parse(r);
            return result.RootElement.GetProperty("kind").GetString() == "response" ? result.RootElement.GetProperty("caseId").GetString() : r;
        }));
    }

    private static ExportResult Export(WebApplication app) => app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();

    private static IEnumerable<string> Cases(ExportResult export, string operation)
    {
        Assert.True(export.Index is not null, string.Join("\n", export.Diagnostics.Items));
        return export.Index.Operations[operation].Responses.Select(r => r.Status + r.Body switch
        {
            NoResponseBody => " none",
            // a type that differs between requests and responses has a name for each
            JsonResponseBody json => " json " + export.Index.Types[json.Use.TypeId].TsName.Replace("Response", "", StringComparison.Ordinal),
            TextResponseBody => " text",
            var other => " " + other.GetType().Name,
        }).Order(StringComparer.Ordinal);
    }

    private static Task<WebApplication> StartAsync(Action<WebApplication> map, Action<IServiceCollection>? configure = null) => StartAsync([], configure, map);

    private static async Task<WebApplication> StartAsync(Type[] controllers, Action<IServiceCollection>? configure = null, Action<WebApplication>? map = null)
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        if (controllers.Length > 0)
        {
            builder.Services.AddControllers().ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new Controllers(controllers)));
        }

        configure?.Invoke(builder.Services);
        builder.Services.AddTisilia(o => o.ApiId = "response-composition");
        var app = builder.Build();
        map?.Invoke(app);
        if (controllers.Length > 0)
        {
            app.MapControllers();
        }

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
}

[ApiController]
[NonController]
[Route("ungenerated")]
public sealed class UngeneratedController : ControllerBase
{
    [HttpGet("first/{id}")]
    [TisiliaOperation("ungenerated.first")]
    public ActionResult<InferredTodo> First(int id) => id > 0 ? new InferredTodo(id, "first") : NotFound();

    [HttpGet("second/{id}")]
    [TisiliaOperation("ungenerated.second")]
    [ProducesResponseType(404)]
    public ActionResult<InferredTodo> Second(int id) => id > 0 ? new InferredTodo(id, "second") : NotFound();
}
