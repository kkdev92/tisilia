using System.Reflection;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Tisilia.Generator.Diagnostics;

namespace Tisilia.AspNetCore.Export;

/// <summary>An endpoint with an operation id, with ApiExplorer's description of it.</summary>
internal sealed record SelectedOperation(TisiliaOperationAttribute Declaration, RouteEndpoint Endpoint, ApiDescription Description);

/// <summary>
/// The endpoints with an operation id. An operation is one endpoint with one HTTP method, which ApiExplorer describes once. Any other is
/// reported with the reason and with what to change in the application.
/// </summary>
internal static class SelectedEndpoints
{
    /// <summary>
    /// The operations in the order of their descriptions, of <paramref name="selection"/> or of every id.
    /// <paramref name="incomplete"/> is true when ApiExplorer does not describe one.
    /// </summary>
    public static IReadOnlyList<SelectedOperation> Read(IReadOnlyList<RouteEndpoint> endpoints, IReadOnlyList<ApiDescription> descriptions,
        IReadOnlySet<string>? selection, DiagnosticBag bag, out bool incomplete)
    {
        incomplete = false;
        var described = descriptions.ToLookup(KeyOf);
        var operations = new Dictionary<ApiDescription, SelectedOperation>(ReferenceEqualityComparer.Instance);
        var selected = endpoints.Select(e => (Endpoint: e, Declaration: e.Metadata.GetMetadata<TisiliaOperationAttribute>()))
            .Where(e => e.Declaration is not null && selection?.Contains(e.Declaration.OperationId) != false);
        foreach (var same in selected.GroupBy(e => e.Declaration!.OperationId, StringComparer.Ordinal))
        {
            var id = same.Key;
            var (endpoint, declaration) = same.First();
            var methods = Methods(endpoint);
            var found = described[KeyOf(endpoint)].ToArray();
            if (same.All(e => !described.Contains(KeyOf(e.Endpoint))))
            {
                incomplete = true;
                var (reason, fix) = WhyUndescribed(endpoint);
                bag.Error(TisiliaCodes.ConfigInvalid, "SV01", "/operations", $"operation '{id}' ({Display(endpoint)}): {reason}", [id], fix);
            }
            else if (same.Count() > 1)
            {
                bag.Error(TisiliaCodes.DuplicateId, "SV02", "/operations", $"operation id '{id}' is registered on {same.Count()} endpoints: {string.Join(", ", same.Select(e => Display(e.Endpoint)))}", [id],
                    "give each endpoint an operation id of its own; an action has one id for all its routes and in every controller that inherits it, so write an action for each");
            }
            else if (methods.Count == 0)
            {
                bag.Error(TisiliaCodes.ConfigInvalid, "SV01", "/operations", $"operation '{id}' ({Display(endpoint)}): the action has no HTTP method, and so answers every one", [id],
                    "give the action one of [HttpGet], [HttpPost], [HttpPut], [HttpPatch] and [HttpDelete]");
            }
            else if (methods.Count > 1)
            {
                bag.Error(TisiliaCodes.DuplicateId, "SV02", "/operations", $"operation '{id}' ({Display(endpoint)}) has {methods.Count} HTTP methods, and an operation has one", [id],
                    "map an endpoint (in MVC, write an action) for each method, and give an operation id to those that the client calls");
            }
            else if (found.Length > 1)
            {
                bag.Error(TisiliaCodes.DuplicateId, "SV02", "/operations", $"operation '{id}' ({Display(endpoint)}) has {found.Length} descriptions in ApiExplorer", [id],
                    "a service of the application (IApiDescriptionProvider) describes the endpoint more than once, such as for each version of the API; map an endpoint for each, with an operation id of its own");
            }
            else
            {
                operations.Add(found[0], new SelectedOperation(declaration!, endpoint, found[0]));
            }
        }

        // ApiExplorer describes an action also when the application maps no endpoint to it
        var mapped = endpoints.Select(KeyOf).ToHashSet();
        foreach (var unmapped in descriptions.Where(d => !mapped.Contains(KeyOf(d))).DistinctBy(KeyOf))
        {
            if (DeclarationOf(unmapped) is { OperationId: var id } && selection?.Contains(id) != false)
            {
                bag.Error(TisiliaCodes.ConfigInvalid, "SV01", "/operations", $"operation '{id}' ({unmapped.HttpMethod} /{unmapped.RelativePath}): the application maps no endpoint to the action", [id],
                    "call app.MapControllers(), or remove the operation id");
            }
        }

        return [.. descriptions.Where(operations.ContainsKey).Select(d => operations[d])];
    }

    /// <summary>The HTTP methods and the route of an endpoint, as in <c>GET /orders/{id}</c>.</summary>
    public static string Display(RouteEndpoint endpoint) => string.Join(", ", Methods(endpoint)) is { Length: > 0 } methods ? methods + " " + Route(endpoint) : Route(endpoint);

    /// <summary>The route of an endpoint with a leading slash, which an attribute route is written without.</summary>
    public static string Route(RouteEndpoint endpoint) => "/" + endpoint.RoutePattern.RawText?.TrimStart('/');

    private static IReadOnlyList<string> Methods(RouteEndpoint endpoint) => endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [];

    /// <summary>
    /// What an endpoint and its description have in common: the action in MVC, and the operation id in a minimal API, whose description
    /// has the metadata of the endpoint. The last id counts, as for all metadata of an endpoint: a group's comes before the endpoint's own.
    /// </summary>
    private static (bool Mvc, string? Key) KeyOf(RouteEndpoint endpoint)
        => endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is { } action ? (true, action.Id) : (false, endpoint.Metadata.GetMetadata<TisiliaOperationAttribute>()?.OperationId);

    private static (bool Mvc, string? Key) KeyOf(ApiDescription description)
        => description.ActionDescriptor is ControllerActionDescriptor action ? (true, action.Id) : (false, DeclarationOf(description)?.OperationId);

    private static TisiliaOperationAttribute? DeclarationOf(ApiDescription description) => description.ActionDescriptor.EndpointMetadata?.OfType<TisiliaOperationAttribute>().LastOrDefault();

    /// <summary>
    /// Why ApiExplorer leaves an endpoint out, and what brings it in (EndpointMetadataApiDescriptionProvider, DefaultApiDescriptionProvider
    /// and ControllerActionDescriptorBuilder, aspnetcore v11.0.1).
    /// </summary>
    private static (string Reason, string Fix) WhyUndescribed(RouteEndpoint endpoint)
    {
        var action = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>();
        if (action is { AttributeRouteInfo: null })
        {
            return ("ApiExplorer does not describe an action that a conventional route leads to", "give the action a route of its own, such as [HttpGet(\"orders/{id}\")]");
        }

        if (action is not null)
        {
            return action.EndpointMetadata.OfType<IApiDescriptionVisibilityProvider>().Any(v => v.IgnoreApi)
                ? ("ApiExplorer does not describe the action, because of [ApiExplorerSettings(IgnoreApi = true)]", "remove that setting, or the operation id")
                : !IsApiController(action)
                    ? ("ApiExplorer does not describe the action, because its controller has no [ApiController]",
                        "add [ApiController] to the controller, or [ApiExplorerSettings(IgnoreApi = false)], which leaves its responses as they are")
                    : Unknown;
        }

        return Methods(endpoint).Count == 0
            ? ("ApiExplorer does not describe an endpoint without an HTTP method", "map it with MapGet, MapPost, MapPut, MapPatch or MapDelete")
            : endpoint.Metadata.GetMetadata<IExcludeFromDescriptionMetadata>() is { ExcludeFromDescription: true }
                ? ("ApiExplorer does not describe the endpoint, because of ExcludeFromDescription()", "remove that call, or the operation id")
                : endpoint.Metadata.GetMetadata<MethodInfo>() is null
                    ? ("ApiExplorer does not describe an endpoint whose handler is a RequestDelegate: it declares no parameters and no result",
                        "map a handler that declares them, such as (int id) => TypedResults.Ok(id)")
                    : Unknown;
    }

    private static readonly (string Reason, string Fix) Unknown = ("ApiExplorer has no description of the endpoint",
        "look for a service of the application (IApiDescriptionProvider, IApiDescriptionGroupCollectionProvider) or a convention that leaves it out");

    /// <summary>Whether MVC gives an action the behavior of [ApiController], which its controller or its assembly has (ApiBehaviorApplicationModelProvider, aspnetcore v11.0.1).</summary>
    public static bool IsApiController(ControllerActionDescriptor action)
        => action.EndpointMetadata.OfType<IApiBehaviorMetadata>().Any() || action.ControllerTypeInfo.Assembly.GetCustomAttributes().OfType<IApiBehaviorMetadata>().Any();
}
