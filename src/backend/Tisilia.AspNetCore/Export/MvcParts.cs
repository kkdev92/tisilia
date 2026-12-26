using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Validation;

namespace Tisilia.AspNetCore.Export;

/// <summary>
/// The parts MVC reads requests and writes responses with, as this application registered them: formatters, model binders, value
/// providers and the factory of client errors. An application can replace each of them. What the contract does not describe is noted,
/// and said once for all the operations it concerns.
/// </summary>
internal sealed class MvcParts
{
    private readonly IServiceProvider _services;
    private readonly MvcOptions _mvc;
    private readonly IModelMetadataProvider? _metadata;
    private readonly List<JsonSerializerOptions> _json;
    private readonly List<(string Code, string Rule, string Message, string Fix, List<string> Operations)> _notes = [];
    private string? _clientErrors;

    /// <summary><paramref name="json"/>: the options of AddJsonOptions.</summary>
    public MvcParts(IServiceProvider services, JsonSerializerOptions json)
    {
        _services = services;
        _mvc = services.GetService<IOptions<MvcOptions>>()?.Value ?? new MvcOptions();
        _metadata = services.GetService<IModelMetadataProvider>();
        _json = [json];
        foreach (var options in _mvc.OutputFormatters.OfType<SystemTextJsonOutputFormatter>().Select(f => f.SerializerOptions)
            .Concat(_mvc.InputFormatters.OfType<SystemTextJsonInputFormatter>().Select(f => f.SerializerOptions)))
        {
            if (!_json.Exists(known => SameJson(known, options)))
            {
                _json.Add(options);
            }
        }
    }

    /// <summary>
    /// The options that a System.Text.Json formatter reads or writes with, and the name of their profile. AddJsonOptions names those of
    /// the two formatters that AddMvcCore adds, and of no other (MvcCoreMvcOptionsSetup, aspnetcore v11.0.0): one that the application
    /// constructed has its own, numbered in the order of the output and then the input formatters.
    /// </summary>
    public (JsonSerializerOptions Options, string Profile) Json(JsonSerializerOptions formatter)
    {
        var index = _json.FindIndex(known => SameJson(known, formatter));
        return (_json[index], index switch { 0 => "mvc", 1 => "mvc.formatter", _ => "mvc.formatter." + index });
    }

    /// <summary>
    /// Whether two options read and write the same JSON. MVC's output formatter has a copy of the options of AddJsonOptions, with an
    /// encoder of its own where they name none (SystemTextJsonOutputFormatter.CreateFormatter): the encoder decides how a character is
    /// escaped, not which one is read.
    /// </summary>
    private static bool SameJson(JsonSerializerOptions first, JsonSerializerOptions second) => ReferenceEquals(first, second)
        || (first.MaxDepth == second.MaxDepth && first.AllowTrailingCommas == second.AllowTrailingCommas && first.ReadCommentHandling == second.ReadCommentHandling
            && first.Converters.SequenceEqual(second.Converters) && ProfileContext.DescribeTypesAlike(first, second));

    /// <summary>
    /// The formatter that writes a type for a client that asks for a media type, the first that can (DefaultOutputFormatterSelector), and
    /// the media type it writes: one for application/vnd.example+json alone writes that for application/json as well, because a type with
    /// the suffix counts as a part of it (MediaType.IsSubsetOf, aspnetcore v11.0.0). No formatter when none says so.
    /// </summary>
    public (IOutputFormatter? Formatter, string Media) Writer(string media, Type type)
    {
        foreach (var formatter in _mvc.OutputFormatters)
        {
            if (formatter is IApiResponseTypeMetadataProvider writes && writes.GetSupportedContentTypes(media, type) is { Count: > 0 } written)
            {
                return (formatter, HttpRules.ParseMediaType(written[0])?.Essence ?? media);
            }
        }

        return (null, media);
    }

    /// <summary>
    /// Whether MVC answers a null value with 204: HttpNoContentOutputFormatter, which MvcCoreMvcOptionsSetup adds first, takes one in
    /// every media type while TreatNullValueAsNoContent is on. A formatter before it writes the null as a body.
    /// </summary>
    public bool NullIsNoContent(IOutputFormatter? writer) =>
        _mvc.OutputFormatters.TakeWhile(f => f != writer).Any(f => f is HttpNoContentOutputFormatter { TreatNullValueAsNoContent: true });

    /// <summary>A formatter of another serializer writes the JSON of an operation, or System.Text.Json's in a media type of its own: the client receives its bytes.</summary>
    public void NoteWriter(IOutputFormatter writer, string media, string operation) => Note(TisiliaCodes.PipelineOrResultClosure, "SV29", writer is SystemTextJsonOutputFormatter
            ? $"{NameOf(writer)} writes the JSON of these actions as {media}, also for a client that asks for application/json: the contract does not describe that media type, so the client receives the bytes"
            : $"{NameOf(writer)} writes the JSON of these actions, and not System.Text.Json's formatter: the contract does not describe what it writes, so the client receives the bytes",
        writer is SystemTextJsonOutputFormatter
            ? $"to have the client decode the values, have the formatter write only the types it is for (override CanWriteType), or put application/json before {media} in its SupportedMediaTypes"
            : "to have the client decode the values, leave application/json to System.Text.Json: take the formatter out of MvcOptions.OutputFormatters (AddNewtonsoftJson() puts one there) and give its settings to AddJsonOptions(…)", operation);

    /// <summary>A formatter of another serializer reads the JSON of an operation: the client sends the bytes it is given.</summary>
    public void NoteReader(IInputFormatter reader, string operation) => Note(TisiliaCodes.MediaTypeInvalid, "SV29",
        $"{NameOf(reader)} reads the JSON of these actions, and not System.Text.Json's formatter: the contract does not describe what it reads, so the client sends the bytes it is given",
        "to have the client encode the values, leave application/json to System.Text.Json: take the formatter out of MvcOptions.InputFormatters (AddNewtonsoftJson() puts one there) and give its settings to AddJsonOptions(…)", operation);

    /// <summary>
    /// A value that MVC reads from the route, the query string or a form, when it asks a value provider of the application before its own:
    /// the first that has the value gives it (CompositeValueProvider).
    /// </summary>
    public void NoteValueProviders(BindingSource source, string operation)
    {
        var own = source == BindingSource.Path ? typeof(RouteValueProviderFactory) : source == BindingSource.Form ? typeof(FormValueProviderFactory)
            : source == BindingSource.Query || source == BindingSource.ModelBinding ? typeof(QueryStringValueProviderFactory) : null;
        var asked = own is null ? [] : _mvc.ValueProviderFactories.TakeWhile(f => f.GetType() != own).Where(f => !IsFrameworks(f)).Select(NameOf).Distinct(StringComparer.Ordinal).ToList();
        if (asked.Count > 0)
        {
            Note(TisiliaCodes.ParameterRouteMismatch, "SV30",
                $"MVC asks a value provider of the application ({string.Join(", ", asked)}, in MvcOptions.ValueProviderFactories) for values of these actions before its own: the contract has the names and texts that MVC's own reads",
                "add the factory after MVC's own when it only supplies further values; else give a value the name it is read under ([FromQuery(Name = \"…\")]), or declare what is read with WithTisiliaRequestReads(…)", operation);
        }
    }

    /// <summary>The name of the application's IClientErrorFactory, which writes the status code results of 400 and above; null for MVC's own.</summary>
    public string? ClientErrorFactory
    {
        get
        {
            if (_clientErrors is null)
            {
                // the filter that calls it is created with the services of a request
                using var scope = _services.CreateScope();
                _clientErrors = scope.ServiceProvider.GetService<IClientErrorFactory>() is { } factory && !IsFrameworks(factory) ? NameOf(factory) : "";
            }

            return _clientErrors.Length > 0 ? _clientErrors : null;
        }
    }

    /// <summary>A status code result that no declaration names a type for.</summary>
    public void NoteClientErrors(string operation) => Note(TisiliaCodes.PipelineOrResultClosure, "SV34",
        $"{ClientErrorFactory}, the application's IClientErrorFactory, writes the bodies of the status code results of 400 and above (NotFound(), StatusCode(503)) of these actions: the contract has the ProblemDetails that MVC's own factory writes",
        "name the type it writes with [ProducesErrorResponseType(typeof(T))] on the controller or its assembly, typeof(ProblemDetails) included, or with [ProducesResponseType<T>(status)]", operation);

    /// <summary>The parameters MVC binds for an action: its own, and the properties of its controller.</summary>
    public static IEnumerable<ParameterDescriptor> Parameters(ActionDescriptor action) => action.Parameters.Concat(action.BoundProperties);

    /// <summary>
    /// The binder that a provider of the application supplies for a value, as MVC creates it for the first request
    /// (ControllerBinderDelegateProvider, aspnetcore v11.0.0); null where a binder of MVC reads it. <paramref name="parameter"/>: the
    /// value is this whole parameter.
    /// </summary>
    public static IModelBinder? SuppliedBinder(IServiceProvider services, ModelMetadata value, ParameterDescriptor? parameter) => Supplied(services, value, parameter?.BindingInfo, parameter);

    private static IModelBinder? Supplied(IServiceProvider services, ModelMetadata value, BindingInfo? binding, object? token)
    {
        if (services.GetService<IOptions<MvcOptions>>()?.Value.ModelBinderProviders.All(IsFrameworks) != false)
        {
            return null;
        }

        try
        {
            return services.GetRequiredService<IModelBinderFactory>().CreateBinder(new ModelBinderFactoryContext { Metadata = value, BindingInfo = binding, CacheToken = token }) is { } binder && !IsFrameworks(binder) ? binder : null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null; // the action fails the same way when it is called
        }
    }

    /// <summary>
    /// The binders of the application's providers that read a parameter, a value of its model or an item of a list, except those whose
    /// reads the contract has: <paramref name="isDeclared"/>, for a parameter or a value of its model.
    /// </summary>
    public void NoteBinders(ActionDescriptor action, Func<Type, bool> isDeclared, string operation)
    {
        if (_metadata is null || _mvc.ModelBinderProviders.All(IsFrameworks))
        {
            return;
        }

        var found = new SortedSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<(Type?, string?, Type, bool)>();
        foreach (var parameter in Parameters(action))
        {
            var metadata = MvcModels.Metadata(parameter, _metadata);
            var source = parameter.BindingInfo?.BindingSource ?? metadata.BindingSource;
            if (source != BindingSource.Services && source != BindingSource.Special)
            {
                Walk(metadata, parameter.BindingInfo, parameter, whole: true);
            }
        }

        foreach (var binder in found)
        {
            Note(TisiliaCodes.ParameterRouteMismatch, "SV30",
                $"{binder}, which a provider of the application supplies (MvcOptions.ModelBinderProviders), reads values of these actions: the contract has the texts that MVC's own binder reads",
                $"declare what it reads for a parameter or a value of a model, options.CustomBinding.ModelBinder<{binder}>(reads => reads.Query<string>(RequestReads.ModelName)); the contract cannot describe the items of a list or a header that it reads", operation);
        }

        // whole: a parameter, or a value of its model, which the contract has as a parameter of its own
        void Walk(ModelMetadata value, BindingInfo? binding, ParameterDescriptor? parameter, bool whole)
        {
            if (!visited.Add((value.ContainerType, value.Name, value.ModelType, whole)))
            {
                return;
            }

            if (Supplied(_services, value, binding, parameter) is { } own)
            {
                if (!whole || !isDeclared(own.GetType()) || (parameter is null && !MvcModelParameters.IsValue(value)))
                {
                    found.Add(NameOf(own));
                }

                return;
            }

            var source = binding?.BindingSource ?? value.BindingSource;
            if (binding?.BinderType is not null || value.BinderType is not null || source == BindingSource.Body)
            {
                return; // [ModelBinder] reads the value itself, and a formatter reads a body
            }

            if (source == BindingSource.Header)
            {
                // the text of a header is read as a value of the type from anywhere is (HeaderModelBinderProvider)
                Walk(_metadata.GetMetadataForType(value.ModelType), new BindingInfo { BindingSource = BindingSource.ModelBinding }, null, whole: false);
            }
            else if (value.ElementMetadata is { } item)
            {
                Walk(item, null, null, whole: false);
            }
            else if (value.IsComplexType)
            {
                foreach (var property in value.Properties)
                {
                    Walk(MvcModels.BoundThrough(value, property), null, null, whole);
                }
            }
        }
    }

    /// <summary>Reports what was noted.</summary>
    public void Report(DiagnosticBag bag)
    {
        foreach (var (code, rule, message, fix, operations) in _notes)
        {
            bag.Warning(code, rule, "/operations", message, operations, fix);
        }
    }

    private void Note(string code, string rule, string message, string fix, string operation)
    {
        var index = _notes.FindIndex(n => n.Message == message);
        if (index < 0)
        {
            _notes.Add((code, rule, message, fix, [operation]));
        }
        else if (!_notes[index].Operations.Contains(operation))
        {
            _notes[index].Operations.Add(operation);
        }
    }

    private static string NameOf(object part) => TisiliaContractExporter.FriendlyName(part.GetType());

    private static bool IsFrameworks(object part) => part.GetType().Assembly == typeof(MvcOptions).Assembly;
}
