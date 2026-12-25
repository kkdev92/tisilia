using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Metadata;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;

namespace Tisilia.AspNetCore.Export;

/// <summary>What MVC does with a request that has no value for a parameter or for a member of a model.</summary>
internal enum Omission
{
    /// <summary>The answer is a 400: the client has to send the value.</summary>
    Refused,

    /// <summary>The action runs with a value that the application wrote down, with an empty collection or with null.</summary>
    Allowed,

    /// <summary>The action runs with the default of a value type, 0 or false, and nothing says that the application means it: the contract asks for the value.</summary>
    Unnamed,
}

/// <summary>
/// How MVC binds a model from the values of a request (ComplexObjectModelBinder, aspnetcore v11.0.0): it constructs the model, a record
/// with the defaults its constructor declares, sets the members the request names, and validates the result. A member that is left out
/// keeps the value the model starts with.
/// </summary>
internal static class MvcModels
{
    /// <summary>The metadata MVC binds a parameter of an action, or a property of its controller, by.</summary>
    public static ModelMetadata Metadata(ParameterDescriptor parameter, IModelMetadataProvider provider) => (parameter, provider) switch
    {
        (IParameterInfoParameterDescriptor { ParameterInfo: { } info }, ModelMetadataProvider own) => own.GetMetadataForParameter(info),
        (IPropertyInfoParameterDescriptor { PropertyInfo: { ReflectedType: { } controller } info }, _) => provider.GetMetadataForProperty(controller, info.Name),
        _ => provider.GetMetadataForType(parameter.ParameterType),
    };

    /// <summary>What binds a property: the parameter of a record's constructor that has its name and type, else the property itself.</summary>
    public static ModelMetadata BoundThrough(ModelMetadata model, ModelMetadata property) =>
        model.BoundConstructor?.BoundConstructorParameters?.FirstOrDefault(p => SameMember(p, property)) ?? property;

    /// <summary>
    /// ComplexObjectModelBinder.CanBindItem: <c>[BindNever]</c>, <c>[Bind("…")]</c> and a property without a public setter leave a member
    /// out, except a mutable object without a setter, which is updated in place.
    /// </summary>
    public static bool CanBind(ModelMetadata model, ModelMetadata member, Func<ModelMetadata, bool>? filter) =>
        model.PropertyFilterProvider?.PropertyFilter?.Invoke(member) != false && filter?.Invoke(member) != false && member.IsBindingAllowed
        && (member.MetadataKind != ModelMetadataKind.Property || !member.IsReadOnly || !member.ModelType.IsValueType && !member.ModelType.IsArray && member.ModelType != typeof(string));

    /// <summary>The model before the request's values are set, or null when its own code cannot build one here.</summary>
    public static object? Start(ModelMetadata model)
    {
        try
        {
            // the invoker takes the declared default of a parameter whose value is null
            return model.BoundConstructor is { BoundConstructorInvoker: { } construct, BoundConstructorParameters: { } parameters }
                ? construct(new object?[parameters.Count])
                : model.ModelType is { IsAbstract: false } type && type.GetConstructor(Type.EmptyTypes) is not null ? Activator.CreateInstance(type) : null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>What a member holds in the model before the request's values are set; null when that is not known.</summary>
    public static object? StartValue(ModelMetadata model, ModelMetadata member, object? start)
    {
        var property = member.MetadataKind == ModelMetadataKind.Property ? member : model.Properties.FirstOrDefault(p => SameMember(member, p));
        try
        {
            return start is null ? null : property?.PropertyGetter?.Invoke(start);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// The parameter of a record's constructor that declares a default. The compiler holds it as a constant; a property's initializer is
    /// code, whose value can change from one start of the server to the next, so the contract names only the former.
    /// </summary>
    public static ParameterInfo? DeclaredDefault(ModelMetadata model, ModelMetadata member) => member.MetadataKind != ModelMetadataKind.Parameter ? null
        : model.ModelType.GetConstructors().Select(c => c.GetParameters()).Where(p => p.Length == model.BoundConstructor?.BoundConstructorParameters?.Count)
            .SelectMany(p => p).FirstOrDefault(p => p.HasDefaultValue && p.Name == member.ParameterName && p.ParameterType == member.ModelType);

    /// <summary>
    /// A parameter of the action, or a property of its controller, without a value (ParameterBinder, aspnetcore v11.0.0): a collection is
    /// bound as an empty one, unless the parameter declares a default, and validated as such; anything else is validated as null, and
    /// only then does the action get the declared default. <paramref name="validated"/>: an invalid model is answered with a 400.
    /// </summary>
    public static Omission OfParameter(ModelMetadata parameter, Type? item, bool hasDefault, bool validated)
    {
        var bound = item is not null && !hasDefault ? Array.CreateInstance(item, 0) : null;
        // FormFileModelBinder does not look at [BindRequired] once it has a collection
        if ((parameter.IsBindingRequired && (bound is null || item != typeof(IFormFile))) || (validated && (bound is not null || parameter.IsRequired) && !IsValid(parameter, bound, null)))
        {
            return Omission.Refused;
        }

        return validated && !parameter.IsReferenceOrNullableType && !hasDefault ? Omission.Unnamed : Omission.Allowed;
    }

    /// <summary>
    /// A member of a model without a value: it keeps <paramref name="value"/>, what the model starts it with, which is then validated.
    /// <paramref name="needed"/>: the model itself has to be in the request, and the contract cannot say that one of its members is enough.
    /// </summary>
    public static Omission OfMember(ModelMetadata model, ModelMetadata member, object? value, object? start, bool needed, bool validated)
    {
        if (member.IsBindingRequired || (validated && !StartsValid(model, member, value, start, new HashSet<object>(ReferenceEqualityComparer.Instance))))
        {
            return Omission.Refused;
        }

        // nothing tells a property that the model sets to 0 from one that it does not set; the default of a record's constructor is written down
        var unnamed = !member.IsReferenceOrNullableType && (value is null || value.Equals(RuntimeHelpers.GetUninitializedObject(value.GetType()))) && DeclaredDefault(model, member) is null;
        return validated && (unnamed || (needed && member.IsRequired && !member.IsEnumerableType)) ? Omission.Unnamed : Omission.Allowed;
    }

    /// <summary>
    /// Whether the value a member starts with passes the validation of the whole model (ValidationVisitor, aspnetcore v11.0.0), which takes in
    /// the members and items of that value too, except where <c>[ValidateNever]</c> stands. A <c>[BindRequired]</c> inside the value asks for
    /// nothing: MVC does not bind a member that is a model until the request names one of its members.
    /// </summary>
    private static bool StartsValid(ModelMetadata model, ModelMetadata member, object? value, object? start, HashSet<object> path) =>
        member.PropertyValidationFilter?.ShouldValidateEntry(new ValidationEntry(member, member.Name!, value), new ValidationEntry(model, "", start)) == false
        || IsValidWithin(member, value, start, path);

    // path: the values from the model down to this one; a value that holds itself is visited once
    private static bool IsValidWithin(ModelMetadata metadata, object? value, object? container, HashSet<object> path)
    {
        if (metadata.HasValidators == false)
        {
            return true;
        }

        if (!IsValid(metadata, value, container))
        {
            return false;
        }

        if (value is null || !metadata.ValidateChildren || path.Count == 32 || !path.Add(value))
        {
            return true;
        }

        var valid = metadata.IsEnumerableType
            ? metadata.ElementMetadata is not { } item || Items(value).All(i => IsValidWithin(item, i, null, path))
            : metadata.Properties.Select(p => BoundThrough(metadata, p)).All(m => StartsValid(metadata, m, StartValue(metadata, m, value), value, path));
        path.Remove(value);
        return valid;

        static List<object?> Items(object collection)
        {
            try
            {
                return [.. ((IEnumerable)collection).Cast<object?>().Take(256)];
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                return [];
            }
        }
    }

    /// <summary>What the validation attributes of a value say about it (DataAnnotationsModelValidator, aspnetcore v11.0.0).</summary>
    private static bool IsValid(ModelMetadata metadata, object? value, object? container)
    {
        try
        {
            var context = new ValidationContext(container ?? value ?? metadata, serviceProvider: null, items: null) { DisplayName = metadata.GetDisplayName(), MemberName = metadata.Name };
            return metadata.ValidatorMetadata.OfType<ValidationAttribute>().All(a => a.GetValidationResult(value, context) == ValidationResult.Success);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // an attribute that asks for a service of the request has no answer here
            return !metadata.IsRequired;
        }
    }

    /// <summary>
    /// What the members of a member that is itself a model start with, once the request names one of them. A record is constructed anew;
    /// another model is updated where it is, or constructed when there is none.
    /// </summary>
    public static object? NestedStart(ModelMetadata member, object? value) => member.BoundConstructor is null && value is not null ? value : Start(member);

    private static bool SameMember(ModelMetadata parameter, ModelMetadata property) =>
        string.Equals(parameter.ParameterName, property.PropertyName, StringComparison.Ordinal) && parameter.ModelType == property.ModelType;
}

/// <summary>
/// The models that an MVC action, or its controller, binds value by value from the query string, headers and the route. ApiExplorer
/// describes each property of such a model as a parameter of its own (DefaultApiDescriptionProvider, aspnetcore v11.0.0), but not as
/// the binder reads it: the names lack the prefix of a parameter's model, a record's properties lack what is declared on its
/// constructor's parameters, and members the binder never sets are there too.
/// </summary>
internal sealed class MvcModelParameters
{
    /// <summary>
    /// A value of a model. <paramref name="Name"/>: the name MVC reads it under. <paramref name="Metadata"/>: what binds it, a property or
    /// a parameter of a record's constructor. <paramref name="Bound"/>: whether MVC sets it at all. <paramref name="Default"/>: the
    /// parameter whose declared default the model starts it with.
    /// </summary>
    internal sealed record Value(string Name, ModelMetadata Metadata, BindingSource? Source, bool Bound, Omission Omission, ParameterInfo? Default);

    private readonly Dictionary<(ParameterDescriptor Model, string Name), Value> _values = [];
    private readonly bool _validated;

    /// <summary>
    /// Models that take values of other parameters when a request has none of their own: the model's name, and the names those values have.
    /// </summary>
    public List<(string Model, string[] Names)> Fallbacks { get; } = [];

    public MvcModelParameters(IReadOnlyList<ApiParameterDescription> parameters, IModelMetadataProvider provider, bool validated)
    {
        _validated = validated;
        // each model, with the prefix its binding names (an empty one is the root)
        var models = new Dictionary<ParameterDescriptor, string?>();
        foreach (var p in parameters)
        {
            if (p.ParameterDescriptor is not { } model || models.ContainsKey(model) || p.ModelMetadata?.MetadataKind != ModelMetadataKind.Property
                || p.Source == BindingSource.Form || p.Source == BindingSource.FormFile)
            {
                continue;
            }

            var metadata = MvcModels.Metadata(model, provider);
            if (!IsValue(metadata))
            {
                models.Add(model, model.BindingInfo?.BinderModelName ?? metadata.BinderModelName);
                var described = metadata.MetadataKind != ModelMetadataKind.Property ? "" : string.IsNullOrEmpty(model.BindingInfo?.BinderModelName) ? model.Name : model.BindingInfo.BinderModelName;
                Walk(model, metadata, described, "", model.BindingInfo?.BindingSource, model.BindingInfo?.BindingSource ?? metadata.BindingSource, true, MvcModels.Start(metadata), metadata.IsBindingRequired, model.BindingInfo?.PropertyFilterProvider?.PropertyFilter, []);
            }
        }

        // ParameterBinder reads a model under the prefix its binding names; else under the parameter's name when a key of the request is that
        // name or starts with it, and at the root when none does. The client writes the parameter's name wherever a key of the operation can
        // have that effect, and where the model has a name in common with another parameter
        var keys = new List<(ParameterDescriptor? Owner, string Name, BindingSource Source)>();
        foreach (var p in parameters.Where(p => p.Source == BindingSource.Query || p.Source == BindingSource.ModelBinding || p.Source == BindingSource.Path))
        {
            if (Find(p) is not { } value) { keys.Add((p.ParameterDescriptor, p.Name, p.Source)); }
            else if (value.Bound && value.Source != BindingSource.Header) { keys.Add((p.ParameterDescriptor, ModelNames.CreatePropertyModelName(models[p.ParameterDescriptor], value.Name), p.Source)); }
        }

        var prefixes = models.ToDictionary(m => m.Key, m => m.Value ?? (m.Key is IPropertyInfoParameterDescriptor
            || keys.Any(k => Reads(m.Key, k.Source) && IsPrefix(m.Key.Name, k.Name)) || Shared(m.Key, k => k.Name).Length > 0 ? m.Key.Name : ""));
        foreach (var model in models.Where(m => m.Value is null).Select(m => m.Key))
        {
            // without a key of its own in the request the model is read at the root, where these still are
            var shared = Shared(model, k => k.Owner is not null && models.TryGetValue(k.Owner, out var named) && named is null ? ModelNames.CreatePropertyModelName(prefixes[k.Owner], k.Name) : k.Name);
            if (shared.Length > 0) { Fallbacks.Add((model.Name, shared)); }
        }

        foreach (var (key, value) in _values.Where(v => v.Value.Source != BindingSource.Header).ToList())
        {
            _values[key] = value with { Name = ModelNames.CreatePropertyModelName(prefixes[key.Model], value.Name) };
        }

        // the values of other parameters that the model reads at the root, by the name they are sent under
        string[] Shared(ParameterDescriptor model, Func<(ParameterDescriptor? Owner, string Name, BindingSource Source), string> sent) =>
            [.. keys.Where(o => o.Owner != model && Reads(model, o.Source)).Select(sent).Where(name => keys.Any(k => k.Owner == model && string.Equals(k.Name, name, StringComparison.OrdinalIgnoreCase)))];
    }

    /// <summary>The value ApiExplorer describes with this parameter; null when it is not a member of a model.</summary>
    public Value? Find(ApiParameterDescription p) => p.ParameterDescriptor is { } model ? _values.GetValueOrDefault((model, p.Name)) : null;

    /// <summary>DefaultApiDescriptionProvider describes these as one parameter, and the members of every other type one by one.</summary>
    public static bool IsValue(ModelMetadata metadata) => metadata.IsEnumerableType || !metadata.IsComplexType || metadata.Properties.Count == 0;

    /// <summary>PrefixContainer.ContainsPrefix.</summary>
    private static bool IsPrefix(string prefix, string key) => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && (key.Length == prefix.Length || key[prefix.Length] is '.' or '[');

    /// <summary>Whether a value of the request is among those a model is read from: a declared source leaves the others out.</summary>
    private static bool Reads(ParameterDescriptor model, BindingSource source) =>
        model.BindingInfo?.BindingSource is not { } declared || declared == BindingSource.ModelBinding || declared == source || (declared == BindingSource.Query && source == BindingSource.ModelBinding);

    // described: the name ApiExplorer gives the model's members; own: the source the model itself declares, which its cycles are told by;
    // needed: the server refuses a request that has none of the members
    private void Walk(ParameterDescriptor owner, ModelMetadata model, string described, string name, BindingSource? own, BindingSource? source, bool bound, object? start, bool needed,
        Func<ModelMetadata, bool>? filter, HashSet<(Type?, string?, BindingSource?)> visited)
    {
        foreach (var property in model.Properties)
        {
            var member = MvcModels.BoundThrough(model, property);
            var describedName = ModelNames.CreatePropertyModelName(described, string.IsNullOrEmpty(property.BinderModelName) ? property.PropertyName! : property.BinderModelName);
            var field = member.BinderModelName ?? member.Name!;
            var memberSource = member.BindingSource ?? source;
            // HeaderModelBinder reads a header under the member's own name, wherever the model is
            var memberName = memberSource == BindingSource.Header ? field : ModelNames.CreatePropertyModelName(name, field);
            var memberBound = bound && MvcModels.CanBind(model, member, filter);
            var value = MvcModels.StartValue(model, member, start);
            var cycle = (property.ContainerType, property.PropertyName, own);
            if (property.BindingSource?.IsGreedy != true && !IsValue(property) && visited.Add(cycle))
            {
                // a member that is a model stays null until the request names one of its own members
                Walk(owner, member, describedName, memberName, property.BindingSource, memberSource, memberBound, MvcModels.NestedStart(member, value),
                    member.IsBindingRequired || (value is null && _validated && member.IsRequired), null, visited);
                visited.Remove(cycle);
                continue;
            }

            var omission = MvcModels.OfMember(model, member, value, start, needed, _validated);
            _values.TryAdd((owner, describedName), new Value(memberName, member, memberSource, memberBound, omission, omission == Omission.Allowed ? MvcModels.DeclaredDefault(model, member) : null));
        }
    }
}
