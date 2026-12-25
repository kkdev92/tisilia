using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Bindings;
using Tisilia.AspNetCore.Export;
using Tisilia.Generator.Diagnostics;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// MVC reads and writes through parts an application can replace: the formatters, the model binders, the value providers and the factory
/// of client errors. The contract describes the ones the application registered, or says that it does not. Oracle: through Kestrel, the
/// runtime's client sends what each part reads, and reads what it writes.
/// </summary>
public sealed class MvcPartsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("tisilia-mvc-parts-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static async Task<(WebApplication App, ExportResult Export)> StartAsync(Action<IMvcBuilder> mvc, Action<TisiliaOptions>? options = null, Type? controller = null)
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        mvc(builder.Services.AddControllers().ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new OneController(controller ?? typeof(PartsController)))));
        builder.Services.AddTisilia(o => { o.ApiId = "parts"; options?.Invoke(o); });
        var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        return (app, app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh());
    }

    private static JsonSerializerOptions Named(JsonNamingPolicy policy) => new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = policy, TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    private static IInputFormatter Reads(JsonNamingPolicy policy)
    {
        var json = new JsonOptions();
        json.JsonSerializerOptions.PropertyNamingPolicy = policy;
        return new SystemTextJsonInputFormatter(json, NullLogger<SystemTextJsonInputFormatter>.Instance);
    }

    private static string[] Names(ExportResult export, TypeUse use) => [.. ((ObjectShape)export.Index!.Types[use.TypeId].Shape).Properties.Select(p => p.Name)];

    private static ResponseBody Body(ExportResult export, string operation, int status) => export.Index!.Operations[operation].Responses.Single(r => r.Status == status).Body;

    private static Dictionary<string, string> Json(string text) => new() { ["$json"] = text };

    [Fact]
    public async Task An_application_with_the_formatters_MVC_adds_has_one_profile()
    {
        // the output formatter has a copy of the options, with another encoder where they name none
        var (app, export) = await StartAsync(m => m.AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter())));
        await using var _ = app;
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        Assert.Equal(["parts.profile.mvc"], export.Index!.Profiles.Keys);
        Assert.Empty(export.Diagnostics.Items);
    }

    [Fact]
    public async Task A_System_Text_Json_formatter_of_the_application_is_described_with_its_own_options()
    {
        var (app, export) = await StartAsync(m => m.AddMvcOptions(o =>
        {
            o.OutputFormatters.Insert(0, new SystemTextJsonOutputFormatter(Named(JsonNamingPolicy.SnakeCaseLower)));
            o.InputFormatters.Insert(0, Reads(JsonNamingPolicy.KebabCaseLower));
        }));
        await using var _ = app;
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var request = Assert.IsType<JsonRequestBody>(export.Index!.Operations["parts.add"].RequestBody);
        var response = Assert.IsType<JsonResponseBody>(Body(export, "parts.add", 200));
        Assert.Equal(["part-name", "unit-count"], Names(export, request.Use));
        Assert.Equal(["part_name", "unit_count"], Names(export, response.Use));
        Assert.Equal(("parts.profile.mvc.formatter.2", "parts.profile.mvc.formatter"), (request.ProfileId, response.ProfileId));

        // before, both were described with the names of AddJsonOptions: the action got an empty part and answered 200
        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [("parts.add", new { body = Json("""{"part-name":"bolt","unit-count":7}""") })], execute: true);
        using var result = JsonDocument.Parse(results[0]);
        Assert.Equal("response", result.RootElement.GetProperty("kind").GetString());
        Assert.Equal("""{"part_name":"bolt","unit_count":7}""", result.RootElement.GetProperty("data").GetRawText());
    }

    [Fact]
    public async Task The_formatter_before_the_one_that_writes_a_null_decides_whether_it_is_204()
    {
        // HttpNoContentOutputFormatter comes first as MVC adds it; a formatter put before it writes the null itself
        var (app, export) = await StartAsync(m => m.AddMvcOptions(o => o.OutputFormatters.Insert(0, new SystemTextJsonOutputFormatter(Named(JsonNamingPolicy.CamelCase)))));
        await using var _ = app;
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        Assert.True(Assert.IsType<JsonResponseBody>(Assert.Single(export.Index!.Operations["parts.none"].Responses).Body).Use.SemanticNullable);
        var (plain, before) = await StartAsync(m => { });
        await using var __ = plain;
        Assert.Equal([200, 204], before.Index!.Operations["parts.none"].Responses.Select(r => r.Status));

        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [("parts.none", new { })], execute: true);
        using var result = JsonDocument.Parse(results[0]);
        Assert.Equal((200, JsonValueKind.Null), (result.RootElement.GetProperty("status").GetInt32(), result.RootElement.GetProperty("data").ValueKind));
    }

    [Fact]
    public async Task JSON_that_another_formatter_reads_or_writes_travels_as_bytes_with_one_warning_for_each()
    {
        var (app, export) = await StartAsync(m => m.AddMvcOptions(o => { o.OutputFormatters.Insert(0, new LinesOutput()); o.InputFormatters.Insert(0, new LinesInput()); }));
        await using var _ = app;
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        Assert.Equal("application/json", Assert.IsType<BinaryRequestBody>(export.Index!.Operations["parts.add"].RequestBody).MediaType);
        Assert.Equal("application/json", Assert.IsType<BinaryResponseBody>(Body(export, "parts.add", 200)).MediaType);
        // it writes application/json alone: the problem details of the same action are System.Text.Json's
        Assert.Equal("application/problem+json", Assert.IsType<JsonResponseBody>(Body(export, "parts.get", 404)).MediaType);
        Assert.Equal(2, export.Diagnostics.Items.Count);
        var writes = Assert.Single(export.Diagnostics.Items, d => d.Message.Contains(nameof(LinesOutput), StringComparison.Ordinal));
        Assert.Equal(("SV29", DiagnosticSeverity.Warning), (writes.Rule, writes.Severity));
        Assert.Equal(["parts.add", "parts.get", "parts.none"], writes.RelatedIds.Order(StringComparer.Ordinal));
        Assert.Contains("AddJsonOptions", writes.Fix, StringComparison.Ordinal);
        var reads = Assert.Single(export.Diagnostics.Items, d => d.Message.Contains(nameof(LinesInput), StringComparison.Ordinal));
        Assert.Equal(("SV29", DiagnosticSeverity.Warning), (reads.Rule, reads.Severity));
        Assert.Equal(["parts.add"], reads.RelatedIds);

        var sent = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [
            ("parts.add", new { body = new Dictionary<string, string> { ["$utf8"] = "bolt\n7" } }),
            ("parts.none", new { }),
        ]);
        Assert.Equal(["200 bolt\n7", "200 nothing"], sent);
    }

    [Fact]
    public async Task A_formatter_for_a_media_type_of_its_own_writes_it_for_application_json_as_well()
    {
        static Action<IMvcBuilder> First(params string[] media) => mvc => mvc.AddMvcOptions(o =>
        {
            var formatter = new SystemTextJsonOutputFormatter(Named(JsonNamingPolicy.SnakeCaseLower));
            formatter.SupportedMediaTypes.Clear();
            Array.ForEach(media, formatter.SupportedMediaTypes.Add);
            o.OutputFormatters.Insert(0, formatter);
        });

        // a media type with the suffix +json counts as a part of application/json, whatever the client asks for
        var (app, export) = await StartAsync(First("application/vnd.parts+json"));
        await using var _ = app;
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        Assert.Equal("application/vnd.parts+json", Assert.IsType<BinaryResponseBody>(Body(export, "parts.add", 200)).MediaType);
        // and not as a part of application/problem+json: MVC's own formatter writes the problem details
        Assert.Equal("application/problem+json", Assert.IsType<JsonResponseBody>(Body(export, "parts.get", 404)).MediaType);
        var warning = Assert.Single(export.Diagnostics.Items);
        Assert.Equal(("SV29", DiagnosticSeverity.Warning), (warning.Rule, warning.Severity));
        Assert.Contains("as application/vnd.parts+json", warning.Message, StringComparison.Ordinal);
        Assert.Contains("CanWriteType", warning.Fix, StringComparison.Ordinal);
        Assert.Equal(["parts.add", "parts.get", "parts.none"], warning.RelatedIds.Order(StringComparer.Ordinal));
        (string, object)[] calls = [("parts.add", new { body = Json("""{"partName":"bolt","unitCount":7}""") })];
        using var bytes = JsonDocument.Parse((await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), calls, execute: true))[0]);
        Assert.Equal(("response", 200), (bytes.RootElement.GetProperty("kind").GetString(), bytes.RootElement.GetProperty("status").GetInt32()));

        // it writes the first of its media types that the client's request admits
        var (both, described) = await StartAsync(First("application/json", "application/vnd.parts+json"));
        await using var __ = both;
        Assert.Empty(described.Diagnostics.Items);
        Assert.Equal("application/json", Assert.IsType<JsonResponseBody>(Body(described, "parts.add", 200)).MediaType);
        using var value = JsonDocument.Parse((await InterpreterRequests.SendAsync(_dir, described.Text!, both.Urls.Single(), calls, execute: true))[0]);
        Assert.Equal("""{"part_name":"bolt","unit_count":7}""", value.RootElement.GetProperty("data").GetRawText());
    }

    [Fact]
    public async Task A_null_that_MVC_answers_with_204_has_its_case_beside_the_bytes()
    {
        var (app, export) = await StartAsync(m => m.AddMvcOptions(o => { o.OutputFormatters.RemoveType<SystemTextJsonOutputFormatter>(); o.OutputFormatters.Add(new LinesOutput()); }));
        await using var _ = app;
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        Assert.Equal([200, 204], export.Index!.Operations["parts.none"].Responses.Select(r => r.Status));
        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [("parts.none", new { })], execute: true);
        using var result = JsonDocument.Parse(results[0]);
        Assert.Equal(("response", 204), (result.RootElement.GetProperty("kind").GetString(), result.RootElement.GetProperty("status").GetInt32()));
    }

    [Fact]
    public async Task A_binder_that_a_provider_of_the_application_supplies_is_named_until_its_reads_are_declared()
    {
        static void DayFirst(IMvcBuilder mvc) => mvc.AddMvcOptions(o => o.ModelBinderProviders.Insert(0, new DayFirstProvider()));
        var (app, export) = await StartAsync(DayFirst, controller: typeof(DatesController));
        await using var _ = app;
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var warning = Assert.Single(export.Diagnostics.Items);
        Assert.Equal(("SV30", DiagnosticSeverity.Warning), (warning.Rule, warning.Severity));
        Assert.Contains(nameof(DayFirstBinder), warning.Message, StringComparison.Ordinal);
        // a value of its own, one of a model and the items of a list
        Assert.Equal(["dates.item", "dates.model", "dates.value"], warning.RelatedIds.Order(StringComparer.Ordinal));

        var (declared, described) = await StartAsync(DayFirst, o => o.CustomBinding.ModelBinder<DayFirstBinder>(reads => reads.Query<string>(RequestReads.ModelName)), typeof(DateController));
        await using var __ = declared;
        Assert.False(described.Diagnostics.HasErrors, string.Join("\n", described.Diagnostics.Items));
        Assert.Empty(described.Diagnostics.Items);
        var parameter = Assert.Single(described.Index!.Operations["date.value"].Parameters);
        Assert.Equal(("from", ParameterLocation.Query, "string"), (parameter.Name, parameter.Location, parameter.Use.TypeId.Split('.')[^1]));
        var sent = await InterpreterRequests.SendAsync(_dir, described.Text!, declared.Urls.Single(), [("date.value", new { from = "05/12/2026" })]);
        Assert.Equal(["200 2026-12-05"], sent);
        var probe = Assert.Single(await declared.Services.GetRequiredService<TisiliaContractExporter>().ProbeCustomBindingsAsync());
        Assert.Equal(("date.value", "from", "matches"), (probe.OperationId, probe.Parameter, probe.Status));

        // the declaration holds for a value of a model too, not for the items of a list
        var (dates, model) = await StartAsync(DayFirst, o => o.CustomBinding.ModelBinder<DayFirstBinder>(reads => reads.Query<string>(RequestReads.ModelName)), typeof(DatesController));
        await using var ___ = dates;
        Assert.Equal(["dates.item"], Assert.Single(model.Diagnostics.Items).RelatedIds);
        Assert.Equal([("From", "string"), ("Count", "int32")], model.Index!.Operations["dates.model"].Parameters.Select(p => (p.Name, p.Use.TypeId.Split('.')[^1])));
        sent = await InterpreterRequests.SendAsync(_dir, model.Text!, dates.Urls.Single(), [("dates.model", new { From = "05/12/2026", Count = 2 })]);
        Assert.Equal(["200 2026-12-05"], sent);
    }

    [Fact]
    public async Task A_type_that_only_such_a_binder_reads_as_one_value_is_a_parameter_of_the_route_and_of_the_query()
    {
        var (app, export) = await StartAsync(m => m.AddMvcOptions(o => o.ModelBinderProviders.Insert(0, new PartIdProvider())),
            o => o.CustomBinding.ModelBinder<PartIdBinder>(reads => reads.Query<string>(RequestReads.ModelName)), typeof(IdsController));
        await using var _ = app;
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        Assert.Empty(export.Diagnostics.Items);
        // ApiExplorer describes the members of the type, and [ApiController] takes the second one for the body
        Assert.IsType<NoRequestBody>(export.Index!.Operations["ids.get"].RequestBody);
        Assert.Equal([("id", ParameterLocation.Path), ("after", ParameterLocation.Query)], export.Index.Operations["ids.get"].Parameters.Select(p => (p.Name, p.Location)));
        var sent = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [("ids.get", new { id = "P-7", after = "P-9" })]);
        Assert.Equal(["200 7 9"], sent);
    }

    [Fact]
    public async Task Value_providers_of_the_application_are_named_with_the_actions_that_read_values()
    {
        var (app, export) = await StartAsync(m => m.AddMvcOptions(o => { o.ValueProviderFactories.RemoveType<QueryStringValueProviderFactory>(); o.ValueProviderFactories.Add(new SnakeQueryFactory()); }), controller: typeof(ValuesController));
        await using var _ = app;
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var warning = Assert.Single(export.Diagnostics.Items);
        Assert.Equal(("SV30", DiagnosticSeverity.Warning), (warning.Rule, warning.Severity));
        Assert.Contains(nameof(SnakeQueryFactory), warning.Message, StringComparison.Ordinal);
        // a header is not read through a value provider, and nothing is read for an action without values
        Assert.Equal(["values.query"], warning.RelatedIds);

        // MVC asks its own first, which has every value that the client sends
        var (after, described) = await StartAsync(m => m.AddMvcOptions(o => o.ValueProviderFactories.Add(new SnakeQueryFactory())), controller: typeof(ValuesController));
        await using var __ = after;
        Assert.Empty(described.Diagnostics.Items);
    }

    [Fact]
    public async Task Client_errors_that_a_factory_of_the_application_writes_are_named_unless_their_type_is_declared()
    {
        var (app, export) = await StartAsync(m => m.Services.AddSingleton<IClientErrorFactory, OwnErrors>());
        await using var _ = app;
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var warning = Assert.Single(export.Diagnostics.Items);
        Assert.Equal(("SV34", DiagnosticSeverity.Warning), (warning.Rule, warning.Severity));
        Assert.Contains(nameof(OwnErrors), warning.Message, StringComparison.Ordinal);
        Assert.Equal(["parts.get"], warning.RelatedIds);

        var (declared, described) = await StartAsync(m => m.Services.AddSingleton<IClientErrorFactory, OwnErrors>(), controller: typeof(ErrorsController));
        await using var __ = declared;
        Assert.Empty(described.Diagnostics.Items);
        var results = await InterpreterRequests.SendAsync(_dir, described.Text!, declared.Urls.Single(), [("errors.get", new { })], execute: true);
        using var result = JsonDocument.Parse(results[0]);
        Assert.Equal("""{"error":"E404"}""", result.RootElement.GetProperty("data").GetRawText());
        // declared for the status code, or for the errors of the controller
        Assert.Equal(["errors.declared", "errors.get", "errors.void"], described.Index!.Operations.Where(o => o.Value.Responses.Any(r => r.Status == 404 && r.Body is JsonResponseBody { MediaType: "application/json" })).Select(o => o.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Bytes_of_another_format_have_the_204_of_a_null_and_an_empty_response_beside_those_of_JSON()
    {
        static void Lines(MvcOptions o) { o.OutputFormatters.RemoveType<SystemTextJsonOutputFormatter>(); o.OutputFormatters.Add(new LinesOutput("application/json", "text/x-lines")); }
        var (app, export) = await StartAsync(m => m.AddMvcOptions(Lines), controller: typeof(LinesController));
        await using var _ = app;
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        Assert.Equal([200, 204], export.Index!.Operations["lines.none"].Responses.Select(r => r.Status).Order());
        Assert.Equal([404, 404], export.Index.Operations["lines.missing"].Responses.Where(r => r.Status == 404).Select(r => r.Status));
        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [("lines.none", new { }), ("lines.missing", new { named = true }), ("lines.missing", new { named = false })], execute: true);
        Assert.Equal([("response", 204), ("response", 404), ("response", 404)], results.Select(r => { using var d = JsonDocument.Parse(r); return (d.RootElement.GetProperty("kind").GetString(), d.RootElement.GetProperty("status").GetInt32()); }));
        Assert.Equal(2, results.Skip(1).Select(r => { using var d = JsonDocument.Parse(r); return d.RootElement.GetProperty("caseId").GetString(); }).Distinct().Count());
    }

    private sealed class OneController(Type controller) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) { feature.Controllers.Clear(); feature.Controllers.Add(controller.GetTypeInfo()); }
    }

    private sealed class LinesOutput : TextOutputFormatter
    {
        public LinesOutput(params string[] media)
        {
            foreach (var type in media.Length == 0 ? ["application/json"] : media) { SupportedMediaTypes.Add(type); }
            SupportedEncodings.Add(Encoding.UTF8);
        }

        public override Task WriteResponseBodyAsync(OutputFormatterWriteContext context, Encoding selectedEncoding)
            => context.HttpContext.Response.WriteAsync(context.Object is Part part ? $"{part.PartName}\n{part.UnitCount}" : "nothing");
    }

    private sealed class LinesInput : TextInputFormatter
    {
        public LinesInput() { SupportedMediaTypes.Add("application/json"); SupportedEncodings.Add(Encoding.UTF8); }

        public override async Task<InputFormatterResult> ReadRequestBodyAsync(InputFormatterContext context, Encoding encoding)
        {
            using var reader = context.ReaderFactory(context.HttpContext.Request.Body, encoding);
            var lines = (await reader.ReadToEndAsync()).Split('\n');
            return InputFormatterResult.Success(new Part(lines[0], int.Parse(lines[1], CultureInfo.InvariantCulture)));
        }
    }

    private sealed class DayFirstProvider : IModelBinderProvider
    {
        public IModelBinder? GetBinder(ModelBinderProviderContext context) => context.Metadata.ModelType == typeof(DateOnly) ? new DayFirstBinder() : null;
    }

    private sealed class DayFirstBinder : IModelBinder
    {
        public Task BindModelAsync(ModelBindingContext bindingContext)
        {
            if (DateOnly.TryParseExact(bindingContext.ValueProvider.GetValue(bindingContext.ModelName).FirstValue, "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) { bindingContext.Result = ModelBindingResult.Success(date); }
            return Task.CompletedTask;
        }
    }

    private sealed class PartIdProvider : IModelBinderProvider
    {
        public IModelBinder? GetBinder(ModelBinderProviderContext context) => context.Metadata.ModelType == typeof(PartId) ? new PartIdBinder() : null;
    }

    private sealed class PartIdBinder : IModelBinder
    {
        public Task BindModelAsync(ModelBindingContext bindingContext)
        {
            if (bindingContext.ValueProvider.GetValue(bindingContext.ModelName).FirstValue is ['P', '-', .. var digits]) { bindingContext.Result = ModelBindingResult.Success(new PartId(int.Parse(digits, CultureInfo.InvariantCulture))); }
            return Task.CompletedTask;
        }
    }

    private sealed class SnakeQueryFactory : IValueProviderFactory
    {
        public Task CreateValueProviderAsync(ValueProviderFactoryContext context) => Task.CompletedTask;
    }

    private sealed class OwnErrors : IClientErrorFactory
    {
        public IActionResult GetClientError(ActionContext actionContext, IClientErrorActionResult clientError) => new ObjectResult(new OwnError("E" + clientError.StatusCode)) { StatusCode = clientError.StatusCode };
    }
}

public sealed record Part(string PartName, int UnitCount);

public sealed record OwnError(string Error);

public readonly record struct PartId(int Value);

[ApiController, NonController, Route("ids")]
public sealed class IdsController : ControllerBase
{
    [HttpGet("{id}"), TisiliaOperation("ids.get")] public string Get([FromRoute] PartId id, PartId after) => $"{id.Value} {after.Value}";
}

[NonController, Route("lines"), ApiExplorerSettings(IgnoreApi = false)]
public sealed class LinesController : ControllerBase
{
    [HttpGet("none"), Produces("text/x-lines"), TisiliaOperation("lines.none")] public Part? None() => null;

    [HttpGet("missing"), TisiliaOperation("lines.missing"), ProducesResponseType<Part>(200), ProducesResponseType<Part>(404), ProducesResponseType(typeof(void), 404)]
    public ActionResult<Part> Missing([FromQuery] bool named) => named ? NotFound(new Part("none", 0)) : NotFound();
}

[ApiController, NonController, Route("parts")]
public sealed class PartsController : ControllerBase
{
    [HttpPost, TisiliaOperation("parts.add"), ProducesResponseType<Part>(200)] public ActionResult<Part> Add(Part part) => part;

    [HttpGet("none"), TisiliaOperation("parts.none")] public Part? None() => null;

    [HttpGet, TisiliaOperation("parts.get"), ProducesResponseType<Part>(200), ProducesResponseType(404)] public ActionResult<Part> Get() => NotFound();
}

public sealed record DateRange(DateOnly From, int Count);

[ApiController, NonController, Route("dates")]
public sealed class DatesController : ControllerBase
{
    [HttpGet("value"), TisiliaOperation("dates.value")] public string Value(DateOnly from) => from.ToString("O", CultureInfo.InvariantCulture);

    [HttpGet("model"), TisiliaOperation("dates.model")] public string Model([FromQuery] DateRange range) => range.From.ToString("O", CultureInfo.InvariantCulture);

    [HttpGet("item"), TisiliaOperation("dates.item")] public string Item([FromQuery] List<DateOnly> days) => days[0].ToString("O", CultureInfo.InvariantCulture);

    [HttpGet("other"), TisiliaOperation("dates.other")] public string Other(int count) => count.ToString(CultureInfo.InvariantCulture);
}

[ApiController, NonController, Route("date")]
public sealed class DateController : ControllerBase
{
    [HttpGet, TisiliaOperation("date.value")] public string Value(DateOnly from) => from.ToString("O", CultureInfo.InvariantCulture);
}

[ApiController, NonController, Route("values")]
public sealed class ValuesController : ControllerBase
{
    [HttpGet("query"), TisiliaOperation("values.query")] public int Query(int pageSize = 10) => pageSize;

    [HttpGet("header"), TisiliaOperation("values.header")] public string Header([FromHeader(Name = "X-Name")] string name) => name;

    [HttpGet("none"), TisiliaOperation("values.none")] public int None() => 0;
}

[ApiController, NonController, Route("errors"), ProducesErrorResponseType(typeof(OwnError))]
public sealed class ErrorsController : ControllerBase
{
    [HttpGet, TisiliaOperation("errors.get"), ProducesResponseType<Part>(200), ProducesResponseType(404)] public ActionResult<Part> Get() => NotFound();

    [HttpGet("declared"), TisiliaOperation("errors.declared"), ProducesResponseType<Part>(200), ProducesResponseType<OwnError>(404)] public ActionResult<Part> Declared() => NotFound();

    [HttpGet("void"), TisiliaOperation("errors.void"), ProducesResponseType<Part>(200), ProducesResponseType(typeof(void), 404)] public ActionResult<Part> Void() => NotFound();
}
