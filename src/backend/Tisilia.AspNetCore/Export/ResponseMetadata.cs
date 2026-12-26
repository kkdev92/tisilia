using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Formatters;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Validation;

namespace Tisilia.AspNetCore.Export;

public sealed partial class TisiliaContractExporter
{
    private static bool IsFileMarker(Type? type) => type == typeof(FileContentResult) || type == typeof(FileStreamResult)
        || type == typeof(Microsoft.AspNetCore.Http.HttpResults.FileContentHttpResult) || type == typeof(Microsoft.AspNetCore.Http.HttpResults.FileStreamHttpResult);

    /// <summary>ProblemDetails and the two types ASP.NET Core derives from it, each of which adds only the errors member.</summary>
    private static bool IsFrameworkProblem(Type? type) => type == typeof(ProblemDetails) || type == typeof(Microsoft.AspNetCore.Http.HttpValidationProblemDetails) || type == typeof(ValidationProblemDetails);

    private static bool HasBody(ApiResponseType response) => response.Type is not null && response.Type != typeof(void);

    private static bool IsSuccess(ApiResponseType response) => response.StatusCode is 0 or (>= 200 and < 300);

    private static string BodyName(ApiResponseType response) => HasBody(response) ? FriendlyName(response.Type!) : "no body";

    /// <summary>
    /// The responses ApiExplorer describes, one per status code and type: it lists every type declared for a status code side by side
    /// (ApiResponseTypeProvider.ResponseKey and EndpointMetadataApiDescriptionProvider, aspnetcore v11.0.0). The file markers of a
    /// status code are one binary body, whose cases SV28 compares with the others by media type.
    /// </summary>
    private static List<ApiResponseType> DescribedResponses(ApiDescription description)
    {
        var responses = description.SupportedResponseTypes.Where(r => !r.IsDefaultResponse).ToList();
        var explicitResponses = new List<ApiResponseType>();
        foreach (var metadata in description.ActionDescriptor.EndpointMetadata)
        {
            if (metadata is IProducesResponseTypeMetadata produces)
            {
                explicitResponses.Add(ResponseOf(produces.StatusCode, produces.Type, produces.ContentTypes));
            }
            else if (metadata is ProducesResponseTypeAttribute attribute)
            {
                var media = new MediaTypeCollection();
                ((IApiResponseMetadataProvider)attribute).SetContentTypes(media);
                explicitResponses.Add(ResponseOf(attribute.StatusCode, attribute.Type, media));
            }
        }
        foreach (var status in explicitResponses.Where(r => IsFileMarker(r.Type)).Select(r => r.StatusCode).ToHashSet())
        {
            // ApiExplorer gives a declaration without media types application/json (CreateDefaultApiResponseFormat), which a file is
            // not, and lets a declaration of a higher scope replace the others of its status code. A status code with a file marker is
            // read from the declarations themselves, each with the media types it names, so SV28 can refuse the ones that conflict.
            responses.RemoveAll(r => r.StatusCode == status);
            responses.AddRange(explicitResponses.Where(r => r.StatusCode == status));
        }

        return DistinctResponses(responses);
    }

    private static List<ApiResponseType> DistinctResponses(IEnumerable<ApiResponseType> responses) =>
        responses.DistinctBy(r => (r.StatusCode, Type: IsFileMarker(r.Type) ? "binary" : HasBody(r) ? r.Type!.AssemblyQualifiedName : null,
            Media: string.Join("|", r.ApiResponseFormats.Select(f => HttpRules.ParseMediaType(f.MediaType)?.Essence ?? f.MediaType.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)))).ToList();

    private static ApiResponseType ResponseOf(int status, Type? type, IEnumerable<string> media, string? description = null)
    {
        var response = new ApiResponseType { StatusCode = status, Type = type ?? typeof(void), Description = description };
        foreach (var value in media.Distinct(StringComparer.OrdinalIgnoreCase)) { response.ApiResponseFormats.Add(new ApiResponseFormat { MediaType = value }); }
        return response;
    }

    /// <summary>
    /// The declarations of responses on the handler, its controller, its group, its application and an API convention, as opposed to
    /// the response that ApiExplorer takes from the handler's return type. [Produces] without a type names media types only.
    /// </summary>
    private static IEnumerable<(int Status, Type? Type, bool IsDefault)> ResponseDeclarations(ApiDescription description)
    {
        var action = description.ActionDescriptor as ControllerActionDescriptor;
        IEnumerable<object> declarations = action is null ? description.ActionDescriptor.EndpointMetadata : [.. description.ActionDescriptor.EndpointMetadata, .. action.FilterDescriptors.Select(f => f.Filter)];
        if (action is not null && action.Properties.TryGetValue(typeof(ApiConventionResult), out var convention))
        {
            declarations = declarations.Concat(((ApiConventionResult)convention!).ResponseMetadataProviders);
        }

        foreach (var declaration in declarations)
        {
            if (declaration is IApiResponseMetadataProvider provider)
            {
                if (provider.Type is not null)
                {
                    yield return (provider.StatusCode, provider.Type, provider is IApiDefaultResponseMetadataProvider);
                }
            }
            else if (declaration is IProducesResponseTypeMetadata produces)
            {
                yield return (produces.StatusCode, produces.Type, false);
            }
        }
    }

    /// <summary>
    /// The media types the contract has for a response, by which the client tells it from the others of its status code; none without
    /// a body. <paramref name="mvc"/>: MVC's output formatters write it.
    /// </summary>
    private static List<string> CaseMedia(ApiResponseType response, bool mvc)
    {
        if (!HasBody(response))
        {
            return [];
        }

        if (typeof(ProblemDetails).IsAssignableFrom(response.Type))
        {
            return ["application/problem+json"];
        }

        var media = response.ApiResponseFormats.Select(f => HttpRules.ParseMediaType(f.MediaType)?.Essence).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var json = media.Find(HttpRules.JsonMediaEssences.Contains);
        var text = media.Find(m => m.StartsWith("text/", StringComparison.Ordinal) && !HttpRules.JsonMediaEssences.Contains(m) && !(mvc && HttpRules.IsXmlMediaType(m)));
        if (response.Type == typeof(string) && (mvc ? media.Count == 0 || text is not null : json is null && text is not null))
        {
            return [text ?? "text/plain"];
        }

        return json is not null ? [json] : media.Count == 0 ? ["application/json"] : media;
    }

    /// <summary>
    /// Whether the client can tell two responses of one status code apart: by their media types, or by the empty body of the one that
    /// has none, when the other is JSON or XML, which are never empty.
    /// </summary>
    private static bool ToldApart(ApiResponseType first, ApiResponseType second, bool mvc)
    {
        var (one, other) = (CaseMedia(first, mvc), CaseMedia(second, mvc));
        return one.Count == 0 || other.Count == 0
            ? one.Count != other.Count && one.Concat(other).All(m => HttpRules.JsonMediaEssences.Contains(m) || HttpRules.IsXmlMediaType(m))
            : !one.Intersect(other, StringComparer.Ordinal).Any();
    }

    /// <summary>Two of the responses that the client could not tell apart; the framework's problem details types are one case.</summary>
    private static (ApiResponseType First, ApiResponseType Second)? Ambiguous(IReadOnlyList<ApiResponseType> responses, bool mvc)
    {
        for (var i = 0; i < responses.Count; i++)
        {
            for (var j = i + 1; j < responses.Count; j++)
            {
                if (!(IsFrameworkProblem(responses[i].Type) && IsFrameworkProblem(responses[j].Type)) && !ToldApart(responses[i], responses[j], mvc))
                {
                    return (responses[i], responses[j]);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The responses as the cases of the client. The framework's problem details types of one status code are one case, read as the
    /// least derived of them, and so are the responses of a status code or a method that has no body. Any other two that the client
    /// could not tell apart are refused here.
    /// </summary>
    private static void OneCaseEach(List<ApiResponseType> responses, bool mvc, bool head, DiagnosticBag bag, string path, string operationId)
    {
        foreach (var status in responses.GroupBy(r => r.StatusCode).Where(g => g.Count() > 1 && !g.Any(r => IsFileMarker(r.Type))).ToList())
        {
            var first = status.First();
            if (head || HttpRules.IsBodylessStatus(status.Key))
            {
                responses.RemoveAll(r => r.StatusCode == status.Key && !ReferenceEquals(r, first));
                continue;
            }

            var problems = status.Where(r => IsFrameworkProblem(r.Type)).ToList();
            var declared = problems.Select(r => r.Type).Distinct().ToList();
            if (declared.Count > 1)
            {
                // A route group's ProducesProblem(400) next to an endpoint's ProducesValidationProblem(), or
                // Results<ValidationProblem, BadRequest<ProblemDetails>>: the server writes either body with the same media type, and
                // what the more derived type adds (errors) is a member the [JsonExtensionData] of ProblemDetails reads. The case is the
                // declared type the others derive from. A type an application derives from them stays refused: its converter or a
                // member it hides can change the JSON the base type describes.
                var common = declared.First(candidate => declared.All(candidate!.IsAssignableFrom));
                responses[responses.IndexOf(problems[0])] = ResponseOf(status.Key, common, problems.SelectMany(r => r.ApiResponseFormats).Select(f => f.MediaType),
                    problems.Select(r => r.Description).FirstOrDefault(text => !string.IsNullOrEmpty(text)));
                responses.RemoveAll(problems.Contains);
            }

            var cases = responses.Where(r => r.StatusCode == status.Key).ToList();
            if (Ambiguous(cases, mvc) is null)
            {
                continue;
            }

            bag.Error(TisiliaCodes.AmbiguousResponseCase, "SV28", path + "/responses",
                $"operation '{operationId}': status {status.Key} is declared with more than one response type ({string.Join(", ", cases.Select(BodyName))}); the client selects a response case by status code and media type, so it could not tell them apart", [operationId],
                "declare one type for the status code: answer the other body with another status code, or declare a type that describes both");
            responses.RemoveAll(r => r.StatusCode == status.Key && !ReferenceEquals(r, cases[0]));
        }
    }
}
