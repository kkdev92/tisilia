#nullable disable
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Tisilia.AspNetCore;

namespace Tisilia.InferenceFixture;

/// <summary>Handlers in code without nullable annotations, where the compiler does not analyze what may be null.</summary>
public static class UnannotatedEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/unannotated/lambda/{id}", (int id) => Find(id)).WithTisiliaOperation("unannotated.lambda");
        app.MapGet("/unannotated/typed/{id}", InferredTodo (int id) => Find(id)).WithTisiliaOperation("unannotated.typed");
        app.MapGet("/unannotated/method/{id}", Find).WithTisiliaOperation("unannotated.method");
        app.MapGet("/unannotated/text/{id}", (int id) => Find(id)?.Title).WithTisiliaOperation("unannotated.text");
        app.MapGet("/unannotated/number/{id}", (int id) => id).WithTisiliaOperation("unannotated.number");
    }

    private static InferredTodo Find(int id) => id == 1 ? new InferredTodo(1, "write") : null;
}
