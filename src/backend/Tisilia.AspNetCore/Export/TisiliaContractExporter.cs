using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tisilia.Contract;
using Tisilia.Generator.Building;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Validation;

namespace Tisilia.AspNetCore.Export;

public sealed record ExportResult(DiagnosticBag Diagnostics, string? Text, JsonObject? Root, int OperationCount, ContractIndex? Index = null, Conformance.RunnerAdapterTable? Adapters = null)
{
    /// <summary>Each converter in effect that the export found serializing a type without a binding, with that type (SV05).</summary>
    internal IReadOnlyList<(Type Converter, Type ClrType)> Unbound { get; init; } = [];

    /// <summary>Each paired registration the export bound a type with, with that type.</summary>
    internal IReadOnlyList<(Bindings.PairedCodecRegistration Registration, Type ClrType)> PairedBound { get; init; } = [];

    /// <summary>An operation was not read, because its endpoint and ApiExplorer's description of it could not be brought together.</summary>
    internal bool Incomplete { get; init; }

    /// <summary>One of the errors is a response that the metadata of its endpoint does not describe: declaring it is the fix.</summary>
    internal bool UndeclaredResponse { get; init; }

    /// <summary>One of the operations lacks a response that its calls can get (<see cref="ValidationAnswer"/>). Only doctor asks for this.</summary>
    internal bool UndeclaredValidation { get; init; }
}

/// <summary>
/// Builds the <c>tisilia.contract</c> from resolved ASP.NET Core metadata (ApiExplorer descriptions for both MVC and
/// minimal APIs) and the effective System.Text.Json options. Only explicitly registered
/// operations are exported; anything that cannot be described exactly is a diagnostic, never a guess.
/// </summary>
public sealed partial class TisiliaContractExporter(IServiceProvider services, IOptions<TisiliaOptions> options)
{
    private readonly object _gate = new();
    private ExportResult? _cached;

    public ExportResult Export()
    {
        lock (_gate)
        {
            return options.Value.ContractGroup is { } group ? ExportGroup(group) : _cached ??= ExportCore();
        }
    }

    /// <summary>Recomputes (tests and watch mode).</summary>
    public ExportResult ExportFresh()
    {
        lock (_gate)
        {
            _cached = null;
            _groups.Clear();
            return Export();
        }
    }

    private ExportResult ExportCore(IReadOnlySet<string>? selection = null, string? group = null, bool readModuleFiles = true, bool diagnose = false)
    {
        var bag = new DiagnosticBag();
        var opts = options.Value;
        var apiId = opts.ApiId;
        if (group is not null && !opts.ContractGroups.TryGetValue(group, out apiId))
        {
            bag.Error(TisiliaCodes.ConfigInvalid, "SV01", "/apiId", $"unknown contract group '{group}'", [], "register the group in TisiliaOptions.ContractGroups");
            return new ExportResult(bag, null, null, 0);
        }
        var builder = new ContractBuilder(apiId);
        if (opts.DateTimes.ServerTimeZone is { } serverTimeZone)
        {
            builder.BindServerTimeZone(ServerTimeZoneTable.Of(serverTimeZone).ToBinding());
        }

        // doctor analyzes one operation at a time: what concerns the application is said once, by the whole export
        var whole = selection is null;
        var provider = services.GetRequiredService<IApiDescriptionGroupCollectionProvider>();
        var minimalJson = services.GetService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()?.Value.SerializerOptions ?? new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };
        var mvcJson = services.GetService<IOptions<Microsoft.AspNetCore.Mvc.JsonOptions>>()?.Value.JsonSerializerOptions;
        var profiles = new Dictionary<JsonSerializerOptions, ProfileContext>(ReferenceEqualityComparer.Instance);
        var mappers = new Dictionary<string, ClrTypeMapper>(StringComparer.Ordinal);
        var adapters = new Conformance.RunnerAdapterTable();
        var files = new ModuleFiles(bag, readModuleFiles);
        var documentation = new ApiDocumentation();
        var names = new TypeNames(builder);
        var xml = new XmlTypeMapper(builder, opts, names);
        var problemDetails = services.GetService<Microsoft.AspNetCore.Http.IProblemDetailsService>() is not null;
        // [ApiController] maps status code results of 400 and above to ProblemDetails unless ApiBehaviorOptions.SuppressMapClientErrors
        var mapClientErrors = services.GetService<IOptions<ApiBehaviorOptions>>()?.Value.SuppressMapClientErrors != true;
        var mvcParts = new MvcParts(services, mvcJson ?? minimalJson);

        ProfileContext ProfileFor(JsonSerializerOptions source, string suffix)
        {
            if (profiles.TryGetValue(source, out var existing))
            {
                return existing;
            }

            var ctx = ProfileContext.Create(builder, builder.ApiId + ".profile." + suffix, source, opts.Resolvers, bag, files);
            profiles[source] = ctx;
            // models are named by CLR type and direction: options that describe types otherwise than the minimal API's (MVC with its own
            // naming policy, converters …) or an endpoint's own options get their own model scope, so neither profile's description
            // replaces the other's
            var ownScope = suffix.StartsWith("endpoint.", StringComparison.Ordinal) || !ReferenceEquals(source, minimalJson) && !ProfileContext.DescribeTypesAlike(source, minimalJson);
            mappers[ctx.Profile.Id] = new ClrTypeMapper(builder, ctx, opts, bag, adapters, ownScope ? ctx.Profile.Id : builder.ApiId) { Files = files, Names = names };
            return ctx;
        }

        (ProfileContext Profile, ClrTypeMapper Mapper) FormatterProfile(JsonSerializerOptions formatter)
        {
            var (source, suffix) = mvcParts.Json(formatter);
            var formatterProfile = ProfileFor(source, suffix);
            return (formatterProfile, mappers[formatterProfile.Profile.Id]);
        }

        List<ApiDescription> descriptions;
        try
        {
            descriptions = provider.ApiDescriptionGroups.Items.SelectMany(g => g.Items).ToList();
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or ArgumentException)
        {
            // ApiExplorer resolves System.Text.Json metadata of every endpoint (e.g. two members with one JSON name): the application itself
            // cannot serve such an endpoint, and the export reports it instead of failing with an unhandled exception
            bag.Error(TisiliaCodes.ConfigInvalid, "SV01", "/operations", $"ASP.NET Core could not describe the endpoints ({e.GetType().Name}: {e.Message})", [],
                "fix the type the message names; the application fails the same way when the endpoint is called");
            return new ExportResult(bag, null, null, 0);
        }
        var endpoints = services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToArray();
        if (opts.ContractGroups.Count > 0 && selection is null)
        {
            selection = SelectGroup(opts, group, descriptions, endpoints, bag);
            if (bag.HasErrors) { return new ExportResult(bag, null, null, 0); }
        }
        var operations = SelectedEndpoints.Read(endpoints, descriptions, selection, bag, out var incomplete);
        var undeclaredResponse = false;
        var undeclaredValidation = false;
        var notGenerated = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        var count = 0;
        foreach (var (metadata, endpoint, description) in operations)
        {
            var opId = metadata.OperationId;
            var opPath = "/operations/" + count;
            var isMvc = description.ActionDescriptor is ControllerActionDescriptor;
            var jsonOptions = isMvc ? (mvcJson ?? minimalJson) : minimalJson;
            ProfileContext Profile() => ProfileFor(jsonOptions, isMvc ? "mvc" : "minimal");
            ClrTypeMapper Mapper() => mappers[Profile().Profile.Id];
            // an IResult writes itself, from an MVC action as from a minimal API: HttpActionResult calls its ExecuteAsync, past the
            // output formatters and the client error mapping, with the minimal API JsonOptions (aspnetcore v11.0.0)
            var mvcWrites = isMvc && !(HandlerMethod(description) is { } action && typeof(IResult).IsAssignableFrom(UnwrapAwaitable(action.ReturnType)));
            var responseDeclaration = endpoint.Metadata.GetMetadata<TisiliaJsonOptionsMetadata>();
            if (isMvc && responseDeclaration is not null && services.GetService<Microsoft.AspNetCore.Mvc.Infrastructure.IActionResultExecutor<JsonResult>>()?.GetType().FullName != "Microsoft.AspNetCore.Mvc.Infrastructure.SystemTextJsonResultExecutor")
            {
                bag.Error(TisiliaCodes.PipelineOrResultClosure, "SV34", opPath, "declared MVC JsonResult options require the standard System.Text.Json result executor", [opId],
                    "leave JsonResult to System.Text.Json (AddNewtonsoftJson() registers an executor of its own), or return ActionResult<T>");
                continue;
            }
            ProfileContext ResponseProfile(int status) => responseDeclaration is null || status != responseDeclaration.StatusCode ? (mvcWrites == isMvc ? Profile() : EventProfile()) : ProfileFor(responseDeclaration.Options, "endpoint." + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(opId)))[..24]);
            ClrTypeMapper ResponseMapper(int status) => mappers[ResponseProfile(status).Profile.Id];
            // ServerSentEventsResult<T> serializes event data with the minimal API JsonOptions from DI, also when an MVC action
            // returns it, and whatever an endpoint declares for TypedResults.Json (aspnetcore v11.0.0)
            ProfileContext EventProfile() => ProfileFor(minimalJson, "minimal");
            ClrTypeMapper EventMapper() => mappers[EventProfile().Profile.Id];
            var conflicts = builder.ProfileConflicts.Count;
            var reader = new OperationReader(description, metadata, isMvc, mvcWrites, Profile, Mapper, ResponseProfile, ResponseMapper, EventProfile, EventMapper, opts.DateTimes, endpoint, services.GetRequiredService<ParameterPolicyFactory>(), services.GetService<Microsoft.AspNetCore.Mvc.ModelBinding.IModelMetadataProvider>(), opts.CustomBinding, builder, bag, opId, opPath, problemDetails, mapClientErrors, mvcParts, FormatterProfile, documentation, services, xml);
            var operation = reader.Read();
            undeclaredResponse |= reader.UndeclaredResponse;
            undeclaredValidation |= diagnose && operation is not null && ValidationAnswer.IsUndeclared(reader.ProblemMedia, reader.IsNullWhenLeftOut, description, endpoint, HandlerMethod(description), services);
            if (operation is not null && reader.NotGenerated is { } unread)
            {
                if (!notGenerated.TryGetValue(unread, out var unreadOperations)) { notGenerated.Add(unread, unreadOperations = []); }
                unreadOperations.Add(opId);
            }

            foreach (var conflict in builder.ProfileConflicts.Skip(conflicts))
            {
                var id = conflict.Id.StartsWith("type:", StringComparison.Ordinal) || conflict.Id.StartsWith("wire:", StringComparison.Ordinal) ? conflict.Id[5..] : conflict.Id;
                var described = builder.GetType(id)?.ClrIdentity ?? id;
                bag.Error(TisiliaCodes.ProfileResolution, "SV16", opPath, $"operation '{opId}': the JSON options of profiles '{conflict.FirstProfileId}' and '{conflict.SecondProfileId}' describe '{described}' differently under one model id ('{id}'), so one description would be wrong for the other's endpoints", [opId, id],
                    "give the minimal API and MVC JSON options the same converters with the same settings, or serve the type through one of them; options that differ in naming, number handling, ignore conditions, converter types or resolvers already get their own models");
            }
            if (operation is not null)
            {
                builder.AddOperation(operation);
                count++;
            }
        }

        mvcParts.Report(bag);
        foreach (var (assembly, unreadOperations) in notGenerated)
        {
            bag.Warning(TisiliaCodes.PipelineOrResultClosure, "SV34", "/operations", $"{assembly} has actions that return ActionResult<T> and declare no success, and Tisilia's source generator did not run for it: a response they write besides the T with 200, such as NotFound(), is in the contract only when it is declared, and the client reports any other as unexpected-response", unreadOperations,
                $"reference Kkdev92.Tisilia.AspNetCore in the project of {assembly} itself, which has the generator read the responses from the source, or declare every response of these actions, the success too, with [ProducesResponseType]");
        }

        if (count == 0 && !bag.HasErrors)
        {
            bag.Error(TisiliaCodes.ConfigInvalid, "SV01", "/operations", "no endpoint is registered with WithTisiliaOperation/[TisiliaOperation]; Tisilia only exports explicit operations", [],
                "name each endpoint of the contract: .WithTisiliaOperation(\"orders.get\") on a minimal API, [TisiliaOperation(\"orders.get\")] on an action");
        }

        if (whole)
        {
            ReportUnknownDateTimeMembers(opts.DateTimes, [minimalJson, .. mvcJson is null ? [] : new[] { mvcJson }, .. profiles.Keys], bag);
        }

        // documentation: what the endpoints, types and XML comments say, then the application's own entries over it
        foreach (var mapper in mappers.Values)
        {
            documentation.Types(mapper.Documented);
        }

        documentation.Types(xml.Documented);

        foreach (var (targetId, doc) in opts.Documentation)
        {
            // The combined export checks every override. A group, or an operation doctor analyzes, only includes targets it describes.
            if (selection is not null && !documentation.HasTarget(targetId)) { continue; }
            documentation.Override(targetId, doc.Summary, doc.Description);
        }

        foreach (var (targetId, summary, description) in documentation.Entries)
        {
            builder.AddDocumentation(targetId, summary, description);
        }

        foreach (var profile in profiles.Values)
        {
            profile.Finish();
        }

        IReadOnlyList<(Bindings.PairedCodecRegistration Registration, Type ClrType)> pairedBound = [.. mappers.Values.SelectMany(m => m.PairedBound).Distinct()];
        if (bag.HasErrors)
        {
            return new ExportResult(bag, null, null, count)
            {
                Unbound = [.. mappers.Values.SelectMany(m => m.Unbound).Distinct()],
                PairedBound = pairedBound,
                Incomplete = incomplete,
                UndeclaredResponse = undeclaredResponse,
                UndeclaredValidation = undeclaredValidation,
            };
        }

        names.Name();
        var root = builder.BuildJson();
        if (readModuleFiles)
        {
            ReportUnstableArtifacts(root, bag);
        }

        // The exporter validates its own output: a contract that fails semantic validation is never written (fail closed). For the hash
        // alone nothing is written: the same checks run on the tree, without computing again the hashes that BuildJson has just put there.
        var text = readModuleFiles ? root.ToJsonString(TisiliaJson.IndentedOptions) + "\n" : null;
        var loaded = text is not null ? ContractLoader.Load(text, bag) : ContractLoader.Load(root, bag);
        var index = loaded is null ? null : SemanticValidator.Validate(loaded, bag, verifyHashes: text is not null);

        return (bag.HasErrors ? new ExportResult(bag, null, null, count) : new ExportResult(bag, text, root, count, index, adapters)) with { PairedBound = pairedBound, UndeclaredValidation = undeclaredValidation };
    }

    /// <summary>A declared DateTime wire whose type has no member of that name applies to nothing, and its member keeps the default.</summary>
    private static void ReportUnknownDateTimeMembers(Bindings.DateTimeBindingCollection dateTimes, JsonSerializerOptions[] json, DiagnosticBag bag)
    {
        bool HasJsonName(Type type, string member)
        {
            try { return json.Any(o => o.GetTypeInfo(type).Properties.Any(p => p.Name == member)); }
            // the type has no JSON metadata: the export says why where the type is used
            catch (Exception e) when (e is InvalidOperationException or NotSupportedException or ArgumentException) { return true; }
        }

        foreach (var (type, member) in dateTimes.Members)
        {
            if (type.GetMember(member, System.Reflection.MemberTypes.Property | System.Reflection.MemberTypes.Field, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).Length == 0 && !HasJsonName(type, member))
            {
                bag.Warning(TisiliaCodes.ConfigInvalid, "SV01", "/types", $"TisiliaOptions.DateTimes declares the wire of '{FriendlyName(type)}.{member}', but the type has no member with that CLR or JSON name: the declaration applies to nothing", [],
                    $"name the member as the type does, with nameof({FriendlyName(type)}.…)");
            }
        }
    }

    /// <summary>
    /// Reads one operation from its endpoint: the parameters and the request body, the response cases, then the pipeline and the
    /// documentation. <see cref="Read"/> runs the steps in the order their diagnostics are reported in.
    /// </summary>
    private sealed class OperationReader(ApiDescription description, TisiliaOperationAttribute metadata, bool isMvc, bool mvcWrites, Func<ProfileContext> profile, Func<ClrTypeMapper> mapper, Func<int, ProfileContext> responseProfile, Func<int, ClrTypeMapper> responseMapper, Func<ProfileContext> eventProfile, Func<ClrTypeMapper> eventMapper, Bindings.DateTimeBindingCollection dateTimes, RouteEndpoint endpoint, ParameterPolicyFactory policyFactory, Microsoft.AspNetCore.Mvc.ModelBinding.IModelMetadataProvider? modelMetadata, Bindings.CustomBindingCollection customBinding, ContractBuilder builder, DiagnosticBag bag, string opId, string opPath, bool problemDetails, bool mapClientErrors, MvcParts mvc, Func<JsonSerializerOptions, (ProfileContext Profile, ClrTypeMapper Mapper)> formatterProfile, ApiDocumentation documentation, IServiceProvider services, XmlTypeMapper xml)
    {
        private readonly List<Parameter> _parameters = [];
        private readonly List<FormField> _formFields = [];
        private readonly List<FormField> _everyFile = [];
        private bool _formNeedsField;
        private RequestBody _requestBody = new NoRequestBody();
        private readonly List<Response> _responses = [];
        // what the documentation is read from, once the operation is known to be exported
        private readonly List<(string Id, ApiParameterDescription Description, Type ValueType)> _documentedParameters = [];
        private readonly List<(int Case, string? Description, bool ReturnedValue)> _documentedResponses = [];
        private System.Reflection.ParameterInfo? _bodyParameter;
        // the names of the parameters that a diagnostic refuses already
        private readonly HashSet<string> _refused = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>One of the errors is a response that the endpoint's metadata does not describe.</summary>
        public bool UndeclaredResponse { get; private set; }

        /// <summary>The media types of the 400 cases that read problem details with their errors.</summary>
        public HashSet<string> ProblemMedia { get; } = new(StringComparer.Ordinal);

        /// <summary>Whether the body can leave a member out, for which the server then holds null; null without a body that the contract describes.</summary>
        public Func<System.Reflection.PropertyInfo, bool>? IsNullWhenLeftOut { get; private set; }

        /// <summary>The assembly of an ActionResult&lt;T&gt; action whose other responses are unknown, because no source generator ran for it.</summary>
        public string? NotGenerated { get; private set; }

        /// <summary>The operation, or null once a diagnostic says why it is not exported.</summary>
        public Operation? Read()
        {
            if (!Enum.TryParse<HttpMethodKind>(description.HttpMethod, ignoreCase: false, out var method))
            {
                bag.Error(TisiliaCodes.ParameterRouteMismatch, "SV30", opPath + "/method", $"operation '{opId}': HTTP method '{description.HttpMethod}' is not supported", [opId],
                    "map the endpoint with " + string.Join(", ", Enum.GetNames<HttpMethodKind>()));
                return null;
            }

            var apiController = isMvc && description.ActionDescriptor is ControllerActionDescriptor action && SelectedEndpoints.IsApiController(action);
            ReadParameters(apiController);

            var endpointMetadata = description.ActionDescriptor.EndpointMetadata;
            var handler = HandlerMethod(description);
            ReadBindAsyncAndPipelineReads();
            if (ResolveResponseTypes(method, apiController, endpointMetadata, handler) is not { } resolved)
            {
                return null;
            }

            ReadFormBody();
            ReadResponses(method, endpointMetadata, resolved);
            NameCases();
            ApplyResponseHeaders();

            var authorize = endpointMetadata.OfType<IAuthorizeData>().Any();
            var anonymous = endpointMetadata.OfType<IAllowAnonymous>().Any();
            var pipeline = PipelineBindings(endpointMetadata, authorize, anonymous, apiController);
            Document(endpointMetadata, handler);

            if (endpointMetadata.OfType<TisiliaEventResumeAttribute>().Any() && !_responses.Any(r => r.Body is SseResponseBody))
            {
                bag.Error(TisiliaCodes.MediaTypeInvalid, "SV29", opPath + "/responses", $"operation '{opId}' declares that its server-sent events resume from Last-Event-ID, but it writes no server-sent events", [opId],
                    "remove TisiliaEventResume, or return TypedResults.ServerSentEvents(...) (SseItem<T> events with ids)");
            }

            var unread = endpoint.RoutePattern.Parameters.Where(part => !_parameters.Exists(p => p.Location == ParameterLocation.Path && p.Name.Equals(part.Name, StringComparison.OrdinalIgnoreCase))).ToList();
            foreach (var part in unread.Where(part => !_refused.Contains(part.Name)))
            {
                bag.Error(TisiliaCodes.ParameterRouteMismatch, "SV30", opPath + "/routePlan", $"operation '{opId}': no parameter reads the route value '{part.Name}', so the contract cannot say what a client sends for it", [opId],
                    $"take it as a parameter ([FromRoute] on an action), or, where a middleware or a service reads it, declare that on the endpoint, its group or MapControllers(): WithTisiliaRequestReads(reads => reads.Route<string>(\"{part.Name}\"))");
            }

            if (unread.Count > 0)
            {
                return null;
            }

            RoutePlan routePlan;
            try { routePlan = ResolvedRoutes.Build(endpoint.RoutePattern, _parameters, policyFactory); }
            catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
            {
                bag.Error(TisiliaCodes.ParameterRouteMismatch, "SV30", opPath + "/routePlan", $"operation '{opId}': {e.Message}", [opId],
                    "correct what the message names in the route of the endpoint");
                return null;
            }
            return new Operation
            {
                Id = opId,
                Method = method,
                Route = RoutePlans.Display(routePlan),
                RoutePlan = routePlan,
                Tags = metadata.Tags ?? [],
                Parameters = _parameters,
                RequestBody = _requestBody,
                Responses = _responses,
                PipelineBindingIds = pipeline,
                Security = new Security
                {
                    AuthPolicyId = authorize && !anonymous ? Builtins.AuthAuthenticated : Builtins.AuthAnonymous,
                    RequestExecution = RequestExecution.BrowserAllowed,
                    Redaction = new Redaction { Default = "mask", Rules = [] },
                    // headers a caller may pass through without a type, as declared on the endpoint or its group: read from the resolved
                    // endpoint, since MVC's ApiExplorer leaves out the conventions of the builder MapControllers returns. The client writes
                    // the ones that are parameters from its arguments
                    RequestHeaderAllowlist = [.. endpoint.Metadata.OfType<TisiliaRequestHeadersMetadata>().SelectMany(h => h.Names).Select(h => h.ToLowerInvariant()).Distinct(StringComparer.Ordinal)
                        .Where(h => !_parameters.Exists(p => p.Location == ParameterLocation.Header && p.Name.Equals(h, StringComparison.OrdinalIgnoreCase))).Order(StringComparer.Ordinal)],
                    CsrfPolicyId = endpoint.Metadata.GetMetadata<IAntiforgeryMetadata>()?.RequiresValidation == true ? Builtins.CsrfAntiforgery : Builtins.CsrfNone,
                },
            };
        }

        /// <summary>The parameters ApiExplorer describes: the body, the form fields, and the values of the route, the query string and the headers.</summary>
        private void ReadParameters(bool apiController)
        {
            var pIndex = 0;
            var mvcFormModels = new HashSet<Microsoft.AspNetCore.Mvc.Abstractions.ParameterDescriptor>();
            // a binder that a provider of the application supplies for a parameter reads it as one that [ModelBinder] names does; ApiExplorer
            // does not know it, and describes a model by its members
            var supplied = new HashSet<Microsoft.AspNetCore.Mvc.Abstractions.ParameterDescriptor>();
            if (isMvc && modelMetadata is not null)
            {
                foreach (var parameter in MvcParts.Parameters(description.ActionDescriptor))
                {
                    if (DeclaredBinder(MvcModels.Metadata(parameter, modelMetadata), parameter) is { } binder)
                    {
                        supplied.Add(parameter);
                        ReadThroughBinder(binder, parameter.BindingInfo?.BinderModelName ?? parameter.Name, opPath + "/parameters");
                    }
                }

                mvc.NoteBinders(description.ActionDescriptor, binder => customBinding.ForModelBinder(binder) is not null, opId);
            }

            var described = description.ParameterDescriptions.Where(p => p.ParameterDescriptor is not { } parameter || !supplied.Contains(parameter)).ToList();
            var models = isMvc && modelMetadata is not null ? new MvcModelParameters(described, modelMetadata, apiController) : null;
            foreach (var (model, names) in models?.Fallbacks ?? [])
            {
                bag.Warning(TisiliaCodes.ParameterRouteMismatch, "SV30", opPath + "/parameters", $"operation '{opId}': when a request has no value of the model '{model}', MVC reads the model without its prefix, and so takes {string.Join(", ", names.Select(n => $"'{n}'"))} of another parameter into it", [opId],
                    $"declare the prefix, which MVC then always reads the model under: [FromQuery(Name = \"{model}\")]");
            }

            foreach (var p in described)
            {
                var pPath = opPath + "/parameters/" + pIndex;
                if (isMvc && p.ModelMetadata is null && p.Source == BindingSource.Path)
                {
                    // a route value that no parameter or property takes: only what the application declares can say what its text is
                    continue;
                }

                // the route is matched before a model is bound, so a route value is needed even where the model does not take it
                var member = p.Source == BindingSource.Path ? null : models?.Find(p);
                if (member is { Bound: false } || (member?.Source == BindingSource.Path && endpoint.RoutePattern.GetParameter(member.Name) is null))
                {
                    continue; // MVC does not set this member from the request
                }

                var source = member?.Source ?? p.Source;
                var type = ParameterClrType(p, isMvc);
                if (source == BindingSource.Body)
                {
                    ReadBodyParameter(p, type, pPath);
                    continue;
                }

                if (isMvc)
                {
                    mvc.NoteValueProviders(source, opId);
                }

                if (source == BindingSource.Services || source == BindingSource.Special || source == BindingSource.FormFile || source == BindingSource.Form)
                {
                    if (source == BindingSource.FormFile || source == BindingSource.Form)
                    {
                        // MVC's ApiExplorer spreads a complex form model into one description per leaf property (DefaultApiDescriptionProvider,
                        // aspnetcore v11.0.0): the model is described once, from the first of them
                        var spread = isMvc && p.ModelMetadata?.MetadataKind == Microsoft.AspNetCore.Mvc.ModelBinding.Metadata.ModelMetadataKind.Property && p.ParameterDescriptor is not null;
                        if (!spread || mvcFormModels.Add(p.ParameterDescriptor!))
                        {
                            _formNeedsField |= AddFormFields(p, isMvc, apiController, endpoint.Metadata.GetOrderedMetadata<IParameterBindingMetadata>(), mapper, modelMetadata, builder, bag, opId, pPath, _formFields, _everyFile);
                        }
                    }

                    continue; // DI and HttpContext parameters are not part of the HTTP contract
                }

                // an MVC model binder ([ModelBinder]) reads the request in its own code: the parameter is what its declaration says
                if (isMvc && (p.BindingInfo?.BinderType ?? member?.Metadata.BinderType ?? p.ModelMetadata?.BinderType ?? DeclaredBinder(member?.Metadata, null)) is { } binderType)
                {
                    ReadThroughBinder(binderType, member?.Name ?? p.BindingInfo?.BinderModelName ?? p.Name, pPath);
                    continue;
                }

                if (ReadValueParameter(p, member, source, type, pPath, apiController))
                {
                    pIndex++;
                }
                else
                {
                    _refused.Add(member?.Name ?? p.Name);
                }
            }
        }

        /// <summary>The binder that a provider of the application supplies for a value, once the application declares what that binder reads.</summary>
        private Type? DeclaredBinder(Microsoft.AspNetCore.Mvc.ModelBinding.ModelMetadata? value, Microsoft.AspNetCore.Mvc.Abstractions.ParameterDescriptor? parameter) =>
            value is not null && MvcParts.SuppliedBinder(services, value, parameter)?.GetType() is { } binder && customBinding.ForModelBinder(binder) is not null ? binder : null;

        private void ReadThroughBinder(Type binder, string modelName, string at) =>
            AddDeclaredReads(customBinding.ForModelBinder(binder), $"binds through the model binder {FriendlyName(binder)}", modelName,
                $"options.CustomBinding.ModelBinder<{FriendlyName(binder)}>(reads => reads.Query<string>(RequestReads.ModelName))", at, $"parameter '{modelName}'");

        /// <summary>The body parameter: a raw upload, a JSON body, or the body an MVC input formatter reads in another media type.</summary>
        private void ReadBodyParameter(ApiParameterDescription p, Type type, string pPath)
        {
            if (_requestBody is not NoRequestBody)
            {
                bag.Error(TisiliaCodes.ParameterRouteMismatch, "SV30", pPath, $"operation '{opId}': more than one body parameter", [opId],
                    "take one type that has the others as members, or take them from the route, the query string or headers");
                return;
            }

            if (type == typeof(Stream) || type == typeof(System.IO.Pipelines.PipeReader))
            {
                var accepts = endpoint.Metadata.GetMetadata<IAcceptsMetadata>();
                var rawMedia = accepts?.ContentTypes.Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
                if (isMvc || rawMedia.Length != 1 || !HttpRules.IsRawRequestMediaType(rawMedia[0]))
                {
                    bag.Error(TisiliaCodes.MediaTypeInvalid, "SV29", pPath, $"operation '{opId}': raw uploads require a minimal API and one concrete, non-form media type", [opId],
                        "declare Accepts<Stream> or Accepts<PipeReader> with the actual media type; multipart and form binding require a separate adapter");
                    return;
                }
                _requestBody = new BinaryRequestBody { MediaType = HttpRules.ParseMediaType(rawMedia[0])!.Essence, Presence = accepts!.IsOptional ? Presence.Optional : Presence.Required };
                return;
            }

            // The media type the client sends the JSON body with. ApiExplorer's request formats are, for MVC, the media types an input
            // formatter reads within the declared ones ([Consumes]); for a minimal API, the declared ones (Accepts<T>, application/json
            // when inferred), of which the request delegate reads application/json and +json types only (HasJsonContentType answers
            // text/json with 415). Routing answers a content type outside the declared ones with 415 (AcceptsMatcherPolicy), so a
            // wildcard declared with Accepts<T> admits application/json; [Consumes] refuses wildcards (aspnetcore v11.0.0).
            static bool IsJson(string media) => HttpRules.ParseMediaType(media) is { } parsed && HttpRules.JsonMediaEssences.Contains(parsed.Essence);
            static string? MinimalApiJson(string declared) => HttpRules.ParseMediaType(declared) switch
            {
                { Type: "*", Subtype: "*" } or { Type: "application", Subtype: "*" } => "application/json",
                { } media when HttpRules.JsonMediaEssences.Contains(media.Essence) && (media.Essence == "application/json" || media.Subtype.EndsWith("+json", StringComparison.Ordinal)) => media.Essence,
                _ => null,
            };
            var requestFormats = description.SupportedRequestFormats.Select(f => f.MediaType).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var mediaType = isMvc ? requestFormats.Where(IsJson).Select(m => HttpRules.ParseMediaType(m)!.Essence).FirstOrDefault()
                : requestFormats.Length == 0 ? "application/json" : requestFormats.Select(MinimalApiJson).FirstOrDefault(m => m is not null);
            // MVC: an input formatter reads the body in a declared media type that is not JSON (XmlSerializerInputFormatter, a custom
            // formatter). The client sends the bytes it is given; the contract does not describe their shape.
            // (XmlSerializerInputFormatter lists application/xml, text/xml and the application/*+xml pattern: the first concrete one is sent)
            var readable = requestFormats.Select(HttpRules.ParseMediaType).FirstOrDefault(m => m is not null && !m.Type.Contains('*') && !m.Subtype.Contains('*') && HttpRules.IsRawRequestMediaType(m.Essence));
            if (mediaType is null && isMvc && readable is not null)
            {
                var presence = p.IsRequired || !IsNullableType(type) ? Presence.Required : Presence.Optional;
                // XmlSerializerInputFormatter reads the body with XmlSerializer: the contract describes it with XmlSerializer's own mapping
                var xmlReason = XmlInput(description.SupportedRequestFormats, readable.Essence, type, xml, out var xmlBody, out var maxDepth);
                if (xmlBody is not null)
                {
                    _requestBody = new XmlRequestBody { MediaType = readable.Essence, Root = xmlBody.Root, Use = xmlBody.Use, Presence = presence, MaxDepth = maxDepth };
                    IsNullWhenLeftOut = xml.IsNullWhenLeftOut;
                    _bodyParameter = (p.ParameterDescriptor as Microsoft.AspNetCore.Mvc.Infrastructure.IParameterInfoParameterDescriptor)?.ParameterInfo;
                    return;
                }

                bag.Warning(TisiliaCodes.MediaTypeInvalid, "SV29", pPath, $"operation '{opId}': an input formatter reads the {FriendlyName(type)} body as {string.Join(", ", requestFormats)}{(xmlReason is null ? "" : $" ({xmlReason})")}; the contract does not describe that representation, so the client sends the bytes it is given as {readable.Essence}", [opId],
                    xmlReason is null ? "accept application/json for this body to have the client encode the value" : "accept application/json for this body, or keep its type to what XmlSerializer writes without xsi:type, choices or xs:any, to have the client encode the value");
                _requestBody = new BinaryRequestBody { MediaType = readable.Essence, Presence = presence };
                return;
            }

            if (mediaType is null)
            {
                var accepted = requestFormats.Length > 0 ? requestFormats : endpoint.Metadata.GetMetadata<IAcceptsMetadata>()?.ContentTypes.ToArray() ?? [];
                bag.Error(TisiliaCodes.MediaTypeInvalid, "SV29", pPath, accepted.Length > 0
                        ? $"operation '{opId}': the request body accepts {string.Join(", ", accepted)}; {(isMvc ? "no input formatter reads it as JSON" : "a minimal API reads only application/json and +json types as JSON")}. Only JSON request bodies, raw uploads and forms are supported"
                        : $"operation '{opId}': no input formatter reads the request body as JSON. Only JSON request bodies, raw uploads and forms are supported", [opId],
                    "accept application/json for this body, or keep the operation out of the Tisilia operations");
                return;
            }

            var bodyPresence = p.IsRequired || !IsNullableType(type) ? Presence.Required : Presence.Optional;
            var reader = isMvc ? description.SupportedRequestFormats.FirstOrDefault(f => HttpRules.ParseMediaType(f.MediaType)?.Essence == mediaType)?.Formatter : null;
            if (reader is not (null or Microsoft.AspNetCore.Mvc.Formatters.SystemTextJsonInputFormatter))
            {
                mvc.NoteReader(reader, opId);
                _requestBody = new BinaryRequestBody { MediaType = mediaType, Presence = bodyPresence };
                return;
            }

            var (bodyProfile, bodyMapper) = reader is Microsoft.AspNetCore.Mvc.Formatters.SystemTextJsonInputFormatter own ? formatterProfile(own.SerializerOptions) : (profile(), mapper());
            var use = bodyMapper.MapBody(type, () => ParameterAnnotations(p.ParameterDescriptor), WireDirection.ServerRead, pPath);
            if (use is null)
            {
                return;
            }

            _requestBody = new JsonRequestBody { MediaType = mediaType, ProfileId = bodyProfile.Profile.Id, Use = use, Presence = bodyPresence };
            IsNullWhenLeftOut = bodyMapper.IsNullWhenLeftOut;
            _bodyParameter = (p.ParameterDescriptor as Microsoft.AspNetCore.Mvc.Infrastructure.IParameterInfoParameterDescriptor)?.ParameterInfo;
        }

        /// <summary>
        /// What the server reads from a parameter text without characters, or of white space alone. A minimal API reads a string as it is,
        /// so an empty one is a value of its own, and gives any other type's parser the text. MVC reads either as null
        /// (SimpleTypeModelBinder, TryParseModelBinder), a string only while ConvertEmptyStringToNull is on. Both drop the empty items of
        /// a header list (HeaderSegmentCollection), and a route segment is never empty (aspnetcore v11.0.0). In a repeated parameter,
        /// <paramref name="scalar"/> and <paramref name="value"/> are an item's.
        /// </summary>
        private EmptyPolicy EmptyText(string scalar, bool serverParsed, ParameterLocation location, bool repeated, Microsoft.AspNetCore.Mvc.ModelBinding.ModelMetadata? value)
        {
            // no other scalar has a text the client could write blank
            if (scalar is not ("string" or "char"))
            {
                return EmptyPolicy.Reject;
            }

            if (isMvc && (serverParsed || scalar == "char" || value?.ConvertEmptyStringToNull != false))
            {
                return EmptyPolicy.RejectBlank;
            }

            // an array that a minimal API parses has null for an empty item when its elements may be null
            return scalar == "char" || location == ParameterLocation.Path || (repeated && (serverParsed || location == ParameterLocation.Header)) ? EmptyPolicy.Reject : EmptyPolicy.Allow;
        }

        /// <summary>
        /// A value of the route, the query string or a header, <paramref name="member"/> when it is one of an MVC model. True when the
        /// operation got a parameter for it.
        /// </summary>
        private bool ReadValueParameter(ApiParameterDescription p, MvcModelParameters.Value? member, BindingSource source, Type type, string pPath, bool apiController)
        {
            var np = NumberProfile.Strict;
            var name = member?.Name ?? p.Name;
            var metadata = member?.Metadata ?? p.ModelMetadata;
            ParameterLocation location;
            if (source == BindingSource.Path || (source == BindingSource.ModelBinding && endpoint.RoutePattern.GetParameter(name) is not null))
            {
                // without [FromRoute], ApiExplorer leaves the source of an optional route value open, for the query string can have it as well
                // (DefaultApiDescriptionProvider.ProcessRouteParameters, aspnetcore v11.0.0)
                location = ParameterLocation.Path;
            }
            else if (source == BindingSource.Query || source == BindingSource.ModelBinding)
            {
                location = ParameterLocation.Query;
            }
            else if (source == BindingSource.Header)
            {
                location = ParameterLocation.Header;
            }
            else
            {
                bag.Error(TisiliaCodes.ParameterRouteMismatch, "SV30", pPath, $"operation '{opId}': parameter '{name}' has binding source '{source?.Id ?? "unknown"}' which requires an explicit binder adapter", [opId],
                    "use [FromRoute]/[FromQuery]/[FromHeader]/[FromBody] or register a binder binding");
                return false;
            }

            if (IsReadTwice(name, location, pPath))
            {
                return false;
            }

            // ParameterInfo.DefaultValue (what minimal APIs report) is DBNull.Value when the parameter declares no default — not a default of
            // its own, and distinct from an explicit null default; MVC reports null then (ProcessParameterDefaultValue). The default of a
            // model's parameter is not that of its members: MVC constructs the model either way
            var declaredDefault = member is not null ? member.Default?.DefaultValue : p.DefaultValue is DBNull or System.Reflection.Missing ? null : p.DefaultValue;
            var (elementType, repeated) = UnwrapCollection(type);
            var parameterInfo = (p.ParameterDescriptor as Microsoft.AspNetCore.Mvc.Infrastructure.IParameterInfoParameterDescriptor)?.ParameterInfo;
            // MVC's ApiExplorer sets IsRequired only for [BindRequired] and route values (DefaultApiDescriptionProvider.ProcessIsRequired,
            // aspnetcore v11.0.0). What is validated as required it leaves out, and under [ApiController] an invalid model is an automatic 400
            // (ModelStateInvalidFilter). A declared read of the request pipeline that needs the value comes before the handler's own default
            var omission = location != ParameterLocation.Path && endpoint.Metadata.OfType<TisiliaRequestReadsMetadata>().SelectMany(m => m.Reads.Values)
                    .Any(read => read.Location == location && !read.IsOptional && read.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ? Omission.Refused
                : !isMvc || metadata is null ? (Omission?)null
                : member?.Omission ?? MvcModels.OfParameter(metadata, repeated ? elementType : null, parameterInfo?.HasDefaultValue == true, apiController);
            // a default that the server never gets to is none
            var hasServerDefault = omission != Omission.Refused && (member is not null ? member.Default is not null : parameterInfo?.HasDefaultValue == true);
            declaredDefault = hasServerDefault ? DefaultOf(type, declaredDefault) : null;
            var isRequired = omission is { } omitted ? omitted != Omission.Allowed : p.IsRequired;
            // A path value cannot be null; undefined omission depends on its resolved route and binder. A query/header is nullable when not
            // required (its nullable annotation / default value); items of a repeated parameter are never null
            var routePart = endpoint.RoutePattern.Parameters.SingleOrDefault(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            // MVC marks all non-nullable value types IsRequired even without a Required validator. An omitted int then binds to 0;
            // only [BindRequired] / an actual [Required] validator prevents omission. Minimal API requirements remain p.IsRequired.
            var validationRequiresValue = metadata?.IsRequired == true && (!elementType.IsValueType
                || Nullable.GetUnderlyingType(elementType) is not null
                || metadata.ValidatorMetadata.OfType<System.ComponentModel.DataAnnotations.RequiredAttribute>().Any());
            var pathBindingRequired = p.IsRequired || (apiController && validationRequiresValue);
            var pathRequired = routePart is null || !(endpoint.RoutePattern.Defaults.ContainsKey(routePart.Name) || ((routePart.IsOptional || routePart.IsCatchAll) && !pathBindingRequired));
            // a [Required] int? has to be there: its null stands for a request without it, which the server refuses
            var nullable = location != ParameterLocation.Path && (Nullable.GetUnderlyingType(elementType) is not null ? repeated || omission != Omission.Refused
                : !elementType.IsValueType && !repeated && !isRequired);
            // a repeated parameter that is absent binds as an empty collection (observed on .NET 11: GET /http/query?q=x → tags [] and 200);
            // where MVC refuses that, the request needs an item
            var required = location == ParameterLocation.Path ? pathRequired : repeated ? omission == Omission.Refused : isRequired && !nullable && declaredDefault is null;
            var scalarType = Nullable.GetUnderlyingType(elementType) ?? elementType;
            var valueMetadata = repeated ? metadata?.ElementMetadata : metadata;
            // the member a wire is declared for: a property of an MVC model, or of an [AsParameters] type
            var property = p.ModelMetadata is { MetadataKind: Microsoft.AspNetCore.Mvc.ModelBinding.Metadata.ModelMetadataKind.Property, ContainerType: { } container, PropertyName: { } propertyName }
                ? container.GetMember(propertyName, System.Reflection.MemberTypes.Property, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public).FirstOrDefault()
                : parameterInfo?.Member as System.Reflection.PropertyInfo;
            var scalar = scalarType == typeof(DateTime) ? dateTimes.Find(property?.ReflectedType, property, null) switch
            { Bindings.DateTimeWire.Utc => "datetime-utc", Bindings.DateTimeWire.Unspecified => "datetime-unspecified", Bindings.DateTimeWire.Local => "datetime-local-wire", _ => "datetime" } : ClrTypeMapper.ScalarNameOf(scalarType);
            if (scalarType == typeof(DateTime) && scalar == "datetime-local-wire")
            {
                // minimal APIs and MVC parse DateTime parameters with DateTimeStyles.AdjustToUniversal (aspnetcore v11.0.0
                // ParameterBindingMethodCache, DateTimeModelBinderProvider): "Z" stays Utc and a zone-less value stays Unspecified,
                // but an offset is converted to UTC — a Local wire cannot travel in a route, query or header value
                bag.Error(TisiliaCodes.ParameterRouteMismatch, "SV30", pPath,
                    $"operation '{opId}': DateTime parameter '{name}' is declared Local, but ASP.NET Core binds DateTime parameters with DateTimeStyles.AdjustToUniversal (an offset becomes UTC)", [opId],
                    "declare it Mixed, Utc or Unspecified, or take a DateTimeOffset");
                return false;
            }

            if (scalarType.IsEnum)
            {
                // Enum.TryParse (minimal APIs) or MVC's enum binder: the client writes a defined member's C# name, else the integer; MVC binds
                // only defined values (EnumTypeModelBinder.CheckModel), so its parameters refuse the others before sending
                if (location == ParameterLocation.Path && repeated)
                {
                    bag.Error(TisiliaCodes.ParameterRouteMismatch, "SV30", pPath, $"operation '{opId}': path parameter '{name}' cannot be a collection", [opId],
                        "take the values from the query string, or the route value as one string");
                    return false;
                }

                var enumUse = mapper().Map(scalarType, WireDirection.ServerRead, pPath, isRoot: false);
                if (enumUse is null)
                {
                    return false;
                }

                var enumBinder = builder.EnumBinder(enumUse, definedOnly: isMvc, location, repeated ? Cardinality.Repeated : Cardinality.Single, nullable ? NullPolicy.Omit : NullPolicy.Reject);
                _parameters.Add(new Parameter
                {
                    Id = ParameterId(opId, name),
                    Name = name,
                    HasServerDefault = hasServerDefault,
                    Location = location,
                    BinderId = enumBinder,
                    Use = nullable ? builder.Nullable(enumUse) : enumUse,
                    Presence = required ? Presence.Required : Presence.Optional,
                    // the domain value of an enum is its integer, or the name the server writes for it when the client holds names
                    ServerDefault = declaredDefault is null ? (hasServerDefault ? new JsonNullValue() : null) : EnumDefault(builder.GetType(enumUse.TypeId)?.Shape as EnumShape, declaredDefault, scalarType),
                });
                _documentedParameters.Add((_parameters[^1].Id, p, scalarType));
                return true;
            }

            if (scalar is null && scalarType != typeof(DateTime) && mapper().PairedParameter(scalarType, pPath) is { } paired)
            {
                // a module type (an additional codec): the client writes its request codec's canonical text, which the server's TryParse reads
                if (location == ParameterLocation.Path && repeated)
                {
                    bag.Error(TisiliaCodes.ParameterRouteMismatch, "SV30", pPath, $"operation '{opId}': path parameter '{name}' cannot be a collection", [opId],
                        "take the values from the query string, or the route value as one string");
                    return false;
                }

                var pairedBinder = builder.CodecBinder(paired.Use, paired.Registration.ParameterGrammarId!, location, repeated ? Cardinality.Repeated : Cardinality.Single, nullable ? NullPolicy.Omit : NullPolicy.Reject);
                _parameters.Add(new Parameter
                {
                    Id = ParameterId(opId, name),
                    Name = name,
                    HasServerDefault = hasServerDefault,
                    Location = location,
                    BinderId = pairedBinder,
                    Use = nullable ? builder.Nullable(paired.Use) : paired.Use,
                    Presence = required ? Presence.Required : Presence.Optional,
                    ServerDefault = declaredDefault is null ? (hasServerDefault ? new JsonNullValue() : null) : paired.Registration.Project?.Invoke(declaredDefault),
                });
                _documentedParameters.Add((_parameters[^1].Id, p, scalarType));
                return true;
            }

            if (scalar is null && ReadsOwnText(scalarType, isMvc, valueMetadata))
            {
                // The server reads the text with the type's own parser (a minimal API through its TryParse, IParsable<T> included; MVC
                // through its TypeConverter or TryParse): the client sends it as a string the contract does not check.
                if (location == ParameterLocation.Path && repeated)
                {
                    bag.Error(TisiliaCodes.ParameterRouteMismatch, "SV30", pPath, $"operation '{opId}': path parameter '{name}' cannot be a collection", [opId],
                        "take the values from the query string, or the route value as one string");
                    return false;
                }

                bag.Warning(TisiliaCodes.ParameterRouteMismatch, "SV30", pPath, $"operation '{opId}': parameter '{name}' is sent as text that the server parses with {FriendlyName(scalarType)}'s own parser; the contract does not describe which texts it accepts, so the client sends any string and the server answers the texts it refuses", [opId],
                    "to have the client check the value, take a builtin scalar or an additional codec type, or give the type a paired registration (TisiliaOptions.Codecs.AddPaired) whose ParameterGrammarId names the grammar of the text its parser reads");
                _parameters.Add(new Parameter
                {
                    Id = ParameterId(opId, name),
                    Name = name,
                    HasServerDefault = hasServerDefault,
                    Location = location,
                    BinderId = builder.ServerParsedBinder("string", location, repeated ? Cardinality.Repeated : Cardinality.Single, nullable ? NullPolicy.Omit : NullPolicy.Reject, EmptyText("string", serverParsed: true, location, repeated, valueMetadata)),
                    Use = builder.Scalar("string", NumberProfile.Strict, nullable),
                    Presence = required ? Presence.Required : Presence.Optional,
                    // a default of the type itself has no text the contract could hold
                    ServerDefault = hasServerDefault ? new JsonNullValue() : null,
                });
                _documentedParameters.Add((_parameters[^1].Id, p, scalarType));
                return true;
            }

            if (scalar is null || scalar is "bytes" or "json-value" or "datetime-local-wire")
            {
                bag.Error(TisiliaCodes.ParameterRouteMismatch, "SV30", pPath, $"operation '{opId}': parameter '{name}' of type '{elementType}' has no standard HTTP string binder", [opId],
                    "take a builtin scalar, an enum or a type with a TryParse method; what a type's BindAsync or a model binder reads is declared with TisiliaOptions.CustomBinding");
                return false;
            }

            if (location == ParameterLocation.Path && repeated)
            {
                bag.Error(TisiliaCodes.ParameterRouteMismatch, "SV30", pPath, $"operation '{opId}': path parameter '{name}' cannot be a collection", [opId],
                    "take the values from the query string, or the route value as one string");
                return false;
            }

            var scalarUse = builder.Scalar(scalar, np, nullable);
            var binderId = builder.StandardBinder(scalar, location, repeated ? Cardinality.Repeated : Cardinality.Single, nullable ? NullPolicy.Omit : NullPolicy.Reject, EmptyText(scalar, serverParsed: false, location, repeated, valueMetadata));
            _parameters.Add(new Parameter
            {
                Id = ParameterId(opId, name),
                Name = name,
                HasServerDefault = hasServerDefault,
                Location = location,
                BinderId = binderId,
                Use = scalarUse,
                Presence = required ? Presence.Required : Presence.Optional,
                ServerDefault = declaredDefault is null ? (hasServerDefault ? new JsonNullValue() : null) : ToJsonValue(declaredDefault),
            });
            _documentedParameters.Add((_parameters[^1].Id, p, scalarType));
            return true;
        }

        /// <summary>
        /// Whether the operation has a parameter for a value already, or one of the same name from another part of the request. The first
        /// would be one text for two readers, and the arguments of a client have one key for both of the second.
        /// </summary>
        private bool IsReadTwice(string name, ParameterLocation location, string pPath)
        {
            // the names of route values, query parameters and headers ignore case; the keys of an object do not
            if (_parameters.Any(other => other.Location == location && string.Equals(other.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                bag.Error(TisiliaCodes.ParameterRouteMismatch, "SV30", pPath, $"operation '{opId}': more than one parameter reads the {LocationName(location)} '{name}', which a client sends once", [opId],
                    "read the value with one parameter, and convert it in the handler where another type is needed");
                return true;
            }

            if (_parameters.FirstOrDefault(other => other.Name == name) is { } same)
            {
                bag.Error(TisiliaCodes.NameCollision, "SV52", pPath, $"operation '{opId}': the {LocationName(same.Location)} and the {LocationName(location)} have one name, '{name}', and the arguments of the client have one key for it", [opId],
                    "give one of them another name ([FromQuery(Name = \"…\")], [FromHeader(Name = \"…\")]) or rename the route value");
                return true;
            }

            return false;
        }

        private static string LocationName(ParameterLocation location) => location switch
        {
            ParameterLocation.Path => "route value",
            ParameterLocation.Query => "query parameter",
            _ => "header",
        };

        /// <summary>What a type's BindAsync and the request pipeline read from the request, as the application declares it.</summary>
        private void ReadBindAsyncAndPipelineReads()
        {
            // EndpointMetadataApiDescriptionProvider files a BindAsync parameter under Services and leaves it out of the description
            // (aspnetcore v11.0.0). The request delegate records how it binds each parameter and [AsParameters] member, so an explicit
            // [FromBody], [FromQuery] … still wins over the type's BindAsync here as it does at run time. BindAsync code may read the body,
            // query or headers: nothing the contract can say.
            foreach (var bound in endpoint.Metadata.GetOrderedMetadata<IParameterBindingMetadata>().Where(p => p.HasBindAsync))
            {
                var boundType = Nullable.GetUnderlyingType(bound.ParameterInfo.ParameterType) ?? bound.ParameterInfo.ParameterType;
                AddDeclaredReads(customBinding.ForBindAsync(boundType), $"binds through {FriendlyName(boundType)}.BindAsync", bound.Name, $"options.CustomBinding.BindAsync<{FriendlyName(boundType)}>(reads => reads.Query<int>(\"page\"))", opPath + "/parameters", $"parameter '{bound.Name}'");
            }

            // what a middleware or an endpoint filter reads from the request outside the parameters: as declared on the endpoint (or its group)
            foreach (var pipelineReads in endpoint.Metadata.OfType<TisiliaRequestReadsMetadata>())
            {
                AddDeclaredReads(pipelineReads.Reads, "", "", "", opPath + "/parameters", "the request pipeline (WithTisiliaRequestReads)");
            }
        }

        // A type's BindAsync or an MVC model binder reads the request in the application's own code, which the contract can describe only
        // as declared (TisiliaOptions.CustomBinding): each declared value is a parameter whose canonical text that code parses.
        private void AddDeclaredReads(Bindings.RequestReads? reads, string binding, string modelName, string declaration, string at, string reader)
        {
            if (reads is null)
            {
                bag.Error(TisiliaCodes.ParameterRouteMismatch, "SV30", at, $"operation '{opId}': parameter '{modelName}' {binding}, which reads the request in code the contract cannot describe without a declaration", [opId],
                    $"declare what it reads — {declaration}, or reads.NotFromRequest() for a value of claims or features — or bind request data with [FromRoute], [FromQuery], [FromHeader], [FromBody] or [FromForm]");
                return;
            }
            foreach (var declared in reads.Values)
            {
                var name = declared.Name.Replace(Bindings.RequestReads.ModelName, modelName, StringComparison.Ordinal);
                // a model binder asks for the value of its model's name, which the route has before the query string (MvcCoreMvcOptionsSetup,
                // aspnetcore v11.0.0): one declaration serves the binder in both places
                var read = isMvc && declared.Location == ParameterLocation.Query && name != declared.Name && endpoint.RoutePattern.GetParameter(name) is not null
                    ? declared with { Location = ParameterLocation.Path } : declared;
                var (readElement, readRepeated) = UnwrapCollection(read.Type);
                var readClr = Nullable.GetUnderlyingType(readElement) ?? readElement;
                var readScalar = readClr == typeof(DateTime) ? "datetime" : ClrTypeMapper.ScalarNameOf(readClr);
                if (readScalar is null or "bytes" or "json-value" or "datetime-local-wire")
                {
                    bag.Error(TisiliaCodes.ParameterRouteMismatch, "SV30", at, $"operation '{opId}': the declared read '{name}' of {reader} is a {FriendlyName(read.Type)}", [opId],
                        "declare a builtin scalar, or an array or list of one; string is the text as it was sent");
                    _refused.Add(name);
                    continue;
                }
                if (read.Location == ParameterLocation.Path && (readRepeated || endpoint.RoutePattern.GetParameter(name) is null))
                {
                    bag.Error(TisiliaCodes.ParameterRouteMismatch, "SV30", at, $"operation '{opId}': the declared route value '{name}' of {reader} is not a single parameter of the route '{endpoint.RoutePattern.RawText}'", [opId],
                        "name a parameter of the route, with a type that is no collection");
                    _refused.Add(name);
                    continue;
                }

                // a middleware and the handler, or two declarations, that read one value: the client sends it once, in the form both read (a
                // string is the text as it was sent), and always where one of them needs it
                var optionalRead = read.Location != ParameterLocation.Path && read.IsOptional && !readRepeated;
                var index = _parameters.FindIndex(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                var other = index < 0 ? null : _parameters[index];
                if (other is not null)
                {
                    const string text = ContractBuilder.StdPrefix + "string";
                    var (otherType, readType) = (other.Use.TypeId, ContractBuilder.StdPrefix + readScalar);
                    var alike = other.Location == read.Location && (builder.GetBinder(other.BinderId)?.Cardinality == Cardinality.Repeated) == readRepeated;
                    if (alike && (readType == text || readType == otherType) && (optionalRead || readRepeated || read.Location == ParameterLocation.Path || other.Presence == Presence.Required))
                    {
                        continue;
                    }

                    if (!alike || (otherType != text && otherType != readType))
                    {
                        bag.Error(TisiliaCodes.ParameterRouteMismatch, "SV30", at, $"operation '{opId}': the declared read '{name}' of {reader} is also another parameter of the operation, {(other.Location == read.Location ? "of another type" : $"a {LocationName(other.Location)}")}", [opId],
                            other.Location == read.Location ? "declare the read as that parameter has it, or as a string: the two are one parameter then" : "give one of the two another name: the arguments of the client have one key for it");
                        continue;
                    }

                    optionalRead &= other.Presence == Presence.Optional;
                    _parameters.RemoveAt(index);
                }

                _parameters.Insert(index < 0 ? _parameters.Count : index, new Parameter
                {
                    Id = other?.Id ?? ParameterId(opId, name),
                    Name = other?.Name ?? name,
                    HasServerDefault = false,
                    Location = read.Location,
                    // the application's code gets the text as it was sent
                    BinderId = builder.ServerParsedBinder(readScalar, read.Location, readRepeated ? Cardinality.Repeated : Cardinality.Single, optionalRead ? NullPolicy.Omit : NullPolicy.Reject,
                        readScalar == "string" && read.Location != ParameterLocation.Path && !(readRepeated && read.Location == ParameterLocation.Header) ? EmptyPolicy.Allow : EmptyPolicy.Reject),
                    Use = builder.Scalar(readScalar, NumberProfile.Strict, optionalRead),
                    Presence = optionalRead || readRepeated ? Presence.Optional : Presence.Required,
                });
            }
        }

        /// <summary>
        /// The response types to describe (declared, read from the handler's source, or the value the handler returns) with what the
        /// handler returns, or null once a diagnostic says why they cannot be described.
        /// </summary>
        private ResolvedResponses? ResolveResponseTypes(HttpMethodKind method, bool apiController, IList<object> endpointMetadata, System.Reflection.MethodInfo? handler)
        {
            var handlerResult = handler is null ? null : UnwrapAwaitable(handler.ReturnType);
            var responseTypes = DescribedResponses(description);
            var jsonDeclaration = endpoint.Metadata.GetMetadata<TisiliaJsonOptionsMetadata>();
            if (jsonDeclaration is not null)
            {
                var matchingReturn = isMvc ? handlerResult == typeof(JsonResult)
                    : handlerResult is { IsGenericType: true } && handlerResult.GetGenericTypeDefinition() == typeof(Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<>)
                        && handlerResult.GetGenericArguments()[0] == jsonDeclaration.ValueType;
                if (endpoint.Metadata.OfType<TisiliaJsonOptionsMetadata>().Count() != 1 || !matchingReturn)
                {
                    bag.Error(TisiliaCodes.PipelineOrResultClosure, "SV34", opPath + "/responses", "WithTisiliaJsonOptions<T> requires one declaration and a handler returning JsonHttpResult<T>, or JsonResult in MVC (optionally Task/ValueTask wrapped)", [opId],
                        "return TypedResults.Json(value, options) as JsonHttpResult<T> itself, or a JsonResult from an action, and declare its T, options and status code once");
                    return null;
                }
                if (isMvc)
                {
                    // MVC ApiExplorer predates endpoint conventions. Read the explicit convention from the resolved endpoint.
                    if (responseTypes.Any(r => r.StatusCode == jsonDeclaration.StatusCode && r.Type is not null && r.Type != typeof(void) && r.Type != jsonDeclaration.ValueType))
                    {
                        bag.Error(TisiliaCodes.PipelineOrResultClosure, "SV34", opPath + "/responses", "MVC JSON declaration conflicts with the produced response type", [opId],
                            "leave out the [ProducesResponseType] of that status code, or give both the same type");
                        return null;
                    }
                    responseTypes.RemoveAll(r => r.StatusCode == jsonDeclaration.StatusCode);
                    responseTypes.Add(ResponseOf(jsonDeclaration.StatusCode, jsonDeclaration.ValueType, [jsonDeclaration.ContentType]));
                }
            }

            var declarations = ResponseDeclarations(description).ToList();
            foreach (var type in declarations.Where(d => d.IsDefault && d.Type is not null && d.Type != typeof(void)).Select(d => d.Type!).Distinct())
            {
                bag.Warning(TisiliaCodes.PipelineOrResultClosure, "SV34", opPath + "/responses", $"operation '{opId}' declares {FriendlyName(type)} as the default response ([ProducesDefaultResponseType]), which names no status code: the contract describes a response by its status code, so this one is not in it", [opId],
                    $"declare each status code that is answered with it: [ProducesResponseType<{FriendlyName(type)}>(status)]");
            }

            responseTypes = [.. responseTypes.Select(r => AsWritten(r, apiController, r.Type == typeof(ProblemDetails) && declarations.Exists(d => d.Status == r.StatusCode && d.Type == typeof(void))))];
            // the value a handler returns (T, Task<T>, ActionResult<T>) and whether its nullable annotation lets it be null
            var returnedValue = handlerResult is null ? null : ReturnedValueType(handlerResult);
            var returnedValueMayBeNull = returnedValue is not null && ReturnValueMayBeNull(handler!, ResponseInference.ReturnedNulls(opId, handler));
            var actionResultOfT = handlerResult is { IsGenericType: true } && handlerResult.GetGenericTypeDefinition() == typeof(ActionResult<>);
            var inferred = false;
            var withoutBody = new HashSet<int>();
            if (handlerResult == typeof(IResult) || handlerResult == typeof(IActionResult) || handlerResult == typeof(ActionResult) || actionResultOfT)
            {
                // a T of object says as little as IActionResult
                var value = actionResultOfT && returnedValue != typeof(object) ? returnedValue : null;
                // EndpointMetadataApiDescriptionProvider treats an IResult return type without response metadata as void and still lists a
                // 200 response (aspnetcore v11.0.0): the result decides at run time what it writes, so that 200 describes nothing
                var declared = responseTypes.Where(r => r.StatusCode == jsonDeclaration?.StatusCode || declarations.Any(d => !d.IsDefault && d.Status == r.StatusCode)).ToList();
                if (ReadFromSource(declared, value, method, apiController, handler!, handlerResult!) is not { } read)
                {
                    return null;
                }

                (responseTypes, inferred, withoutBody) = read;
            }
            else if (responseTypes.Count == 0 || (!isMvc && typeof(IResult).IsAssignableFrom(handlerResult) && declarations.Count == 0)
                || (jsonDeclaration is null && CanSucceed(handlerResult) && responseTypes.All(r => r.StatusCode >= 400)))
            {
                RefuseUndeclared(!isMvc && declarations.Count == 0 ? [] : responseTypes, handlerResult, null);
                return null;
            }
            else if (handlerResult == typeof(void) && responseTypes.All(r => r.StatusCode >= 400))
            {
                // ApiExplorer lists the empty 200 of a handler that returns nothing only when no response is declared at all: a failure
                // declared for a group or a controller dropped the success
                responseTypes.Insert(0, ResponseOf(200, null, []));
            }

            // TypedResults.Json and MVC's JsonResult serialize with the JsonSerializerOptions handed to them at run time, which metadata cannot
            // show (explicit options are checked per result); the contract would describe the endpoint's options instead
            if (OpaqueJsonResults(handlerResult) is { Count: > 0 } opaque && endpoint.Metadata.GetMetadata<TisiliaJsonOptionsMetadata>() is null)
            {
                bag.Error(TisiliaCodes.PipelineOrResultClosure, "SV34", opPath + "/responses", $"operation '{opId}' returns {string.Join(", ", opaque.Select(FriendlyName))}, which serializes with JsonSerializerOptions chosen at run time; endpoint metadata cannot show them", [opId],
                    "return TypedResults.Ok<T>/Created<T>/… or the value itself (written with the endpoint's JSON options), or ActionResult<T> in MVC");
                return null;
            }

            // a handler that receives HttpContext/HttpResponse and returns nothing can write any body itself: the contract declares what the
            // metadata says (no body), which only holds if the handler writes nothing
            var successes = responseTypes.Where(IsSuccess).ToList();
            if (!isMvc && handlerResult == typeof(void) && !successes.Any(HasBody) && handler!.GetParameters().Any(p => p.ParameterType == typeof(HttpContext) || p.ParameterType == typeof(HttpResponse)))
            {
                bag.Warning(TisiliaCodes.PipelineOrResultClosure, "SV34", opPath + "/responses", $"operation '{opId}' returns no result but receives {(handler.GetParameters().Any(p => p.ParameterType == typeof(HttpResponse)) ? "HttpResponse" : "HttpContext")}: a body it writes itself is not described; the contract declares {string.Join(", ", (successes.Count > 0 ? successes : responseTypes).Select(r => r.StatusCode == 0 ? 200 : r.StatusCode))} without a body", [opId],
                    "return a typed result (TypedResults.Ok<T>, Results<…>) instead of writing to the response");
            }

            // a Results<…> member that adds no endpoint metadata (UnauthorizedHttpResult, ProblemHttpResult, …) has no response case unless
            // the endpoint declares its status: the client would report it as unexpected-response
            if (UndescribedResults(description, responseTypes.Select(r => r.StatusCode == 0 ? 200 : r.StatusCode).ToHashSet()) is { Count: > 0 } undescribed)
            {
                bag.Warning(TisiliaCodes.PipelineOrResultClosure, "SV34", opPath + "/responses", $"operation '{opId}' can return {string.Join(", ", undescribed.Select(FriendlyName))}, which add no response metadata: the statuses they write are not in the contract and the client reports them as unexpected-response", [opId],
                    "declare them with .Produces(status) / .ProducesProblem(status) or [ProducesResponseType]");
            }

            // MVC's ApiExplorer lists the 200 of an action's return type only when no status is declared at all (ApiResponseTypeProvider,
            // aspnetcore v11.0.0): declaring only an error ([ProducesResponseType<ValidationProblemDetails>(400)]) dropped the 200 the action
            // still writes. It is restored unless a success status is declared, with the media types ApiExplorer would have given it. (Minimal
            // APIs keep it: RequestDelegateFactory adds 200 metadata for a value-returning handler.)
            if (returnedValue is not null && !actionResultOfT && !responseTypes.Any(IsSuccess))
            {
                responseTypes.Insert(0, ReturnedResponse(returnedValue));
            }

            OneCaseEach(responseTypes, mvcWrites, method == HttpMethodKind.HEAD, bag, opPath, opId);
            return new ResolvedResponses(responseTypes, handler, handlerResult, jsonDeclaration, inferred, withoutBody, returnedValue, returnedValueMayBeNull);
        }

        /// <summary>
        /// The responses of a handler whose result type does not name them all: IResult and IActionResult name none, and
        /// ActionResult&lt;T&gt; only its value. Declarations with a success are the whole answer, and a response that only the source
        /// shows is reported. Without one they are the failures that a group or a controller shares, and the return paths that Tisilia's
        /// source generator read say the rest. Null once a diagnostic says why they are not known. <paramref name="value"/> is the T of
        /// an ActionResult&lt;T&gt; action.
        /// </summary>
        private (List<ApiResponseType> Types, bool Inferred, HashSet<int> WithoutBody)? ReadFromSource(List<ApiResponseType> declared, Type? value, HttpMethodKind method, bool apiController, System.Reflection.MethodInfo handler, Type handlerResult)
        {
            var outcome = ResponseInference.Read(opId, handler, description, services);
            var source = DistinctResponses((outcome.Responses ?? []).Select(r => AsWritten(r, apiController))).OrderBy(r => r.StatusCode).ToList();
            bool NoBody(int status) => method == HttpMethodKind.HEAD || HttpRules.IsBodylessStatus(status);
            // a declaration of the status code describes the body the source writes in the same representation, by whatever type
            bool Describes(ApiResponseType declaration, ApiResponseType written) => declaration.StatusCode == written.StatusCode
                && (NoBody(written.StatusCode) || !(IsFrameworkProblem(declaration.Type) && IsFrameworkProblem(written.Type) && declaration.Type != written.Type) && !ToldApart(declaration, written, mvcWrites));
            // paths that write one status code with bodies the client cannot tell apart leave it unread
            var ambiguous = new List<(ApiResponseType First, ApiResponseType Second)>();
            List<ApiResponseType> ToldApartOnly(IEnumerable<ApiResponseType> responses) => [.. responses.GroupBy(r => r.StatusCode).Where(g =>
            {
                if (NoBody(g.Key) || Ambiguous([.. g], mvcWrites) is not { } pair) { return true; }
                ambiguous.Add(pair);
                return false;
            }).SelectMany(g => g)];

            if (declared.Any(IsSuccess))
            {
                // a status code declared without a type says nothing about the body, and the source does
                var types = new List<ApiResponseType>();
                foreach (var declaration in declared)
                {
                    var shown = IsSuccess(declaration) && !HasBody(declaration) && !NoBody(declaration.StatusCode) && DeclaredVoidContentTypes(description.ActionDescriptor.EndpointMetadata, declaration.StatusCode).Count == 0
                        ? ToldApartOnly(source.Where(r => r.StatusCode == declaration.StatusCode)) : [];
                    shown.ForEach(r => r.Description ??= declaration.Description);
                    types.AddRange(shown.Count > 0 ? shown : [declaration]);
                }

                // an application that answers an empty failure itself (UseStatusCodePages) writes the problem details it declares
                var missing = source.Where(r => !types.Any(t => Describes(t, r)
                    || (problemDetails && !HasBody(r) && t.StatusCode == r.StatusCode && typeof(ProblemDetails).IsAssignableFrom(t.Type)))).ToList();
                if (missing.Count > 0)
                {
                    bag.Warning(TisiliaCodes.PipelineOrResultClosure, "SV34", opPath + "/responses", $"operation '{opId}' also writes {string.Join(", ", missing.Select(r => $"{r.StatusCode} ({BodyName(r)})"))}, which it does not declare: a declared success makes the declarations the whole answer, so the client reports {(missing.Count == 1 ? "it" : "them")} as unexpected-response", [opId],
                        "declare every response, with .Produces(status) / .ProducesProblem(status) or [ProducesResponseType], or declare no success, and Tisilia reads the responses from the source");
                }

                return (types, types.Any(source.Contains), [.. source.Where(r => !HasBody(r)).Select(r => r.StatusCode)]);
            }

            var added = ToldApartOnly(source.Where(r => !declared.Any(d => Describes(d, r))));
            var unread = outcome.Failure ?? (ambiguous.Count == 0 ? null
                : $"status {ambiguous[0].First.StatusCode} is written with {BodyName(ambiguous[0].First)} on one path and {BodyName(ambiguous[0].Second)} on another");
            if (value is null && unread is not null)
            {
                if (declared.Any(r => r.StatusCode < 400))
                {
                    return (declared, false, []);
                }

                RefuseUndeclared(declared, handlerResult, unread);
                return null;
            }

            var all = declared.Concat(added).ToList();
            if (value is not null && (unread is not null ? !all.Any(r => r.StatusCode == 200) : !all.Any(IsSuccess)))
            {
                all.Add(ReturnedResponse(value));
            }

            if (outcome.NotGenerated is not null)
            {
                // every action of the assembly has the same cause: one diagnostic for all of them
                NotGenerated = outcome.NotGenerated;
            }
            else if (unread is not null)
            {
                bag.Warning(TisiliaCodes.PipelineOrResultClosure, "SV34", opPath + "/responses", $"operation '{opId}' returns {FriendlyName(handlerResult)}, and Tisilia could not read every response it writes from the source: {unread}; the contract has {string.Join(", ", all.Select(r => r.StatusCode).Distinct().Order())}, and the client reports any other as unexpected-response", [opId],
                    "declare every response, the success too, with [ProducesResponseType]; Tisilia reads the responses itself from actions whose every path returns the value or a ControllerBase helper");
            }

            return ([.. all.OrderBy(r => r.StatusCode)], added.Count > 0, [.. added.Where(r => !HasBody(r)).Select(r => r.StatusCode)]);
        }

        /// <summary>
        /// Under [ApiController] ClientErrorResultFilter turns every status code result of 400 and above (NotFound(), StatusCode(500))
        /// into what IClientErrorFactory makes of it: a ProblemDetails (ProblemDetailsClientErrorFactory, aspnetcore v11.0.0), or, from a
        /// factory of the application, the type that a declaration names. <paramref name="untyped"/>: ApiExplorer gave a bare
        /// [ProducesResponseType(404)] the first already, which it does not do for an explicit typeof(void) or a 5xx status.
        /// </summary>
        private ApiResponseType AsWritten(ApiResponseType response, bool apiController, bool untyped = false)
        {
            if (!mvcWrites || !apiController || !mapClientErrors || response.StatusCode < 400 || (HasBody(response) && !untyped) || HttpRules.IsBodylessStatus(response.StatusCode))
            {
                return response;
            }

            var problem = ResponseOf(response.StatusCode, typeof(ProblemDetails), [], response.Description);
            if (mvc.ClientErrorFactory is null || description.ActionDescriptor is not ControllerActionDescriptor action)
            {
                return problem;
            }

            // the last declaration is the nearest: the method's own comes after its controller's
            var named = ResponseDeclarations(description).LastOrDefault(d => d.Status == response.StatusCode && !d.IsDefault && d.Type != typeof(void)).Type
                ?? (action.EndpointMetadata.OfType<ProducesErrorResponseTypeAttribute>().LastOrDefault()
                    ?? System.Reflection.CustomAttributeExtensions.GetCustomAttribute<ProducesErrorResponseTypeAttribute>(action.ControllerTypeInfo.Assembly))?.Type;
            if (named is null)
            {
                mvc.NoteClientErrors(opId);
                return problem;
            }

            var written = ResponseInference.Formatted(response.StatusCode, named, action, services);
            written.Description = response.Description;
            return written;
        }

        /// <summary>The 200 of the value a handler returns, in the media types ApiExplorer gives it.</summary>
        private ApiResponseType ReturnedResponse(Type value) => description.ActionDescriptor is ControllerActionDescriptor action
            ? ResponseInference.Formatted(200, value, action, services)
            : ResponseOf(200, value, [value == typeof(string) ? "text/plain" : "application/json"]);

        /// <summary>The handler's result type leaves a success open that nothing describes: the endpoint declares no response, or failures only.</summary>
        private void RefuseUndeclared(IReadOnlyList<ApiResponseType> declared, Type? handlerResult, string? unread)
        {
            var returns = handlerResult is null ? "" : $" (it returns {FriendlyName(handlerResult)})";
            var why = unread is null ? "" : $", and Tisilia could not read them from the source: {unread}";
            if (declared.Count == 0)
            {
                Undeclared(TisiliaCodes.PipelineOrResultClosure, "SV34", opPath + "/responses", $"operation '{opId}' declares no response types{returns}; IActionResult/IResult without produces metadata cannot be exported{why}",
                    "return TypedResults (Ok<T>, Created<T>, Results<…>) or ActionResult<T>, or add [ProducesResponseType]/Produces<T>() metadata; Tisilia reads the responses itself from handlers whose every path returns a Results, TypedResults or ControllerBase helper");
                return;
            }

            Undeclared(TisiliaCodes.PipelineOrResultClosure, "SV34", opPath + "/responses", $"operation '{opId}' declares only {string.Join(", ", declared.Select(r => r.StatusCode).Distinct().Order())}{returns}: the contract would have none of the responses it succeeds with{why}",
                "declare the success too, with .Produces<T>(status) or [ProducesResponseType<T>(status)], or return TypedResults (Ok<T>, Created<T>, Results<…>) or ActionResult<T>; Tisilia reads the responses itself from handlers whose every path returns a Results, TypedResults or ControllerBase helper");
        }

        /// <summary>The form fields the parameters gave, as the request body.</summary>
        private void ReadFormBody()
        {
            if (_formFields.Count > 0)
            {
                if (_everyFile.Count > 0 && FormField.Descendants(_formFields).Count(f => f.Kind == "file") > 1)
                {
                    bag.Error(TisiliaCodes.ParameterRouteMismatch, "SV30", opPath + "/requestBody", $"'{_everyFile[0].Name}' (IFormFileCollection) receives every file of the request, so it cannot be combined with another file field", [opId],
                        "make it the operation's only file field, or name the files: IReadOnlyList<IFormFile> on a model, or a controller action, whose IFormFileCollection receives the files of its own name");
                }
                if (_requestBody is not NoRequestBody)
                {
                    bag.Error(TisiliaCodes.ParameterRouteMismatch, "SV30", opPath + "/requestBody", "form fields cannot share a request with a JSON or raw body", [opId],
                        "take the values of the body as fields of the form ([FromForm]), or the form in an operation of its own");
                }
                // Routing answers another media type than the endpoint's with 415 (AcceptsMatcherPolicy, aspnetcore v11.0.0): those of [Consumes]
                // or Accepts<T>, and both forms of a minimal API that declares none. A controller without [Consumes] reads both.
                const string urlencoded = "application/x-www-form-urlencoded", multipart = "multipart/form-data";
                var accepted = endpoint.Metadata.GetMetadata<IAcceptsMetadata>()?.ContentTypes ?? [];
                bool Accepts(string media) => accepted.Count == 0 || accepted.Select(HttpRules.ParseMediaType).Any(m => m is not null
                    && (m.Essence == media || m.Subtype == "*" && (m.Type == "*" || media.StartsWith(m.Type + "/", StringComparison.Ordinal))));
                var file = FormField.Descendants(_formFields).Any(f => f.Kind == "file");
                // A minimal API answers a request without a body with 400, and a urlencoded form without a field has none. One without a field is
                // a request of its own only when no parameter needs one: a model that must not be null would be null
                var canBeEmpty = !isMvc && !_formNeedsField && _formFields.All(f => f.Presence == Presence.Optional);
                var media = !file && Accepts(urlencoded) && (!Accepts(multipart) || (!isMvc && !canBeEmpty)) ? urlencoded : multipart;
                if (!Accepts(media))
                {
                    bag.Error(TisiliaCodes.MediaTypeInvalid, "SV29", opPath + "/requestBody", $"operation '{opId}': the endpoint accepts {string.Join(", ", accepted)}, which {(file ? "cannot carry the form's files" : "is not a form")}, so the server answers every request with 415", [opId],
                        $"accept {media}, or leave the media types undeclared");
                }

                _requestBody = new FormRequestBody { MediaType = media, Fields = _formFields, Presence = Presence.Required };
            }
        }

        /// <summary>An error that a declaration on the endpoint fixes: its metadata does not say what a response is.</summary>
        private void Undeclared(string code, string rule, string path, string message, string fix)
        {
            UndeclaredResponse = true;
            bag.Error(code, rule, path, message, [opId], fix);
        }

        /// <summary>The response cases: one or more for each response type, by the body the server writes for it.</summary>
        private void ReadResponses(HttpMethodKind method, IList<object> endpointMetadata, ResolvedResponses resolved)
        {
            var (responseTypes, handler, handlerResult, jsonDeclaration, inferred, withoutBody, returnedValue, returnedValueMayBeNull) = resolved;
            IReadOnlyList<ResponseInference.HelperWrite>? helperWrites = null;
            var rIndex = 0;
            foreach (var r in responseTypes)
            {
                var rPath = opPath + "/responses/" + rIndex++;
                var status = r.StatusCode == 0 ? 200 : r.StatusCode;
                var caseId = opId + "." + CaseSuffix(status);
                var bodyType = r.Type;
                var isVoid = !HasBody(r);
                // the source shows a response without a body where a helper writes none (Ok(), NoContent(), StatusCode(202))
                if (isVoid && !withoutBody.Contains(status) && status is >= 200 and < 300 && !HttpRules.IsBodylessStatus(status) && method != HttpMethodKind.HEAD
                    && (handlerResult == typeof(IResult) || handlerResult == typeof(IActionResult) || handlerResult == typeof(ActionResult)))
                {
                    Undeclared(TisiliaCodes.PipelineOrResultClosure, "SV34", rPath, $"operation '{opId}': status {status} has no body type on an opaque result; a bare Produces(status) cannot establish an empty or file body",
                        "declare the actual body using Produces<T> / ProducesResponseType; a finite file uses FileContentResult/FileStreamResult plus concrete media; known bodyless results may use TypedResults.NoContent");
                    continue;
                }
                var formats = r.ApiResponseFormats.Select(f => f.MediaType).Where(m => !string.IsNullOrEmpty(m)).ToList();
                if (isVoid && IsFileMarker(handlerResult))
                {
                    formats = formats.Concat(DeclaredVoidContentTypes(endpointMetadata, status)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                }
                var parsedFormats = formats.Select(HttpRules.ParseMediaType).OfType<HttpRules.MediaType>().ToList();
                if (parsedFormats.Any(m => m.Essence == "text/event-stream") || (bodyType is { IsGenericType: true } sse && sse.GetGenericTypeDefinition().FullName == "System.Net.ServerSentEvents.SseItem`1"))
                {
                    // ServerSentEventsResult<T> writes strings directly and other data as JSON, except byte[] (raw UTF-8).
                    // Metadata must identify the event data type; a text/event-stream content type alone cannot do so.
                    if (bodyType is not { IsGenericType: true } eventType || eventType.GetGenericTypeDefinition() != typeof(System.Net.ServerSentEvents.SseItem<>)
                        || eventType.GetGenericArguments()[0] is var declared && declared != typeof(byte[]) && declared != typeof(object) && declared.IsAssignableFrom(typeof(byte[]))
                        || parsedFormats.Count != 1 || parsedFormats[0].Essence != "text/event-stream")
                    {
                        Undeclared(TisiliaCodes.PipelineOrResultClosure, "SV29", rPath, $"operation '{opId}': SSE needs explicit SseItem<T> metadata with a string or JSON data type",
                            "use TypedResults.ServerSentEvents with a concrete event data type; raw byte[] and object events have no single declared data encoding");
                        continue;
                    }
                    var dataType = eventType.GetGenericArguments()[0];
                    // byte[] data goes out as its bytes, and object data as JSON unless the value is a byte[] (FormatSseItem, aspnetcore
                    // v11.0.0): the client receives either as the event's text, which the contract does not describe
                    var opaqueEvents = dataType == typeof(byte[]) || dataType == typeof(object);
                    if (opaqueEvents)
                    {
                        bag.Warning(TisiliaCodes.PipelineOrResultClosure, "SV29", rPath, $"operation '{opId}': the server writes {FriendlyName(dataType)} event data {(dataType == typeof(byte[]) ? "as its bytes" : "as JSON, or as its bytes for a byte[] value")}; the client receives each event's data as text, whose shape the contract does not describe (CR and CRLF become LF, and data that is not UTF-8 fails the subscription)", [opId],
                            "declare the event data type (SseItem<T> with a string or a JSON type) to have the client decode it");
                    }
                    var textEvents = dataType == typeof(string) || opaqueEvents;
                    var eventUse = textEvents ? builder.Scalar("string") : eventMapper().MapBody(dataType, () => AnnotatedType.Response(handler, ResponseInference.ReturnedNulls(opId, handler), dataType), WireDirection.ServerWrite, rPath + "/body/use", nullableRoot: !dataType.IsValueType);
                    if (eventUse is null) { continue; }
                    _responses.Add(new Response
                    {
                        Id = caseId,
                        Status = status,
                        Body = new SseResponseBody
                        {
                            MediaType = "text/event-stream",
                            DataFormat = textEvents ? "text" : "json",
                            ProfileId = textEvents ? null : eventProfile().Profile.Id,
                            Use = eventUse,
                            Resume = endpointMetadata.OfType<TisiliaEventResumeAttribute>().Any() ? "last-event-id" : null,
                        },
                        ResultAdapterId = builder.StandardResultAdapter(ResultAdapterKind.Sse, textEvents ? [] : [eventProfile().Profile.Id]),
                        Hydration = Hydration.ServerOnly,
                        ExposedHeaders = [],
                    });
                    _documentedResponses.Add((_responses.Count - 1, r.Description, false));
                    continue;
                }

                var binary = IsFileMarker(bodyType) || (isVoid && IsFileMarker(handlerResult));
                if (binary && !HttpRules.IsBodylessStatus(status) && method != HttpMethodKind.HEAD)
                {
                    if (parsedFormats.Count == 0 || parsedFormats.Count != formats.Count || parsedFormats.Any(m => m.Type.Contains('*') || m.Subtype.Contains('*')))
                    {
                        Undeclared(TisiliaCodes.MediaTypeInvalid, "SV29", rPath, $"operation '{opId}': file case requires explicit status and concrete media", "add .Produces<FileContentResult>(200, contentType: the actual media) or [ProducesResponseType(typeof(FileContentResult), 200, actualMedia)]");
                        continue;
                    }
                    foreach (var format in parsedFormats.DistinctBy(m => m.Essence))
                    {
                        AddBytes(caseId, status, format.Essence, status == 206 ? ["content-disposition", "content-range"] : ["content-disposition"], r.Description);
                    }
                    continue;
                }

                if (!isVoid && !binary && NonDataBodyType(bodyType!) is { } nonData)
                {
                    Undeclared(TisiliaCodes.PipelineOrResultClosure, "SV29", rPath, $"operation '{opId}': status {status} declares a {FriendlyName(bodyType!)} body ({nonData}); its wire representation is not declared",
                        "declare the actual JSON data type, or use a FileContentResult/FileStreamResult marker with explicit status and concrete media for a finite file");
                    continue;
                }

                // ApiExplorer drops the content types of a response without a type (CalculateResponseFormatForType returns early for void), so
                // .Produces(200, contentType: "application/pdf") reaches the description as a bare 200: the metadata still names them
                var voidContentTypes = isVoid && !HttpRules.IsBodylessStatus(status) && method != HttpMethodKind.HEAD ? formats.Concat(DeclaredVoidContentTypes(endpointMetadata, status)).Distinct(StringComparer.OrdinalIgnoreCase).ToList() : [];
                if (voidContentTypes.Count > 0)
                {
                    Undeclared(TisiliaCodes.PipelineOrResultClosure, "SV29", rPath, $"operation '{opId}': status {status} declares the content type {string.Join(", ", voidContentTypes)} but no body type",
                        "declare the body type with Produces<T> / ProducesResponseType; a finite file uses FileContentResult/FileStreamResult and concrete media");
                    continue;
                }

                if (isVoid || HttpRules.IsBodylessStatus(status) || method == HttpMethodKind.HEAD)
                {
                    _responses.Add(new Response
                    {
                        Id = caseId,
                        Status = status,
                        Body = new NoResponseBody(),
                        ResultAdapterId = builder.StandardResultAdapter(ResultAdapterKind.Bodyless),
                        Hydration = Hydration.BrowserSafe,
                        ExposedHeaders = [],
                    });
                    _documentedResponses.Add((_responses.Count - 1, r.Description, false));
                    continue;
                }

                var jsonFormats = parsedFormats.Where(m => HttpRules.JsonMediaEssences.Contains(m.Essence)).ToList();
                // MVC's StringOutputFormatter writes text/plain only: text/xml goes to the XML formatter, which writes a string as <string>…</string>
                var textFormats = parsedFormats.Where(m => m.Type == "text" && !HttpRules.JsonMediaEssences.Contains(m.Essence) && !(mvcWrites && HttpRules.IsXmlMediaType(m.Essence))).ToList();
                if (bodyType == typeof(string) && ((mvcWrites && (formats.Count == 0 || textFormats.Count > 0)) || (!mvcWrites && textFormats.Count > 0 && jsonFormats.Count == 0)))
                {
                    // MVC StringOutputFormatter: string return types are text/plain (observed); a Minimal API handler returning
                    // string is written directly as text/plain too (learn.microsoft.com "Responses in Minimal API apps": string → text/plain),
                    // while TypedResults.Ok<string> stays JSON (its metadata names application/json). A declared text type (Produces<string>(200,
                    // "text/html") for TypedResults.Content) is the media type the case is selected by.
                    _responses.Add(new Response
                    {
                        Id = caseId,
                        Status = status,
                        Body = new TextResponseBody { MediaType = textFormats.FirstOrDefault()?.Essence ?? "text/plain", Use = builder.Scalar("string") },
                        ResultAdapterId = builder.StandardResultAdapter(ResultAdapterKind.Text),
                        Hydration = Hydration.ServerOnly,
                        ExposedHeaders = [],
                    });
                    _documentedResponses.Add((_responses.Count - 1, r.Description, status == 200 && returnedValue == typeof(string)));
                    continue;
                }

                // MVC writes every ProblemDetails value as application/problem+json, whatever the Accept header or the declared formats say
                // (ObjectResultExecutor.InferContentTypes puts application/problem+json and application/problem+xml first, aspnetcore v11.0.0)
                var formatted = mvcWrites && jsonDeclaration?.StatusCode != status;
                var mvcProblem = formatted && typeof(ProblemDetails).IsAssignableFrom(bodyType);
                // a null return value: minimal APIs write the JSON null (RequestDelegateFactory → WriteAsJsonAsync), MVC writes 204 while
                // HttpNoContentOutputFormatter (TreatNullValueAsNoContent) comes before the formatter of the body, else the JSON null (aspnetcore v11.0.0)
                var returnsValue = status == 200 && returnedValue is not null && (Nullable.GetUnderlyingType(returnedValue) ?? returnedValue) == (Nullable.GetUnderlyingType(bodyType!) ?? bodyType);
                // A minimal API writes a ProblemDetails value as application/problem+json when a Results or TypedResults helper writes it,
                // whatever the endpoint declares (HttpResultsHelper.WriteResultAsJsonAsync, aspnetcore v11.0.0: Produces<ProblemDetails>(404)
                // declares application/json), and as application/json when the handler returns the value itself, which
                // RequestDelegateFactory writes like any other value although its metadata names application/problem+json
                // (ProducesResponseTypeMetadata.CreateUnvalidated). Both observed on ASP.NET Core 11. For every other body only the declared
                // formats are trusted.
                var minimalProblem = !mvcWrites && typeof(ProblemDetails).IsAssignableFrom(bodyType);
                var media = mvcProblem || (minimalProblem && !returnsValue) ? "application/problem+json"
                    : minimalProblem ? "application/json"
                    : jsonFormats.FirstOrDefault()?.Essence ?? "application/json";
                var otherFormat = mvcProblem || jsonFormats.Count > 0 ? null : parsedFormats.FirstOrDefault()?.Essence;
                var (writer, written) = formatted ? mvc.Writer(otherFormat ?? media, bodyType!) : (null, media);
                var nullIsNoContent = formatted && mvc.NullIsNoContent(writer) && !responseTypes.Any(x => x.StatusCode == 204) && (returnsValue ? returnedValueMayBeNull : status == 200 && !bodyType!.IsValueType);
                // An MVC output formatter writes the body in a declared media type that is not JSON (XmlSerializerOutputFormatter, a custom
                // formatter), and a minimal API string goes out as the declared media type it was given (TypedResults.Content): the client
                // receives the bytes, whose shape the contract does not describe. A minimal API writes any other body as JSON, whatever the
                // metadata declares.
                if (formats.Count > 0 && jsonFormats.Count == 0 && !mvcProblem && (mvcWrites || bodyType == typeof(string))
                    && parsedFormats.Count == formats.Count && parsedFormats.All(m => !m.Type.Contains('*') && !m.Subtype.Contains('*') && m.Essence != "text/event-stream"))
                {
                    // MVC's XmlSerializerOutputFormatter writes the body with XmlSerializer: the contract describes such a case with XmlSerializer's
                    // own mapping; any other formatter's bytes are what the client receives
                    var xmlCases = new List<(HttpRules.MediaType Format, XmlBody Body)>();
                    var opaqueFormats = new List<HttpRules.MediaType>();
                    string? xmlReason = null;
                    foreach (var format in parsedFormats.DistinctBy(m => m.Essence))
                    {
                        XmlBody? xmlBody = null;
                        var reason = mvcWrites ? XmlOutput(r, format.Essence, bodyType!, xml, out xmlBody) : null;
                        if (xmlBody is not null)
                        {
                            xmlCases.Add((format, xmlBody));
                        }
                        else
                        {
                            opaqueFormats.Add(format);
                            xmlReason ??= reason;
                        }
                    }

                    foreach (var (format, xmlBody) in xmlCases)
                    {
                        var xmlId = xmlCases.Count == 1 && opaqueFormats.Count == 0 ? caseId : "xml." + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(caseId + "\n" + format.Essence)));
                        // XmlSerializer writes a null root as xsi:nil, when HttpNoContentOutputFormatter does not answer it with 204 first
                        var nullableRoot = returnsValue && returnedValueMayBeNull && !nullIsNoContent && xmlBody.RootNillable;
                        _responses.Add(new Response
                        {
                            Id = xmlId,
                            Status = status,
                            Body = new XmlResponseBody { MediaType = format.Essence, Root = xmlBody.Root, Use = xmlBody.Use with { SemanticNullable = nullableRoot } },
                            ResultAdapterId = builder.StandardResultAdapter(ResultAdapterKind.Xml),
                            Hydration = Hydration.ServerOnly,
                            ExposedHeaders = [],
                        });
                        _documentedResponses.Add((_responses.Count - 1, r.Description, returnsValue));
                    }

                    if (nullIsNoContent)
                    {
                        AddNoContent(builder.StandardResultAdapter(xmlCases.Count > 0 ? ResultAdapterKind.Xml : ResultAdapterKind.Bodyless));
                    }

                    if (opaqueFormats.Count == 0)
                    {
                        continue;
                    }

                    bag.Warning(TisiliaCodes.PipelineOrResultClosure, "SV29", rPath, $"operation '{opId}': status {status} writes the {FriendlyName(bodyType!)} body as {string.Join(", ", opaqueFormats.Select(m => m.Essence))}{(xmlReason is null ? "" : $" ({xmlReason})")}; the contract does not describe that representation, so the client receives its bytes", [opId],
                        xmlReason is null ? "declare a JSON media type (Produces<T>() defaults to application/json) to have the client decode the value" : "declare a JSON media type, or keep the type to what XmlSerializer writes without xsi:type, choices or xs:any, to have the client decode the value");
                    foreach (var format in opaqueFormats)
                    {
                        AddBytes(caseId, status, format.Essence, [], r.Description);
                    }
                    continue;
                }

                if (formats.Count > 0 && jsonFormats.Count == 0 && !mvcProblem)
                {
                    // Produces<byte[]>(200, "application/octet-stream"), [Produces("application/xml")], a text type for a non-string body: the
                    // server writes no JSON, and the client would never select a JSON case for the declared media type
                    bag.Error(TisiliaCodes.PipelineOrResultClosure, "SV29", rPath, $"operation '{opId}': status {status} declares {string.Join(", ", formats)} for a {FriendlyName(bodyType!)} body; only JSON ({string.Join(", ", HttpRules.JsonMediaEssences.Order(StringComparer.Ordinal))}) and text bodies of a string are supported — file transfer, XML and other media types are not", [opId],
                        "declare a JSON media type (Produces<T>() defaults to application/json), or serve the file outside the Tisilia operations");
                    continue;
                }

                if (writer is not null && (writer is not Microsoft.AspNetCore.Mvc.Formatters.SystemTextJsonOutputFormatter || !HttpRules.JsonMediaEssences.Contains(written)))
                {
                    mvc.NoteWriter(writer, written, opId);
                    AddBytes(caseId, status, written, [], r.Description);
                    if (status == 400 && mvcProblem)
                    {
                        ProblemMedia.Add(written);
                    }

                    if (nullIsNoContent)
                    {
                        AddNoContent(builder.StandardResultAdapter(ResultAdapterKind.Bodyless));
                    }

                    continue;
                }

                var (jsonProfile, jsonMapper) = writer is Microsoft.AspNetCore.Mvc.Formatters.SystemTextJsonOutputFormatter own ? formatterProfile(own.SerializerOptions) : (responseProfile(status), responseMapper(status));
                // MVC writes a value passed to Ok(value), Created…(value), StatusCode(status, value) … with the value's own type, whatever the
                // action declares (ObjectResult has no DeclaredType: ObjectResultExecutor, aspnetcore v11.0.0): a derived value of a polymorphic
                // type goes out without the discriminator its union requires, where returning the value itself from ActionResult<T> keeps it.
                // The source shows which statuses such helpers write.
                if (mvcWrites && PolymorphicJson(jsonProfile.Options, bodyType!)
                    && (helperWrites ??= ResponseInference.HelperWrites(opId, handler) ?? []).FirstOrDefault(w => w.Status is null || w.Status == status) is { } write)
                {
                    bag.Error(TisiliaCodes.PipelineOrResultClosure, "SV34", rPath, $"operation '{opId}': status {status} is written by {write.Helper}(value), which MVC writes with the value's own type, so a value of a type derived from {FriendlyName(bodyType!)} has no discriminator", [opId],
                        "return the value itself from an ActionResult<T> action (return value;), which MVC writes with the declared type");
                    continue;
                }

                var mapped = nullIsNoContent ? Nullable.GetUnderlyingType(bodyType!) ?? bodyType!
                    : returnsValue && returnedValueMayBeNull && bodyType!.IsValueType && Nullable.GetUnderlyingType(bodyType) is null ? typeof(Nullable<>).MakeGenericType(bodyType) : bodyType!;
                var use = jsonMapper.MapBody(mapped, () => AnnotatedType.Response(handler, ResponseInference.ReturnedNulls(opId, handler), bodyType!), WireDirection.ServerWrite, rPath, nullableRoot: returnsValue && returnedValueMayBeNull && !nullIsNoContent);
                if (use is null)
                {
                    continue;
                }

                var adapterKind = mvcWrites ? ResultAdapterKind.MvcObject : (inferred || description.ActionDescriptor.EndpointMetadata.OfType<IProducesResponseTypeMetadata>().Any() ? ResultAdapterKind.MinimalResult : ResultAdapterKind.MinimalJson);
                _responses.Add(new Response
                {
                    Id = caseId,
                    Status = status,
                    Body = new JsonResponseBody { MediaType = written, ProfileId = jsonProfile.Profile.Id, Use = use },
                    ResultAdapterId = builder.StandardResultAdapter(adapterKind, [jsonProfile.Profile.Id]),
                    Hydration = status < 400 ? Hydration.BrowserSafe : Hydration.ServerOnly,
                    ExposedHeaders = [],
                });
                _documentedResponses.Add((_responses.Count - 1, r.Description, returnsValue));
                if (status == 400 && (typeof(ProblemDetails).IsAssignableFrom(bodyType) || JsonMember(jsonProfile.Options, bodyType!, "errors")))
                {
                    ProblemMedia.Add(written);
                }

                // MVC HttpNoContentOutputFormatter: a null result becomes 204 (observed) — a returned value only when its annotation
                // lets it be null, an untyped one (IActionResult with [ProducesResponseType(typeof(T), 200)]) whenever it is a reference
                if (nullIsNoContent)
                {
                    AddNoContent(builder.StandardResultAdapter(ResultAdapterKind.MvcObject, [jsonProfile.Profile.Id]));
                }
            }
        }

        /// <summary>A body whose bytes the client receives: a file, or what the contract does not describe.</summary>
        private void AddBytes(string caseId, int status, string media, IReadOnlyList<string> exposedHeaders, string? documentation)
        {
            _responses.Add(new Response
            {
                // Media tokens contain punctuation outside the identifier alphabet; replacing it loses distinctions
                // such as application/a+b versus application/a.b. Hash the complete selector into a bounded stable id.
                Id = "binary." + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(caseId + "\n" + media))),
                Status = status,
                Body = new BinaryResponseBody { MediaType = media },
                ResultAdapterId = builder.StandardResultAdapter(ResultAdapterKind.Binary),
                Hydration = Hydration.ServerOnly,
                ExposedHeaders = exposedHeaders,
            });
            _documentedResponses.Add((_responses.Count - 1, documentation, false));
        }

        /// <summary>The 204 that HttpNoContentOutputFormatter answers a null value with; the browser hydrates it, whatever writes the value.</summary>
        private void AddNoContent(string resultAdapterId) => _responses.Add(new Response
        {
            Id = opId + ".no-content",
            Status = 204,
            Body = new NoResponseBody(),
            ResultAdapterId = resultAdapterId,
            Hydration = Hydration.BrowserSafe,
            ExposedHeaders = [],
        });

        /// <summary>
        /// A case is named after its status code. Where a status code has more than one (Item or nothing, the application's own 400 beside
        /// the validation problem), the JSON value keeps that name, else the first by the order below, and the others say what they carry.
        /// </summary>
        private void NameCases()
        {
            foreach (var cases in _responses.Select((response, index) => (response, index)).GroupBy(c => c.response.Id, StringComparer.Ordinal).Where(g => g.Count() > 1).ToList())
            {
                foreach (var (response, index) in cases.OrderBy(c => Order(c.response.Body)).Skip(1).ToList())
                {
                    var suffix = response.Body switch
                    {
                        NoResponseBody => "empty",
                        JsonResponseBody { MediaType: "application/problem+json" } => "problem",
                        JsonResponseBody json => Name(json.MediaType),
                        TextResponseBody text => Name(text.MediaType),
                        SseResponseBody => "events",
                        XmlResponseBody xml => Name(xml.MediaType),
                        _ => "body",
                    };
                    _responses[index] = response with { Id = response.Id + "." + suffix };
                }
            }

            static int Order(ResponseBody body) => body switch
            {
                JsonResponseBody { MediaType: not "application/problem+json" } => 0,
                TextResponseBody or SseResponseBody => 1,
                XmlResponseBody => 2,
                JsonResponseBody => 3,
                _ => 4,
            };

            static string Name(string media) => string.Concat(media.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-'));
        }

        /// <summary>The response headers the endpoint declares, added to the cases they are declared for.</summary>
        private void ApplyResponseHeaders()
        {
            // Read the resolved endpoint: MVC's ApiExplorer does not include MapControllers conventions. Apply the declarations
            // after every case has been inferred, including implicit 204s and non-JSON bodies, preserving built-in file headers.
            var responseHeaders = endpoint.Metadata.OfType<TisiliaResponseHeadersAttribute>().ToArray();
            foreach (var declaration in responseHeaders)
            {
                if (declaration.StatusCode is { } declaredStatus && !_responses.Any(r => r.Status == declaredStatus))
                {
                    Undeclared(TisiliaCodes.AmbiguousResponseCase, "SV28", opPath + "/responses",
                        $"operation '{opId}': response headers are declared for status {declaredStatus}, but it has no response case",
                        "declare the response with Produces / ProducesResponseType, or correct the status in WithTisiliaResponseHeaders / TisiliaResponseHeaders");
                }
            }
            if (responseHeaders.Length > 0)
            {
                for (var i = 0; i < _responses.Count; i++)
                {
                    var response = _responses[i];
                    _responses[i] = response with
                    {
                        ExposedHeaders = [.. response.ExposedHeaders.Concat(responseHeaders
                            .Where(h => h.StatusCode is null || h.StatusCode == response.Status).SelectMany(h => h.Names))
                            .Select(h => h.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                    };
                }
            }
        }

        /// <summary>The pipeline behaviors the endpoint runs with.</summary>
        private List<string> PipelineBindings(IList<object> endpointMetadata, bool authorize, bool anonymous, bool apiController)
        {
            var pipeline = new List<string>();
            if (problemDetails)
            {
                pipeline.Add("tisilia.pipeline.problem-details@0.1");
            }

            if (authorize && !anonymous)
            {
                pipeline.Add("tisilia.pipeline.authentication@0.1");
                pipeline.Add("tisilia.pipeline.authorization@0.1");
            }

            if (apiController)
            {
                pipeline.Add("tisilia.pipeline.api-controller-validation@0.1");
            }

            if (endpointMetadata.Any(m => m.GetType().FullName == "Microsoft.AspNetCore.Http.Validation.ValidationEndpointFilterMetadata" || m.GetType().Name.Contains("Validation", StringComparison.Ordinal) && m.GetType().Namespace?.StartsWith("Microsoft.AspNetCore.Http.Validation", StringComparison.Ordinal) == true))
            {
                pipeline.Add("tisilia.pipeline.minimal-validation@0.1");
            }

            return pipeline;
        }

        /// <summary>Hands the documentation the operation, its parameters and its responses.</summary>
        private void Document(IList<object> endpointMetadata, System.Reflection.MethodInfo? handler)
        {
            documentation.Operation(opId, endpointMetadata, handler, _bodyParameter);
            foreach (var (id, parameter, valueType) in _documentedParameters)
            {
                documentation.Parameter(id, parameter, valueType);
            }

            foreach (var (index, text, returned) in _documentedResponses)
            {
                documentation.Response(_responses[index].Id, _responses[index].Status, text, handler, returned);
            }
        }

        /// <summary>The response types of an operation and what its handler returns.</summary>
        private sealed record ResolvedResponses(List<ApiResponseType> Types, System.Reflection.MethodInfo? Handler, Type? HandlerResult, TisiliaJsonOptionsMetadata? JsonDeclaration, bool Inferred, HashSet<int> WithoutBody, Type? ReturnedValue, bool ReturnedValueMayBeNull);
    }

    private static string ParameterId(string operationId, string name) => name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':' or '@')
        ? operationId + "." + name
        : operationId + ".parameter-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name))).ToLowerInvariant();

    private static string CaseSuffix(int status) => status switch
    {
        200 => "ok",
        201 => "created",
        202 => "accepted",
        204 => "no-content",
        400 => "bad-request",
        401 => "unauthorized",
        403 => "forbidden",
        404 => "not-found",
        409 => "conflict",
        422 => "unprocessable",
        500 => "server-error",
        _ => "status-" + status.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    private static bool IsNullableType(Type type) => !type.IsValueType || Nullable.GetUnderlyingType(type) is not null;

    /// <summary>
    /// The XML body XmlSerializerInputFormatter reads in <paramref name="essence"/> (the first input formatter of that media type is the one
    /// MVC reads the body with), or the reason it is not described. Only the formatter itself, with its own wrapper providers, reads with
    /// <c>new XmlSerializer(type)</c>: a derived formatter can read otherwise.
    /// </summary>
    private static string? XmlInput(IList<ApiRequestFormat> formats, string essence, Type type, XmlTypeMapper xml, out XmlBody? body, out int maxDepth)
    {
        body = null;
        maxDepth = 0;
        var formatter = formats.FirstOrDefault(f => HttpRules.ParseMediaType(f.MediaType)?.Essence == essence)?.Formatter;
        if (formatter is null || !HttpRules.IsXmlMediaType(essence))
        {
            return null;
        }

        if (formatter.GetType() != typeof(Microsoft.AspNetCore.Mvc.Formatters.XmlSerializerInputFormatter))
        {
            return $"{formatter.GetType().Name} reads it, not XmlSerializerInputFormatter";
        }

        var input = (Microsoft.AspNetCore.Mvc.Formatters.XmlSerializerInputFormatter)formatter;
        if (!DefaultXmlWrappers(input.WrapperProviderFactories, output: false) || XmlWrapped(type))
        {
            return $"MVC reads {FriendlyName(type)} through a wrapper type";
        }

        body = xml.Map(type, WireDirection.ServerRead, out var reason);
        maxDepth = input.MaxDepth;
        return reason;
    }

    /// <summary>The XML body XmlSerializerOutputFormatter writes in <paramref name="essence"/>, or the reason it is not described.</summary>
    private static string? XmlOutput(ApiResponseType response, string essence, Type type, XmlTypeMapper xml, out XmlBody? body)
    {
        body = null;
        var formatter = response.ApiResponseFormats.FirstOrDefault(f => HttpRules.ParseMediaType(f.MediaType)?.Essence == essence)?.Formatter;
        if (formatter is null || !HttpRules.IsXmlMediaType(essence))
        {
            return null;
        }

        if (formatter.GetType() != typeof(Microsoft.AspNetCore.Mvc.Formatters.XmlSerializerOutputFormatter))
        {
            return $"{formatter.GetType().Name} writes it, not XmlSerializerOutputFormatter";
        }

        var output = (Microsoft.AspNetCore.Mvc.Formatters.XmlSerializerOutputFormatter)formatter;
        if (!DefaultXmlWrappers(output.WrapperProviderFactories, output: true) || XmlWrapped(type))
        {
            return $"MVC writes {FriendlyName(type)} through a wrapper type";
        }

        // an interface collection is written through DelegatingEnumerable<T, T>, whose items are T (EnumerableWrapperProviderFactory)
        var serialized = type;
        if (type.IsInterface && type.IsGenericType && output.WrapperProviderFactories.Any(f => f is Microsoft.AspNetCore.Mvc.Formatters.Xml.EnumerableWrapperProviderFactory)
            && (type.GetGenericTypeDefinition() == typeof(IEnumerable<>) ? type : type.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))) is { } enumerable)
        {
            var element = enumerable.GenericTypeArguments[0];
            if (XmlWrapped(element))
            {
                return $"MVC writes the items of {FriendlyName(type)} through a wrapper type";
            }

            serialized = typeof(Microsoft.AspNetCore.Mvc.Formatters.Xml.DelegatingEnumerable<,>).MakeGenericType(element, element);
        }

        body = xml.Map(serialized, WireDirection.ServerWrite, out var reason);
        return reason;
    }

    /// <summary>SerializableError, ProblemDetails and ValidationProblemDetails are read and written through IXmlSerializable wrappers.</summary>
    private static bool XmlWrapped(Type type) => type == typeof(SerializableError) || type == typeof(ProblemDetails) || type == typeof(ValidationProblemDetails);

    /// <summary>The wrapper providers AddXmlSerializerFormatters gives the formatters (and the formatter's constructor its own): no other.</summary>
    private static bool DefaultXmlWrappers(IList<Microsoft.AspNetCore.Mvc.Formatters.Xml.IWrapperProviderFactory> factories, bool output)
        => factories.Select(f => f.GetType()).Distinct().Count() == factories.Count && factories.All(f => f.GetType() == typeof(Microsoft.AspNetCore.Mvc.Formatters.Xml.SerializableErrorWrapperProviderFactory)
            || f.GetType().FullName == "Microsoft.AspNetCore.Mvc.Formatters.Xml.ProblemDetailsWrapperProviderFactory"
            || (output && f.GetType() == typeof(Microsoft.AspNetCore.Mvc.Formatters.Xml.EnumerableWrapperProviderFactory)));

    /// <summary>
    /// Members of a <c>Results&lt;…&gt;</c> return type that describe no response: a result type that implements no
    /// IEndpointMetadataProvider, and ProblemHttpResult, whose own only adds DisableCookieRedirectMetadata (aspnetcore v11.0.0). ApiExplorer
    /// cannot know what they write. They are reported unless the endpoint declares a status that none of the describing members
    /// produces (then the application has declared them, e.g. with ProducesProblem), or, for one that can succeed, unless the
    /// contract has a success: a failure the group declares does not describe a file.
    /// </summary>
    private static List<Type> UndescribedResults(ApiDescription description, HashSet<int> declaredStatuses)
    {
        var method = HandlerMethod(description);
        var type = method is null ? null : UnwrapAwaitable(method.ReturnType);
        if (method is null || !IsResultsUnion(type))
        {
            return [];
        }

        var described = new HashSet<int>();
        var undescribed = new List<Type>();
        foreach (var member in type!.GetGenericArguments())
        {
            if (!typeof(IEndpointMetadataProvider).IsAssignableFrom(member))
            {
                undescribed.Add(member);
                continue;
            }

            // the statuses the member describes: what its static PopulateMetadata adds to an endpoint
            var populate = member.GetMethod("PopulateMetadata", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                ?? member.GetMethod(typeof(IEndpointMetadataProvider).FullName + ".PopulateMetadata", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            if (populate is null)
            {
                return [];
            }

            var endpoint = new Microsoft.AspNetCore.Routing.RouteEndpointBuilder(null, Microsoft.AspNetCore.Routing.Patterns.RoutePatternFactory.Parse("/"), 0);
            populate.Invoke(null, [method, endpoint]);
            var statuses = endpoint.Metadata.OfType<IProducesResponseTypeMetadata>().Select(m => m.StatusCode).ToList();
            if (statuses.Count == 0)
            {
                undescribed.Add(member);
            }

            described.UnionWith(statuses);
        }

        return declaredStatuses.All(described.Contains) ? undescribed
            : declaredStatuses.All(s => s >= 400) ? undescribed.FindAll(CanSucceed)
            : [];
    }

    /// <summary>
    /// Whether a result type can write a success that its own metadata does not describe. The results that describe themselves
    /// (Ok&lt;T&gt;, ProblemHttpResult), those of a fixed failure ([DefaultStatusCode(404)]) and those of an authentication scheme
    /// that refuses the caller cannot.
    /// </summary>
    private static bool CanSucceed(Type? result) => result is not null && !IsResultsUnion(result)
        && (typeof(IResult).IsAssignableFrom(result) || typeof(IActionResult).IsAssignableFrom(result))
        && !typeof(IEndpointMetadataProvider).IsAssignableFrom(result)
        && result.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.Infrastructure.DefaultStatusCodeAttribute), inherit: true) is not [Microsoft.AspNetCore.Mvc.Infrastructure.DefaultStatusCodeAttribute { StatusCode: >= 400 }]
        && result != typeof(ChallengeResult) && result != typeof(ForbidResult) && result != typeof(Microsoft.AspNetCore.Http.HttpResults.UnauthorizedHttpResult)
        && result != typeof(Microsoft.AspNetCore.Http.HttpResults.ChallengeHttpResult) && result != typeof(Microsoft.AspNetCore.Http.HttpResults.ForbidHttpResult);

    /// <summary>
    /// Content types the metadata declares for <paramref name="status"/> on a response without a type: <c>.Produces(200, contentType: …)</c>
    /// (IProducesResponseTypeMetadata) and <c>[ProducesResponseType(typeof(void), 200, "…")]</c>. ApiExplorer drops them from the description.
    /// </summary>
    private static List<string> DeclaredVoidContentTypes(IList<object> metadata, int status)
    {
        var types = new List<string>();
        foreach (var produces in metadata.OfType<IProducesResponseTypeMetadata>().Where(m => m.StatusCode == status && (m.Type is null || m.Type == typeof(void))))
        {
            types.AddRange(produces.ContentTypes);
        }

        foreach (var attribute in metadata.OfType<ProducesResponseTypeAttribute>().Where(a => a.StatusCode == status && a.Type == typeof(void)))
        {
            var collection = new Microsoft.AspNetCore.Mvc.Formatters.MediaTypeCollection();
            ((IApiResponseMetadataProvider)attribute).SetContentTypes(collection);
            types.AddRange(collection);
        }

        return types;
    }

    /// <summary>
    /// The contract pins the application's module artifacts byte for byte, so bytes that depend on the commit or the checkout change it
    /// without a code change — committed contracts and generated clients go stale and evidence lapses. The causes are
    /// reported once per file: the .NET SDK puts the git commit into an assembly's InformationalVersion (SourceRevisionId) and into the
    /// Source Link map of its PDB, whose content the assembly's PDB id and checksum hash (.NET 8 and later); the PDB also records the
    /// identity of every referenced assembly, so a project the assembly references that carries the commit changes it as well
    /// (unless the assembly is built without a PDB, which then records none); the
    /// C# compiler can number the anonymous delegate types of lambdas with optional parameters differently from one build of the
    /// same source to the next; and Git for Windows checks a script out with CRLF unless .gitattributes pins it (core.autocrlf=true
    /// by default).
    /// Tisilia's own module (tisilia-additional) is versioned by its package and installed with its own .gitattributes.
    /// </summary>
    private void ReportUnstableArtifacts(JsonObject root, DiagnosticBag bag)
    {
        var contentRoot = services.GetService<Microsoft.Extensions.Hosting.IHostEnvironment>()?.ContentRootPath ?? Directory.GetCurrentDirectory();
        var artifacts = (root["modules"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Where(m => m["id"]?.GetValue<string>() != Generator.Additional.AdditionalModule.ModuleId)
            .SelectMany(m => (m["artifacts"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(a => (Module: m["id"]!.GetValue<string>(), Dotnet: a["target"]?.GetValue<string>() == "dotnet", Path: a["path"]!.GetValue<string>())))
            .GroupBy(a => (a.Dotnet, a.Path));
        foreach (var artifact in artifacts.OrderBy(g => g.Key.Path, StringComparer.Ordinal))
        {
            var file = Path.Combine(contentRoot, artifact.Key.Path);
            if (!File.Exists(file))
            {
                continue;
            }

            var modules = artifact.Select(a => a.Module).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            if (!artifact.Key.Dotnet)
            {
                if (File.ReadAllBytes(file).AsSpan().IndexOf("\r\n"u8) >= 0)
                {
                    bag.Warning(TisiliaCodes.ModuleArtifact, "SV44", "/modules", $"{artifact.Key.Path} (modules {string.Join(", ", modules)}) has CRLF line endings: when git converted them on checkout (core.autocrlf=true, the Git for Windows default), its digest differs from a checkout elsewhere, where generate then rejects the module", modules,
                        $"put a .gitattributes with `{Path.GetFileName(file)} -text` in {Path.GetDirectoryName(Path.GetFullPath(file))}, delete the file, restore it with `git checkout` and export again");
                }

                continue;
            }

            var informationalVersion = Generator.Canonical.SourceRevision.InformationalVersion(file);
            var sourceLinkCommit = Generator.Canonical.SourceRevision.SourceLinkCommit(file);
            if (informationalVersion is not null || sourceLinkCommit is not null)
            {
                var where = new[] { informationalVersion is null ? null : $"InformationalVersion {informationalVersion}", sourceLinkCommit is null ? null : $"Source Link of its PDB, commit {sourceLinkCommit}" }.OfType<string>();
                var settings = new[] { informationalVersion is null ? null : "<IncludeSourceRevisionInInformationalVersion>false</IncludeSourceRevisionInInformationalVersion>", sourceLinkCommit is null ? null : "<EnableSourceLink>false</EnableSourceLink>" }.OfType<string>();
                bag.Warning(TisiliaCodes.ModuleArtifact, "SV44", "/modules", $"{artifact.Key.Path} (modules {string.Join(", ", modules)}) embeds the source revision ({string.Join("; ", where)}): its digest in the contract changes with every commit, so a committed contract and its generated client go stale without a code change", modules,
                    $"set {string.Join(" and ", settings)} in the project that builds it (a released package keeps them: its assembly never changes)");
            }

            var stamped = Generator.Canonical.SourceRevision.StampedProjectReferences(file);
            if (stamped.Count > 0)
            {
                var references = stamped.Select(reference => $"{Path.GetFileName(reference.Path)} ({(reference.InformationalVersion is not null ? $"InformationalVersion {reference.InformationalVersion}" : $"Source Link of its PDB, commit {reference.SourceLinkCommit}")})");
                var settings = new[]
                {
                    stamped.Any(reference => reference.InformationalVersion is not null) ? "<IncludeSourceRevisionInInformationalVersion>false</IncludeSourceRevisionInInformationalVersion>" : null,
                    stamped.Any(reference => reference.SourceLinkCommit is not null) ? "<EnableSourceLink>false</EnableSourceLink>" : null,
                }.OfType<string>();
                bag.Warning(TisiliaCodes.ModuleArtifact, "SV44", "/modules", $"{artifact.Key.Path} (modules {string.Join(", ", modules)}) references projects that embed the source revision ({string.Join("; ", references)}): its PDB records the identity of each assembly it references, so its digest in the contract changes with every commit even though it carries no commit itself", modules,
                    $"set {string.Join(" and ", settings)} in those projects as well, for example in a Directory.Build.props above them, keep the module in an assembly that references none of them, or build that assembly without a PDB (<DebugType>none</DebugType>)");
            }

            var numbered = Generator.Canonical.AnonymousDelegates.UnstablyNumbered(file);
            if (numbered.Count > 0)
            {
                var methods = numbered.SelectMany(numberedDelegate => numberedDelegate.Methods).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
                var where = methods.Count <= 3 ? string.Join(", ", methods) : $"{string.Join(", ", methods.Take(3))} and {methods.Count - 3} more";
                var created = numbered.Count == 1 ? "one of them is" : $"{numbered.Count} of them are";
                bag.Warning(TisiliaCodes.ModuleArtifact, "SV44", "/modules", $"{artifact.Key.Path} (modules {string.Join(", ", modules)}) can build to different bytes from the same source: the C# compiler gives a lambda or method with an optional or params parameter that becomes a Delegate (a minimal API route handler, say) a delegate type of its own, and numbers these types in an order that depends on which lambda its parallel build reaches first. {created} created in more than one place ({numbered.Sum(numberedDelegate => numberedDelegate.Uses)} times, in {where}), so its digest in the contract can change between two builds of the same commit", modules,
                    "give those parameters no default value and no params (in a minimal API route handler a nullable parameter is optional without one), or keep the module in an assembly of its own");
            }
        }
    }

    /// <summary>The type of a body as the handler's parameter, or the controller's bound property, writes it; null for a body that only metadata names.</summary>
    private static AnnotatedType? ParameterAnnotations(Microsoft.AspNetCore.Mvc.Abstractions.ParameterDescriptor? descriptor) => descriptor switch
    {
        Microsoft.AspNetCore.Mvc.Infrastructure.IParameterInfoParameterDescriptor { ParameterInfo: { } parameter } => AnnotatedType.Of(parameter),
        Microsoft.AspNetCore.Mvc.Infrastructure.IPropertyInfoParameterDescriptor { PropertyInfo: { DeclaringType: { } controller } property } => AnnotatedType.Plain(controller).Member(property, null),
        _ => null,
    };

    /// <summary>The value type a handler returns: T of T, Task&lt;T&gt;, ValueTask&lt;T&gt; and ActionResult&lt;T&gt;; null for results (IResult, IActionResult) and void.</summary>
    private static Type? ReturnedValueType(Type result)
    {
        if (result.IsGenericType && result.GetGenericTypeDefinition() == typeof(ActionResult<>))
        {
            result = result.GetGenericArguments()[0];
        }

        return result == typeof(void) || typeof(IResult).IsAssignableFrom(result) || typeof(IActionResult).IsAssignableFrom(result) || typeof(Microsoft.AspNetCore.Mvc.Infrastructure.IConvertToActionResult).IsAssignableFrom(result) ? null : result;
    }

    /// <summary>
    /// Whether a handler's returned value may be null: a Nullable&lt;T&gt;, or a reference whose nullable annotation is nullable or oblivious
    /// (#nullable disable) — the awaited value of Task&lt;T&gt;/ValueTask&lt;T&gt;, the value of ActionResult&lt;T&gt;. A lambda whose return type
    /// is inferred carries no annotation at all (the C# compiler emits none, observed with the .NET 11 SDK), and neither does any lambda in
    /// code without annotations: <paramref name="nulls"/> has what Tisilia's source generator read of it. Where it did not run, the value
    /// counts as not null, and a lambda that returns null declares it (<c>Item? (…) =&gt; …</c>).
    /// </summary>
    private static bool ReturnValueMayBeNull(System.Reflection.MethodInfo handler, string? nulls)
    {
        if (nulls is not null)
        {
            // of a reference: a minimal API that returns a Nullable<T> has the response described with that type
            return AnnotatedType.Returned(handler, nulls).Value().MayBeNull;
        }

        System.Reflection.NullabilityInfo info;
        try
        {
            info = new System.Reflection.NullabilityInfoContext().Create(handler.ReturnParameter);
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
        {
            return true;
        }

        while (info.Type.IsGenericType && info.GenericTypeArguments.Length == 1
            && (info.Type.GetGenericTypeDefinition() == typeof(Task<>) || info.Type.GetGenericTypeDefinition() == typeof(ValueTask<>) || info.Type.GetGenericTypeDefinition() == typeof(ActionResult<>)))
        {
            info = info.GenericTypeArguments[0];
        }

        if (info.Type.IsValueType)
        {
            return Nullable.GetUnderlyingType(info.Type) is not null;
        }

        return info.ReadState == System.Reflection.NullabilityState.Nullable
            || (info.ReadState == System.Reflection.NullabilityState.Unknown && !handler.Name.Contains(">b__", StringComparison.Ordinal));
    }

    /// <summary>The action method of a controller, or the handler a minimal API endpoint was created from (RequestDelegateFactory adds it to the metadata).</summary>
    private static System.Reflection.MethodInfo? HandlerMethod(ApiDescription description) =>
        description.ActionDescriptor is ControllerActionDescriptor controller ? controller.MethodInfo : description.ActionDescriptor.EndpointMetadata.OfType<System.Reflection.MethodInfo>().FirstOrDefault();

    /// <summary>The result type a handler produces: <c>void</c> for void, Task and ValueTask; T for Task&lt;T&gt; and ValueTask&lt;T&gt;.</summary>
    internal static Type UnwrapAwaitable(Type type)
    {
        if (type == typeof(Task) || type == typeof(ValueTask))
        {
            return typeof(void);
        }

        return type.IsGenericType && (type.GetGenericTypeDefinition() == typeof(Task<>) || type.GetGenericTypeDefinition() == typeof(ValueTask<>)) ? type.GetGenericArguments()[0] : type;
    }

    private static bool IsResultsUnion(Type? type) => type is { IsGenericType: true } && type.GetGenericTypeDefinition().FullName?.StartsWith("Microsoft.AspNetCore.Http.HttpResults.Results`", StringComparison.Ordinal) == true;

    /// <summary>Whether System.Text.Json writes the type through a polymorphic contract, with a discriminator for its derived types.</summary>
    private static bool PolymorphicJson(JsonSerializerOptions options, Type type)
    {
        try
        {
            return options.GetTypeInfo(type).PolymorphismOptions is not null;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            // a type System.Text.Json cannot describe: the mapper reports it
            return false;
        }
    }

    /// <summary>Whether the JSON of the type has a member of that name.</summary>
    private static bool JsonMember(JsonSerializerOptions options, Type type, string name)
    {
        try
        {
            return options.GetTypeInfo(type).Properties.Any(p => p.Name == name);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>JsonHttpResult&lt;T&gt; (TypedResults.Json) and MVC's JsonResult in a handler's result type, directly or as a member of Results&lt;…&gt;.</summary>
    private static List<Type> OpaqueJsonResults(Type? result)
    {
        if (result is null)
        {
            return [];
        }

        var candidates = IsResultsUnion(result) ? result.GetGenericArguments() : [result];
        return candidates.Where(t => (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<>)) || typeof(JsonResult).IsAssignableFrom(t)).ToList();
    }

    /// <summary>
    /// Why a declared response type is not a data body: a stream, a pipe, or a result object ([ProducesResponseType(typeof(FileContentResult))]
    /// names what the action returns, not what it writes). Null for data types.
    /// </summary>
    private static string? NonDataBodyType(Type type)
    {
        if (typeof(Stream).IsAssignableFrom(type) || type == typeof(System.IO.Pipelines.PipeReader))
        {
            return "a stream";
        }

        if (typeof(IActionResult).IsAssignableFrom(type) || typeof(IResult).IsAssignableFrom(type))
        {
            return "a result object, not the data it writes";
        }

        return null;
    }

    /// <summary>
    /// The CLR type a parameter binds to. MVC's ApiExplorer reports string for a parseable or convertible type other than a primitive,
    /// an enum, decimal, the date and time types, Guid and Uri — Int128, Version, IPAddress, a type with its own TryParse
    /// (DefaultApiDescriptionProvider.GetModelType → EndpointModelMetadata.GetDisplayType, aspnetcore v11.0.0) — and keeps the type in
    /// the model metadata. A minimal API reports the parameter's own type, and the display type in its model metadata.
    /// </summary>
    private static Type ParameterClrType(ApiParameterDescription p, bool mvc) => mvc && p.ModelMetadata is { } metadata ? metadata.ModelType : p.Type;

    /// <summary>
    /// Whether the server reads a value of this type from one text with the type's own parser: a minimal API when the type has a TryParse
    /// (IParsable&lt;T&gt;, TryParse(string, IFormatProvider, out T) or TryParse(string, out T), as ParameterBindingMethodCache finds them),
    /// MVC when its model metadata is not complex (a TypeConverter from string or a TryParse; aspnetcore v11.0.0).
    /// </summary>
    private static bool ReadsOwnText(Type type, bool mvc, Microsoft.AspNetCore.Mvc.ModelBinding.ModelMetadata? metadata) => mvc
        ? metadata is { IsComplexType: false }
        : type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IParsable<>) && i.GetGenericArguments()[0] == type)
            || new[] { new[] { typeof(string), typeof(IFormatProvider), type.MakeByRefType() }, new[] { typeof(string), type.MakeByRefType() } }
                .Any(signature => type.GetMethod("TryParse", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.FlattenHierarchy, signature)?.ReturnType == typeof(bool));

    /// <summary>The value of a declared default: reflection reports the <c>= default</c> of a struct as null.</summary>
    private static object? DefaultOf(Type type, object? declared) =>
        declared ?? (type.IsValueType && Nullable.GetUnderlyingType(type) is null ? System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type) : null);

    /// <summary>C#-like type names for diagnostics (<c>Results&lt;Ok&lt;Item&gt;, NotFound&gt;</c> instead of <c>Results`2</c>).</summary>
    internal static string FriendlyName(Type type)
    {
        if (!type.IsGenericType)
        {
            return type.Name;
        }

        var name = type.Name;
        var tick = name.IndexOf('`', StringComparison.Ordinal);
        return (tick < 0 ? name : name[..tick]) + "<" + string.Join(", ", type.GetGenericArguments().Select(FriendlyName)) + ">";
    }

    private static (Type ElementType, bool Repeated) UnwrapCollection(Type type)
    {
        if (type == typeof(string) || type == typeof(byte[]))
        {
            return (type, false);
        }

        if (type.IsArray)
        {
            return (type.GetElementType()!, true);
        }

        if (type.IsGenericType)
        {
            var def = type.GetGenericTypeDefinition();
            if (def == typeof(IEnumerable<>) || def == typeof(IReadOnlyList<>) || def == typeof(IList<>) || def == typeof(List<>) || def == typeof(IReadOnlyCollection<>) || def == typeof(ICollection<>))
            {
                return (type.GetGenericArguments()[0], true);
            }
        }

        return (type, false);
    }

    /// <summary>A parameter's declared enum default as the client holds it: the integer, or the name the server writes for it in a name domain.</summary>
    private static Contract.JsonValue EnumDefault(EnumShape? shape, object value, Type enumType)
    {
        var text = Convert.ToString(Convert.ChangeType(value, Enum.GetUnderlyingType(enumType), System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture)!;
        return shape?.NameDomain == true && shape.Members.FirstOrDefault(m => m.Value == text) is { } member
            ? new JsonStringValue { Value = member.SerializedName ?? member.Name }
            : new Contract.JsonNumberValue { Text = text };
    }

    private static Contract.JsonValue? ToJsonValue(object value)
    {
        try
        {
            var node = JsonSerializer.SerializeToNode(value, TisiliaJson.Plain);
            return node is null ? new JsonNullValue() : FromNode(node);
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static Contract.JsonValue FromNode(JsonNode node) => node switch
    {
        JsonObject o => new JsonObjectValue { Entries = o.Select(kv => new JsonObjectEntry { Name = kv.Key, Value = kv.Value is null ? new JsonNullValue() : FromNode(kv.Value) }).ToList() },
        JsonArray a => new JsonArrayValue { Items = a.Select(i => i is null ? new JsonNullValue() : FromNode(i)).ToList() },
        System.Text.Json.Nodes.JsonValue v when v.GetValueKind() == JsonValueKind.String => new JsonStringValue { Value = v.GetValue<string>() },
        System.Text.Json.Nodes.JsonValue v when v.GetValueKind() == JsonValueKind.Number => new JsonNumberValue { Text = v.ToJsonString() },
        System.Text.Json.Nodes.JsonValue v when v.GetValueKind() == JsonValueKind.True => new JsonBooleanValue { Value = true },
        System.Text.Json.Nodes.JsonValue v when v.GetValueKind() == JsonValueKind.False => new JsonBooleanValue { Value = false },
        _ => new JsonNullValue(),
    };
}
