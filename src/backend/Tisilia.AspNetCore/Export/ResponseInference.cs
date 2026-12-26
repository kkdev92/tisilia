using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tisilia.AspNetCore.Export;

/// <summary>
/// The responses Tisilia's source generator read from an operation's handler, which the exporter uses for an endpoint that declares
/// no success, and whether the value that a lambda returns may be null. The generator compiles them into the handler's assembly as
/// <c>Tisilia.Generated.TisiliaResponseInference</c>.
/// </summary>
/// <remarks>
/// Each inferred response is the response type ApiExplorer would list had the endpoint declared it the typed way. A minimal API
/// path names the TypedResults type it creates, and the metadata comes from that type's own PopulateMetadata, as for a handler
/// that returns it; the results that publish none (StatusCode, Problem, Text, Json, Empty) carry the status code,
/// body and media type aspnetcore v11.0.0 writes. An MVC path is what [ProducesResponseType(typeof(T), status)] declares, with the
/// media types ApiExplorer gives it (ApiResponseTypeProvider.CalculateResponseFormatForType: the [Produces] content types, else each
/// output formatter's).
/// </remarks>
internal static class ResponseInference
{
    private const string ClassName = "Tisilia.Generated.TisiliaResponseInference";
    private const int Format = 3;
    private static readonly ConditionalWeakTable<Assembly, Registry> Registries = [];
    private static readonly MethodInfo PopulateMethod = typeof(ResponseInference).GetMethod(nameof(Populate), BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>
    /// The responses the source shows, or why it does not show all of them: an ActionResult&lt;T&gt; action has both when one of its
    /// paths cannot be read. <paramref name="NotGenerated"/> is the handler's assembly when no generator ran for it.
    /// </summary>
    internal sealed record Outcome(List<ApiResponseType>? Responses, string? Failure, string? NotGenerated = null);

    /// <summary>A ControllerBase helper that writes a value, which MVC writes with the value's own type; a null status code is one the source does not fix.</summary>
    internal sealed record HelperWrite(int? Status, string Helper);

    /// <summary>
    /// The ControllerBase helpers an MVC action passes values to, as its source shows them, whatever it declares; null when the
    /// source was not read (no generator ran for the handler's assembly, or it declares the operation for another handler).
    /// </summary>
    public static IReadOnlyList<HelperWrite>? HelperWrites(string operationId, System.Reflection.MethodInfo? handler)
    {
        if (handler is null || Registries.GetValue(handler.Module.Assembly, Registry.Load) is not { Failure: null } registry)
        {
            return null;
        }

        var matching = registry.Operations.Where(o => o.Id == operationId && o.Handler.Kind is "method" or "lambda" && o.Handler.Matches(handler)).ToList();
        return matching.Count == 0 ? null : matching.SelectMany(o => o.Writes).Distinct().ToList();
    }

    /// <summary>
    /// Which references in the return type of a lambda may be null, a digit for each with the values of NullableAttribute
    /// (<see cref="AnnotatedType.Returned"/>): 1 for one that is never null, 2 for one that may be, 0 in code without annotations. Null when
    /// the source was not read, or the assembly has the annotations.
    /// </summary>
    public static string? ReturnedNulls(string operationId, System.Reflection.MethodInfo? handler)
    {
        // a method or a local function that the source declares the operation for beside a lambda has its own in the assembly
        if (handler is null || !AnnotatedType.IsLambda(handler) || Registries.GetValue(handler.Module.Assembly, Registry.Load) is not { Failure: null } registry)
        {
            return null;
        }

        var found = registry.Operations
            .Where(o => o.Id == operationId && o.Handler.Nulls is not null && o.Handler.Matches(handler) && (o.Handler.Returns is not null || !Nameable(handler.ReturnType)))
            .Select(o => o.Handler.Nulls!).Distinct(StringComparer.Ordinal).ToList();
        return found switch
        {
            // empty where the assembly has them
            [] or [""] => null,
            [var only] => only,
            // lambdas that the source declares the operation for, of which one runs: each reference may be null
            _ => "0",
        };
    }

    /// <summary>
    /// Whether the generated code can name a type (HandlerReader.Nameable): no anonymous or file-local type, and none that only the type
    /// around it sees.
    /// </summary>
    private static bool Nameable(Type type)
    {
        for (var t = type; t is not null; t = t.DeclaringType)
        {
            if (t.Name.StartsWith('<') || t.IsNestedPrivate || t.IsNestedFamily || t.IsNestedFamANDAssem)
            {
                return false;
            }
        }

        return type.HasElementType ? Nameable(type.GetElementType()!) : type.GetGenericArguments().All(Nameable);
    }

    public static Outcome Read(string operationId, System.Reflection.MethodInfo? handler, ApiDescription description, IServiceProvider services)
    {
        if (handler is null)
        {
            return new(null, "the endpoint names no handler method");
        }

        var assembly = handler.Module.Assembly;
        var registry = Registries.GetValue(assembly, Registry.Load);
        if (registry.Failure is { } unavailable)
        {
            return new(null, unavailable, registry.NotGenerated ? assembly.GetName().Name : null);
        }

        // without the lambdas that return a value themselves, of which only the nulls are recorded
        var declared = registry.Operations.Where(o => o.Id == operationId && o.Handler.Nulls is null).ToList();
        var known = declared.Where(o => o.Handler.Kind is "method" or "lambda").ToList();
        var matching = known.Where(o => o.Handler.Matches(handler)).ToList();
        if (matching.Count == 0)
        {
            return new(null, declared.Count == 0
                ? $"the source of {assembly.GetName().Name} has no WithTisiliaOperation(\"{operationId}\") on a Map call and no [TisiliaOperation(\"{operationId}\")] with a constant id"
                : known.Count == 0
                    ? $"{declared[0].Failure} ({declared[0].At})"
                    : $"the source declares '{operationId}' at {known[0].At} for another handler");
        }

        if (matching.Select(o => o.Content).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            return new(null, $"the source declares '{operationId}' at {string.Join(" and ", matching.Select(o => o.At))} with handlers that return different responses");
        }

        var entry = matching[0];
        var failure = entry.Failure is null ? null : $"{entry.Failure} ({entry.FailureAt})";
        if (failure is not null && entry.Flavor != "mvc-typed")
        {
            return new(null, failure);
        }

        // an IResult writes itself, from a minimal API and from an MVC action alike (HttpActionResult, aspnetcore v11.0.0)
        var outcome = entry.Flavor == "minimal" ? Minimal(entry, handler)
            : description.ActionDescriptor is ControllerActionDescriptor action ? Mvc(entry, handler, action, services)
            : new(null, "the handler returns IActionResult, which a minimal API writes as a JSON object");
        return outcome with { Failure = outcome.Failure ?? failure };
    }

    private static Outcome Minimal(Entry entry, System.Reflection.MethodInfo handler)
    {
        var responses = new List<ApiResponseType>();
        foreach (var inferred in entry.Responses)
        {
            if (inferred.Kind == "result")
            {
                // what the TypedResults type declares about itself, as RequestDelegateFactory reads it for a handler that returns it
                var builder = new RouteEndpointBuilder(null, RoutePatternFactory.Parse("/"), 0);
                if (!typeof(IEndpointMetadataProvider).IsAssignableFrom(inferred.Result))
                {
                    return new(null, $"{inferred.Result} publishes no endpoint metadata");
                }

                PopulateMethod.MakeGenericMethod(inferred.Result!).Invoke(null, [handler, builder]);
                var metadata = builder.Metadata.OfType<IProducesResponseTypeMetadata>().ToList();
                if (metadata.Count == 0)
                {
                    return new(null, $"{inferred.Result} publishes no response metadata");
                }

                foreach (var produced in metadata)
                {
                    var type = produced.Type ?? typeof(void);
                    var response = new ApiResponseType { StatusCode = produced.StatusCode, Type = type };
                    if (type != typeof(void))
                    {
                        // EndpointMetadataApiDescriptionProvider: the declared content types, else text/plain for a string and application/json
                        foreach (var media in produced.ContentTypes.DefaultIfEmpty(type == typeof(string) ? "text/plain" : "application/json"))
                        {
                            response.ApiResponseFormats.Add(new ApiResponseFormat { MediaType = media });
                        }
                    }

                    responses.Add(response);
                }
            }
            else if (inferred.Kind == "none")
            {
                responses.Add(new ApiResponseType { StatusCode = inferred.Status!.Value, Type = typeof(void) });
            }
            else if (inferred is { Body: { } body, Media: { } media })
            {
                var response = new ApiResponseType { StatusCode = inferred.Status!.Value, Type = body };
                response.ApiResponseFormats.Add(new ApiResponseFormat { MediaType = media });
                responses.Add(response);
            }
            else
            {
                return new(null, $"the source records a {inferred.Kind} response without its body or media type");
            }
        }

        return new(responses, null);
    }

    private static Outcome Mvc(Entry entry, System.Reflection.MethodInfo handler, ControllerActionDescriptor action, IServiceProvider services)
    {
        // ControllerBase's helpers are virtual: the controller that runs the action must not replace one the action calls
        var controller = action.ControllerTypeInfo.AsType();
        foreach (var helper in entry.Helpers)
        {
            var method = helper.Parameters.Any(p => p is null) ? null : controller.GetMethod(helper.Name, BindingFlags.Public | BindingFlags.Instance, helper.Parameters!);
            if (method?.DeclaringType != typeof(ControllerBase))
            {
                return new(null, $"{controller.Name} overrides ControllerBase.{helper.Name}, which the action calls");
            }
        }

        if (entry.Responses.Any(r => r.Kind is "problem" or "validation")
            && services.GetService<Microsoft.AspNetCore.Mvc.Infrastructure.ProblemDetailsFactory>()?.GetType().FullName != "Microsoft.AspNetCore.Mvc.Infrastructure.DefaultProblemDetailsFactory")
        {
            return new(null, "Problem() and ValidationProblem() take their status code from the application's own ProblemDetailsFactory");
        }

        var responses = new List<ApiResponseType>();
        foreach (var inferred in entry.Responses)
        {
            var type = inferred.Kind switch
            {
                "none" => typeof(void),
                "problem" => typeof(ProblemDetails),
                "validation" => typeof(ValidationProblemDetails),
                "text" => typeof(string),
                // the value of an ActionResult<T> action, or one it passes to Ok(value)
                "returned" => TisiliaContractExporter.UnwrapAwaitable(handler.ReturnType).GetGenericArguments()[0],
                _ => inferred.Body,
            };
            if (type is null || (inferred.Kind == "text" && inferred.Media is null))
            {
                return new(null, $"the source records a {inferred.Kind} response without its body or media type");
            }

            if (inferred.Kind == "text")
            {
                // ContentResult writes its own content type, past the formatters
                var response = new ApiResponseType { StatusCode = inferred.Status!.Value, Type = type };
                response.ApiResponseFormats.Add(new ApiResponseFormat { MediaType = inferred.Media! });
                responses.Add(response);
            }
            else
            {
                responses.Add(Formatted(inferred.Status!.Value, type, action, services));
            }
        }

        return new(responses, null);
    }

    /// <summary>
    /// A response an MVC action writes through the output formatters, with the media types ApiExplorer gives it: those of [Produces] on
    /// the action or its controller, in filter order, each narrowing what the previous allowed, else each formatter's.
    /// </summary>
    public static ApiResponseType Formatted(int status, Type type, ControllerActionDescriptor action, IServiceProvider services)
    {
        var response = new ApiResponseType { StatusCode = status, Type = type };
        if (type == typeof(void))
        {
            return response;
        }

        var formatters = services.GetService<IOptions<MvcOptions>>()?.Value.OutputFormatters.OfType<IApiResponseTypeMetadataProvider>().ToList() ?? [];
        var declared = new MediaTypeCollection();
        foreach (var provider in action.FilterDescriptors.Select(f => f.Filter).OfType<IApiResponseMetadataProvider>().Where(p => p is not ProducesResponseTypeAttribute))
        {
            provider.SetContentTypes(declared);
        }

        foreach (var contentType in declared.Count == 0 ? [null] : declared.Cast<string?>())
        {
            var supported = false;
            foreach (var formatter in formatters)
            {
                if (formatter.GetSupportedContentTypes(contentType!, type) is not { } media)
                {
                    continue;
                }

                supported = true;
                foreach (var m in media)
                {
                    response.ApiResponseFormats.Add(new ApiResponseFormat { Formatter = (IOutputFormatter)formatter, MediaType = m });
                }
            }

            if (!supported && contentType is not null)
            {
                response.ApiResponseFormats.Add(new ApiResponseFormat { MediaType = contentType });
            }
        }

        return response;
    }

    private static void Populate<T>(System.Reflection.MethodInfo method, EndpointBuilder builder) where T : IEndpointMetadataProvider =>
        T.PopulateMetadata(method, builder);

    private sealed record Registry(IReadOnlyList<Entry> Operations, string? Failure, bool NotGenerated = false)
    {
        public static Registry Load(Assembly assembly)
        {
            var name = assembly.GetName().Name;
            if (assembly.GetType(ClassName, throwOnError: false) is not { } type)
            {
                return new([], $"Tisilia's source generator did not run for {name}: the project that defines the handler reads the responses only when it references Kkdev92.Tisilia.AspNetCore itself", NotGenerated: true);
            }

            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
            if (type.GetField("Format", flags)?.GetRawConstantValue() is not Format)
            {
                return new([], $"{name} was compiled by another version of Tisilia's source generator; rebuild it with this one");
            }

            try
            {
                var types = (Type[])type.GetField("Types", flags)!.GetValue(null)!;
                var json = (string)type.GetField("Operations", flags)!.GetRawConstantValue()!;
                using var document = JsonDocument.Parse(json);
                return new(document.RootElement.EnumerateArray().Select(o => Entry.Parse(o, types)).ToList(), null);
            }
            catch (Exception e) when (e is TargetInvocationException or TypeLoadException or JsonException or InvalidCastException or KeyNotFoundException or IndexOutOfRangeException)
            {
                return new([], $"the responses {name} records cannot be read ({e.GetType().Name}: {e.Message})");
            }
        }
    }

    private sealed record Entry(string Id, string At, string Flavor, HandlerRef Handler, string? Failure, string? FailureAt, IReadOnlyList<Inferred> Responses, IReadOnlyList<Helper> Helpers, IReadOnlyList<HelperWrite> Writes, string Content)
    {
        public static Entry Parse(JsonElement o, Type[] types)
        {
            Type? TypeAt(JsonElement e) => e.ValueKind == JsonValueKind.Number ? types[e.GetInt32()] : null;
            string? Text(JsonElement e, string name) => e.GetProperty(name).GetString();
            var handler = o.GetProperty("handler");
            return new Entry(
                Text(o, "id")!,
                Text(o, "at")!,
                Text(o, "flavor")!,
                new HandlerRef(
                    Text(handler, "kind")!,
                    TypeAt(handler.GetProperty("type")),
                    Text(handler, "name"),
                    handler.GetProperty("parameters").EnumerateArray().Select(p => (Text(p, "name")!, TypeAt(p.GetProperty("type")))).ToList(),
                    TypeAt(handler.GetProperty("returns")),
                    Text(handler, "nulls")),
                Text(o, "failure"),
                Text(o, "failureAt"),
                o.GetProperty("responses").EnumerateArray().Select(r => new Inferred(
                    Text(r, "kind")!,
                    r.TryGetProperty("status", out var status) ? status.GetInt32() : null,
                    TypeAt(r.GetProperty("result")),
                    TypeAt(r.GetProperty("body")),
                    Text(r, "media"))).ToList(),
                o.GetProperty("helpers").EnumerateArray().Select(h => new Helper(Text(h, "name")!, h.GetProperty("parameters").EnumerateArray().Select(TypeAt).ToArray())).ToList(),
                o.GetProperty("writes").EnumerateArray().Select(w => new HelperWrite(w.GetProperty("status").ValueKind == JsonValueKind.Number ? w.GetProperty("status").GetInt32() : null, Text(w, "helper")!)).ToList(),
                o.GetProperty("flavor").GetRawText() + o.GetProperty("failure").GetRawText() + o.GetProperty("responses").GetRawText());
        }
    }

    /// <summary>
    /// The handler the source declares the operation on. A method is found by its declaring type and name; a lambda or local
    /// function compiles to a method of the type it is written in or of a closure type nested in it. Both by their parameters'
    /// names and types and their return type.
    /// </summary>
    private sealed record HandlerRef(string Kind, Type? Type, string? Name, IReadOnlyList<(string Name, Type? Type)> Parameters, Type? Returns, string? Nulls)
    {
        public bool Matches(System.Reflection.MethodInfo handler)
        {
            if (Kind == "method" ? handler.DeclaringType != Type || handler.Name != Name : Type is null || !NestedIn(handler.DeclaringType, Type))
            {
                return false;
            }

            var parameters = handler.GetParameters();
            return parameters.Length == Parameters.Count
                && parameters.Zip(Parameters).All(p => p.First.Name == p.Second.Name && (p.Second.Type is null || p.First.ParameterType == p.Second.Type))
                && (Returns is null || handler.ReturnType == Returns);
        }

        private static bool NestedIn(Type? type, Type outer)
        {
            for (var t = type; t is not null; t = t.DeclaringType)
            {
                if (t == outer)
                {
                    return true;
                }
            }

            return false;
        }
    }

    private sealed record Inferred(string Kind, int? Status, Type? Result, Type? Body, string? Media);

    private sealed record Helper(string Name, Type?[] Parameters);
}
