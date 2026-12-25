using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Tisilia.AspNetCore;

namespace Tisilia.InferenceFixture;

/// <summary>Lambdas that return a value without naming its type, each with the twin that names the type the compiler infers.</summary>
public static class NullEndpoints
{
    public static readonly IReadOnlyList<string> Names = ["found", "either", "async", "task", "present", "checked", "tags", "holder", "typed", "either-list", "number", "private", "events"];

    private static readonly Dictionary<int, InferredTodo> Todos = new() { [1] = new(1, "write") };
    private static readonly Dictionary<int, Row> Rows = new() { [1] = new("a") };

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/inferred/found/{id}", (int id) => Todos.GetValueOrDefault(id)).WithTisiliaOperation("inferred.found");
        app.MapGet("/declared/found/{id}", InferredTodo? (int id) => Todos.GetValueOrDefault(id)).WithTisiliaOperation("declared.found");

        // one of two return statements
        app.MapGet("/inferred/either/{id}", (int id) =>
        {
            if (id == 1)
            {
                return Todos[1];
            }

            return null;
        }).WithTisiliaOperation("inferred.either");
        app.MapGet("/declared/either/{id}", InferredTodo? (int id) => id == 1 ? Todos[1] : null).WithTisiliaOperation("declared.either");

        app.MapGet("/inferred/async/{id}", async (int id) => { await Task.Yield(); return Todos.GetValueOrDefault(id); }).WithTisiliaOperation("inferred.async");
        app.MapGet("/declared/async/{id}", async Task<InferredTodo?> (int id) => { await Task.Yield(); return Todos.GetValueOrDefault(id); }).WithTisiliaOperation("declared.async");
        app.MapGet("/inferred/task/{id}", (int id) => FindAsync(id)).WithTisiliaOperation("inferred.task");
        app.MapGet("/declared/task/{id}", Task<InferredTodo?> (int id) => FindAsync(id)).WithTisiliaOperation("declared.task");

        // never null: the value itself, and one that the lambda has checked
        app.MapGet("/inferred/present", () => new InferredTodo(1, "write")).WithTisiliaOperation("inferred.present");
        app.MapGet("/declared/present", InferredTodo () => new InferredTodo(1, "write")).WithTisiliaOperation("declared.present");
        app.MapGet("/inferred/checked/{id}", (int id) => Todos.GetValueOrDefault(id) ?? throw new InvalidOperationException("no todo")).WithTisiliaOperation("inferred.checked");
        app.MapGet("/declared/checked/{id}", InferredTodo (int id) => Todos.GetValueOrDefault(id) ?? throw new InvalidOperationException("no todo")).WithTisiliaOperation("declared.checked");

        // inside the value: a collection, a type argument beside one that is not null, a typed result, one of two results
        app.MapGet("/inferred/tags", () => new List<string?> { "a", null }).WithTisiliaOperation("inferred.tags");
        app.MapGet("/declared/tags", List<string?> () => ["a", null]).WithTisiliaOperation("declared.tags");
        app.MapGet("/inferred/holder", () => new Holder<List<string>, List<string?>>(["a"], [null])).WithTisiliaOperation("inferred.holder");
        app.MapGet("/declared/holder", Holder<List<string>, List<string?>> () => new(["a"], [null])).WithTisiliaOperation("declared.holder");
        app.MapGet("/inferred/typed", () => TypedResults.Ok(new Dictionary<string, string?> { ["a"] = null })).WithTisiliaOperation("inferred.typed");
        app.MapGet("/declared/typed", Ok<Dictionary<string, string?>> () => TypedResults.Ok(new Dictionary<string, string?> { ["a"] = null })).WithTisiliaOperation("declared.typed");
        app.MapGet("/inferred/either-list/{all}", (bool all) => all ? new List<string?> { null } : null).WithTisiliaOperation("inferred.either-list");
        app.MapGet("/declared/either-list/{all}", List<string?>? (bool all) => all ? [null] : null).WithTisiliaOperation("declared.either-list");

        // a value type says it in the type itself
        app.MapGet("/inferred/number/{id}", (int id) => id == 1 ? id : (int?)null).WithTisiliaOperation("inferred.number");
        app.MapGet("/declared/number/{id}", int? (int id) => id == 1 ? id : null).WithTisiliaOperation("declared.number");

        // a type that generated code cannot name
        app.MapGet("/inferred/private/{id}", (int id) => Rows.GetValueOrDefault(id)).WithTisiliaOperation("inferred.private");
        app.MapGet("/declared/private/{id}", Row? (int id) => Rows.GetValueOrDefault(id)).WithTisiliaOperation("declared.private");

        app.MapGet("/inferred/tag-events", () => TypedResults.ServerSentEvents(Events())).WithTisiliaOperation("inferred.events");
        app.MapGet("/declared/tag-events", ServerSentEventsResult<List<string?>> () => TypedResults.ServerSentEvents(Events())).WithTisiliaOperation("declared.events");

        // an anonymous type, which no return type can name
        app.MapGet("/inferred/anonymous", () => new { Names = new List<string> { "a" }, Notes = new List<string?> { null } }).WithTisiliaOperation("inferred.anonymous");
    }

    /// <summary>Two lambdas that the source declares one operation for, of which one runs.</summary>
    public static void MapEither(IEndpointRouteBuilder app, bool missing)
    {
        if (!missing)
        {
            app.MapGet("/either/{id}", (int id) => Todos[id]).WithTisiliaOperation("either");
        }
        else
        {
            app.MapGet("/either/{id}", (int id) => Todos.GetValueOrDefault(id)).WithTisiliaOperation("either");
        }
    }

    /// <summary>Handlers that the source declares one operation for, of which one runs: the type each returns tells them apart.</summary>
    public static void MapOneOfTypes(IEndpointRouteBuilder app, string handler)
    {
        switch (handler)
        {
            case "anonymous":
                app.MapGet("/one-of", () => new { Titles = new List<string> { "a" } }).WithTisiliaOperation("one-of");
                break;
            case "result":
                app.MapGet("/one-of", () => Results.Ok(new InferredTodo(1, "write"))).WithTisiliaOperation("one-of");
                break;
            case "list":
                app.MapGet("/one-of", () => new List<InferredTodo>()).WithTisiliaOperation("one-of");
                break;
            case "named task":
                app.MapGet("/one-of", async Task<InferredTodo?> () => { await Task.Yield(); return null; }).WithTisiliaOperation("one-of");
                break;
            case "named":
                app.MapGet("/one-of", InferredTodo () => new InferredTodo(1, "write")).WithTisiliaOperation("one-of");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(handler), handler, null);
        }
    }

    /// <summary>Handlers of one type that the source declares an operation for: a lambda that never returns null, and one whose type says that it may.</summary>
    public static void MapEitherLambda(IEndpointRouteBuilder app, bool named)
    {
        if (named)
        {
            app.MapGet("/either-lambda", InferredTodo? () => null).WithTisiliaOperation("either-lambda");
        }
        else
        {
            app.MapGet("/either-lambda", () => new InferredTodo(1, "write")).WithTisiliaOperation("either-lambda");
        }
    }

    /// <summary>The same lambda beside a method and a local function, which may return null.</summary>
    public static void MapLambdaOrMethod(IEndpointRouteBuilder app, string handler)
    {
        switch (handler)
        {
            case "lambda":
                app.MapGet("/lambda-or-method", () => new InferredTodo(1, "write")).WithTisiliaOperation("lambda-or-method");
                break;
            case "method":
                app.MapGet("/lambda-or-method", Missing).WithTisiliaOperation("lambda-or-method");
                break;
            case "local function":
                app.MapGet("/lambda-or-method", None).WithTisiliaOperation("lambda-or-method");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(handler), handler, null);
        }

        static InferredTodo? None() => null;
    }

    private static InferredTodo? Missing() => null;

    private static Task<InferredTodo?> FindAsync(int id) => Task.FromResult(Todos.GetValueOrDefault(id));

    private static async IAsyncEnumerable<List<string?>> Events()
    {
        await Task.Yield();
        yield return ["a", null];
    }

    public sealed record Holder<TFirst, TSecond>(TFirst First, TSecond Second);

    private sealed record Row(string Name);
}
