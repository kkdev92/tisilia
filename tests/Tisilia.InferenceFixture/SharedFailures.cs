using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Tisilia.AspNetCore;

namespace Tisilia.InferenceFixture;

/// <summary>
/// Endpoints of a group that declares the failures they share. The other responses are in the source, or in the type a handler
/// returns.
/// </summary>
public static class SharedFailureEndpoints
{
    public static readonly IReadOnlyList<string> Unreadable = ["helper", "content", "file", "union"];

    public static void Map(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/shared").ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        group.MapGet("/todos/{id}", (int id) => id > 0 ? Results.Ok(new InferredTodo(id, "read")) : Results.Problem(statusCode: StatusCodes.Status404NotFound))
            .WithTisiliaOperation("shared.todo");
        // a 404 without a body beside the declared one, and a 400 that the group does not declare
        group.MapGet("/found/{id}", (int id) => id switch
        {
            > 0 => Results.Ok(new InferredTodo(id, "found")),
            0 => Results.NotFound(),
            -1 => Results.Problem(statusCode: StatusCodes.Status404NotFound),
            _ => Results.BadRequest(new InferredSummary(id)),
        }).WithTisiliaOperation("shared.found");
        group.MapPost("/void", () => { }).WithTisiliaOperation("shared.void");
        group.MapPost("/task", async () => await Task.Yield()).WithTisiliaOperation("shared.task");
        group.MapPost("/value-task", () => ValueTask.CompletedTask).WithTisiliaOperation("shared.value-task");
    }

    /// <summary>Handlers that succeed with a response neither the source nor the type names, mapped one at a time.</summary>
    public static void MapUnreadable(IEndpointRouteBuilder app, string name)
    {
        var group = app.MapGroup("/shared").ProducesProblem(StatusCodes.Status500InternalServerError);
        switch (name)
        {
            case "helper":
                group.MapGet("/unreadable", () => Helper()).WithTisiliaOperation("shared.unreadable");
                break;
            case "content":
                group.MapGet("/unreadable", () => TypedResults.Content("<p>hello</p>", "text/html")).WithTisiliaOperation("shared.unreadable");
                break;
            case "file":
                group.MapGet("/unreadable", () => TypedResults.File(new byte[] { 1 }, "application/pdf")).WithTisiliaOperation("shared.unreadable");
                break;
            case "union":
                group.MapGet("/unreadable/{id}", Results<FileContentHttpResult, NotFound> (int id) => id > 0 ? TypedResults.File(new byte[] { 1 }, "application/pdf") : TypedResults.NotFound())
                    .WithTisiliaOperation("shared.unreadable");
                break;
        }
    }

    private static IResult Helper() => Results.Ok(1);
}

/// <summary>Endpoints that declare their success, whose source shows more, or shows the body that a declaration leaves out.</summary>
public static class DeclaredSuccessEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/success/missing/{id}", (int id) => id > 0 ? Results.Ok(new InferredTodo(id, "read")) : id == 0 ? Results.NotFound() : Results.BadRequest(new InferredSummary(id)))
            .Produces<InferredTodo>().WithTisiliaOperation("success.missing");
        app.MapGet("/success/problem/{id}", (int id) => id > 0 ? Results.Ok(new InferredTodo(id, "read")) : Results.NotFound())
            .Produces<InferredTodo>().ProducesProblem(StatusCodes.Status404NotFound).WithTisiliaOperation("success.problem");
        app.MapGet("/success/bare/{id}", (int id) => id > 0 ? Results.Ok(new InferredTodo(id, "read")) : Results.NotFound())
            .Produces(StatusCodes.Status200OK).Produces(StatusCodes.Status404NotFound).WithTisiliaOperation("success.bare");
        app.MapPost("/success/empty", () => Results.Ok()).Produces(StatusCodes.Status200OK).WithTisiliaOperation("success.empty");
    }
}

/// <summary>A controller that declares a failure its actions share.</summary>
[ApiController]
[NonController]
[Route("shared-mvc")]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
public sealed class SharedFailuresController : ControllerBase
{
    [HttpGet("todos/{id}")]
    [TisiliaOperation("mvc.shared.todo")]
    public IActionResult Get(int id) => id > 0 ? Ok(new InferredTodo(id, "read")) : NotFound();

    [HttpGet("values/{id}")]
    [TisiliaOperation("mvc.shared.value")]
    public ActionResult<InferredTodo> Value(int id) => id > 0 ? new InferredTodo(id, "value") : NotFound();

    [HttpPost("void")]
    [TisiliaOperation("mvc.shared.void")]
    public void Nothing()
    {
    }

    [HttpPost("task")]
    [TisiliaOperation("mvc.shared.task")]
    public async Task Later() => await Task.Yield();
}

/// <summary>Actions that return ActionResult&lt;T&gt; without response metadata: T is one of the responses they write.</summary>
[ApiController]
[NonController]
[Route("typed-mvc")]
public sealed class TypedActionController : ControllerBase
{
    [HttpGet("todos/{id}")]
    [TisiliaOperation("mvc.typed.todo")]
    public ActionResult<InferredTodo> Get(int id)
    {
        if (id == 0)
        {
            return NotFound();
        }

        if (id < 0)
        {
            return BadRequest(new InferredSummary(id));
        }

        return new InferredTodo(id, "typed");
    }

    [HttpPost("todos")]
    [TisiliaOperation("mvc.typed.create")]
    public async Task<ActionResult<InferredTodo>> Create(InferredTodo todo)
    {
        await Task.Yield();
        return CreatedAtAction(nameof(Get), new { id = todo.Id }, todo);
    }

    [HttpGet("coalesced/{id}")]
    [TisiliaOperation("mvc.typed.coalesced")]
    public ActionResult<InferredTodo> Coalesced(int id) => Find(id) ?? (ActionResult<InferredTodo>)NotFound();

    // an interface has no conversion to ActionResult<T>, so a list goes through Ok
    [HttpGet("list")]
    [TisiliaOperation("mvc.typed.list")]
    public ActionResult<IEnumerable<InferredTodo>> List() => Ok(new[] { new InferredTodo(1, "listed") });

    [HttpGet("objects/{id}")]
    [TisiliaOperation("mvc.typed.object")]
    public ActionResult<object> Opaque(int id) => id > 0 ? Ok(new InferredTodo(id, "object")) : NotFound();

    [HttpGet("texts/{id}")]
    [TisiliaOperation("mvc.typed.text")]
    public ActionResult<InferredTodo> Text(int id) => id > 0 ? new InferredTodo(id, "text") : NotFound("no todo " + id);

    private static InferredTodo? Find(int id) => id > 0 ? new InferredTodo(id, "coalesced") : null;
}

/// <summary>Actions with a path whose response the source does not fix, next to others that it does.</summary>
[ApiController]
[NonController]
[Route("partly-mvc")]
public sealed class PartlyReadController : ControllerBase
{
    [HttpGet("forbidden/{id}")]
    [TisiliaOperation("mvc.partly.forbidden")]
    public ActionResult<InferredTodo> Forbidden(int id) => id switch
    {
        0 => NotFound(),
        < 0 => Forbid(),
        _ => new InferredTodo(id, "guarded"),
    };

    [HttpGet("others/{id}")]
    [TisiliaOperation("mvc.partly.other")]
    public ActionResult<InferredTodo> Other(int id) => id > 0 ? Ok(new InferredSummary(id)) : Conflict();
}

/// <summary>Actions whose result writes itself, past MVC's output formatters, and one whose value MVC writes.</summary>
[ApiController]
[NonController]
[Route("self-written")]
public sealed class SelfWrittenController : ControllerBase
{
    [HttpGet("results/{id}")]
    [TisiliaOperation("mvc.self.result")]
    public IResult Get(int id) => id > 0 ? Results.Ok(new InferredTodo(id, "result")) : Results.NotFound();

    [HttpGet("unions/{id}")]
    [TisiliaOperation("mvc.self.union")]
    public Results<Ok<InferredTodo>, NotFound> Union(int id) => id > 0 ? TypedResults.Ok(new InferredTodo(id, "union")) : TypedResults.NotFound();

    [HttpGet("values/{id}")]
    [TisiliaOperation("mvc.self.value")]
    public ActionResult<InferredTodo> Value(int id) => id > 0 ? new InferredTodo(id, "value") : NotFound();
}

public sealed class InferredDraft
{
    [Required]
    public string Name { get; set; } = "";
}

/// <summary>An action that answers a 400 of its own, beside the one of [ApiController] for a body that breaks a rule.</summary>
[ApiController]
[NonController]
[Route("own-failure")]
public sealed class OwnFailureController : ControllerBase
{
    [HttpPost]
    [TisiliaOperation("mvc.own-failure")]
    [ProducesResponseType<InferredTodo>(StatusCodes.Status200OK)]
    [ProducesResponseType<InferredSummary>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    public IActionResult Post(InferredDraft draft) => draft.Name == "taken" ? BadRequest(new InferredSummary(1)) : Ok(new InferredTodo(1, draft.Name));
}

/// <summary>An action that declares a response for every status code it does not name.</summary>
[ApiController]
[NonController]
[Route("default-response")]
public sealed class DefaultResponseController : ControllerBase
{
    [HttpGet]
    [TisiliaOperation("mvc.default")]
    [ProducesDefaultResponseType(typeof(ProblemDetails))]
    public ActionResult<InferredTodo> Get() => new InferredTodo(1, "default");
}
