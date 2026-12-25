using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Validation;
using Tisilia.AspNetCore;

namespace Tisilia.ValidationFixture;

public static class ValidatedEndpoints
{
    /// <summary>The validation of minimal APIs. The call is in this project, whose endpoints ASP.NET Core's generator then reads.</summary>
    public static void AddFixtureValidation(this IServiceCollection services) => services.AddValidation();

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost("/body", (CheckedLine line) => TypedResults.Ok(line.Count)).WithTisiliaOperation("body");
        app.MapPost("/items", (List<CheckedLine> lines) => TypedResults.Ok(lines.Count)).WithTisiliaOperation("items");
        app.MapPost("/nested", (CheckedOrder order) => TypedResults.Ok(order.Lines.Count)).WithTisiliaOperation("nested");
        app.MapPost("/derived", (CheckedVehicle vehicle) => TypedResults.Ok(vehicle is CheckedBoat)).WithTisiliaOperation("derived");
        app.MapPost("/object", (CheckedByItself value) => TypedResults.Ok(value.Count)).WithTisiliaOperation("object");
        app.MapGet("/query", ([Range(1, 5)] int count) => TypedResults.Ok(count)).WithTisiliaOperation("query");
        app.MapGet("/as-parameters", ([AsParameters] CheckedLine line) => TypedResults.Ok(line.Count)).WithTisiliaOperation("asParameters");
        app.MapPost("/form", ([FromForm] CheckedLine line) => TypedResults.Ok(line.Count)).DisableAntiforgery().WithTisiliaOperation("form");
        app.MapPost("/nullable", (NeedsNullableName value) => TypedResults.Ok(value.Name)).WithTisiliaOperation("nullable");
        app.MapPost("/empty", (NeedsName value) => TypedResults.Ok(value.Name)).WithTisiliaOperation("empty");
        app.MapPost("/nullable-line", (NeedsNullableLine value) => TypedResults.Ok(value.Line)).WithTisiliaOperation("nullableLine");
        app.MapPost("/nullable-count", (NeedsNullableCount value) => TypedResults.Ok(value.Count)).WithTisiliaOperation("nullableCount");
        app.MapPost("/values", (Dictionary<string, CheckedLine> lines) => TypedResults.Ok(lines.Count)).WithTisiliaOperation("values");
        app.MapPost("/unbreakable", (Unbreakable value) => TypedResults.Ok(value.Count)).WithTisiliaOperation("unbreakable");
        app.MapPost("/left-out", (NeedsLine value) => TypedResults.Ok(value.Line.Count)).WithTisiliaOperation("leftOut");
        app.MapPost("/left-out-argument", ([AsParameters] BodyArgument value) => TypedResults.Ok(value.Body.Line.Count)).WithTisiliaOperation("leftOutArgument");
        app.MapPost("/defaulted", (NeedsLineOrDefault value) => TypedResults.Ok(value.Line.Count)).WithTisiliaOperation("defaulted");
        app.MapPost("/argument", ([AsParameters] NamedArgument value) => TypedResults.Ok(value.Body.Count)).WithTisiliaOperation("argument");
        app.MapPost("/plain", (UncheckedLine line) => TypedResults.Ok(line.Count)).WithTisiliaOperation("plain");
        app.MapPost("/disabled", (CheckedLine line) => TypedResults.Ok(line.Count)).DisableValidation().WithTisiliaOperation("disabled");
        app.MapPost("/skipped", ([SkipValidation] CheckedLine line) => TypedResults.Ok(line.Count)).WithTisiliaOperation("skipped");
        app.MapPost("/skipped-member", (SkippedMember value) => TypedResults.Ok(value.Line)).WithTisiliaOperation("skippedMember");
        app.MapPost("/skipped-parameter", (SkippedParameter value) => TypedResults.Ok(value.Line)).WithTisiliaOperation("skippedParameter");
        app.MapPost("/derived-record", (DerivedFromChecked value) => TypedResults.Ok(value.Count)).WithTisiliaOperation("derivedRecord");
        app.MapPost("/skipped-type", (SkippedLine line) => TypedResults.Ok(line.Count)).WithTisiliaOperation("skippedType");
        app.MapPost("/skipped-type-member", (SkippedOrder order) => TypedResults.Ok(order.Line.Count)).WithTisiliaOperation("skippedTypeMember");
        app.MapPost("/skipped-type-items", (List<SkippedLine> lines) => TypedResults.Ok(lines.Count)).WithTisiliaOperation("skippedTypeItems");
        app.MapPost("/unread", (HiddenRule value) => TypedResults.Ok(value.Name)).WithTisiliaOperation("unread");
        app.MapGet("/service", (CheckedService service) => TypedResults.Ok(service.Count)).WithTisiliaOperation("service");
        app.MapPost("/declared", (CheckedLine line) => TypedResults.Ok(line.Count)).ProducesValidationProblem().WithTisiliaOperation("declared");
        app.MapGroup("/group").ProducesValidationProblem().MapPost("/", (CheckedLine line) => TypedResults.Ok(line.Count)).WithTisiliaOperation("group");
    }
}

public sealed record BodyArgument([FromBody] NeedsLine Body);

/// <summary>A query value that the request always has.</summary>
public sealed record NamedArgument([FromQuery, Required(AllowEmptyStrings = true)] string Name, [FromBody] UncheckedLine Body);

[ApiController, Route("validated")]
public sealed class ValidatedController : ControllerBase
{
    [HttpPost("body"), TisiliaOperation("body")]
    public ActionResult<int> Body(CheckedLine line) => line.Count;

    [HttpPost("values"), TisiliaOperation("values")]
    public ActionResult<int> Values(Dictionary<string, CheckedLine> lines) => lines.Count;

    [HttpPost("derived"), TisiliaOperation("derived")]
    public ActionResult<bool> Derived(CheckedVehicle vehicle) => vehicle is CheckedBoat;

    [HttpPost("object"), TisiliaOperation("object")]
    public ActionResult<int> ByItself(CheckedByItself value) => value.Count;

    [HttpGet("query"), TisiliaOperation("query")]
    public ActionResult<int> InQuery([Range(1, 5)] int count) => count;

    [HttpGet("model"), TisiliaOperation("model")]
    public ActionResult<int> Model([FromQuery] CheckedLine line) => line.Count;

    [HttpPost("declared"), TisiliaOperation("declared"), ProducesResponseType<ValidationProblemDetails>(400)]
    public ActionResult<int> Declared(CheckedLine line) => line.Count;

    [HttpPost("base"), TisiliaOperation("base"), ProducesResponseType<ProblemDetails>(400)]
    public ActionResult<int> Base(CheckedLine line) => line.Count;

    [HttpPost("plain"), TisiliaOperation("plain")]
    public ActionResult<int> Plain(NeededOrder order) => order.Line.Count;

    [HttpPost("left-out"), TisiliaOperation("leftOut")]
    public ActionResult<int> LeftOut(UncheckedOrder order) => order.Line.Count;

    [HttpPost("left-out-items"), TisiliaOperation("leftOutItems")]
    public ActionResult<int> LeftOutItems(List<UncheckedOrder> orders) => orders.Count;

    [HttpPost("defaulted"), TisiliaOperation("defaulted")]
    public ActionResult<int> Defaulted(DefaultedOrder order) => order.Line.Count;

    [HttpPost("defaulted-parameter"), TisiliaOperation("defaultedParameter")]
    public ActionResult<int> DefaultedParameter(DefaultedName value) => value.Count;

    [HttpPost("never"), TisiliaOperation("never")]
    public ActionResult<int> Never(NeverChecked value) => value.Line.Count;

    [HttpPost("never-of-record"), TisiliaOperation("neverOfRecord")]
    public ActionResult<int> NeverOfRecord(SkippedParameter value) => value.Line.Count;

    [HttpPost("derived-record"), TisiliaOperation("derivedRecord")]
    public ActionResult<int> DerivedRecord(DerivedFromChecked value) => value.Count;

    [HttpPost("never-parameter"), TisiliaOperation("neverParameter")]
    public ActionResult<int> NeverParameter([ValidateNever] CheckedLine line) => line.Count;

    [HttpPost("never-type"), TisiliaOperation("neverType")]
    public ActionResult<int> NeverType(NeverCheckedLine line) => line.Count;

    [HttpPost("never-members"), TisiliaOperation("neverMembers")]
    public ActionResult<int> NeverMembers(NeverCheckedMembers value) => value.Count;

    [HttpGet("service"), TisiliaOperation("service")]
    public ActionResult<int> Service(CheckedService service) => service.Count;
}

/// <summary>Bodies that XmlSerializer reads.</summary>
[ApiController, Route("xml"), Consumes("application/xml")]
public sealed class XmlController : ControllerBase
{
    [HttpPost("left-out"), TisiliaOperation("xmlLeftOut")]
    public ActionResult<int> LeftOut(XmlOrder order) => order.Lines.Count;

    [HttpPost("defaulted"), TisiliaOperation("xmlDefaulted")]
    public ActionResult<int> Defaulted(XmlLines value) => value.Lines.Count;
}

[ApiController, Route("paged")]
public sealed class PagedController : ControllerBase
{
    [BindProperty(SupportsGet = true), Range(1, 5)]
    public int? Page { get; set; }

    [HttpGet, TisiliaOperation("property")]
    public ActionResult<int> Get() => Page ?? 0;
}
