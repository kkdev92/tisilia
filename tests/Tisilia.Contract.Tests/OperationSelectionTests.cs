using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Bindings;
using Tisilia.AspNetCore.Export;
using Tisilia.Generator.Diagnostics;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// An operation is one endpoint with one HTTP method, which ApiExplorer describes once, and it reads each value with one parameter. A
/// refusal names the endpoint, the reason and what to change in the application.
/// </summary>
public sealed class OperationSelectionTests
{
    private static readonly Dictionary<string, Action<IEndpointRouteBuilder>> Endpoints = new(StringComparer.Ordinal)
    {
        ["two methods"] = app => app.MapMethods("/x", ["GET", "HEAD"], () => 1).WithTisiliaOperation("r"),
        ["no method"] = app => app.Map("/x", () => 1).WithTisiliaOperation("r"),
        ["request delegate"] = app => app.MapGet("/x", (HttpContext context) => context.Response.WriteAsync("x")).WithTisiliaOperation("r"),
        ["excluded"] = app => app.MapGet("/x", () => 1).ExcludeFromDescription().WithTisiliaOperation("r"),
        ["excluded group"] = app => app.MapGroup("/g").ExcludeFromDescription().MapGet("/x", () => 1).WithTisiliaOperation("r"),
        ["two endpoints"] = app =>
        {
            app.MapGet("/x", () => 1).WithTisiliaOperation("r");
            app.MapGet("/y", () => 1).WithTisiliaOperation("r");
        },
        ["one of two excluded"] = app =>
        {
            app.MapGet("/x", () => 1).WithTisiliaOperation("r");
            app.MapPost("/y", () => 1).ExcludeFromDescription().WithTisiliaOperation("r");
        },
        ["group with an id"] = app =>
        {
            var group = app.MapGroup("/g").WithTisiliaOperation("r");
            group.MapGet("/x", () => 1);
            group.MapGet("/y", () => 1);
        },
        ["described twice"] = app => app.MapGet("/x", () => 1).WithTisiliaOperation("r"),
        ["route value twice"] = app => app.MapGet("/x/{id}", (int id, [FromRoute(Name = "id")] string text) => text).WithTisiliaOperation("r"),
        ["query parameter twice"] = app => app.MapGet("/x", ([FromQuery] int id, [FromQuery(Name = "id")] string text) => text).WithTisiliaOperation("r"),
        ["query parameter in two cases"] = app => app.MapGet("/x", ([FromQuery] int id, [FromQuery(Name = "ID")] string text) => text).WithTisiliaOperation("r"),
        ["header twice"] = app => app.MapGet("/x", ([FromHeader(Name = "x-id")] int id, [FromHeader(Name = "X-ID")] string text) => text).WithTisiliaOperation("r"),
        ["route value and query parameter"] = app => app.MapGet("/x/{id}", ([FromRoute] int id, [FromQuery(Name = "id")] string text) => text).WithTisiliaOperation("r"),
        ["route value and header"] = app => app.MapGet("/x/{id}", ([FromRoute] int id, [FromHeader(Name = "id")] string text) => text).WithTisiliaOperation("r"),
    };

    private static readonly Dictionary<string, Type> Controllers = new(StringComparer.Ordinal)
    {
        ["action with two methods"] = typeof(TwoMethodsController),
        ["action with two routes"] = typeof(TwoRoutesController),
        ["controller with two routes"] = typeof(TwoPrefixesController),
        ["action without a method"] = typeof(NoMethodController),
        ["controller without [ApiController]"] = typeof(PlainController),
        ["ignored action"] = typeof(IgnoredController),
        ["conventional route"] = typeof(ConventionalController),
    };

    [Theory]
    [InlineData("two methods", "SV02", "operation 'r' (GET, HEAD /x) has 2 HTTP methods, and an operation has one", "map an endpoint (in MVC, write an action) for each method", 3)]
    [InlineData("no method", "SV01", "operation 'r' (/x): ApiExplorer does not describe an endpoint without an HTTP method", "map it with MapGet", 6)]
    [InlineData("request delegate", "SV01", "operation 'r' (GET /x): ApiExplorer does not describe an endpoint whose handler is a RequestDelegate: it declares no parameters and no result", "map a handler that declares them", 6)]
    [InlineData("excluded", "SV01", "operation 'r' (GET /x): ApiExplorer does not describe the endpoint, because of ExcludeFromDescription()", "remove that call, or the operation id", 6)]
    [InlineData("excluded group", "SV01", "operation 'r' (GET /g/x): ApiExplorer does not describe the endpoint, because of ExcludeFromDescription()", "remove that call, or the operation id", 6)]
    [InlineData("two endpoints", "SV02", "operation id 'r' is registered on 2 endpoints: GET /x, GET /y", "give each endpoint an operation id of its own", 3)]
    [InlineData("one of two excluded", "SV02", "operation id 'r' is registered on 2 endpoints: GET /x, POST /y", "give each endpoint an operation id of its own", 3)]
    [InlineData("group with an id", "SV02", "operation id 'r' is registered on 2 endpoints: GET /g/x, GET /g/y", "give each endpoint an operation id of its own", 3)]
    [InlineData("described twice", "SV02", "operation 'r' (GET /x) has 2 descriptions in ApiExplorer", "a service of the application (IApiDescriptionProvider) describes the endpoint more than once", 3)]
    [InlineData("route value twice", "SV30", "operation 'r': more than one parameter reads the route value 'id', which a client sends once", "read the value with one parameter", 3)]
    [InlineData("query parameter twice", "SV30", "operation 'r': more than one parameter reads the query parameter 'id', which a client sends once", "read the value with one parameter", 3)]
    [InlineData("query parameter in two cases", "SV30", "operation 'r': more than one parameter reads the query parameter 'ID', which a client sends once", "read the value with one parameter", 3)]
    [InlineData("header twice", "SV30", "operation 'r': more than one parameter reads the header 'X-ID', which a client sends once", "read the value with one parameter", 3)]
    [InlineData("route value and query parameter", "SV52", "operation 'r': the route value and the query parameter have one name, 'id', and the arguments of the client have one key for it", "give one of them another name", 3)]
    [InlineData("route value and header", "SV52", "operation 'r': the route value and the header have one name, 'id', and the arguments of the client have one key for it", "give one of them another name", 3)]
    [InlineData("action with two methods", "SV02", "operation 'r' (GET, HEAD /x) has 2 HTTP methods, and an operation has one", "map an endpoint (in MVC, write an action) for each method", 3)]
    [InlineData("action with two routes", "SV02", "operation id 'r' is registered on 2 endpoints: GET /x, GET /y", "give each endpoint an operation id of its own", 3)]
    [InlineData("controller with two routes", "SV02", "operation id 'r' is registered on 2 endpoints: GET /v1/x, GET /v2/x", "give each endpoint an operation id of its own", 3)]
    [InlineData("action without a method", "SV01", "operation 'r' (/x): the action has no HTTP method, and so answers every one", "give the action one of [HttpGet]", 3)]
    [InlineData("controller without [ApiController]", "SV01", "operation 'r' (GET /x): ApiExplorer does not describe the action, because its controller has no [ApiController]", "add [ApiController] to the controller", 6)]
    [InlineData("ignored action", "SV01", "operation 'r' (GET /x): ApiExplorer does not describe the action, because of [ApiExplorerSettings(IgnoreApi = true)]", "remove that setting, or the operation id", 6)]
    [InlineData("conventional route", "SV01", "operation 'r' (/{controller}/{action}): ApiExplorer does not describe an action that a conventional route leads to", "give the action a route of its own", 6)]
    public async Task A_refusal_says_which_endpoint_it_is_and_what_to_change(string form, string rule, string message, string fix, int exitCode)
    {
        await using var app = await StartAsync(form);
        var exporter = app.Services.GetRequiredService<TisiliaContractExporter>();

        var refusal = Assert.Single(exporter.ExportFresh().Diagnostics.Items, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal((rule, message), (refusal.Rule, refusal.Message));
        Assert.StartsWith(fix, refusal.Fix, StringComparison.Ordinal);
        Assert.Equal(["r"], refusal.RelatedIds);

        var report = exporter.Diagnose();
        var cause = Assert.Single(report.Causes);
        Assert.Equal((message, exitCode), (cause.Message, report.ExitCode));
        Assert.Equal(["r"], cause.OperationIds);
    }

    [Fact]
    public async Task An_endpoint_has_its_own_id_and_not_that_of_its_group()
    {
        // metadata of a group comes before the endpoint's, and the last counts
        await using var app = await StartAsync(app =>
        {
            var group = app.MapGroup("/orders").WithTisiliaOperation("orders");
            group.MapGet("/", () => 1).WithTisiliaOperation("orders.list");
            group.MapDelete("/{id}", (int id) => TypedResults.NoContent()).WithTisiliaOperation("orders.delete");
            group.MapGet("/count", () => 1);
        });

        Assert.Equal(["orders /orders/count", "orders.delete /orders/{id}", "orders.list /orders"], Operations(Export(app)));
    }

    [Fact]
    public async Task An_id_given_to_mapped_controllers_reaches_their_action()
    {
        // a convention adds to the metadata of the endpoint and not to that of the action
        await using var app = await StartAsync(app => app.MapControllers().WithTisiliaOperation("r"), controller: typeof(NoIdController));
        Assert.Equal(["r /x"], Operations(Export(app)));
    }

    [Fact]
    public async Task An_action_without_an_endpoint_is_refused()
    {
        // ApiExplorer describes the action although the application does not call MapControllers()
        await using var app = await StartAsync(app => app.MapGet("/count", () => 1).WithTisiliaOperation("count"), controller: typeof(SearchController));
        var exporter = app.Services.GetRequiredService<TisiliaContractExporter>();

        var refusal = Assert.Single(exporter.ExportFresh().Diagnostics.Items);
        Assert.Equal("operation 'search' (GET /search): the application maps no endpoint to the action", refusal.Message);
        Assert.StartsWith("call app.MapControllers()", refusal.Fix, StringComparison.Ordinal);
        Assert.Equal(3, exporter.Diagnose().ExitCode);
    }

    [Fact]
    public async Task A_group_whose_operation_is_refused_is_not_called_empty()
    {
        await using var app = await StartAsync(app =>
        {
            app.MapGet("/items", () => 1).WithGroupName("public").WithTisiliaOperation("items");
            app.MapGet("/users", () => 1).WithGroupName("staff").ExcludeFromDescription().WithTisiliaOperation("users");
        }, options =>
        {
            options.ContractGroups.Add("public", "items-api");
            options.ContractGroups.Add("staff", "staff-api");
        });

        var refusal = Assert.Single(app.Services.GetRequiredService<TisiliaContractExporter>().ExportGroup("public").Diagnostics.Items);
        Assert.StartsWith("operation 'users' (GET /users): ApiExplorer does not describe the endpoint", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Doctor_hides_a_local_path_and_shows_a_route_that_begins_like_one()
    {
        await using var app = await StartAsync(app =>
        {
            app.MapMethods("/home/{id}", ["GET", "HEAD"], (int id) => id).WithTisiliaOperation("home");
            app.MapGet("/notes", () => new Note("a")).WithTisiliaOperation("notes");
        }, options => options.Behaviors.Add(new BehaviorRegistration
        {
            ClrType = typeof(Note),
            Kind = BehaviorKind.Constructor,
            Effect = BehaviorEffect.Opaque,
            ModuleId = "test.notes",
            Artifacts = [new ModuleArtifactSpec(ArtifactTarget.Dotnet, "/home/alice/app.dll")],
            DotnetBehaviorExport = nameof(Note),
            SettingsText = "trims the text",
        }));

        var messages = app.Services.GetRequiredService<TisiliaContractExporter>().Diagnose().Causes.Select(c => c.Message).ToArray();
        Assert.Contains("operation 'home' (GET, HEAD /home/{id}) has 2 HTTP methods, and an operation has one", messages);
        Assert.Contains(messages, m => m.StartsWith("module 'test.notes' artifact '[local-path]' ", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, m => m.Contains("alice", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, Presence.Optional, HttpStatusCode.OK)]
    [InlineData(true, Presence.Required, HttpStatusCode.BadRequest)]
    public async Task An_assembly_with_ApiController_has_it_for_its_controllers(bool marked, Presence presence, HttpStatusCode withoutQuery)
    {
        var controller = marked ? InMarkedAssembly(typeof(SearchController)) : typeof(SearchController);
        await using var app = await StartAsync(app => app.MapControllers(), controller: controller);

        var operation = Export(app).Index!.Operations["search"];
        Assert.Equal(presence, Assert.Single(operation.Parameters).Presence);
        Assert.Equal(marked, operation.PipelineBindingIds.Contains("tisilia.pipeline.api-controller-validation@0.1"));

        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var response = await client.GetAsync("/search", TestContext.Current.CancellationToken);
        Assert.Equal(withoutQuery, response.StatusCode);
    }

    /// <summary>A controller that inherits everything from another, in an assembly with <c>[assembly: ApiController]</c>.</summary>
    private static Type InMarkedAssembly(Type controller)
    {
        var marked = new CustomAttributeBuilder(typeof(ApiControllerAttribute).GetConstructor([])!, []);
        return AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("MarkedControllers"), AssemblyBuilderAccess.Run, [marked])
            .DefineDynamicModule("MarkedControllers").DefineType("MarkedController", TypeAttributes.Public, controller).CreateType();
    }

    private static ExportResult Export(WebApplication app)
    {
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        return export;
    }

    private static IEnumerable<string> Operations(ExportResult export) => export.Index!.Operations.Values.Select(o => o.Id + " " + o.Route).Order(StringComparer.Ordinal);

    private static Task<WebApplication> StartAsync(string form) => Endpoints.TryGetValue(form, out var map)
        ? StartAsync(map, services: s =>
        {
            if (form == "described twice") { s.AddSingleton<IApiDescriptionProvider, EveryVersionDescriptions>(); }
        })
        : StartAsync(app =>
        {
            app.MapControllers();
            if (form == "conventional route") { app.MapControllerRoute("default", "{controller}/{action}"); }
        }, controller: Controllers[form]);

    private static async Task<WebApplication> StartAsync(Action<WebApplication> map, Action<TisiliaOptions>? configure = null, Type? controller = null, Action<IServiceCollection>? services = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        if (controller is not null)
        {
            builder.Services.AddControllers().ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new OneController(controller)));
        }

        builder.Services.AddTisilia(o => { o.ApiId = "selection"; configure?.Invoke(o); });
        services?.Invoke(builder.Services);
        var app = builder.Build();
        map(app);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private sealed class OneController(Type controller) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            feature.Controllers.Add(controller.GetTypeInfo());
        }
    }

    /// <summary>Describes each endpoint once more, as a service that describes it for each version of the API does.</summary>
    private sealed class EveryVersionDescriptions : IApiDescriptionProvider
    {
        public int Order => 0;

        public void OnProvidersExecuting(ApiDescriptionProviderContext context) { }

        public void OnProvidersExecuted(ApiDescriptionProviderContext context)
        {
            foreach (var first in context.Results.ToArray())
            {
                context.Results.Add(new ApiDescription { ActionDescriptor = first.ActionDescriptor, GroupName = "v2", HttpMethod = first.HttpMethod, RelativePath = first.RelativePath });
            }
        }
    }

    public sealed class Note(string text)
    {
        public string Text { get; } = text.Trim();
    }

    [ApiController, NonController, Route("x")]
    public sealed class TwoMethodsController : ControllerBase
    {
        [AcceptVerbs("GET", "HEAD"), TisiliaOperation("r")]
        public ActionResult<int> Get() => 1;
    }

    [ApiController, NonController]
    public sealed class TwoRoutesController : ControllerBase
    {
        [HttpGet("x"), HttpGet("y"), TisiliaOperation("r")]
        public ActionResult<int> Get() => 1;
    }

    [ApiController, NonController, Route("v1/x"), Route("v2/x")]
    public sealed class TwoPrefixesController : ControllerBase
    {
        [HttpGet, TisiliaOperation("r")]
        public ActionResult<int> Get() => 1;
    }

    [ApiController, NonController]
    public sealed class NoMethodController : ControllerBase
    {
        [Route("x"), TisiliaOperation("r")]
        public ActionResult<int> Get() => 1;
    }

    [NonController, Route("x")]
    public sealed class PlainController : ControllerBase
    {
        [HttpGet, TisiliaOperation("r")]
        public ActionResult<int> Get() => 1;
    }

    [ApiController, NonController, Route("x")]
    public sealed class IgnoredController : ControllerBase
    {
        [HttpGet, ApiExplorerSettings(IgnoreApi = true), TisiliaOperation("r")]
        public ActionResult<int> Get() => 1;
    }

    [NonController]
    public sealed class ConventionalController : ControllerBase
    {
        [TisiliaOperation("r")]
        public ActionResult<int> Get() => 1;
    }

    [ApiController, NonController, Route("x")]
    public sealed class NoIdController : ControllerBase
    {
        [HttpGet]
        public ActionResult<int> Get() => 1;
    }

    [NonController, Route("search")]
    public class SearchController : ControllerBase
    {
        [HttpGet, ApiExplorerSettings(IgnoreApi = false), TisiliaOperation("search")]
        public ActionResult<string> Search([FromQuery] string q) => q ?? "";
    }
}
