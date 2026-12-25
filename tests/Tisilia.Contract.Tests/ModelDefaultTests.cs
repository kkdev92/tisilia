using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Export;
using Tisilia.Generator.Diagnostics;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// MVC constructs a model and binds the members the request names (<c>ComplexObjectModelBinder</c>, aspnetcore v11.0.0): a member left out
/// keeps the value the model starts with, and under <c>[ApiController]</c> that value is what validation sees. The contract asks for the
/// members whose absence the server answers with a 400, and says what the others are.
/// </summary>
public sealed class ModelDefaultTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-model-defaults-" + Guid.NewGuid().ToString("N"));

    public ModelDefaultTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    // asked: a number or a Guid that the server takes as 0 when it is missing. Nothing says that it means 0, so the contract asks for it
    [Theory]
    [InlineData(typeof(ModelDefaultController), "query.class", "Size")]
    [InlineData(typeof(ModelDefaultController), "query.record")]
    [InlineData(typeof(ModelDefaultController), "query.nested")]
    [InlineData(typeof(ModelDefaultController), "query.lists")]
    [InlineData(typeof(PresenceController), "presence.members", "Asked", "Id")]
    [InlineData(typeof(PresenceController), "presence.record")]
    [InlineData(typeof(PresenceController), "presence.values", "asked", "count")]
    [InlineData(typeof(PresenceController), "presence.lists")]
    [InlineData(typeof(PresenceController), "presence.headers", "asked")]
    [InlineData(typeof(PresencePropertyController), "presence.properties", "Started")]
    public async Task A_value_is_required_where_the_server_refuses_a_request_without_it(Type controller, string operation, params string[] asked)
    {
        await using var app = await StartAsync(controller);
        var export = Export(app);
        var parameters = export.Index!.Operations[operation].Parameters;
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        async Task<HttpStatusCode> WithoutAsync(Parameter? left)
        {
            // a nested model whose members are all left out is left out itself
            var group = left?.Name.Contains('.', StringComparison.Ordinal) == true ? left.Name[..(left.Name.IndexOf('.', StringComparison.Ordinal) + 1)] : null;
            var sent = parameters.Where(p => p != left && (group is null || !p.Name.StartsWith(group, StringComparison.Ordinal))).ToList();
            var query = sent.Where(p => p.Location == ParameterLocation.Query).SelectMany(p => Enumerable.Repeat(p.Name + "=" + Text(p), p.BinderId.Contains(".repeated", StringComparison.Ordinal) ? 2 : 1));
            using var request = new HttpRequestMessage(HttpMethod.Get, export.Index.Operations[operation].Route + "?" + string.Join("&", query));
            foreach (var header in sent.Where(p => p.Location == ParameterLocation.Header)) { request.Headers.Add(header.Name, Text(header)); }
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await WithoutAsync(null));
        var differences = new List<string>();
        foreach (var parameter in parameters)
        {
            var status = await WithoutAsync(parameter);
            if ((status == HttpStatusCode.OK && !asked.Contains(parameter.Name) ? Presence.Optional : Presence.Required) != parameter.Presence)
            {
                differences.Add($"{parameter.Name}: {(int)status}, {parameter.Presence}");
            }
        }

        Assert.Empty(differences);

        static string Text(Parameter p) => p.Use.TypeId switch
        {
            "std.string" => "s",
            "std.guid" => "00000000-0000-0000-0000-000000000001",
            var type when type.Contains("DayOfWeek", StringComparison.Ordinal) => "Monday",
            _ => "2",
        };
    }

    [Fact]
    public async Task A_member_left_out_keeps_the_value_the_contract_names()
    {
        await using var app = await StartAsync();
        var export = Export(app);
        var sent = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(),
        [
            ("query.class", new { Blank = "b", Name = "n", Size = 3, Bound = 4 }),
            ("query.record", new { }),
            ("query.nested", new Dictionary<string, object> { ["Missing.Sort"] = "s", ["Missing.Page"] = 2 }),
            ("form.class", new { body = new { form = new { Blank = "b", Name = "n", Bound = 4 } } }),
            ("form.nested", new { body = new { form = new { Missing = new { Sort = "s" } } } }),
        ]);
        Assert.Equal("""200 {"sort":"name","filter":"","note":"n","owner":"me","blank":"b","name":"n","page":1,"size":3,"bound":4,"day":5,"tags":["t"]}""", sent[0]);
        Assert.Equal("""200 {"sort":"name","page":1,"filter":""}""", sent[1]);
        Assert.Equal("""200 {"inner":{"sort":"inner","page":7},"maybe":null,"missing":{"sort":"s","page":2}}""", sent[2]);
        Assert.Equal("""200 {"sort":"name","filter":"","note":"n","owner":"me","blank":"b","name":"n","page":1,"size":0,"bound":4,"day":5,"tags":["t"]}""", sent[3]);
        Assert.Equal("""200 {"inner":{"sort":"inner","page":7},"maybe":null,"missing":{"sort":"s","page":7}}""", sent[4]);

        // an initializer is code, whose value can change from one start of the server to the next, and the contract's hash with it: the
        // contract does not repeat it. A default of a record's constructor is a constant
        Assert.DoesNotContain(export.Index!.Operations["query.class"].Parameters, p => p.HasServerDefault);
        Assert.Equal([new JsonStringValue { Value = "name" }, new JsonNumberValue { Text = "1" }, new JsonStringValue { Value = "" }],
            new[] { "Sort", "Page", "Filter" }.Select(name => export.Index.Operations["query.record"].Parameters.Single(p => p.Name == name).ServerDefault));
    }

    [Fact]
    public async Task The_default_of_a_parameter_is_named_where_the_action_gets_it()
    {
        await using var app = await StartAsync(typeof(PresenceController));
        var export = Export(app);
        var values = export.Index!.Operations["presence.values"].Parameters.ToDictionary(p => p.Name);
        // reflection reports the `= default` of a struct as null
        JsonValue zero = new JsonStringValue { Value = Guid.Empty.ToString() };
        Assert.All([values["zero"], export.Index.Operations["presence.record"].Parameters.Single(p => p.Name == "Id")], p => Assert.Equal((true, zero), (p.HasServerDefault, p.ServerDefault)));
        Assert.Equal((true, (JsonValue)new JsonNumberValue { Text = "30" }), (values["started"].HasServerDefault, values["started"].ServerDefault));
        // the 400 comes before this one
        Assert.Equal((false, null), (values["withDefault"].HasServerDefault, values["withDefault"].ServerDefault));

        // the null of the parameter is not what its members are: MVC constructs the model without a value of the request too
        await using var models = await StartAsync();
        var maybe = Export(models).Index!.Operations["query.maybe"].Parameters;
        Assert.All(maybe, p => Assert.Equal((Presence.Optional, false), (p.Presence, p.HasServerDefault)));
        Assert.Equal(["Page", "Sort"], maybe.Select(p => p.Name).Order(StringComparer.Ordinal));
        using var client = new HttpClient { BaseAddress = new Uri(models.Urls.Single()) };
        Assert.Equal("""{"sort":"inner","page":7}""", await client.GetStringAsync("/defaults/maybe"));
    }

    [Fact]
    public async Task A_form_value_with_a_declared_default_may_be_left_out()
    {
        await using var app = await StartAsync(typeof(PresenceFormController));
        var export = Export(app);
        var fields = Assert.IsType<FormRequestBody>(export.Index!.Operations["presence.form"].RequestBody).Fields;
        Assert.Equal([("text", Presence.Required, false), ("asked", Presence.Required, false), ("needed", Presence.Required, false), ("count", Presence.Optional, true), ("zero", Presence.Optional, true)], fields.Select(f => (f.Name, f.Presence, f.HasServerDefault)));
        Assert.Equal([new JsonNumberValue { Text = "3" }, new JsonStringValue { Value = Guid.Empty.ToString() }], fields.TakeLast(2).Select(f => f.ServerDefault));
        var files = Assert.IsType<FormRequestBody>(export.Index.Operations["presence.files"].RequestBody).Fields;
        Assert.Equal([("files", Presence.Optional), ("title", Presence.Optional)], files.Select(f => (f.Name, f.Presence)));
        var sent = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(),
        [
            ("presence.form", new { body = new { text = "t", asked = 1, needed = 2 } }),
            // FormFileModelBinder has a list for the parameter whether or not a file is there, so [BindRequired] refuses nothing
            ("presence.files", new { body = new { title = "t" } }),
        ]);
        Assert.Equal(["200 \"t|3|1|2|00000000-0000-0000-0000-000000000000\"", "200 \"0|t\""], sent);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var refused = await client.PostAsync("/presence/form", new FormUrlEncodedContent([new("text", "t"), new("asked", "1")]));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
    }

    [Fact]
    public async Task A_route_value_that_a_model_takes_is_one_parameter()
    {
        await using var app = await StartAsync(typeof(RouteModelController));
        var export = Export(app);
        // ApiExplorer describes what a record's constructor takes from the route on its own and as a member; a service is no request data
        (string Operation, string Query)[] cases = [("route.record", "Expand"), ("route.class", "Expand"), ("route.prefixed", "f.Expand")];
        Assert.All(cases, c => Assert.Equal([(ParameterLocation.Path, "Id", Presence.Required), (ParameterLocation.Query, c.Query, Presence.Optional)],
            export.Index!.Operations[c.Operation].Parameters.Select(p => (p.Location, p.Name, p.Presence)).Order()));
        var sent = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(),
        [
            ("route.record", new { Id = 7, Expand = "e" }), ("route.class", new { Id = 8 }),
            // the model reads f.Id, which the route does not have, and the route still needs its value
            ("route.prefixed", new Dictionary<string, object> { ["Id"] = 9, ["f.Expand"] = "e" }),
        ]);
        Assert.Equal(["200 \"7|e|True\"", "200 \"8|\"", "200 \"0|e\""], sent);
    }

    [Fact]
    public async Task A_route_value_that_no_parameter_takes_has_to_be_declared()
    {
        // ApiExplorer describes such a value without a type
        await using var undeclared = await StartAsync(typeof(UnreadRouteController));
        var error = Assert.Single(undeclared.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh().Diagnostics.Items);
        Assert.Equal((DiagnosticSeverity.Error, "SV30"), (error.Severity, error.Rule));
        Assert.Contains("no parameter reads the route value 'id'", error.Message, StringComparison.Ordinal);
        Assert.Contains("WithTisiliaRequestReads(reads => reads.Route<string>(\"id\"))", error.Fix, StringComparison.Ordinal);

        await using var app = await StartAsync(typeof(UnreadRouteController), controllers => controllers.WithTisiliaRequestReads(reads => reads.Route<int>("id")));
        var sent = await InterpreterRequests.SendAsync(_dir, Export(app).Text!, app.Urls.Single(), [("route.unread", new { id = 7 })]);
        Assert.Equal(["200 \"7\""], sent);
    }

    [Fact]
    public async Task An_optional_route_value_is_a_path_parameter_without_ApiController_too()
    {
        await using var app = await StartAsync(typeof(OptionalRouteController));
        var export = Export(app);
        var year = Assert.Single(export.Index!.Operations["route.optional"].Parameters);
        Assert.Equal((ParameterLocation.Path, Presence.Optional), (year.Location, year.Presence));
        Assert.Equal(["200 2026", "200 0"], await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [("route.optional", new { year = 2026 }), ("route.optional", new { })]));
    }

    [Fact]
    public async Task The_members_of_a_model_reach_it_under_the_names_the_server_reads()
    {
        await using var app = await StartAsync();
        var export = Export(app);
        (string Operation, string Expected)[] cases =
        [
            // [FromQuery(Name = "f")]: MVC reads f.Sort, and ApiExplorer says Sort
            ("query.prefixed", """{"sort":"s","page":2}"""),
            // SearchQuery search has a Search: a key of the parameter's name makes MVC read search.Search
            ("query.same", """{"search":"s","page":2}"""),
            // another parameter is named as the model's
            ("query.sibling", """{"filter":{"sort":"s","page":2},"text":"s"}"""),
            // two models with a Page: each is sent under its parameter's name
            ("query.pair", """{"first":{"sort":"s","page":2},"second":{"search":"s","page":2}}"""),
            // [FromQuery(Name = "")]
            ("query.root", """{"search":"s","page":2}"""),
            ("query.longer", """{"filter":{"sort":"s","page":2},"text":"s"}"""),
            ("query.declared.prefixed", """{"text":"s","header":"s","owner":"s","page":2,"extra":2}"""),
            // what a record declares is on its constructor's parameters
            ("query.declared", """{"text":"s","header":"s","owner":"s","page":2,"extra":2}"""),
        ];
        var sent = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [.. cases.Select(c =>
            (c.Operation, (object)export.Index!.Operations[c.Operation].Parameters.ToDictionary(p => p.Name, p => (object)(export.Index.Types[p.Use.TypeId].Shape is PrimitiveShape { PrimitiveId: "tisilia.string@0.1" } ? "s" : 2))))]);
        Assert.Equal(cases.Select(c => c.Operation + " 200 " + c.Expected), cases.Select((c, i) => c.Operation + " " + sent[i]));
        Assert.Equal(["Extra", "Owner", "Page", "X-Note", "q"], export.Index!.Operations["query.declared"].Parameters.Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(Presence.Required, export.Index.Operations["query.declared"].Parameters.Single(p => p.Name == "Owner").Presence);
        // a header has no prefix: HeaderModelBinder reads the member's own name
        Assert.Equal(["X-Note", "f.Extra", "f.Owner", "f.Page", "f.q"], export.Index.Operations["query.declared.prefixed"].Parameters.Select(p => p.Name).Order(StringComparer.Ordinal));
        // a name that only begins with the parameter's is no prefix
        Assert.Equal(["Page", "Sort", "innerText"], export.Index.Operations["query.longer"].Parameters.Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Members_that_the_server_never_sets_are_not_parameters()
    {
        await using var app = await StartAsync();
        var export = Export(app);
        Assert.Equal(["Init", "Items", "Nested.Page", "Nested.Sort", "Page"], export.Index!.Operations["query.unbound"].Parameters.Select(p => p.Name).Order(StringComparer.Ordinal));
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        // every name ApiExplorer describes: the server takes those five
        Assert.Equal("""{"page":2,"skip":20,"hidden":null,"private":null,"init":"i","nested":{"sort":"s","page":3},"items":["a"],"fixed":[1]}""",
            await client.GetStringAsync("/defaults/unbound?Page=2&Skip=99&Hidden=h&Private=p&Init=i&Nested.Page=3&Nested.Sort=s&Items=a&Fixed=5"));
    }

    [Fact]
    public async Task A_list_that_is_required_is_not_sent_empty()
    {
        await using var app = await StartAsync();
        var export = Export(app);
        var sent = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(),
        [
            ("query.lists", new { Ids = new[] { 1 }, Names = new[] { "n" }, Bound = new[] { "b" } }),
            ("query.lists", new { Ids = Array.Empty<int>(), Names = new[] { "n" }, Bound = new[] { "b" } }),
            ("form.lists", new { body = new { form = new { Ids = new[] { 1 }, Names = new[] { "n" }, Bound = new[] { "b" } } } }),
            ("form.lists", new { body = new { form = new { Ids = new[] { 1 }, Names = Array.Empty<string>(), Bound = new[] { "b" } } } }),
            ("form.lists", new { body = new { form = new { Names = new[] { "n" }, Bound = new[] { "b" } } } }),
        ]);
        Assert.Equal(
        [
            """200 {"ids":[1],"names":["n"],"bound":["b"],"started":["t"],"any":null}""",
            "missing-required: parameter 'Ids' requires at least one item",
            """200 {"ids":[1],"names":["n"],"bound":["b"],"started":["t"],"any":null}""",
            "missing-required: this form field requires at least one item",
            "missing-required: form field is required",
        ], sent);
    }

    [Theory]
    [InlineData(typeof(SharedValueController), "shared.value")]
    [InlineData(typeof(SharedModelController), "shared.model")]
    [InlineData(typeof(SharedPropertyController), "shared.property")]
    public async Task A_model_and_a_value_of_one_name_both_arrive(Type controller, string operation)
    {
        await using var app = await StartAsync(controller);
        var export = Export(app);
        Assert.Equal(["Inner.Page", "Inner.Sort", "Sort"], export.Index!.Operations[operation].Parameters.Select(p => p.Name).Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        var names = export.Index.Operations[operation].Parameters.ToDictionary(p => p.Name, p => p.Name, StringComparer.OrdinalIgnoreCase);
        var sent = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(),
        [
            (operation, new Dictionary<string, object> { [names["Inner.Sort"]] = "a", [names["Sort"]] = "b" }),
            (operation, new Dictionary<string, object> { [names["Inner.Page"]] = 2, [names["Sort"]] = "b" }),
            (operation, new Dictionary<string, object> { [names["Inner.Sort"]] = "a" }),
            (operation, new Dictionary<string, object> { [names["Sort"]] = "b" }),
        ]);
        // the last request is the one the export warns about: with no value of the model, MVC reads the other parameter's into it
        Assert.Equal(["200 \"a|b\"", "200 \"inner|b\"", "200 \"a|\"", "200 \"b|b\""], sent);
        var warning = Assert.Single(export.Diagnostics.Items, d => d is { Severity: DiagnosticSeverity.Warning, Rule: "SV30" });
        Assert.Contains($"takes '{names["Sort"]}' of another parameter into it", warning.Message, StringComparison.Ordinal);
        Assert.Contains("[FromQuery(Name = \"" + names["Inner.Sort"][..5] + "\")]", warning.Fix, StringComparison.Ordinal);
    }

    private static async Task<WebApplication> StartAsync(Type? controller = null, Action<ControllerActionEndpointConventionBuilder>? conventions = null)
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.AddControllers().ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new OneController(controller ?? typeof(ModelDefaultController))));
        builder.Services.AddTisilia(o => o.ApiId = "model-defaults");
        var app = builder.Build();
        var controllers = app.MapControllers();
        conventions?.Invoke(controllers);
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

public sealed class PageQuery
{
    public string Sort { get; set; } = "name";

    public string Filter { get; set; } = "";

    public string? Note { get; set; } = "n";

    [Required]
    public string Owner { get; set; } = "me";

    // [Required] refuses the empty string the model starts with
    [Required]
    public string Blank { get; set; } = "";

    public string Name { get; set; } = null!;

    public int Page { get; set; } = 1;

    public int Size { get; set; }

    [BindRequired]
    public int Bound { get; set; } = 5;

    public DayOfWeek Day { get; set; } = DayOfWeek.Friday;

    public List<string> Tags { get; set; } = ["t"];
}

public sealed record RecordQuery(string Sort = "name", int Page = 1, string Filter = "");

public sealed class InnerQuery
{
    public string Sort { get; set; } = "inner";

    public int Page { get; set; } = 7;
}

public sealed class NestedQuery
{
    public InnerQuery Inner { get; set; } = new();

    public InnerQuery? Maybe { get; set; }

    // null until the request names one of its members: a 400 without them
    public InnerQuery Missing { get; set; } = null!;
}

public sealed class PresenceQuery
{
    [Required]
    public int? Needed { get; set; }

    [Required]
    public DayOfWeek? Day { get; set; }

    [BindRequired]
    public int? Bound { get; set; }

    // the value the model starts with is refused
    [Range(1, 100)]
    public int? High { get; set; } = 500;

    [MinLength(1)]
    public string? Empty { get; set; } = "";

    [Range(1, 100)]
    public int Low { get; set; }

    // null passes
    [Range(1, 100)]
    public int? Free { get; set; }

    [Range(1, 100)]
    public int Started { get; set; } = 20;

    // [Required] says nothing about a value type that is not nullable
    [Required]
    public Guid Id { get; set; }

    public int Asked { get; set; }

    [MinLength(1)]
    public List<string>? NoItems { get; set; } = [];

    [MinLength(2)]
    public List<string> TooFew { get; set; } = ["a"];

    [MinLength(1)]
    public List<string>? NoList { get; set; }

    [Required]
    public int[] Items { get; set; } = [];

    [ValidateNever]
    public string Unchecked { get; set; } = null!;
}

public sealed record PresenceRecord([Required] int? Needed, [Range(1, 9)] int Low, [Range(1, 9)] int High = 30, [Range(1, 9)] int Started = 3, [Required] string? Text = "t", [Required] string Blank = "", string[]? List = null, Guid Id = default);

public sealed record RouteRecord([FromRoute] int Id, string? Expand, [FromServices] ILoggerFactory? Loggers);

public sealed class RouteClass
{
    [FromRoute]
    public int Id { get; set; }

    public string? Expand { get; set; }
}

public sealed record SortQuery(string? Sort);

public sealed record SiblingResult(InnerQuery Filter, string? Text);

public sealed record PairResult(InnerQuery First, SearchQuery Second);

public sealed class SearchQuery
{
    public string? Search { get; set; }

    public int Page { get; set; } = 1;
}

public sealed record DeclaredQuery([FromQuery(Name = "q")] string? Text, [FromHeader(Name = "X-Note")] string? Header, [Required] string? Owner, [BindRequired] int Page)
{
    public int Extra { get; set; } = 3;
}

public sealed class UnboundQuery
{
    public int Page { get; set; } = 1;

    public int Skip => Page * 10;

    [BindNever]
    public string? Hidden { get; set; }

    public string? Private { get; private set; }

    public string? Init { get; init; }

    public InnerQuery Nested { get; } = new();

    public List<string> Items { get; } = [];

    public int[] Fixed { get; } = [1];
}

public sealed class ListQuery
{
    [Required]
    public List<int>? Ids { get; set; }

    public string[] Names { get; set; } = null!;

    [BindRequired]
    public List<string>? Bound { get; set; }

    [MinLength(1)]
    public List<string> Started { get; set; } = ["t"];

    public List<string>? Any { get; set; }
}

[ApiController]
[NonController]
public sealed class RouteModelController : ControllerBase
{
    [HttpGet("/route/record/{id}")]
    [TisiliaOperation("route.record")]
    public ActionResult<string> Record([FromQuery] RouteRecord value) => new JsonResult($"{value.Id}|{value.Expand}|{value.Loggers is not null}");

    [HttpGet("/route/class/{id}")]
    [TisiliaOperation("route.class")]
    public ActionResult<string> Class([FromQuery] RouteClass value) => new JsonResult($"{value.Id}|{value.Expand}");

    [HttpGet("/route/prefixed/{id}")]
    [TisiliaOperation("route.prefixed")]
    public ActionResult<string> Prefixed([FromQuery(Name = "f")] RouteClass value) => new JsonResult($"{value.Id}|{value.Expand}");
}

[ApiController]
[NonController]
public sealed class UnreadRouteController : ControllerBase
{
    [HttpGet("/route/unread/{id}")]
    [TisiliaOperation("route.unread")]
    public ActionResult<string> Get() => new JsonResult(RouteData.Values["id"]);
}

// no [ApiController], which would infer [FromRoute]
[NonController]
[ApiExplorerSettings(IgnoreApi = false)]
public sealed class OptionalRouteController : ControllerBase
{
    [HttpGet("/route/years/{year?}")]
    [TisiliaOperation("route.optional")]
    public int Get(int? year) => year ?? 0;
}

[ApiController]
[NonController]
public sealed class SharedValueController : ControllerBase
{
    [HttpGet("/shared/value")]
    [TisiliaOperation("shared.value")]
    public ActionResult<string> Get([FromQuery] InnerQuery inner, [FromQuery] string? sort) => new JsonResult(inner.Sort + "|" + sort);
}

[ApiController]
[NonController]
public sealed class SharedModelController : ControllerBase
{
    [HttpGet("/shared/model")]
    [TisiliaOperation("shared.model")]
    public ActionResult<string> Get([FromQuery] InnerQuery inner, [FromQuery(Name = "")] SortQuery value) => new JsonResult(inner.Sort + "|" + value.Sort);
}

[ApiController]
[NonController]
public sealed class SharedPropertyController : ControllerBase
{
    // a model bound to a property of the controller is always read under the property's name first
    [FromQuery]
    public InnerQuery Inner { get; set; } = null!;

    [HttpGet("/shared/property")]
    [TisiliaOperation("shared.property")]
    public ActionResult<string> Get([FromQuery] string? sort) => new JsonResult(Inner.Sort + "|" + sort);
}

[ApiController]
[NonController]
public sealed class PresenceController : ControllerBase
{
    [HttpGet("/presence/members")]
    [TisiliaOperation("presence.members")]
    public ActionResult<int> Members([FromQuery] PresenceQuery query) => query.Asked;

    [HttpGet("/presence/record")]
    [TisiliaOperation("presence.record")]
    public ActionResult<int> Record([FromQuery] PresenceRecord query) => query.Low;

    // a parameter is validated before it gets its declared default
    [HttpGet("/presence/values")]
    [TisiliaOperation("presence.values")]
    public ActionResult<int> Values([FromQuery, Required] int? needed, [FromQuery, BindRequired] int? bound, [FromQuery, Required] DayOfWeek? day, [FromQuery] string text, [FromQuery, Required] Guid id, [FromQuery] int asked,
        [FromQuery, Range(1, 9)] int count, [FromQuery, Range(1, 9)] int? free, [FromQuery] string? any, [FromQuery, Required] string withDefault = "d", [FromQuery, Range(1, 9)] int started = 30, [FromQuery] Guid zero = default) => asked;

    // a list that is missing is an empty one, and null when the parameter declares that
    [HttpGet("/presence/lists")]
    [TisiliaOperation("presence.lists")]
    public ActionResult<int> Lists([FromQuery, MinLength(1)] string[] some, [FromQuery, MinLength(1)] List<int>? someOrNull, [FromQuery, Required] string[] any, [FromQuery] int[] none, [FromQuery, Required] string[]? needed = null, [FromQuery, MinLength(1)] string[]? free = null) => none.Length;

    [HttpGet("/presence/headers")]
    [TisiliaOperation("presence.headers")]
    public ActionResult<int> Headers([FromHeader, Required] int? needed, [FromHeader] string text, [FromHeader] int asked, [FromHeader, MinLength(1)] string[] some, [FromHeader, Required] string[] any, [FromHeader] string withDefault = "d") => asked;
}

[ApiController]
[NonController]
public sealed class PresenceFormController : ControllerBase
{
    [HttpPost("/presence/form")]
    [TisiliaOperation("presence.form")]
    public ActionResult<string> Form([FromForm] string text, [FromForm] int asked, [FromForm, Required] int? needed = 5, [FromForm] int count = 3, [FromForm] Guid zero = default) => new JsonResult($"{text}|{count}|{asked}|{needed}|{zero}");

    [HttpPost("/presence/files")]
    [TisiliaOperation("presence.files")]
    public ActionResult<string> Files([BindRequired] List<IFormFile> files, [FromForm] string? title) => new JsonResult($"{files.Count}|{title}");
}

[ApiController]
[NonController]
public sealed class PresencePropertyController : ControllerBase
{
    // a property that the request does not name is validated as null, and a list as an empty one, whatever the controller sets it to
    [FromQuery, Required]
    public int? Needed { get; set; } = 1;

    [FromQuery]
    public string Text { get; set; } = "t";

    [FromQuery, MinLength(1)]
    public string[] List { get; set; } = ["l"];

    [FromQuery]
    public string? Free { get; set; }

    [FromQuery]
    public int Started { get; set; } = 1;

    [HttpGet("/presence/properties")]
    [TisiliaOperation("presence.properties")]
    public ActionResult<int> Get() => Started;
}

[ApiController]
[NonController]
public sealed class ModelDefaultController : ControllerBase
{
    [HttpGet("/defaults/sibling")]
    [TisiliaOperation("query.sibling")]
    public ActionResult<SiblingResult> Sibling([FromQuery] InnerQuery filter, [FromQuery(Name = "filter")] string? text) => new SiblingResult(filter, text);

    [HttpGet("/defaults/longer")]
    [TisiliaOperation("query.longer")]
    public ActionResult<SiblingResult> Longer([FromQuery] InnerQuery inner, [FromQuery] string? innerText) => new SiblingResult(inner, innerText);

    [HttpGet("/defaults/declared-prefixed")]
    [TisiliaOperation("query.declared.prefixed")]
    public ActionResult<DeclaredQuery> DeclaredPrefixed([FromQuery(Name = "f")] DeclaredQuery value) => value;

    [HttpGet("/defaults/pair")]
    [TisiliaOperation("query.pair")]
    public ActionResult<PairResult> Pair([FromQuery] InnerQuery a, [FromQuery] SearchQuery b) => new PairResult(a, b);

    [HttpGet("/defaults/root")]
    [TisiliaOperation("query.root")]
    public ActionResult<SearchQuery> Root([FromQuery(Name = "")] SearchQuery search) => search;

    [HttpGet("/defaults/declared")]
    [TisiliaOperation("query.declared")]
    public ActionResult<DeclaredQuery> Declared([FromQuery] DeclaredQuery value) => value;

    [HttpGet("/defaults/unbound")]
    [TisiliaOperation("query.unbound")]
    public ActionResult<UnboundQuery> Unbound([FromQuery] UnboundQuery value) => value;

    [HttpGet("/defaults/lists")]
    [TisiliaOperation("query.lists")]
    public ActionResult<ListQuery> Lists([FromQuery] ListQuery value) => value;

    [HttpPost("/defaults/form-lists")]
    [TisiliaOperation("form.lists")]
    public ActionResult<ListQuery> FormLists([FromForm] ListQuery form) => form;

    [HttpGet("/defaults/class")]
    [TisiliaOperation("query.class")]
    public ActionResult<PageQuery> Class([FromQuery] PageQuery query) => query;

    [HttpGet("/defaults/record")]
    [TisiliaOperation("query.record")]
    public ActionResult<RecordQuery> Record([FromQuery] RecordQuery query) => query;

    [HttpGet("/defaults/nested")]
    [TisiliaOperation("query.nested")]
    public ActionResult<NestedQuery> Nested([FromQuery] NestedQuery query) => query;

    [HttpPost("/defaults/form")]
    [TisiliaOperation("form.class")]
    public ActionResult<PageQuery> Form([FromForm] PageQuery form) => form;

    [HttpPost("/defaults/form-nested")]
    [TisiliaOperation("form.nested")]
    public ActionResult<NestedQuery> NestedForm([FromForm] NestedQuery form) => form;

    [HttpGet("/defaults/maybe")]
    [TisiliaOperation("query.maybe")]
    public ActionResult<InnerQuery> Maybe([FromQuery] InnerQuery? value = null) => value!;

    [HttpGet("/defaults/prefixed")]
    [TisiliaOperation("query.prefixed")]
    public ActionResult<InnerQuery> Prefixed([FromQuery(Name = "f")] InnerQuery inner) => inner;

    [HttpGet("/defaults/same")]
    [TisiliaOperation("query.same")]
    public ActionResult<SearchQuery> Same([FromQuery] SearchQuery search) => search;
}
