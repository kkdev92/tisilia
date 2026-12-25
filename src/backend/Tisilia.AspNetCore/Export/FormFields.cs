using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Metadata;
using Tisilia.Contract;
using Tisilia.Generator.Building;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Validation;

namespace Tisilia.AspNetCore.Export;

public sealed partial class TisiliaContractExporter
{
    // FormValueProviderFactory reads form values with CultureInfo.CurrentCulture (aspnetcore v11.0.0)
    private const string MvcValueBinder = "MVC binds this form value through the type's TypeConverter or TryParse with the request culture";

    private static bool IsDictionary(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() is var definition
        && (definition == typeof(Dictionary<,>) || definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>))
        || type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDictionary<,>));

    /// <summary>
    /// Adds what a parameter bound from the form reads; <paramref name="everyFile"/> receives the fields the server fills with every file of
    /// the request (a minimal API's IFormFileCollection). True when the request has to have one of the parameter's fields though each of
    /// them can be left out: a minimal API makes no model from a form without its fields, and passes null to a parameter that is not
    /// nullable (FormDataMapper, aspnetcore v11.0.0).
    /// </summary>
    private static bool AddFormFields(ApiParameterDescription parameter, bool mvc, bool apiController, IReadOnlyList<IParameterBindingMetadata> bindings, Func<ClrTypeMapper> mapper,
        IModelMetadataProvider? modelMetadata, ContractBuilder builder, DiagnosticBag bag, string operationId, string path, List<FormField> fields, List<FormField> everyFile)
    {
        var count = 0;
        if (mvc && parameter.ModelMetadata?.MetadataKind == ModelMetadataKind.Property)
        {
            AddMvcModel();
            return false;
        }

        var info = (parameter.ParameterDescriptor as IParameterInfoParameterDescriptor)?.ParameterInfo;
        var parameterType = ParameterClrType(parameter, mvc);
        var (element, repeated) = UnwrapCollection(parameterType);
        if (parameterType == typeof(IFormFileCollection)) { element = typeof(IFormFile); repeated = true; }
        var omission = !mvc || parameter.ModelMetadata is null ? (Omission?)null : MvcModels.OfParameter(parameter.ModelMetadata, repeated ? element : null, info?.HasDefaultValue == true, apiController);
        var required = omission is { } omitted ? omitted != Omission.Allowed : parameter.IsRequired;
        if (parameterType.IsArray && parameterType.GetArrayRank() != 1) { Unsupported("multidimensional form arrays need an explicit binding"); return false; }
        if (!mvc && repeated && element == typeof(IFormFile) && parameterType != typeof(IFormFileCollection))
        {
            Unsupported("root file collections require IFormFileCollection; named collections belong on a model"); return false;
        }
        var rootIndexed = !mvc && repeated && parameterType != typeof(IFormFileCollection) && !parameterType.IsArray;
        // RequestDelegateFactory binds a parameter whose type, or array element type, has a TryParse (IParsable<T> included) through it,
        // and a string or a string array as it is, as it binds a query value, not through the form mapper, and records that as HasTryParse
        // (useSimpleBinding, aspnetcore v11.0.0).
        // ApiExplorer describes the parameter from that record, so it is always there for a minimal API.
        var binding = mvc ? null : bindings.FirstOrDefault(b => ReferenceEquals(b.ParameterInfo, info));
        if (TryLeaf(element, parameter.Name, repeated, indexed: rootIndexed, required, fields,
            mvc && parameter.ModelMetadata?.ConvertEmptyStringToNull != false, info?.HasDefaultValue == true && omission != Omission.Refused, info?.DefaultValue,
            rootIndexed ? "" : null, simpleBinding: binding?.HasTryParse,
            ownParser: mvc && (repeated ? parameter.ModelMetadata?.ElementMetadata : parameter.ModelMetadata)?.IsComplexType == false,
            needsItem: omission == Omission.Refused))
        {
            // RequestDelegateFactory binds an IFormFileCollection parameter to form.Files, every file whatever its name; MVC's
            // FormFileModelBinder picks the files of its own name, ignoring case (aspnetcore v11.0.0)
            if (!mvc && parameterType == typeof(IFormFileCollection)) { everyFile.Add(fields[^1]); }
            return false;
        }
        if (mvc)
        {
            // a type MVC reads from one value (a TypeConverter or a TryParse) is not a model
            if (parameter.ModelMetadata?.IsComplexType == false) { Unsupported(MvcValueBinder); return false; }
            AddMvcModel();
            return false;
        }
        if (binding is null) { Unsupported("the endpoint does not record how it binds this parameter"); return false; }
        if (binding.HasTryParse)
        {
            Unsupported("its type parses the form value with its own TryParse, which the contract cannot describe; use a builtin scalar, a type with a registered codec (the additional codecs) or a model"); return false;
        }
        // FormDataMapper reads complex parameters at the form root, including root collections and dictionaries.
        if (TryMap(parameterType, parameter.Name, required, fields, wireName: "")) { return false; }
        if (repeated) { AddObject(element, parameter.Name, true, required, fields, [], 0, ""); return false; }
        Walk(parameterType, "", fields, [], 0);
        // the default of a struct is a value, so the handler gets one from a form without its fields too
        return required && !parameterType.IsValueType;

        // simpleBinding: whether RequestDelegateFactory reads this root value through the type's TryParse (false: the form mapper reads it;
        // null: the endpoint does not say). ownParser: an MVC root value whose model metadata is not complex, which MVC reads through the
        // type's TypeConverter or TryParse. needsItem: whether the server refuses a collection without a value.
        bool TryLeaf(Type type, string name, bool many, bool indexed, bool needed, List<FormField> target, bool rejectBlank = false, bool hasDefault = false, object? defaultValue = null, string? wireName = null, bool? simpleBinding = false, bool ownParser = false, bool needsItem = false)
        {
            defaultValue = hasDefault ? DefaultOf(type, defaultValue) : null;
            type = Nullable.GetUnderlyingType(type) ?? type;
            var file = type == typeof(IFormFile);
            var scalar = type == typeof(DateTime) ? "datetime" : ClrTypeMapper.ScalarNameOf(type);
            // a module type with a parameter grammar (an additional codec) is written as its request codec's canonical text, as a parameter
            // is; MVC reads it with the request culture, so there it is text its own parser reads, like a type no codec describes
            var paired = file || type.IsEnum || scalar is not null || mvc ? null : mapper().PairedParameter(type, path);
            // A type the server reads from one text with its own parser — a minimal API root value through its TryParse, a member through
            // IParsable<T> (ParsableConverter), an MVC value through its TypeConverter or TryParse — is a string the contract does not check.
            var serverParsed = !file && !type.IsEnum && scalar is null && paired is null
                && (mvc ? ownParser : simpleBinding == true || simpleBinding == false && type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IParsable<>) && i.GetGenericArguments()[0] == type));
            if (serverParsed)
            {
                bag.Warning(TisiliaCodes.ParameterRouteMismatch, "SV30", path, $"operation '{operationId}': form field '{name}' is sent as text that the server parses with {FriendlyName(type)}'s own parser; the contract does not describe which texts it accepts, so the client sends any string and the server answers the texts it refuses", [operationId],
                    "to have the client check the value, take a builtin scalar or an additional codec type, or give the type a paired registration (TisiliaOptions.Codecs.AddPaired) whose ParameterGrammarId names the grammar of the text its parser reads");
                scalar = "string";
            }
            if (!file && !type.IsEnum && paired is null && (scalar is null or "bytes" or "json-value" or "datetime-local-wire")) { return false; }
            // MVC reads a builtin scalar with the request culture: the client writes it so that every culture reads the same value
            // or refuses it. Strings, enum names and files read the same in every culture.
            var requestCulture = mvc && !file && !type.IsEnum && scalar != "string";
            if (requestCulture && !HttpRules.RequestCultureScalars.Contains(Builtins.Scalar(scalar!)))
            {
                Unsupported(MvcValueBinder); return true;
            }
            if (paired is not null)
            {
                // RequestDelegateFactory reads a root value or array through the type's TryParse, as it reads a query value. The form mapper
                // reads members and other collections through IParsable<T>.TryParse (ParsableConverter) or Uri.TryCreate(RelativeOrAbsolute)
                // (UriFormDataConverter), with the invariant culture either way (aspnetcore v11.0.0); for these types that is the method a
                // query parameter of the type uses. A type without IParsable<T> is a model to the form mapper (Version).
                if (simpleBinding is null) { Unsupported("the endpoint does not record how it binds this parameter"); return true; }
                if (simpleBinding == false && type != typeof(Uri) && !type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IParsable<>) && i.GetGenericArguments()[0] == type))
                {
                    Unsupported($"the form mapper reads {FriendlyName(type)} as a model, not as one value, because it does not implement IParsable<T>; a [FromForm] {FriendlyName(type)} or {FriendlyName(type)}[] parameter binds through its TryParse");
                    return true;
                }
            }
            var use = file ? null : type.IsEnum ? mapper().Map(type, WireDirection.ServerRead, path, isRoot: false) : paired?.Use ?? builder.Scalar(scalar!, NumberProfile.Strict);
            if (!file && use is null) { return true; }
            if (hasDefault && defaultValue is Enum) { defaultValue = Convert.ChangeType(defaultValue, Enum.GetUnderlyingType(type), System.Globalization.CultureInfo.InvariantCulture); }
            count++;
            target.Add(new FormField
            {
                Name = name,
                Kind = file ? "file" : "value",
                Use = use,
                Repeated = many,
                Indexed = indexed && many,
                WireName = wireName,
                EnumDefinedOnly = mvc && type.IsEnum,
                RequestCulture = requestCulture,
                GrammarId = paired?.Registration.ParameterGrammarId,
                ServerParsed = serverParsed,
                // MVC reads a text without characters or of white space alone as null: a string while ConvertEmptyStringToNull is on, a char and
                // a type with its own parser always (SimpleTypeModelBinder, TryParseModelBinder, aspnetcore v11.0.0)
                RejectBlank = scalar is "string" or "char" && (rejectBlank && !serverParsed || mvc && (serverParsed || scalar == "char")),
                Presence = needed && (!many || indexed || needsItem) ? Presence.Required : Presence.Optional,
                HasServerDefault = hasDefault,
                ServerDefault = !hasDefault ? null : defaultValue is null ? new JsonNullValue() : paired is not null ? paired.Value.Registration.Project?.Invoke(defaultValue) : ToJsonValue(defaultValue),
            });
            return true;
        }

        // FormDataMapper reads a dictionary from name[key], a root one from [key]: the key is the text up to the first ']', parsed with the
        // invariant culture, and keys are gathered ignoring case (DictionaryConverter, FormDataReader.GetKeys, aspnetcore v11.0.0). The
        // client writes each key's canonical text and refuses ']' and keys that are equal ignoring case.
        bool TryMap(Type type, string name, bool needed, List<FormField> target, string? wireName = null)
        {
            if (!type.IsGenericType || type.GetGenericTypeDefinition() is var definition
                && definition != typeof(Dictionary<,>) && definition != typeof(IDictionary<,>) && definition != typeof(IReadOnlyDictionary<,>))
            {
                return false;
            }
            var arguments = type.GetGenericArguments();
            var keyScalar = ClrTypeMapper.ScalarNameOf(arguments[0]);
            if (keyScalar is not ("string" or "int8" or "uint8" or "int16" or "uint16" or "int32" or "uint32" or "int64" or "uint64" or "guid"))
            {
                Unsupported("form dictionary keys must be strings, integers or Guids"); return true;
            }
            var values = new List<FormField>();
            if (!TryLeaf(arguments[1], name, false, indexed: false, true, values) || values is [{ Kind: "file" }])
            {
                Unsupported("form dictionary values must be builtin scalars, enums or values of the additional codec types"); return true;
            }
            if (values is [var value])
            {
                target.Add(value with { Kind = "map", KeyUse = builder.Scalar(keyScalar), WireName = wireName, Presence = needed ? Presence.Required : Presence.Optional });
            }
            return true;
        }

        void AddObject(Type type, string name, bool many, bool needed, List<FormField> target, HashSet<Type> ancestors, int depth, string? wireName = null, bool collectionElement = false)
        {
            var children = new List<FormField>();
            Walk(type, "", children, new HashSet<Type>(ancestors), depth + 1, many || collectionElement);
            count++;
            target.Add(new FormField
            {
                Name = name,
                Kind = "object",
                Fields = children,
                Repeated = many,
                Indexed = many,
                WireName = wireName,
                Presence = needed ? Presence.Required : Presence.Optional
            });
        }

        void AddMember(Type type, string name, bool needed, bool constructor, List<FormField> target, HashSet<Type> ancestors, int depth, bool collectionElement = false)
        {
            var (item, many) = UnwrapCollection(type);
            if (type.IsArray && type.GetArrayRank() != 1) { Unsupported("multidimensional form arrays need an explicit binding"); return; }
            if (type == typeof(IFormFileCollection))
            {
                // the form mapper fills a member IFormFileCollection with every file of the request too (FormDataMapper's IFormFileCollection
                // converter, aspnetcore v11.0.0): exact as the operation's only file field, which the operation checks; in a model
                // collection each item would take them all
                if (collectionElement) { Unsupported("an IFormFileCollection in a model collection receives every file of the request for each item; use single IFormFile members"); return; }
                if (TryLeaf(typeof(IFormFile), name, true, indexed: false, needed, target)) { everyFile.Add(target[^1]); }
                return;
            }
            if (collectionElement && type == typeof(IReadOnlyList<IFormFile>))
            {
                Unsupported("file-list converters always report a value, preventing a surrounding model collection from terminating; use single IFormFile members"); return;
            }
            if (many && item == typeof(IFormFile) && type != typeof(IReadOnlyList<IFormFile>))
            {
                Unsupported("named file collections require IReadOnlyList<IFormFile>"); return;
            }
            if (TryMap(type, name, needed, target) || TryLeaf(item, name, many, indexed: item != typeof(IFormFile), needed, target)) { return; }
            if (many || constructor) { AddObject(item, name, many, needed, target, ancestors, depth, collectionElement: collectionElement); }
            else { Walk(type, name, target, new HashSet<Type>(ancestors), depth + 1, collectionElement); }
        }

        void Walk(Type type, string prefix, List<FormField> target, HashSet<Type> ancestors, int depth, bool collectionElement = false)
        {
            // FormDataMetadataFactory (aspnetcore v11.0.0): a model is made by its one public constructor, and a struct without one as its default
            var constructors = type.GetConstructors();
            var refusal = Nullable.GetUnderlyingType(type) is { } value
                    ? $"the server reads a nullable struct from one value, so a {FriendlyName(value)}? is null whatever members the form has; take {FriendlyName(value)}, or make it a class"
                : type.IsInterface ? $"{FriendlyName(type)} is an interface, which the server cannot make; take a class or a struct"
                : type.IsAbstract ? $"{FriendlyName(type)} is an abstract class, which the server cannot make; take a class or a struct"
                : typeof(System.Collections.IEnumerable).IsAssignableFrom(type) ? $"{FriendlyName(type)} is a collection inside another, or a collection type of its own, which needs an explicit binding"
                : constructors.Length > 1 ? $"{FriendlyName(type)} has {constructors.Length} public constructors, and the server makes a form model by its only one"
                : constructors.Length == 0 && !type.IsValueType ? $"{FriendlyName(type)} has no public constructor, and the server makes a form model by its only one"
                : type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IParsable<>)) ? $"{FriendlyName(type)} has a parser (IParsable<T>), which needs an explicit binding"
                : !ancestors.Add(type) ? $"{FriendlyName(type)} contains itself, and the contract cannot describe a recursive form"
                : depth > 8 || count > 256 ? "a form model has at most 8 levels and 256 fields"
                : null;
            if (refusal is not null) { Unsupported(refusal); return; }
            var before = target.Count;
            var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0 && p.GetMethod?.IsPublic == true).ToArray();
            var parameters = constructors.Length == 0 ? [] : constructors[0].GetParameters();
            foreach (var argument in parameters)
            {
                var property = properties.FirstOrDefault(p => p.Name.Equals(argument.Name, StringComparison.OrdinalIgnoreCase));
                var member = property?.GetCustomAttribute<DataMemberAttribute>();
                var component = member is { IsNameSetExplicitly: true, Name: not null } ? member.Name : argument.Name!;
                var name = prefix.Length == 0 ? component : prefix + "." + component;
                // Every constructor parameter is required, including parameters with CLR defaults. A name with '.', '[' or ']'
                // is read as that exact key; two members that come out as one key are overlapping wire names (SV30).
                if (component.Length == 0)
                {
                    Unsupported("form member names cannot be empty"); continue;
                }
                AddMember(argument.ParameterType, name, true, true, target, ancestors, depth, collectionElement);
            }
            foreach (var property in properties.OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                if (parameters.Any(p => p.Name!.Equals(property.Name, StringComparison.OrdinalIgnoreCase)) || property.SetMethod?.IsPublic != true
                    || property.IsDefined(typeof(IgnoreDataMemberAttribute))) { continue; }
                var member = property.GetCustomAttribute<DataMemberAttribute>();
                var component = member is { IsNameSetExplicitly: true, Name: not null } ? member.Name : property.Name;
                if (component.Length == 0) { Unsupported("form member names cannot be empty"); continue; }
                var name = prefix.Length == 0 ? component : prefix + "." + component;
                var needed = property.IsDefined(typeof(RequiredMemberAttribute)) || member is { IsNameSetExplicitly: true, Name: not null, IsRequired: true };
                AddMember(property.PropertyType, name, needed, false, target, ancestors, depth, collectionElement);
            }
            if (target.Count == before) { Unsupported("form model has no supported writable fields"); }
        }

        // MVC (aspnetcore v11.0.0): ParameterBinder reads a complex model under its BinderModelName when one is set, else under the
        // parameter's name when a key starts with it, else at the root, and ApiExplorer describes the model's leaves without that prefix.
        // The client always writes the prefix, so the model never reads a sibling's keys: the model is one object field named by it,
        // walked through the metadata ComplexObjectModelBinder binds by — the bound constructor's parameters, then the other bindable
        // properties, each under its BinderModelName or own name.
        void AddMvcModel()
        {
            if (parameter.ParameterDescriptor is not { } owner || modelMetadata is null)
            {
                Unsupported("the endpoint does not record the MVC model this field belongs to"); return;
            }
            var ownerMetadata = MvcModels.Metadata(owner, modelMetadata);
            var prefix = owner.BindingInfo?.BinderModelName ?? ownerMetadata.BinderModelName ?? owner.Name;
            if (prefix.Length == 0) { Unsupported("an MVC form model with an empty prefix reads its sibling fields' keys"); return; }
            var filter = owner.BindingInfo?.PropertyFilterProvider?.PropertyFilter;
            if (IsDictionary(ownerMetadata.ModelType)) { Unsupported("MVC form dictionaries need an explicit binding"); return; }
            if (ownerMetadata.IsEnumerableType)
            {
                if (ownerMetadata.ElementMetadata is not { IsComplexType: true } item || item.ModelType == typeof(IFormFile)) { Unsupported("complex MVC forms need an explicit binding"); return; }
                var hasDefault = (owner as IParameterInfoParameterDescriptor)?.ParameterInfo?.HasDefaultValue == true;
                var omission = MvcModels.OfParameter(ownerMetadata, item.ModelType, hasDefault, apiController);
                MvcObject(item, prefix, many: true, omission == Omission.Refused, fields, [], 0, MvcModels.Start(item), filter);
                return;
            }
            MvcObject(ownerMetadata, prefix, many: false, ownerMetadata.IsBindingRequired, fields, [], 0, MvcModels.Start(ownerMetadata), filter, always: true);
        }

        // start: the model before the request's values are set (MvcModels.Start). always: MVC makes the model and validates it whether or not
        // the form has a field of it (ComplexObjectModelBinder.CanCreateModel, aspnetcore v11.0.0), so what it needs has to be sent
        void MvcObject(ModelMetadata model, string name, bool many, bool needed, List<FormField> target, HashSet<Type> ancestors, int depth, object? start, Func<ModelMetadata, bool>? filter = null, bool always = false)
        {
            var children = new List<FormField>();
            needed |= MvcWalk(model, children, new HashSet<Type>(ancestors), depth + 1, start, filter) && always;
            if (children.Count == 0) { return; }
            count++;
            target.Add(new FormField { Name = name, Kind = "object", Fields = children, Repeated = many, Indexed = many, Presence = needed ? Presence.Required : Presence.Optional });
        }

        // True when the server refuses the model without one of its members
        bool MvcWalk(ModelMetadata model, List<FormField> target, HashSet<Type> ancestors, int depth, object? start, Func<ModelMetadata, bool>? filter)
        {
            var refused = false;
            if (!ancestors.Add(model.ModelType) || depth > 8 || count > 256)
            {
                Unsupported("nested MVC forms require finite, non-recursive models"); return refused;
            }
            var parameters = model.BoundConstructor?.BoundConstructorParameters ?? [];
            // A [FromServices] member is not request data. A member with another request source
            // ([FromQuery], [FromRoute] …) is read under the model's prefix there, which the names ApiExplorer reports for it lack, and a
            // [ModelBinder] member reads the request in its own code: neither is described.
            bool Bindable(ModelMetadata member)
            {
                if (!MvcModels.CanBind(model, member, filter) || member.BindingSource == BindingSource.Services || member.BindingSource == BindingSource.Special) { return false; }
                if (member.BinderType is not null || member.BindingSource == BindingSource.Custom)
                {
                    Unsupported($"MVC form member '{member.Name}' binds through a [ModelBinder], which reads the request in code the contract cannot describe"); return false;
                }
                if (member.BindingSource is { } source && source != BindingSource.Form && source != BindingSource.FormFile && source != BindingSource.ModelBinding)
                {
                    Unsupported($"MVC form member '{member.Name}' is bound from {source.DisplayName}, under the form model's prefix; move it to its own action parameter"); return false;
                }
                return true;
            }
            var before = target.Count;
            foreach (var member in parameters.Where(Bindable)) { refused |= AddMvcMember(model, member, target, ancestors, depth, start) == Omission.Refused; }
            foreach (var property in model.Properties)
            {
                // ModelMetadata.BoundProperties: a record's constructor parameter is bound once, as the parameter
                if (!ReferenceEquals(MvcModels.BoundThrough(model, property), property) || !Bindable(property)) { continue; }
                refused |= AddMvcMember(model, property, target, ancestors, depth, start) == Omission.Refused;
            }
            if (target.Count == before)
            {
                Unsupported(model.ModelType.IsValueType
                    ? $"MVC does not set the members of the struct {FriendlyName(Nullable.GetUnderlyingType(model.ModelType) ?? model.ModelType)}; make it a class"
                    : "form model has no supported writable fields");
            }
            return refused;
        }

        Omission AddMvcMember(ModelMetadata model, ModelMetadata member, List<FormField> target, HashSet<Type> ancestors, int depth, object? start)
        {
            var name = member.BinderModelName ?? member.Name!;
            var value = MvcModels.StartValue(model, member, start);
            var omission = MvcModels.OfMember(model, member, value, start, needed: false, apiController);
            if (name.Length == 0) { Unsupported("form member names cannot be empty"); return omission; }
            // a value type that a form leaves out is 0 or false: a browser's form has no field for an empty box, so only [Required] asks for it
            var needed = omission == Omission.Refused || (omission == Omission.Unnamed && member.ValidatorMetadata.OfType<System.ComponentModel.DataAnnotations.RequiredAttribute>().Any());
            var type = member.ModelType;
            if (IsDictionary(type)) { Unsupported("MVC form dictionaries need an explicit binding"); return omission; }
            // FormFileModelBinder binds a file member, or every file part of the member's name for a file collection
            if (type == typeof(IFormFile)) { TryLeaf(type, name, false, indexed: false, needed, target); return omission; }
            if (type == typeof(IFormFileCollection) || UnwrapCollection(type) is ({ } fileItem, true) && fileItem == typeof(IFormFile))
            {
                TryLeaf(typeof(IFormFile), name, true, indexed: false, needed, target, needsItem: true); return omission;
            }
            if (!member.IsComplexType)
            {
                var declared = needed ? null : MvcModels.DeclaredDefault(model, member);
                if (!TryLeaf(type, name, false, indexed: false, needed, target, rejectBlank: member.ConvertEmptyStringToNull, hasDefault: declared is not null, defaultValue: declared?.DefaultValue, ownParser: true)) { Unsupported(MvcValueBinder); }
                return omission;
            }
            if (member.IsEnumerableType && member.ElementMetadata is { } element)
            {
                // CollectionModelBinder reads repeated values of the member's name for simple items, indexed names for models
                if (!element.IsComplexType)
                {
                    if (!TryLeaf(element.ModelType, name, true, indexed: false, needed, target, rejectBlank: element.ConvertEmptyStringToNull, ownParser: true, needsItem: true)) { Unsupported(MvcValueBinder); }
                    return omission;
                }
                MvcObject(element, name, many: true, needed, target, ancestors, depth, MvcModels.Start(element));
                return omission;
            }
            MvcObject(member, name, many: false, needed, target, ancestors, depth, MvcModels.NestedStart(member, value));
            return omission;
        }

        void Unsupported(string reason) => bag.Error(TisiliaCodes.ParameterRouteMismatch, "SV30", path,
            $"operation '{operationId}': form parameter '{parameter.Name}': {reason}", [operationId],
            "take the form as builtin scalars, enums, Guids, dates, IFormFile, and models and lists of them, or take the value as JSON ([FromBody])");
    }
}
