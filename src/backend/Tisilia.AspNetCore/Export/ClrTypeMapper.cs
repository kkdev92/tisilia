using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Tisilia.AspNetCore.Bindings;
using Tisilia.Contract;
using Tisilia.Generator.Building;
using Tisilia.Generator.Canonical;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Validation;

namespace Tisilia.AspNetCore.Export;

/// <summary>
/// Maps closed CLR types to Contract IR through the resolved <see cref="JsonTypeInfo"/> of one profile.
/// Object, collection and union models are emitted per direction (<c>XRequest</c> / <c>XResponse</c>)
/// because presence and nullability differ between what the server reads and what it writes. Standard types use builtin
/// codecs; custom converters require a registered paired binding; anything else is a diagnostic — never <c>any</c>.
/// </summary>
public sealed class ClrTypeMapper(ContractBuilder builder, ProfileContext profile, TisiliaOptions options, DiagnosticBag bag, Conformance.RunnerAdapterTable adapters, string? modelScope = null)
{
    private readonly Dictionary<(Type, string, WireDirection), TypeUse?> _cache = new();

    /// <summary>What digests the files of the modules this mapper registers; an export shares one among its profiles.</summary>
    internal ModuleFiles Files { get; init; } = new(bag, read: true);

    /// <summary>What names the models; an export shares one among its profiles.</summary>
    internal TypeNames Names { get; init; } = new(builder);

    /// <summary>The models this mapper wrote with the CLR type behind each (and an object's members): what documentation is read from.</summary>
    public List<DocumentedType> Documented { get; } = [];

    /// <summary>Each converter in effect that this mapper found serializing a type without a binding, with that type: what doctor groups by converter.</summary>
    internal List<(Type Converter, Type ClrType)> Unbound { get; } = [];

    /// <summary>Each paired registration this mapper bound a type with: what doctor checks for the delegates conformance runs need.</summary>
    internal List<(PairedCodecRegistration Registration, Type ClrType)> PairedBound { get; } = [];
    private readonly HashSet<(Type, string, WireDirection)> _inProgress = [];
    private readonly HashSet<string> _recursive = new(StringComparer.Ordinal); // the models that hold a value of themselves
    private readonly HashSet<string> _pairedRegistered = new(StringComparer.Ordinal);
    private readonly HashSet<PairedCodecRegistration> _pairedRefused = [];
    private readonly HashSet<Type> _enumDomainWarned = [];
    private readonly Dictionary<NumberProfile, JsonSerializerOptions> _numberOptions = new();
    private readonly Dictionary<JsonConverter, JsonSerializerOptions> _converterOptions = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(Type, WireDirection), JsonStringEnumConverter?> _keyNames = new();

    /// <summary>
    /// How the numbers and DateTimes at a position are written: the number handling there, and the builtin scalar of a DateTime. The items
    /// of a collection take both from the position of the collection.
    /// </summary>
    private readonly record struct Position(NumberProfile Numbers, string DateTime);

    /// <summary>
    /// The options that read and write a value of the type on its own with a position's number handling: the profile's where that is what
    /// the type has by itself, else equal to them except for the handling (runner adapters).
    /// </summary>
    private JsonSerializerOptions OptionsForNumbers(Type type, NumberProfile numbers)
    {
        if (numbers == NumbersAt(Nullable.GetUnderlyingType(type) ?? type))
        {
            return profile.Options;
        }

        if (!_numberOptions.TryGetValue(numbers, out var opts))
        {
            var handling = JsonNumberHandling.Strict;
            if (numbers.ReadFromString)
            {
                handling |= JsonNumberHandling.AllowReadingFromString;
            }

            if (numbers.WriteAsString)
            {
                handling |= JsonNumberHandling.WriteAsString;
            }

            if (numbers.NamedLiterals)
            {
                handling |= JsonNumberHandling.AllowNamedFloatingPointLiterals;
            }

            // the handling of a member also wins over the attribute of the collection's own class
            opts = new JsonSerializerOptions(profile.Options) { NumberHandling = handling };
            opts.TypeInfoResolver = (opts.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver()).WithAddedModifier(info =>
            {
                if (info.NumberHandling is not null && info.Kind is JsonTypeInfoKind.Enumerable or JsonTypeInfoKind.Dictionary)
                {
                    info.NumberHandling = handling;
                }
            });
            opts.MakeReadOnly(populateMissingResolver: true);
            _numberOptions[numbers] = opts;
        }

        return opts;
    }

    private void RecordAdapter(TypeUse use, Type clrType, NumberProfile numbers, PairedCodecRegistration? paired = null, JsonConverter? converter = null)
    {
        // a generated converter calls the one of a model inside it itself, so the model's record need not name it: the runner reads and writes that model with it too
        if (converter is null && paired is { Origin: CodecOrigin.Portable } && EffectiveConverterType(profile.Options, paired.ClrType) != paired.ConverterType)
        {
            converter = Activator.CreateInstance(paired.ConverterType) as JsonConverter;
        }

        adapters.Add(new Conformance.RunnerAdapter(use.CodecId, profile.Profile.Id, clrType, paired is null || paired.NumberHandling ? OptionsForNumbers(clrType, numbers) : profile.Options, numbers, paired, converter));
        // the codec lists the profiles it was derived in (builtin codecs too), so the suite runs it under a profile the runner serves
        builder.TagCodecProfile(use.CodecId, profile.Profile.Id);
    }

    public static string? ScalarNameOf(Type type)
    {
        if (type == typeof(string))
        {
            return "string";
        }

        if (type == typeof(bool))
        {
            return "boolean";
        }

        if (type == typeof(char))
        {
            return "char";
        }

        if (type == typeof(Guid))
        {
            return "guid";
        }

        // System.Text.Json's MemoryByteConverter/ReadOnlyMemoryByteConverter read and write base64 exactly like byte[] (a JSON null reads as
        // an empty value, never written back as null)
        if (type == typeof(byte[]) || type == typeof(Memory<byte>) || type == typeof(ReadOnlyMemory<byte>))
        {
            return "bytes";
        }

        if (type == typeof(JsonElement) || type == typeof(JsonNode) || type == typeof(JsonDocument) || type == typeof(object))
        {
            return "json-value";
        }

        if (type == typeof(sbyte))
        {
            return "int8";
        }

        if (type == typeof(byte))
        {
            return "uint8";
        }

        if (type == typeof(short))
        {
            return "int16";
        }

        if (type == typeof(ushort))
        {
            return "uint16";
        }

        if (type == typeof(int))
        {
            return "int32";
        }

        if (type == typeof(uint))
        {
            return "uint32";
        }

        if (type == typeof(long))
        {
            return "int64";
        }

        if (type == typeof(ulong))
        {
            return "uint64";
        }

        if (type == typeof(decimal))
        {
            return "decimal";
        }

        if (type == typeof(float))
        {
            return "float32";
        }

        if (type == typeof(double))
        {
            return "float64";
        }

        if (type == typeof(DateOnly))
        {
            return "date-only";
        }

        if (type == typeof(TimeOnly))
        {
            return "time-only";
        }

        if (type == typeof(DateTimeOffset))
        {
            return "datetime-offset";
        }

        if (type == typeof(TimeSpan))
        {
            return "duration";
        }

        return null;
    }

    /// <summary>
    /// Maps a type at a position of the given direction. Returns null (with diagnostics) when it cannot be described. <paramref name="nullableRoot"/>:
    /// a root reference the server may write as the JSON null (a handler's nullable return value).
    /// </summary>
    public TypeUse? Map(Type type, WireDirection direction, string path, bool isRoot, JsonPropertyInfo? member = null, bool nullableRoot = false)
        => Map(type, null, direction, path, isRoot, member, nullableRoot);

    /// <summary>
    /// Maps the type of a body with the annotations of the place that names it: the handler's parameter or its return type.
    /// <paramref name="annotated"/> is asked only where the application takes the annotations of items
    /// (<see cref="Bindings.JsonCollectionOptions.RespectNullableAnnotations"/>), and answers null for a body that only metadata names.
    /// </summary>
    internal TypeUse? MapBody(Type type, Func<AnnotatedType?> annotated, WireDirection direction, string path, bool nullableRoot = false)
        => Map(type, options.Collections.RespectNullableAnnotations ? annotated() : null, direction, path, isRoot: true, member: null, nullableRoot);

    /// <summary>
    /// <paramref name="owner"/> is the type that has the member, whichever class declares it; <paramref name="holder"/> the position of the
    /// collection or presence wrapper that holds a value without a member of its own.
    /// </summary>
    private TypeUse? Map(Type type, AnnotatedType? annotated, WireDirection direction, string path, bool isRoot, JsonPropertyInfo? member = null, bool nullableRoot = false, JsonTypeInfo? owner = null, Position? holder = null)
    {
        // the builder compares what each profile describes under one model id (ContractBuilder.ProfileConflicts)
        var outer = builder.ActiveProfileId;
        builder.ActiveProfileId = profile.Profile.Id;
        try
        {
            return MapInProfile(type, annotated, direction, path, isRoot, member, nullableRoot, owner, holder);
        }
        finally
        {
            builder.ActiveProfileId = outer;
        }
    }

    private TypeUse? MapInProfile(Type type, AnnotatedType? annotated, WireDirection direction, string path, bool isRoot, JsonPropertyInfo? member, bool nullableRoot, JsonTypeInfo? owner, Position? holder)
    {
        var nullable = false;
        var underlying = Nullable.GetUnderlyingType(type);
        if (underlying is not null)
        {
            nullable = true;
            type = underlying;
        }
        else if (!type.IsValueType && member is null)
        {
            nullable = nullableRoot;
        }
        else if (!type.IsValueType && member is not null)
        {
            // Responses: without RespectNullableAnnotations the server may write null for any reference member
            // (observed on .NET 11), so the null branch stays unless the profile enforces annotations.
            // Requests: the client only sends null where the setter is annotated nullable.
            nullable = direction == WireDirection.ServerWrite ? member.IsGetNullable || !profile.Options.RespectNullableAnnotations : member.IsSetNullable;
        }

        // a union with a case that may be null is read from null as that case, and written as null for it
        nullable |= NamedConverter(member) is null && UnionInfo(type)?.UnionCases.Any(c => c.IsNullable) == true;
        var position = new Position(NumbersAt(type, member, owner, holder), member is null && holder is { } outer ? outer.DateTime : DateTimeScalar(member, owner));
        var use = MapCore(type, Annotations(type, annotated), direction, path, isRoot, member, position);
        if (use is null)
        {
            return null;
        }

        if (!nullable)
        {
            return use;
        }

        var nullableUse = builder.Nullable(use);
        RecordAdapter(nullableUse, underlying is not null ? typeof(Nullable<>).MakeGenericType(type) : type, position.Numbers, options.Codecs.Paired.FirstOrDefault(r => r.ModelId == use.TypeId), NamedConverter(member));
        return nullableUse;
    }

    /// <summary>
    /// The converter a member itself names, by <c>[JsonConverter]</c> or a type info modifier; null for a member that takes its type's.
    /// On a <c>T?</c> member System.Text.Json wraps the converter of a <c>T</c> in its own NullableConverter, whose class says nothing of
    /// how the T is written, so the attribute is read again as it is read there (dotnet/runtime v11.0.0,
    /// <c>DefaultJsonTypeInfoResolver.GetConverterFromAttribute</c>).
    /// </summary>
    internal static JsonConverter? NamedConverter(JsonPropertyInfo? member)
    {
        if (member?.CustomConverter is not { } converter)
        {
            return null;
        }

        return Nullable.GetUnderlyingType(member.PropertyType) is { } underlying && IsBuiltinConverter(converter)
            && member.AttributeProvider?.GetCustomAttributes(typeof(JsonConverterAttribute), inherit: false).OfType<JsonConverterAttribute>().FirstOrDefault() is { } attribute
            && ConverterOf(attribute, member.PropertyType) is { } named && !named.CanConvert(member.PropertyType) && named.CanConvert(underlying)
            ? named
            : converter;
    }

    /// <summary>The converter an attribute gives a type: the one it creates, or an instance of the class it names.</summary>
    private static JsonConverter? ConverterOf(JsonConverterAttribute attribute, Type type)
        => attribute.ConverterType is { } declared ? Activator.CreateInstance(Closed(declared, type)) as JsonConverter : attribute.CreateConverter(type);

    /// <summary>An open generic converter class closed over the arguments of the type it converts, as System.Text.Json closes one an attribute names; any other class as it is.</summary>
    private static Type Closed(Type converterType, Type type)
    {
        if (!converterType.IsGenericTypeDefinition || !type.IsGenericType || converterType.GetGenericArguments().Length != type.GetGenericArguments().Length)
        {
            return converterType;
        }

        try
        {
            return converterType.MakeGenericType(type.GetGenericArguments());
        }
        catch (ArgumentException)
        {
            // a constraint the arguments do not meet: System.Text.Json cannot make the converter either
            return converterType;
        }
    }

    /// <summary>Whether a converter named for <paramref name="type"/> is System.Text.Json's own: it is one, or it is a factory (a class derived from JsonStringEnumConverter) that creates one.</summary>
    private bool IsStandard(JsonConverter converter, Type type)
    {
        if (converter is not JsonConverterFactory factory || IsBuiltinConverter(converter))
        {
            return IsBuiltinConverter(converter);
        }

        try
        {
            return factory.CreateConverter(type, profile.Options) is { } created && IsBuiltinConverter(created);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // application code: a factory that cannot create its converter here is no standard one
            return false;
        }
    }

    /// <summary>
    /// The converter type System.Text.Json uses for a type at type level, in its own precedence (dotnet/runtime v11.0.0,
    /// <c>DefaultJsonTypeInfoResolver.GetConverterForType</c>): the first options converter that can convert the type, else the
    /// type's <c>[JsonConverter]</c>, else the resolved built-in converter. A factory is reported as the factory type — what a
    /// registration names — whereas <see cref="JsonTypeInfo.Converter"/> holds the converter the factory created.
    /// </summary>
    public static Type EffectiveConverterType(JsonSerializerOptions options, Type type, JsonTypeInfo? info = null)
    {
        foreach (var converter in options.Converters)
        {
            if (converter.CanConvert(type))
            {
                return converter.GetType();
            }
        }

        if (type.GetCustomAttribute<JsonConverterAttribute>(inherit: false) is { } attribute)
        {
            if (attribute.ConverterType is { } declared)
            {
                return Closed(declared, type);
            }

            if (attribute.CreateConverter(type) is { } created)
            {
                return created.GetType();
            }
        }

        try
        {
            return (info ?? options.GetTypeInfo(type)).Converter.GetType();
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
        {
            return typeof(JsonConverter);
        }
    }

    // the types whose JSON the number handling decides (JsonPropertyInfo.NumberHandingIsApplicable, dotnet/runtime v11.0.0); object is one
    // too, but the contract says of an object only that it is a JSON value
    private static readonly HashSet<Type> NumberTypes =
    [
        typeof(sbyte), typeof(byte), typeof(short), typeof(ushort), typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(Int128), typeof(UInt128),
        typeof(Half), typeof(float), typeof(double), typeof(decimal),
        typeof(System.Numerics.BFloat16), typeof(System.Numerics.Decimal32), typeof(System.Numerics.Decimal64), typeof(System.Numerics.Decimal128),
    ];

    /// <summary>
    /// The number handling at a position, as System.Text.Json decides it: the member's attribute, then the one of the type that has the
    /// member (not of the class that declares it), then the one of a collection's own class, then the options. It reaches a number and the
    /// items of a collection of numbers, and nothing deeper (JsonPropertyInfo.DetermineNumberHandlingForProperty and ReadStack.Push,
    /// dotnet/runtime v11.0.0).
    /// </summary>
    private NumberProfile NumbersAt(Type type, JsonPropertyInfo? member = null, JsonTypeInfo? owner = null, Position? holder = null)
    {
        var handling = member?.NumberHandling ?? owner?.NumberHandling;
        if (NumberTypes.Contains(type))
        {
            return handling is { } own ? ProfileOf(own) : holder?.Numbers ?? profile.Numbers;
        }

        return CollectionInfo(type) is { ElementType: { } item } info && NumberTypes.Contains(Nullable.GetUnderlyingType(item) ?? item) && (handling ?? info.NumberHandling) is { } items
            ? ProfileOf(items)
            : profile.Numbers;

        static NumberProfile ProfileOf(JsonNumberHandling handling) => new(handling.HasFlag(JsonNumberHandling.AllowReadingFromString), handling.HasFlag(JsonNumberHandling.WriteAsString),
            handling.HasFlag(JsonNumberHandling.AllowNamedFloatingPointLiterals));
    }

    /// <summary>The metadata of a type that System.Text.Json writes with its own collection or dictionary converters; null for any other type.</summary>
    private JsonTypeInfo? CollectionInfo(Type type) => Metadata(type) is { Kind: JsonTypeInfoKind.Enumerable or JsonTypeInfoKind.Dictionary } info ? info : null;

    /// <summary>The metadata of a C# union, which System.Text.Json writes as the case it holds; null for any other type, also for a union with a converter of its own.</summary>
    private JsonTypeInfo? UnionInfo(Type type) => Metadata(type) is { Kind: JsonTypeInfoKind.Union } info ? info : null;

    private JsonTypeInfo? Metadata(Type type)
    {
        if (type.IsEnum || type == typeof(DateTime) || ScalarNameOf(type) is not null)
        {
            return null;
        }

        try
        {
            return profile.Options.GetTypeInfo(type);
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// What a position adds to the id of a collection or a union whose items or cases it writes in another way than the type by itself has
    /// them; empty for any other type. The same CLR type is a model of its own for each such way.
    /// </summary>
    private string ItemVariant(Type type, Position position)
    {
        if (CollectionInfo(type) is null && UnionInfo(type) is null)
        {
            return "";
        }

        var numbers = position.Numbers == NumbersAt(type) ? "" : position.Numbers == NumberProfile.Strict ? ".strict" : position.Numbers.Suffix;
        return numbers + (position.DateTime != DateTimeScalar(null) && HoldsDateTime(type, []) ? "." + position.DateTime : "");
    }

    /// <summary>Whether a collection has DateTime items or keys, or a union a DateTime case, itself or in the collections and unions it holds.</summary>
    private bool HoldsDateTime(Type type, HashSet<Type> seen)
    {
        var held = !seen.Add(type) ? [] : UnionInfo(type) is { } union ? union.UnionCases.Select(c => c.CaseType) : CollectionInfo(type) is { } info ? new[] { info.KeyType, info.ElementType }.OfType<Type>() : [];
        return held.Select(t => Nullable.GetUnderlyingType(t) ?? t).Any(t => t == typeof(DateTime) || HoldsDateTime(t, seen));
    }

    /// <summary>The annotations to map a type with: none without the option, so that items stay what System.Text.Json allows; unknown ones where <paramref name="annotated"/> is another type.</summary>
    private AnnotatedType? Annotations(Type type, AnnotatedType? annotated)
    {
        if (!options.Collections.RespectNullableAnnotations)
        {
            return null;
        }

        var named = annotated?.WithoutNullable() ?? AnnotatedType.Plain(type);
        return named.Type == type ? named : AnnotatedType.Unknown(type);
    }

    private TypeUse? MapCore(Type type, AnnotatedType? annotated, WireDirection direction, string path, bool isRoot, JsonPropertyInfo? member, Position position)
    {
        var numbers = position.Numbers;
        if (NamedConverter(member) is { } named)
        {
            // property context: the member's converter decides the codec, and the runner gets that instance
            if (options.Codecs.TryGetPaired(type, named.GetType(), out _) || !IsStandard(named, type))
            {
                return MapPaired(type, named.GetType(), path, named, numbers);
            }

            if (type.IsEnum)
            {
                // before anything the type's own converter decides: the member's may write numbers where that writes names, or other names
                var enumUse = MapEnum(type, named);
                if (enumUse is not null)
                {
                    RecordAdapter(enumUse, type, numbers, converter: named);
                }

                return enumUse;
            }
        }

        // a converter the application registers for a scalar type (the options list or [JsonConverter] on the type) decides that type's
        // wire, never the builtin scalar of the type: such types take the paired path below
        var applicationConverter = (type == typeof(DateTime) || ScalarNameOf(type) is not null)
            && EffectiveConverterInstance(type) is { } effectiveScalarConverter && !IsBuiltinConverter(effectiveScalarConverter);
        if (type == typeof(DateTime) && !applicationConverter)
        {
            return MapDateTime(position);
        }

        // JsonObject and JsonArray fix the JSON kind of an otherwise arbitrary value: an object (string keys, unique, any JSON values)
        // and an array of any JSON values. JsonNode? members/items are null for JSON null, so the values are nullable json-value.
        if (type == typeof(JsonObject) || type == typeof(JsonArray))
        {
            var anyJson = builder.Scalar("json-value");
            RecordAdapter(anyJson, typeof(JsonNode), numbers);
            var anyOrNull = builder.Nullable(anyJson);
            RecordAdapter(anyOrNull, typeof(JsonNode), numbers);
            RecordTypeScope(type);
            var nodesId = ModelId(type, null, direction);
            TypeUse nodesUse;
            if (type == typeof(JsonObject))
            {
                var keyUse = builder.Scalar("string");
                RecordAdapter(keyUse, typeof(string), numbers);
                nodesUse = builder.MapOf(nodesId, Names.JsonNodes(nodesId, "JsonObjectMap", direction), CleanName(type), keyUse, anyOrNull, builder.StandardComparer("string"));
            }
            else
            {
                nodesUse = builder.ArrayOf(nodesId, Names.JsonNodes(nodesId, "JsonNodeArray", direction), CleanName(type), anyOrNull);
            }

            RecordAdapter(nodesUse, type, numbers);
            return nodesUse;
        }

        if (type == typeof(System.Text.Json.Nodes.JsonValue))
        {
            // the additional codecs describe it exactly (a JSON string, number or boolean, as read): JsonScalar
            var valueConverter = EffectiveConverterType(profile.Options, type);
            if (options.Codecs.TryGetPaired(type, valueConverter, out _))
            {
                return MapPaired(type, valueConverter, path, numbers: numbers);
            }

            return Unsupported(type, path, "JsonValue is a JSON string, number or boolean (never an object, an array or null); the builtin json-value domain cannot express that restriction — declare the member as JsonNode or JsonElement (any JSON value), or use the additional codecs: TisiliaOptions.Codecs.AddAdditionalCodecs(contentRoot) and options.AddTisiliaAdditionalConverters() (JsonValueJsonConverter; System.Text.Json's own answers an object or array with InvalidOperationException, a 500)");
        }

        var scalar = applicationConverter ? null : ScalarNameOf(type);
        if (scalar is not null)
        {
            RecordTypeScope(type);
            var scalarUse = builder.Scalar(scalar, numbers);
            RecordAdapter(scalarUse, type, numbers);
            return scalarUse;
        }

        // List<string> and List<string?> are one CLR type and two models, and so is a List<int> whose member writes its items as strings
        var variant = ItemVariant(type, position);
        var key = (type, (annotated is { HoldsNull: true } ? CleanName(type, annotated) : "") + variant, direction);
        if (_cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        if (_inProgress.Contains(key))
        {
            var id = ModelId(type, annotated, direction, variant);
            _recursive.Add(id);
            return new TypeUse { TypeId = id, CodecId = id + ".codec", SemanticNullable = false };
        }

        JsonTypeInfo info;
        try
        {
            info = profile.Options.GetTypeInfo(type);
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
        {
            bag.Error(TisiliaCodes.UnresolvedReference, "SV03", path, $"System.Text.Json cannot resolve metadata for '{type}': {e.Message}", [type.FullName ?? type.Name],
                "correct what the message names; the server fails the same way when it reads or writes the type");
            return null;
        }

        // the registration must name the converter System.Text.Json actually uses for the type here (type attribute or options
        // converter); a registration for another converter of the same type is a member-level binding and never applies silently
        var effectiveConverter = EffectiveConverterType(profile.Options, type, info);
        if (options.Codecs.TryGetPaired(type, effectiveConverter, out var typeLevel))
        {
            var pairedUse = MapPaired(type, effectiveConverter, path, numbers: numbers);
            if (!typeLevel.NumberHandling)
            {
                // a codec that follows the position's number handling is one per handling: never reuse the first position's
                _cache[key] = pairedUse;
            }

            return pairedUse;
        }

        if (options.Codecs.PairedFactoryProblem(type, effectiveConverter) is { } factoryProblem)
        {
            bag.Error(TisiliaCodes.MissingCapability, "SV05", path, $"type '{type}' is serialized by converter factory '{effectiveConverter}', but {factoryProblem}", [type.FullName ?? type.Name],
                "return the closed type's registration from the callback given to TisiliaOptions.Codecs.AddPairedFactory (ClrType = the type, ConverterType = the factory), or register the type with AddPaired");
            Unbound.Add((effectiveConverter, type));
            _cache[key] = null;
            return null;
        }

        // the CLR type of a portable definition over an array is a collection of .NET, and the definitions that refer to it call its converter: where
        // System.Text.Json writes such a collection itself, it is the array it is without the definition
        var bound = options.Codecs.PairedFor(type).ToList();
        var ownCollection = info.Kind == JsonTypeInfoKind.Enumerable && (type.IsArray || AnnotatedType.IsFramework(type)) && bound.All(r => r.Origin == CodecOrigin.Portable);
        if (bound.Count > 0 && !ownCollection)
        {
            var registered = string.Join(", ", bound.Select(r => r.ConverterType.Name));
            var additional = bound.Any(r => r.ModuleId == Generator.Additional.AdditionalModule.ModuleId && r.ConverterType.Assembly == typeof(ClrTypeMapper).Assembly);
            bag.Error(TisiliaCodes.MissingCapability, "SV05", path, $"type '{type}' is bound by paired converter(s) {registered} but System.Text.Json serializes it with '{effectiveConverter.Name}' at this position; a type-level binding must name the converter in effect", [type.FullName ?? type.Name],
                additional ? "add the converter to the JSON options the application serves with: options.AddTisiliaAdditionalConverters() (Tisilia.AspNetCore.Codecs)" : null);
            _cache[key] = null;
            return null;
        }

        if (!IsBuiltinConverter(info.Converter))
        {
            // a registration names the converter in effect: for a factory's product that is the factory, not the closed converter it created
            var created = info.Converter.GetType();
            if (effectiveConverter != created && typeof(JsonConverterFactory).IsAssignableFrom(effectiveConverter))
            {
                bag.Error(TisiliaCodes.MissingCapability, "SV05", path, $"type '{type}' is serialized by custom converter '{created}', which converter factory '{effectiveConverter}' creates; the factory has no registered Tisilia binding, and Tisilia never falls back to any/unknown", [type.FullName ?? type.Name],
                    $"register the factory once with TisiliaOptions.Codecs.AddPairedFactory(typeof({effectiveConverter.Name}), type => /* the closed type's PairedCodecRegistration */), or this type with AddPaired (ConverterType = typeof({effectiveConverter.Name}))");
            }
            else
            {
                bag.Error(TisiliaCodes.MissingCapability, "SV05", path, $"type '{type}' is serialized by custom converter '{created}' which has no registered Tisilia binding; Tisilia never falls back to any/unknown", [type.FullName ?? type.Name],
                    "register a paired codec with TisiliaOptions.Codecs.AddPaired(...) or a portable definition");
            }

            Unbound.Add((effectiveConverter, type));
            _cache[key] = null;
            return null;
        }

        if (UndescribedForm(type, info) is var (form, instead))
        {
            _cache[key] = null;
            return Unsupported(type, path, $"type '{type}' is {form}, which the contract does not describe", instead);
        }

        if (info.Kind == JsonTypeInfoKind.Object && info.PolymorphismOptions is null && FrameworkObjectProblem(type, info) is var (frameworkProblem, frameworkFix))
        {
            _cache[key] = null;
            return Unsupported(type, path, frameworkProblem, frameworkFix);
        }

        // a request type must be one System.Text.Json can create: an interface, an abstract class, a type without a usable constructor or a
        // read-only/abstract collection would be a request contract the server answers with an exception (G1 needs acceptance)
        if (direction == WireDirection.ServerRead && info.PolymorphismOptions is null && ServerCannotRead(type, info) is { } readProblem)
        {
            bag.Error(TisiliaCodes.MissingCapability, "SV05", path, $"type '{type}' cannot be read by System.Text.Json ({readProblem}); it can only appear in responses", [type.FullName ?? type.Name],
                "use a concrete type with a public parameterless constructor (or a [JsonConstructor]) for requests, e.g. List<T> instead of a read-only collection");
            _cache[key] = null;
            return null;
        }

        _inProgress.Add(key);
        try
        {
            TypeUse? result = info.Kind switch
            {
                JsonTypeInfoKind.Enumerable => MapEnumerable(type, annotated, info, direction, path, position, variant),
                JsonTypeInfoKind.Dictionary => MapDictionary(type, annotated, info, direction, path, position, variant),
                JsonTypeInfoKind.Object => MapObject(type, annotated, info, direction, path),
                JsonTypeInfoKind.Union => MapUnion(type, annotated, info, direction, path, position, variant),
                _ when type.IsEnum => MapEnum(type),
                _ => Unsupported(type, path, $"type '{type}' ({TisiliaContractExporter.FriendlyName(info.Converter.GetType())}) is not a standard Tisilia type",
                    type == typeof(Int128) || type == typeof(UInt128) || type == typeof(Half) || type == typeof(Uri) || type == typeof(Version)
                        ? "register the additional codecs, which have one for it: TisiliaOptions.Codecs.AddAdditionalCodecs(contentRoot)" : OtherType),
            };
            _cache[key] = result;
            if (result is not null)
            {
                RecordAdapter(result, type, numbers);
            }

            return result;
        }
        finally
        {
            _inProgress.Remove(key);
        }
    }

    private TypeUse? Unsupported(Type type, string path, string message, string? fix = null)
    {
        bag.Error(TisiliaCodes.UnresolvedReference, "SV03", path, message, [type.FullName ?? type.Name], fix);
        return null;
    }

    private const string OtherType = "use a builtin scalar (decimal, double, string ...) or a type of your own with the members the client needs, or give the type a converter of your own with a paired codec (TisiliaOptions.Codecs.AddPaired)";

    /// <summary>
    /// What System.Text.Json writes for a type through a converter of its own, in a form that the metadata of the type does not show, and
    /// what to use in its place: the unions and options of F# (FSharpCoreReflectionProxy.DetectFSharpKind, dotnet/runtime v11.0.0), whose
    /// metadata has their .NET properties.
    /// </summary>
    private static (string Form, string Fix)? UndescribedForm(Type type, JsonTypeInfo info)
    {
        if (type.IsGenericType && type.GetGenericTypeDefinition().FullName is "Microsoft.FSharp.Core.FSharpOption`1" or "Microsoft.FSharp.Core.FSharpValueOption`1")
        {
            return ("an F# option, whose JSON is its value or null", "use a type with null, whose JSON is the same: Nullable<T>, or a reference type");
        }

        const int kindMask = 31, sumType = 1; // SourceConstructFlags of FSharp.Core
        return info.Kind == JsonTypeInfoKind.Object && type.GetCustomAttributes(inherit: true).FirstOrDefault(a => a.GetType().FullName == "Microsoft.FSharp.Core.CompilationMappingAttribute") is { } mapping
            && mapping.GetType().GetProperty("SourceConstructFlags")?.GetValue(mapping) is { } flags && (Convert.ToInt32(flags, System.Globalization.CultureInfo.InvariantCulture) & kindMask) == sumType
            ? ("an F# union, whose JSON is the name of the case, with its fields where it has any", "make the cases derived types of one base, with [<JsonDerivedType>] and a discriminator for each, or give the union a converter of your own with a paired codec (TisiliaOptions.Codecs.AddPaired)")
            : null;
    }

    /// <summary>
    /// .NET types whose public properties System.Text.Json writes through its generic object converter although they are not data
    /// transfer objects (BigInteger, Complex, Rune, Index, Range, CultureInfo, TimeZoneInfo, Exception…): they need a certified
    /// additional codec. KeyValuePair, DictionaryEntry and the tuples are documented object contracts; a value tuple
    /// has members only when fields are included.
    /// </summary>
    private (string Problem, string Fix)? FrameworkObjectProblem(Type type, JsonTypeInfo info)
    {
        var assembly = type.Assembly.GetName().Name ?? "";
        if (!(assembly == "System.Private.CoreLib" || assembly.StartsWith("System.", StringComparison.Ordinal)) || !(type.Namespace ?? "").StartsWith("System", StringComparison.Ordinal))
        {
            return null;
        }

        var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        if (definition == typeof(KeyValuePair<,>) || definition == typeof(System.Collections.DictionaryEntry) || (definition.FullName ?? "").StartsWith("System.Tuple`", StringComparison.Ordinal))
        {
            return null;
        }

        if ((definition.FullName ?? "").StartsWith("System.ValueTuple`", StringComparison.Ordinal))
        {
            return info.Properties.Count > 0 ? null : ("a value tuple has no serializable members unless JsonSerializerOptions.IncludeFields is set; System.Text.Json writes it as {}", "use a record with the members the client needs, or set IncludeFields");
        }

        return type == typeof(System.Numerics.BigInteger) || type == typeof(System.Net.IPAddress) || type == typeof(System.Text.Rune)
            || type == typeof(System.Net.IPNetwork) || type == typeof(Index) || type == typeof(Range) || type == typeof(System.Numerics.Complex)
            || type == typeof(TimeZoneInfo) || type == typeof(System.Globalization.CultureInfo)
            ? ($"'{type}' has no System.Text.Json converter: it would be written as its public properties", "add the converter Tisilia ships to the JSON options (options.AddTisiliaAdditionalConverters()) and register its codec (TisiliaOptions.Codecs.AddAdditionalCodecs(contentRoot))")
            : ($"'{type}' is a .NET framework type without a System.Text.Json converter: it would be written as its public properties and is not a data contract", OtherType);
    }

    /// <summary>Why System.Text.Json cannot deserialize the type, or null when it can (abstract/interface types, no usable constructor, read-only or abstract collections).</summary>
    private string? ServerCannotRead(Type type, JsonTypeInfo info)
    {
        switch (info.Kind)
        {
            case JsonTypeInfoKind.Object:
                if (type.IsInterface || type.IsAbstract)
                {
                    return "interfaces and abstract classes cannot be instantiated";
                }

                return info.CreateObject is null && !info.Properties.Any(p => p.AssociatedParameter is not null) && !type.IsValueType
                    ? "no public parameterless constructor and no single constructor System.Text.Json can bind"
                    : null;
            case JsonTypeInfoKind.Enumerable:
            case JsonTypeInfoKind.Dictionary:
            {
                // System.Text.Json decides on the first token whether it can create and fill the collection; a one-item probe also
                // catches collections whose Add is typed narrower than the element type it reports (StringCollection)
                var probes = info.Kind == JsonTypeInfoKind.Dictionary ? new[] { "{}" } : info.ElementType == typeof(object) ? new[] { "[]", "[\"x\"]" } : new[] { "[]" };
                foreach (var probe in probes)
                {
                    try
                    {
                        JsonSerializer.Deserialize(probe, type, profile.Options);
                    }
                    catch (Exception e) when (e is NotSupportedException or InvalidCastException or InvalidOperationException)
                    {
                        return e.GetType().Name + ": " + FirstSentence(e.Message);
                    }
                    catch (JsonException e) when (e.Path is null or "$")
                    {
                        return "JsonException: " + FirstSentence(e.Message);
                    }
                    catch (JsonException)
                    {
                        // an element-level failure says nothing about the collection type itself
                    }
                }

                return null;
            }

            default:
                return null;
        }
    }

    /// <summary>The first sentence of a message: the full stops in the name of a type are none of its ends.</summary>
    private static string FirstSentence(string message) => message.Split(". ")[0].TrimEnd('.');

    /// <summary>
    /// The nullable form of a collection item or dictionary value of reference type: System.Text.Json never enforces the nullability of
    /// collection elements (learn.microsoft.com "Respect nullable annotations", limitations), so null items are read and written whatever
    /// the annotation says, unless the application declares that its annotations hold (<paramref name="annotated"/>: the item as written).
    /// </summary>
    private TypeUse NullableItem(TypeUse use, Type clrType, AnnotatedType? annotated)
    {
        if (use.SemanticNullable || clrType.IsValueType || annotated is { MayBeNull: false })
        {
            return use;
        }

        var nullableUse = builder.Nullable(use);
        RecordAdapter(nullableUse, clrType, NumbersAt(clrType), options.Codecs.Paired.FirstOrDefault(r => r.ModelId == use.TypeId));
        return nullableUse;
    }

    /// <summary>
    /// Collections whose read changes the value the client sent: sets drop duplicates (and hash/sorted sets reorder), stacks
    /// enumerate in reverse of the JSON order. Returns the notPreserved aspects of the request, or null for order- and duplicate-keeping collections.
    /// </summary>
    private static string[]? NormalizingCollection(Type type)
    {
        static bool Implements(Type t, Type open) => (t.IsGenericType && t.GetGenericTypeDefinition() == open) || t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == open);
        var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        if (definition == typeof(Stack<>) || definition == typeof(System.Collections.Concurrent.ConcurrentStack<>) || Implements(type, typeof(System.Collections.Immutable.IImmutableStack<>)) || type == typeof(System.Collections.Stack))
        {
            return ["order"];
        }

        var sorted = definition == typeof(SortedSet<>) || definition == typeof(System.Collections.Immutable.ImmutableSortedSet<>);
        var hashOrdered = definition == typeof(System.Collections.Immutable.ImmutableHashSet<>) || definition == typeof(System.Collections.Immutable.IImmutableSet<>);
        if (sorted || hashOrdered)
        {
            return ["duplicates", "order"];
        }

        return Implements(type, typeof(ISet<>)) || Implements(type, typeof(IReadOnlySet<>)) ? ["duplicates"] : null;
    }

    /// <summary>Downgrades a structural equivalence to G1 with the value aspects the server does not keep (no G2 claim for a normalization the builtin registry cannot express).</summary>
    private void DowngradeToG1(string equivalenceId, IReadOnlyList<string> notPreserved)
    {
        if (builder.GetEquivalence(equivalenceId) is { } eq)
        {
            builder.AddEquivalence(eq with { Grade = Grade.G1, NotPreserved = [.. eq.NotPreserved.Concat(notPreserved).Distinct(StringComparer.Ordinal)] });
        }
    }

    /// <summary>A DateTime with its optional narrowed wire, or the mixed-Kind builtin scalar.</summary>
    private TypeUse MapDateTime(Position position)
    {
        RecordTypeScope(typeof(DateTime));
        var use = builder.Scalar(position.DateTime);
        RecordAdapter(use, typeof(DateTime), position.Numbers);
        return use;
    }

    /// <summary>The builtin scalar for a DateTime position: a member declaration, the default, or the mixed-Kind union.</summary>
    public string DateTimeScalar(JsonPropertyInfo? member) => DateTimeScalar(member, null);

    /// <summary>A declaration may name the member on the type that has it, or on the class that declares it.</summary>
    private string DateTimeScalar(JsonPropertyInfo? member, JsonTypeInfo? owner) => options.DateTimes.Find(owner?.Type ?? member?.DeclaringType, member?.AttributeProvider as MemberInfo, member?.Name) switch
    {
        DateTimeWire.Utc => "datetime-utc",
        DateTimeWire.Unspecified => "datetime-unspecified",
        DateTimeWire.Local => "datetime-local-wire",
        _ => "datetime",
    };

    // JsonConverter.CanHaveMetadata (internal, System.Text.Json v11.0.0): true for the object converters and the mutable collection and
    // dictionary converters, false for arrays, immutable collections, Memory<T>, the JSON node converters and custom converters
    private static readonly PropertyInfo? CanHaveMetadata = typeof(JsonConverter).GetProperty("CanHaveMetadata", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>
    /// Whether the server writes reference metadata for a value at this position: under ReferenceHandler.Preserve, System.Text.Json writes
    /// <c>$id</c> (and <c>$ref</c> for a value it wrote before) for a value that is not a value type when its converter can have metadata
    /// (JsonConverter.TryHandleSerializedObjectReference and WriteMetadataForObject, v11.0.0).
    /// </summary>
    private bool WritesReferenceMetadata(Type type, JsonConverter converter, WireDirection direction, string path)
    {
        if (direction != WireDirection.ServerWrite || !ReferenceEquals(profile.Options.ReferenceHandler, ReferenceHandler.Preserve) || type.IsValueType)
        {
            return false;
        }

        if (CanHaveMetadata?.GetValue(converter) is bool canHaveMetadata)
        {
            return canHaveMetadata;
        }

        bag.Error(TisiliaCodes.ReferencePreserve, "SV20", path, $"'{type}': this System.Text.Json version does not show where ReferenceHandler.Preserve writes reference metadata", [NeutralModelId(type)],
            "write the response with a profile without reference preservation (WithTisiliaJsonOptions for a TypedResults.Json or JsonResult response)");
        return false;
    }

    /// <summary>
    /// Whether a request may carry reference metadata for a value at this position, also inside the value: under ReferenceHandler.Preserve,
    /// System.Text.Json reads <c>$id</c> and <c>{"$ref"}</c> where the converter can have metadata on a value that is not a value type, and
    /// registers an object, collection or dictionary before it reads the members or items (ObjectDefaultConverter, JsonCollectionConverter,
    /// JsonDictionaryConverter, v11.0.0). An object built through a constructor with parameters is registered only after its members are
    /// read, and refuses metadata read while it waits for its constructor (ObjectWithParameterizedConstructorConverter), so the request writes
    /// it without any; <paramref name="referenceOnly"/> asks only whether <c>{"$ref"}</c> can stand at the position (a polymorphic base,
    /// which builds nothing itself). Without the internal flag the request writes trees, which the server always reads.
    /// </summary>
    private bool ReadsReferenceMetadata(Type type, JsonTypeInfo info, WireDirection direction, bool referenceOnly = false)
        => direction == WireDirection.ServerRead && ReferenceEquals(profile.Options.ReferenceHandler, ReferenceHandler.Preserve) && !type.IsValueType
            && (referenceOnly || info.Kind != JsonTypeInfoKind.Object || !info.Properties.Any(p => p.AssociatedParameter is not null))
            && CanHaveMetadata?.GetValue(info.Converter) is true;

    private static bool IsBuiltinConverter(JsonConverter converter)
    {
        var ns = converter.GetType().Namespace ?? "";
        return ns.StartsWith("System.Text.Json", StringComparison.Ordinal);
    }

    private static string DirectionSuffix(WireDirection direction) => direction == WireDirection.ServerRead ? "request" : "response";

    /// <summary>The longest suffix the builder appends to a model id (".codec.nullable"), reserved so that every derived id fits the 160-character id grammar.</summary>
    private const int IdReserve = 16;

    private string ModelPrefix => (modelScope ?? options.ApiId) + ".";

    private string ModelId(Type type, AnnotatedType? annotated, WireDirection direction, string variant = "")
    {
        var suffix = variant + "." + DirectionSuffix(direction);
        return ModelPrefix + ProfileContext.IdPart(ModelPrefix, ProfileContext.IdText(CleanName(type, annotated)), suffix, IdReserve) + suffix;
    }

    private string NeutralModelId(Type type, string variant = "") => ModelPrefix + ProfileContext.IdPart(ModelPrefix, CleanName(type), ".string" + variant, IdReserve);

    /// <summary>
    /// Anonymous types (minimal API handlers often return them) carry compiler names such as <c>&lt;&gt;f__AnonymousType0`2</c> whose
    /// index Roslyn assigns across the whole assembly: an unrelated anonymous type elsewhere can renumber them. Their identity in
    /// the contract is their shape — member names and types — which is all the wire depends on.
    /// </summary>
    internal static bool IsAnonymous(Type type)
        => type.Namespace is null && type.Name.Contains("AnonymousType", StringComparison.Ordinal) && type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), inherit: false);

    /// <summary>The CLR name of a type in the contract; <paramref name="annotated"/> adds the <c>?</c> of the types inside it that may be null (<c>List&lt;System.String?&gt;</c>).</summary>
    internal static string CleanName(Type type, AnnotatedType? annotated = null)
    {
        string Inner(Type inner, int index) => annotated?.Arguments[index] is { } part ? CleanName(inner, part) + (part.MayBeNull ? "?" : "") : CleanName(inner);
        if (IsAnonymous(type))
        {
            return "Anonymous{" + string.Join(",", type.GetProperties().Select(p => p.Name + ":" + CleanName(p.PropertyType))) + "}";
        }

        if (type.IsGenericType)
        {
            var name = type.GetGenericTypeDefinition().FullName ?? type.Name;
            var tick = name.IndexOf('`', StringComparison.Ordinal);
            if (tick >= 0)
            {
                name = name[..tick];
            }

            return name + "<" + string.Join(",", type.GetGenericArguments().Select(Inner)) + ">";
        }

        if (type.IsArray)
        {
            return Inner(type.GetElementType()!, 0) + "[]";
        }

        return type.FullName ?? type.Name;
    }

    private TypeUse? MapEnumerable(Type type, AnnotatedType? annotated, JsonTypeInfo info, WireDirection direction, string path, Position position, string variant)
    {
        var elementType = info.ElementType;
        if (elementType is null)
        {
            return Unsupported(type, path, $"collection '{type}' has no element type");
        }

        var item = annotated?.Item(elementType, dictionary: false);
        var element = Map(elementType, item, direction, path + "/element", isRoot: false, holder: position);
        if (element is null)
        {
            return null;
        }

        element = NullableItem(element, elementType, item);
        RecordTypeScope(type, annotated);
        var arrayId = ModelId(type, annotated, direction, variant);
        var arrayUse = builder.ArrayOf(arrayId, Names.Array(arrayId, element.TypeId, item, direction), CleanName(type, annotated), element,
            writeReferenceMetadata: WritesReferenceMetadata(type, info.Converter, direction, path), readReferenceMetadata: ReadsReferenceMetadata(type, info, direction));
        // the model has both capabilities whichever direction built it: the read normalizes for every use of the CLR type
        if (NormalizingCollection(type) is { } aspects)
        {
            DowngradeToG1(arrayId + ".request", aspects);
        }

        return arrayUse;
    }

    private TypeUse? MapDictionary(Type type, AnnotatedType? annotated, JsonTypeInfo info, WireDirection direction, string path, Position position, string variant)
    {
        var keyType = info.KeyType;
        var valueType = info.ElementType;
        if (keyType is null || valueType is null)
        {
            return Unsupported(type, path, $"dictionary '{type}' has no key/value types");
        }

        // System.Text.Json's NullableConverter<T> has no property-name support (v11.0.0): a Nullable<T> key throws NotSupportedException
        // on read and on write
        if (Nullable.GetUnderlyingType(keyType) is not null)
        {
            return Unsupported(type, path, $"dictionary key type '{keyType}' is Nullable<T>, which System.Text.Json cannot read or write as a property name; use the underlying type as the key");
        }

        var keyScalar = ScalarNameOf(keyType);
        TypeUse? key;
        WireDirection? only = null;
        if (keyType.IsEnum)
        {
            key = MapEnumKey(keyType, direction, path + "/key", out only);
        }
        else if (keyType == typeof(DateTime))
        {
            // System.Text.Json writes and reads DateTime property names like DateTime values (WritePropertyName(DateTime)): the wire
            // declared for the dictionary's member holds for them too
            key = Map(keyType, null, direction, path + "/key", isRoot: false, holder: position);
        }
        else if (keyScalar is null && PairedKeyConverter(keyType) is { } keyConverter)
        {
            // System.Text.Json reads and writes property names with the type-level converter's property-name methods, which no number
            // handling affects: the registration's key capability, in its strict variant
            key = MapPaired(keyType, keyConverter, path + "/key", numbers: NumberProfile.Strict);
        }
        else if (keyScalar is null || keyScalar is "bytes" or "json-value")
        {
            return Unsupported(type, path, $"dictionary key type '{keyType}' has no key codec", "use string, an integer, a Guid, a date or an enum as the key, or register a codec with a key form (TisiliaOptions.Codecs.AddPaired)");
        }
        else
        {
            key = builder.Scalar(keyScalar, position.Numbers);
            RecordAdapter(key, keyType, position.Numbers);
        }

        if (key is null)
        {
            return null;
        }

        var item = annotated?.Item(valueType, dictionary: true);
        var value = Map(valueType, item, direction, path + "/value", isRoot: false, holder: position);
        if (value is null)
        {
            return null;
        }

        value = NullableItem(value, valueType, item);

        // The comparer is an instance property invisible in metadata: the ordinal default is recorded and API authors
        // register a comparer binding for case-insensitive dictionaries.
        var comparerId = builder.StandardComparer(keyScalar ?? (keyType == typeof(DateTime) ? position.DateTime : "string"));
        RecordTypeScope(type, annotated);
        var mapId = ModelId(type, annotated, direction, variant);
        var mapUse = builder.MapOf(mapId, Names.Map(mapId, value.TypeId, item, direction), CleanName(type, annotated), key, value, comparerId,
            writeReferenceMetadata: WritesReferenceMetadata(type, info.Converter, direction, path), readReferenceMetadata: ReadsReferenceMetadata(type, info, direction), only: only);
        // DictionaryKeyPolicy is applied when System.Text.Json writes string and enum keys, never when it reads them (observed on .NET 11):
        // the response does not keep the key names of the value the server holds
        if (profile.Options.DictionaryKeyPolicy is not null && (keyType == typeof(string) || keyType.IsEnum))
        {
            DowngradeToG1(mapId + ".response", ["key-names"]);
        }

        return mapUse;
    }

    /// <summary>
    /// The use of an enum key: the type's own model where it has the key's names, else an enum written with those names.
    /// <paramref name="only"/> is the direction when the key has other names in the other one, so that a map of it goes one way.
    /// </summary>
    private TypeUse? MapEnumKey(Type keyType, WireDirection direction, string path, out WireDirection? only)
    {
        JsonStringEnumConverter? names;
        try
        {
            names = KeyNames(keyType, direction);
            only = ReferenceEquals(KeyNames(keyType, WireDirection.ServerRead), KeyNames(keyType, WireDirection.ServerWrite)) ? null : direction;
        }
        catch (InvalidOperationException e)
        {
            only = null;
            bag.Error(TisiliaCodes.EnumInvalid, "SV49", path, $"System.Text.Json cannot write the keys of enum '{keyType}' with DictionaryKeyPolicy: {e.Message}", [keyType.FullName ?? keyType.Name],
                "correct what the message names in the policy; the server fails the same way when it writes such a key");
            return null;
        }

        if (names is null)
        {
            return Map(keyType, direction, path, isRoot: false);
        }

        var outer = builder.ActiveProfileId;
        builder.ActiveProfileId = profile.Profile.Id;
        try
        {
            var key = MapEnum(keyType, names, forKey: true);
            if (key is not null)
            {
                RecordAdapter(key, keyType, profile.Numbers, converter: names);
            }

            return key;
        }
        finally
        {
            builder.ActiveProfileId = outer;
        }
    }

    /// <summary>
    /// The converter that writes the names an enum key has in a direction; null where the type's own model has them. System.Text.Json
    /// writes every enum key as a name, also where it writes the value as a number: the name <c>[JsonStringEnumMemberName]</c> gives the
    /// member, else its own, which DictionaryKeyPolicy changes on write and never on read (EnumConverter, dotnet/runtime v11.0.0).
    /// </summary>
    private JsonStringEnumConverter? KeyNames(Type keyType, WireDirection direction)
    {
        if (_keyNames.TryGetValue((keyType, direction), out var known))
        {
            return known;
        }

        var fields = keyType.GetFields(BindingFlags.Public | BindingFlags.Static);
        if (fields.Length == 0 || options.Codecs.TryGetPaired(keyType, EffectiveConverterType(profile.Options, keyType), out _)
            || EffectiveConverterInstance(keyType) is not { } own || !IsBuiltinConverter(own))
        {
            return _keyNames[(keyType, direction)] = null;
        }

        var ownNames = EnumNames(keyType, profile.Options);
        var holdsNames = options.Enums.Find(keyType).Domain == EnumDomain.Names && NamesRefusal(keyType, null, ownNames is not null) is null;
        var plain = EnumNames(keyType, OptionsFor(PlainNames))!;
        var policy = direction == WireDirection.ServerWrite && profile.Options.DictionaryKeyPolicy is { } keyPolicy
            ? new JsonStringEnumConverter(keyPolicy, allowIntegerValues: !EnumNamesOnly(keyType, null)) : null;
        var used = policy is null ? ownNames ?? plain : EnumNames(keyType, OptionsFor(policy))!;
        return _keyNames[(keyType, direction)] = Has(ownNames ?? [.. fields.Select(f => f.Name)]) ? null : ownNames is null && Has(plain) ? PlainNames : policy;

        // a client that holds integers finds a member by its name in any case, unless two members differ by case alone
        bool Has(IReadOnlyList<string> names)
        {
            var exact = holdsNames || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() < names.Distinct(StringComparer.Ordinal).Count();
            var values = names.Select((name, i) => (Name: name, Value: fields[i].GetRawConstantValue())).ToLookup(m => m.Name, m => m.Value, exact ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            return used.Select((name, i) => values[name].Contains(fields[i].GetRawConstantValue())).All(found => found);
        }
    }

    /// <summary>
    /// An enum as a converter writes it: <paramref name="converter"/>, or the type's own without one. The names are part of what a model
    /// says, so one enum has a model for each form and each set of names its positions give it.
    /// </summary>
    private TypeUse? MapEnum(Type type, JsonConverter? converter = null, bool forKey = false)
    {
        var underlyingType = Enum.GetUnderlyingType(type);
        var underlying = ScalarNameOf(underlyingType)!;
        var fields = type.GetFields(BindingFlags.Public | BindingFlags.Static);

        // the contract schema's enum shape requires at least one member (common.schema.json: members minItems 1)
        if (fields.Length == 0)
        {
            bag.Error(TisiliaCodes.EnumInvalid, "SV49", "", $"enum '{type}' has no members; the contract's enum shape needs at least one (common.schema.json members minItems 1)", fix: "declare a member, or use the underlying integer type for an open numeric value");
            return null;
        }

        var names = EnumNames(type, OptionsFor(converter));
        var stringForm = names is not null;
        var flags = type.GetCustomAttribute<FlagsAttribute>() is not null;
        var members = new List<Contract.EnumMember>();
        for (var i = 0; i < fields.Length; i++)
        {
            var raw = fields[i].GetRawConstantValue()!;
            var value = underlyingType == typeof(ulong)
                ? ((ulong)raw).ToString(System.Globalization.CultureInfo.InvariantCulture)
                : Convert.ToInt64(raw, System.Globalization.CultureInfo.InvariantCulture).ToString(System.Globalization.CultureInfo.InvariantCulture);
            members.Add(new Contract.EnumMember { Name = fields[i].Name, Value = value, SerializedName = names is null || names[i] == fields[i].Name ? null : names[i] });
        }

        RecordTypeScope(type);
        var documentedMembers = fields.Select(f => new DocumentedMember(f.Name, type, f, null)).ToList();

        // the plain ids are those of the names the type's own converter writes; other names of the same enum are other models
        var variant = names is null || converter is null || names.SequenceEqual(PlainEnumNames(type), StringComparer.Ordinal) ? "" : "." + VariantSuffix(string.Join("\n", names));

        // the client holds the names the server writes only where the converter in effect reads and writes nothing else
        var (domain, declared) = options.Enums.Find(type);
        if (domain == EnumDomain.Names)
        {
            var refusal = NamesRefusal(type, converter, stringForm);
            if (refusal is null)
            {
                var namesId = NeutralModelId(type, variant) + ".names" + variant;
                Documented.Add(new DocumentedType(namesId, type, documentedMembers));
                return builder.NameEnumOf(namesId, Names.Enum(namesId, type, stringForm: true, variant.Length > 0, forKey), CleanName(type), underlying, members);
            }

            // an explicit declaration is always answered; the default only where the names were in reach (a string-form enum)
            if (!forKey && (declared || stringForm) && _enumDomainWarned.Add(type))
            {
                bag.Warning(TisiliaCodes.EnumInvalid, "SV49", "", $"enum '{type}' keeps its integer values on the client: {refusal}", [type.FullName ?? type.Name],
                    "for names, serialize the enum with new JsonStringEnumConverter(namingPolicy, allowIntegerValues: false); or declare TisiliaOptions.Enums.Add(typeof(...), EnumDomain.Values)");
            }
        }

        // a converter that takes no integers is another form of the same names: one contract can hold both
        var byName = stringForm && EnumNamesOnly(type, converter);
        var id = NeutralModelId(type, variant) + (byName ? ".strict" + variant : stringForm ? ".string" + variant : ".number");
        Documented.Add(new DocumentedType(id, type, documentedMembers));
        var tsName = Names.Enum(id, type, stringForm, variant.Length > 0, forKey);
        return byName ? builder.EnumByNameOf(id, tsName, CleanName(type), underlying, members, flags) : builder.EnumOf(id, tsName, CleanName(type), underlying, members, flags, stringForm);
    }

    /// <summary>Why the client holds an enum's integers where its names are asked for: null when the converter reads and writes nothing but names.</summary>
    private string? NamesRefusal(Type type, JsonConverter? converter, bool stringForm)
        => !stringForm ? "System.Text.Json writes it as an integer: no JsonStringEnumConverter applies to it"
            : type.GetCustomAttribute<FlagsAttribute>() is not null ? "it is a [Flags] enum, whose combinations the server writes as lists of names or as integers"
            : !EnumNamesOnly(type, converter) ? "its converter reads integers, or writes as an integer a value no member defines"
            : null;

    /// <summary>The name the options write for each member, in the order the type declares them; null where they write numbers.</summary>
    private static IReadOnlyList<string>? EnumNames(Type type, JsonSerializerOptions options)
    {
        var names = new List<string>();
        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var json = JsonSerializer.Serialize(field.GetValue(null)!, type, options);
            if (!json.StartsWith('"'))
            {
                return null;
            }

            names.Add(JsonSerializer.Deserialize<string>(json, TisiliaJson.Plain)!);
        }

        return names.Count == 0 ? null : names;
    }

    /// <summary>The names of an enum's plain string form: what the type's own converter writes, or a JsonStringEnumConverter without options where that writes no names.</summary>
    private IReadOnlyList<string> PlainEnumNames(Type type)
        => (EffectiveConverterInstance(type) is { } own && IsBuiltinConverter(own) ? EnumNames(type, profile.Options) : null) ?? EnumNames(type, OptionsFor(PlainNames))!;

    private static readonly JsonStringEnumConverter PlainNames = new();

    /// <summary>
    /// Whether the converter in effect reads and writes the enum by name alone, observed as the string form is: a JSON number and an
    /// integer string are refused on read, and a value no member defines is refused on write. JsonStringEnumConverter does this with
    /// <c>allowIntegerValues: false</c> (dotnet/runtime v11.0.0, <c>EnumConverter</c>).
    /// </summary>
    private bool EnumNamesOnly(Type type, JsonConverter? converter)
    {
        var options = OptionsFor(converter);
        var first = Enum.GetValuesAsUnderlyingType(type).GetValue(0)!;
        var text = Convert.ToString(first, System.Globalization.CultureInfo.InvariantCulture)!;
        return Refused(() => _ = JsonSerializer.Deserialize(text, type, options))
            && Refused(() => _ = JsonSerializer.Deserialize("\"" + text + "\"", type, options))
            && (UndefinedEnumValue(type) is not { } undefined || Refused(() => _ = JsonSerializer.Serialize(undefined, type, options)));

        static bool Refused(Action action)
        {
            try
            {
                action();
                return false;
            }
            catch (JsonException)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// A value of the enum's underlying type that no member defines, nor a combination of members where the enum is <c>[Flags]</c>, or
    /// null when they define every value.
    /// </summary>
    private static object? UndefinedEnumValue(Type type)
    {
        var underlying = Enum.GetUnderlyingType(type);
        var defined = Enum.GetValuesAsUnderlyingType(type).Cast<object>().Select(v => Convert.ToDecimal(v, System.Globalization.CultureInfo.InvariantCulture)).ToHashSet();
        var flags = type.IsDefined(typeof(FlagsAttribute), inherit: false) ? defined.Select(Bits).ToList() : [];
        (decimal Min, decimal Max) range = Type.GetTypeCode(underlying) switch
        {
            TypeCode.SByte => (sbyte.MinValue, sbyte.MaxValue),
            TypeCode.Byte => (byte.MinValue, byte.MaxValue),
            TypeCode.Int16 => (short.MinValue, short.MaxValue),
            TypeCode.UInt16 => (ushort.MinValue, ushort.MaxValue),
            TypeCode.Int32 => (int.MinValue, int.MaxValue),
            TypeCode.UInt32 => (uint.MinValue, uint.MaxValue),
            TypeCode.Int64 => (long.MinValue, long.MaxValue),
            _ => (ulong.MinValue, ulong.MaxValue),
        };
        var (min, max) = range;
        var candidates = new[] { defined.Max() + 1, defined.Min() - 1, 0m, 1m }.Concat(Enumerable.Range(0, 1 << 16).Select(i => min + i));
        foreach (var candidate in candidates)
        {
            if (candidate >= min && candidate <= max && !defined.Contains(candidate) && !Combines(Bits(candidate)))
            {
                return Enum.ToObject(type, Convert.ChangeType(candidate, underlying, System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return null;

        static ulong Bits(decimal value) => value < 0 ? unchecked((ulong)(long)value) : (ulong)value;
        bool Combines(ulong value) => value != 0 && flags.Where(f => (value & f) == f).Aggregate(0UL, (all, f) => all | f) == value;
    }

    /// <summary>The profile's options with a converter in effect before their own; the profile's without one.</summary>
    private JsonSerializerOptions OptionsFor(JsonConverter? converter)
    {
        if (converter is null)
        {
            return profile.Options;
        }

        if (!_converterOptions.TryGetValue(converter, out var opts))
        {
            opts = new JsonSerializerOptions(profile.Options);
            opts.Converters.Insert(0, converter);
            _converterOptions[converter] = opts;
        }

        return opts;
    }

    private sealed record MemberPlan(JsonPropertyInfo Property, Presence Presence, IgnoreCondition Ignore, bool CanRead, bool CanWrite);

    private TypeUse? MapObject(Type type, AnnotatedType? annotated, JsonTypeInfo info, WireDirection direction, string path, string? variantId = null, string? variantTsName = null)
    {
        // a variant of a polymorphic type is the derived type's own contract plus the discriminator: even when the derived type is
        // itself polymorphic (the base listed as one of its own variants), the variant is a plain object, never the union again
        if (variantId is null && info.PolymorphismOptions is { } poly)
        {
            return MapPolymorphic(type, annotated, poly, direction, path);
        }

        // Populate, set for the type or for all types, applies to every member that can be populated (JsonPropertyInfo
        // .DetermineEffectiveObjectCreationHandlingForProperty, dotnet/runtime v11.0.0); each such member needs a registered behavior,
        // resolved below per member. The setting for all types leaves out a type that is built through constructor parameters
        var builtThroughParameters = info.CreateObject is null && info.Properties.Any(p => p.AssociatedParameter is not null);
        var typePopulate = (info.PreferredPropertyObjectCreationHandling ?? (builtThroughParameters ? JsonObjectCreationHandling.Replace : profile.Options.PreferredObjectCreationHandling)) == JsonObjectCreationHandling.Populate
            && info.PolymorphismOptions?.DerivedTypes.Any(d => d.TypeDiscriminator is not null) != true;

        // The effect of constructors, initializers and serialization callbacks is registered per type; callbacks
        // (IJsonOnDeserializing etc.) are detected and need a registration, other kinds are declared by the application
        var id = variantId ?? ModelId(type, annotated, direction);
        var hasCallbacks = info.OnDeserializing is not null || info.OnDeserialized is not null || info.OnSerializing is not null || info.OnSerialized is not null;
        var typeRegistration = options.Behaviors.FindType(type);
        if (hasCallbacks && typeRegistration?.Kind != BehaviorKind.Callback)
        {
            bag.Error(TisiliaCodes.BehaviorEffect, "SV19", path, $"type '{type}' has serialization callbacks (IJsonOnDeserializing etc.) whose effect is not described", [NeutralModelId(type)],
                "register a BehaviorRegistration of kind 'callback' for the type: identity, normalized with a projection, or opaque");
            return null;
        }

        IReadOnlyList<string>? typeBehaviorIds = null;
        var opaque = false;
        if (typeRegistration is not null)
        {
            var typeBehaviorId = RegisterBehavior(type, annotated, null, typeRegistration, path);
            if (typeBehaviorId is null)
            {
                return null;
            }

            typeBehaviorIds = [typeBehaviorId];
            opaque |= typeRegistration.Effect == BehaviorEffect.Opaque;
        }
        var props = new List<PropertySpec>();
        var documented = new List<DocumentedMember>();
        var failed = false;
        Extension extension = new NoExtension();
        AdditionalPolicy additional = direction == WireDirection.ServerRead
            // the type's own [JsonUnmappedMemberHandling] decides over the options' (JsonTypeInfo.EffectiveUnmappedMemberHandling, dotnet/runtime v11.0.0)
            ? ((info.UnmappedMemberHandling ?? profile.Options.UnmappedMemberHandling) == JsonUnmappedMemberHandling.Disallow ? new RejectAdditional() : new IgnoreAdditional())
            : new IgnoreAdditional();
        // what the server constructs from {} — initializers, constructor defaults and constructor logic — observed once per type
        var constructedFromEmpty = direction == WireDirection.ServerRead && typeRegistration is null ? new Lazy<object?>(() => ConstructFromEmpty(type)) : null;
        // members the server writes but never reads, and members it reads and has no getter for: (CLR name, wire name)
        var computed = new List<(string Member, string Wire)>();
        var hidden = new List<(string Member, string Wire)>();
        foreach (var prop in info.Properties)
        {
            var pPath = path + "/" + prop.Name;
            // under ReferenceHandler.Preserve System.Text.Json reads a property name that starts with '$' as reference metadata and throws
            // ("Properties that start with '$' are not allowed in types that support metadata", observed on .NET 11)
            if (direction == WireDirection.ServerRead && ReferenceEquals(profile.Options.ReferenceHandler, ReferenceHandler.Preserve) && prop.Name.StartsWith('$'))
            {
                bag.Error(TisiliaCodes.ReferencePreserve, "SV20", pPath, $"'{type.Name}.{prop.Name}': under ReferenceHandler.Preserve, System.Text.Json reads a property name that starts with '$' as reference metadata and refuses the request", [id],
                    "rename the JSON property, or read this body with a profile without reference preservation");
                failed = true;
                continue;
            }

            if (prop.IsExtensionData)
            {
                // a JsonObject's entries are written as members of the object, like a dictionary's (JsonObjectConverter.WriteExtensionDataValue,
                // dotnet/runtime v11.0.0)
                var valueType = prop.PropertyType.IsGenericType ? prop.PropertyType.GetGenericArguments().Last() : typeof(object);
                var valueUse = Map(valueType, direction, pPath, isRoot: false);
                if (valueUse is null)
                {
                    failed = true;
                    continue;
                }

                extension = new CaptureExtension { Value = valueUse, Collision = "reject" };
                var valueCodec = builder.GetCodec(valueUse.CodecId)!;
                var cap = direction == WireDirection.ServerRead ? valueCodec.Capabilities.Request : valueCodec.Capabilities.Response;
                if (cap is not null)
                {
                    additional = new CaptureAdditional { Wire = cap.Wire };
                }

                continue;
            }

            // Populate reuses the initialized instance through the getter, so a get-only collection/object member is readable on the
            // server (learn.microsoft.com "Populate initialized properties": read-only properties can be populated)
            var populate = prop.ObjectCreationHandling == JsonObjectCreationHandling.Populate || (prop.ObjectCreationHandling is null && typePopulate && CanPopulate(prop));
            var canRead = prop.Set is not null || prop.AssociatedParameter is not null || (populate && prop.Get is not null);
            var canWrite = prop.Get is not null;
            // System.Text.Json (JsonPropertyInfo.DetermineSerializationCapabilities, v11.0.0): without a [JsonIgnore] of its own or of
            // its type, a collection member that only has a setter is never read, and a read-only member of another type is not written
            // under IgnoreReadOnlyProperties (properties) / IgnoreReadOnlyFields (fields) unless a ShouldSerialize predicate was set
            var memberInfo = prop.AttributeProvider as MemberInfo;
            if (DeclaredIgnoreCondition(prop, type, out _) is null)
            {
                var collectionMember = IsCollectionType(prop.PropertyType);
                if (collectionMember && prop.Get is null && prop.Set is not null && prop.AssociatedParameter is null)
                {
                    canRead = false;
                }

                var ignoreReadOnly = memberInfo is PropertyInfo ? profile.Options.IgnoreReadOnlyProperties : memberInfo is FieldInfo && profile.Options.IgnoreReadOnlyFields;
                if (!collectionMember && prop.Get is not null && prop.Set is null && ignoreReadOnly && prop.ShouldSerialize is null)
                {
                    canWrite = false;
                }
            }
            var (ignore, ownPredicate, replaced) = WriteCondition(prop, type);
            if (ignore == IgnoreCondition.Always || (direction == WireDirection.ServerRead && !canRead) || (direction == WireDirection.ServerWrite && !canWrite))
            {
                continue;
            }

            var conditional = ignore is IgnoreCondition.WhenWritingNull or IgnoreCondition.WhenWritingDefault or IgnoreCondition.WhenWriting;
            var memberName = (prop.AttributeProvider as MemberInfo)?.Name;
            var memberRegistration = options.Behaviors.FindMember(type, memberName, prop.Name);
            // a member of a declared presence wrapper type (Optional<T>) is the wrapper's value, which a request may leave out; a response
            // must leave the absent state out too, or the client could not tell a member never set from one sent
            var wrapper = options.PresenceWrappers.Find(prop.PropertyType);
            if (wrapper is not null && direction == WireDirection.ServerWrite && !OmitsAbsentState(type, prop, ignore))
            {
                bag.Error(TisiliaCodes.BehaviorEffect, "SV19", pPath, $"member '{type.Name}.{prop.Name}' holds presence wrapper '{CleanName(wrapper.OpenType)}', and System.Text.Json writes the wrapper's absent state too: a response would carry a value for a member never set", [id],
                    "leave the absent state out of responses: a ShouldSerialize predicate that answers false for it (a type info modifier), or [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] on the member");
                failed = true;
                continue;
            }

            // a predicate of the application's own decides whether the member is written, whatever ignore condition it replaced: an undescribed
            // delegate that needs a registration (the predicate of a [JsonIgnore] condition is System.Text.Json's, which the condition describes)
            if (direction == WireDirection.ServerWrite && ownPredicate && memberRegistration?.Kind != BehaviorKind.ShouldSerialize && wrapper is null)
            {
                bag.Error(TisiliaCodes.BehaviorEffect, "SV19", pPath, $"property '{type.Name}.{prop.Name}' has a ShouldSerialize delegate whose condition is not described{(replaced is null ? "" : $" (it decides instead of {replaced})")}", [id],
                    "register a BehaviorRegistration of kind 'should-serialize' for the member");
                failed = true;
                continue;
            }

            var written = MemberAnnotations(annotated, prop, direction);
            var use = wrapper is not null ? MapWrapped(prop, info, written, wrapper, direction, pPath) : Map(prop.PropertyType, written, direction, pPath, isRoot: false, prop, owner: info);
            if (use is null)
            {
                failed = true;
                continue;
            }

            var presence = direction == WireDirection.ServerRead
                ? (HasToBeSent(prop) ? Presence.Required : Presence.Optional)
                : (conditional || ownPredicate ? Presence.Optional : Presence.Required);
            var creation = populate ? ObjectCreationHandling.Populate : ObjectCreationHandling.Replace;
            // a populated member changes the constructed value and needs a registration of kind 'populate'; other registered
            // member effects (setter, getter, other) are recorded as declared by the application
            if (creation == ObjectCreationHandling.Populate && direction == WireDirection.ServerRead && memberRegistration?.Kind != BehaviorKind.Populate)
            {
                bag.Error(TisiliaCodes.BehaviorEffect, "SV19", pPath, $"member '{type.Name}.{prop.Name}' uses Populate object creation: the received JSON and the constructed value differ; register the effect with TisiliaOptions.Behaviors.Add(...) as identity, normalized (with a projection) or opaque", [id],
                    "new BehaviorRegistration { ClrType = typeof(" + type.Name + "), MemberName = \"" + prop.Name + "\", Kind = BehaviorKind.Populate, Effect = BehaviorEffect.Normalized, ... }");
                failed = true;
                continue;
            }

            // An omitted wrapper member is the wrapper's absent state: an initializer or constructor that sets it changes the received value
            if (wrapper is not null && constructedFromEmpty is not null && presence == Presence.Optional && !populate && memberRegistration is null
                && constructedFromEmpty.Value is { } built && Conformance.DomainProjector.GetterOf(prop)?.Invoke(built) is { } held && wrapper.IsPresent(held))
            {
                bag.Error(TisiliaCodes.BehaviorEffect, "SV19", pPath, $"member '{type.Name}.{prop.Name}' is optional in the request, but when the client leaves it out the server holds a present '{CleanName(wrapper.OpenType)}' instead of its absent state (an initializer, a constructor default or constructor logic)", [id],
                    "remove the default, or make the member required");
                failed = true;
                continue;
            }

            // An omitted optional nullable member reads as null (the suite's request oracle); an initializer, a constructor
            // default or constructor logic that constructs something else changes the received value and must be registered
            if (wrapper is null && constructedFromEmpty is not null && presence == Presence.Optional && use.SemanticNullable && !populate && memberRegistration is null
                && ConstructedMemberValue(prop, constructedFromEmpty.Value) is { } constructed)
            {
                bag.Error(TisiliaCodes.BehaviorEffect, "SV19", pPath, $"member '{type.Name}.{prop.Name}' is optional and nullable in the request, but when the client omits it the server constructs {constructed} instead of null (an initializer, a constructor default or constructor logic)", [id],
                    "make the member required, remove the default, or register a BehaviorRegistration of kind 'initializer' or 'constructor' for it (normalized with a projection, or opaque)");
                failed = true;
                continue;
            }

            // null is one of the values of any JSON, so the type cannot leave it out; a server that respects nullable annotations refuses it
            // (JsonPropertyInfo<T>.ReadJsonAndSetMember, dotnet/runtime v11.0.0). JsonElement holds a null as a value of its own
            if (direction == WireDirection.ServerRead && profile.Options.RespectNullableAnnotations && !prop.IsSetNullable && (prop.PropertyType == typeof(object) || prop.PropertyType == typeof(JsonNode)))
            {
                bag.Warning(TisiliaCodes.NullabilityMismatch, "SV06", pPath, $"member '{type.Name}.{prop.Name}' takes any JSON value and is not nullable: the server refuses null for it (RespectNullableAnnotations), and the client, for which null is one of the values, sends it", [id],
                    $"declare it '{(prop.PropertyType == typeof(object) ? "object" : nameof(JsonNode))}?' where null is a value the server takes, or JsonElement, which holds a null; else check the value before it is sent");
            }

            // Without a getter of any kind, the runner cannot see what the server made of the value, whatever a registration says of it (an opaque one claims nothing
            // already)
            if (direction == WireDirection.ServerRead && Conformance.DomainProjector.GetterOf(prop) is null)
            {
                if (memberRegistration?.Effect != BehaviorEffect.Opaque && typeRegistration?.Effect != BehaviorEffect.Opaque)
                {
                    hidden.Add((memberName ?? prop.Name, prop.Name));
                }
            }
            // What a hand-written setter stores cannot be read from metadata (auto-property accessors are
            // [CompilerGenerated]); without a registration the request claim rests on the conformance suite alone
            else if (direction == WireDirection.ServerRead && memberRegistration is null && typeRegistration is null && prop.AssociatedParameter is null && prop.Set is not null
                && memberInfo is PropertyInfo { SetMethod: { } setter } && !setter.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), inherit: false))
            {
                bag.Warning(TisiliaCodes.BehaviorEffect, "SV19", pPath, $"property '{type.Name}.{prop.Name}' has a hand-written setter: what it stores cannot be read from metadata, so the request claim rests on the conformance suite", [id],
                    "register a BehaviorRegistration of kind 'setter' for the member: identity when it stores the value unchanged, normalized with a projection, or opaque");
            }

            IReadOnlyList<string>? behaviorIds = null;
            if (memberRegistration is not null)
            {
                var behaviorId = RegisterBehavior(type, annotated, prop.Name, memberRegistration, pPath);
                if (behaviorId is null)
                {
                    failed = true;
                    continue;
                }

                behaviorIds = [behaviorId];
                opaque |= memberRegistration.Effect == BehaviorEffect.Opaque;
            }

            // A member that System.Text.Json writes but cannot read (no setter, init accessor, constructor parameter
            // or Populate; [JsonIgnore(Condition = WhenReading)] removes the setter) holds what the type's own code puts there, an
            // initializer or a computed getter. The runner builds server values by reading generated ones, so the response round trip
            // through it is observable one way only, unless a registered getter behavior describes the effect with a projection (or a
            // type-level one does: normalized, its projection may compute the member; opaque, the type is G1 already; an identity
            // registration — a validating callback — says nothing about the member)
            if (direction == WireDirection.ServerWrite && !canRead && memberRegistration is null && (typeRegistration is null || typeRegistration.Effect == BehaviorEffect.Identity))
            {
                computed.Add((memberName ?? prop.Name, prop.Name));
            }

            // the use is direction-specific (a request model's codec has no response capability): each direction records its own codec
            // id and the scope merges the two when the type is used both ways (SV20)
            profile.AddScope(CleanName(type, annotated) + "." + prop.Name, ScopeKind.Member, canRead && direction == WireDirection.ServerRead ? use.CodecId : null, canWrite && direction == WireDirection.ServerWrite ? use.CodecId : null, prop.IsRequired,
                prop.IsGetNullable ? Nullability.Yes : Nullability.No, prop.IsSetNullable ? Nullability.Yes : Nullability.No, creation, ignore, behaviorIds);
            if (wrapper is not null)
            {
                profile.SetPresenceWrapper(CleanName(type, annotated) + "." + prop.Name, new Contract.PresenceWrapper { ClrType = CleanName(wrapper.OpenType), PresentMember = wrapper.PresentMember, ValueMember = wrapper.ValueMember });
            }
            props.Add(new PropertySpec(prop.Name, use, presence, presence, presence));
            documented.Add(new DocumentedMember(prop.Name, prop.PropertyType, memberInfo, prop.AssociatedParameter?.AttributeProvider, OptionsFor(NamedConverter(prop))));
        }

        if (failed)
        {
            return null;
        }

        RecordTypeScope(type, annotated, typeBehaviorIds);
        var objectUse = builder.ObjectOf(id, variantTsName ?? Names.Object(id, type, annotated, direction), CleanName(type, annotated), props, profile.NameMatchingId, profile.DuplicatePolicyId,
            readAdditional: additional, writeAdditional: additional, extension: extension,
            emitRead: direction == WireDirection.ServerRead, emitWrite: direction == WireDirection.ServerWrite,
            writeReferenceMetadata: WritesReferenceMetadata(type, info.Converter, direction, path), readReferenceMetadata: ReadsReferenceMetadata(type, info, direction));
        Documented.Add(new DocumentedType(id, type, documented));
        if (computed.Count > 0)
        {
            // the structural equivalence preserves "member-values"; these members' values are the exception
            var aspects = computed.Select(c => "member-value:" + c.Wire).ToList();
            DowngradeToG1(id + ".response", aspects);
            var members = string.Join(", ", computed.Select(c => c.Member));
            var one = computed.Count == 1;
            bag.Warning(TisiliaCodes.BehaviorEffect, "SV19", path, $"'{type.Name}' writes {members} but System.Text.Json never reads {(one ? "it" : "them")} (no setter, init accessor or constructor parameter, or [JsonIgnore(Condition = WhenReading)]): {(one ? "its value comes" : "their values come")} from the type itself (an initializer or a computed getter), so the conformance runner cannot build a server value from a generated one and the response claims no round trip (G1, notPreserved {string.Join(", ", aspects)})", [id],
                $"to claim G2, let System.Text.Json read {(one ? "it" : "each of them")} (an init accessor or a constructor parameter), or register a BehaviorRegistration of kind 'getter' for {(one ? "the member" : "each member")} (normalized, with a projection that computes the value)");
        }

        if (hidden.Count > 0)
        {
            var aspects = hidden.Select(h => "member-value:" + h.Wire).ToList();
            DowngradeToG1(id + ".request", aspects);
            var one = hidden.Count == 1;
            bag.Warning(TisiliaCodes.BehaviorEffect, "SV19", path, $"'{type.Name}' takes {string.Join(", ", hidden.Select(h => h.Member))} but has no getter for {(one ? "it" : "them")}: the type alone knows what the server made of the value, so the conformance runner cannot compare it with what the client sent and the request claims no round trip (G1, notPreserved {string.Join(", ", aspects)})", [id],
                $"to claim G2, give {(one ? "the member" : "each member")} a getter; a private one is enough, and the member stays out of responses");
        }

        if (opaque)
        {
            // SV19: an opaque behavior on the path forbids G2 claims — the type's own equivalences are G1 (no round-trip claim)
            foreach (var suffix in new[] { "request", "response" })
            {
                if (builder.GetEquivalence(id + "." + suffix) is { } eq && eq.Grade != Grade.G1)
                {
                    builder.AddEquivalence(eq with { Grade = Grade.G1 });
                }
            }
        }

        return objectUse;
    }

    /// <summary>
    /// The value of a presence wrapper member: the wrapper's type argument as the wrapper's converter reads and writes it, with the
    /// profile's options — no number handling reaches it, a declared DateTime wire does — and nullable when the member's own converter reads
    /// JSON null as a present wrapper that holds null (observed).
    /// </summary>
    private TypeUse? MapWrapped(JsonPropertyInfo prop, JsonTypeInfo owner, AnnotatedType? annotated, PresenceWrapperRegistration wrapper, WireDirection direction, string path)
    {
        var value = prop.PropertyType.GetGenericArguments()[0];
        var nullable = ReadsNullAsPresent(prop, wrapper);
        return Map(nullable ? value : Nullable.GetUnderlyingType(value) ?? value, annotated?.Arguments[0], direction, path, isRoot: false, member: null, nullableRoot: nullable,
            holder: new Position(profile.Numbers, DateTimeScalar(prop, owner)));
    }

    /// <summary>
    /// The type of a member as C# wrote it: at the constructor parameter that a request is read into, else at the property or field.
    /// Unknown for a member that a type info modifier added or gave another type.
    /// </summary>
    private static AnnotatedType? MemberAnnotations(AnnotatedType? owner, JsonPropertyInfo prop, WireDirection direction)
    {
        if (owner is null)
        {
            return null;
        }

        var read = direction == WireDirection.ServerRead ? prop.AssociatedParameter?.AttributeProvider as ParameterInfo : null;
        return prop.AttributeProvider is MemberInfo member && owner.Member(member, read) is { } written && written.Type == prop.PropertyType
            ? written
            : AnnotatedType.Unknown(prop.PropertyType);
    }

    private bool ReadsNullAsPresent(JsonPropertyInfo prop, PresenceWrapperRegistration wrapper)
    {
        try
        {
            return JsonSerializer.Deserialize("null", prop.PropertyType, OptionsFor(NamedConverter(prop))) is { } read && wrapper.IsPresent(read) && wrapper.ValueOf(read) is null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether System.Text.Json leaves a presence wrapper's absent state out of what it writes. A ShouldSerialize predicate decides when
    /// the member has one — [JsonIgnore(Condition = WhenWritingDefault)] on the member is one, and one a type info modifier sets replaces
    /// any ignore condition (dotnet/runtime v11.0.0, <c>JsonPropertyInfo.ShouldSerialize</c>) — asked with an instance of the type that no
    /// constructor ran for. Without one, the options' WhenWritingDefault leaves the default out, which the absent state is, and a member
    /// whose [JsonIgnore] predicate a modifier removed is always written (<paramref name="ignore"/> is then Never).
    /// </summary>
    private static bool OmitsAbsentState(Type type, JsonPropertyInfo prop, IgnoreCondition ignore)
    {
        if (prop.ShouldSerialize is not { } predicate)
        {
            return ignore == IgnoreCondition.WhenWritingDefault;
        }

        if (type.IsAbstract)
        {
            return false;
        }

        try
        {
            return !predicate(System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type), Activator.CreateInstance(prop.PropertyType));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>
    /// The value System.Text.Json constructs for an empty JSON object — what the server holds for every omitted member — or null
    /// when it cannot build one (a constructor or callback that rejects it). The object is read with options that require no member:
    /// one that every request carries says nothing about those a request may leave out. The application's own code runs, exactly as
    /// for a request with an empty body; any failure only means the effect cannot be observed.
    /// </summary>
    private object? ConstructFromEmpty(Type type)
    {
        try
        {
            return JsonSerializer.Deserialize("{}", type, _withoutRequired ??= WithoutRequired(profile.Options));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }

    private JsonSerializerOptions? _withoutRequired;

    /// <summary>Whether System.Text.Json refuses an object without the member.</summary>
    private bool HasToBeSent(JsonPropertyInfo prop) => prop.IsRequired || (profile.Options.RespectRequiredConstructorParameters && prop.AssociatedParameter is { HasDefaultValue: false });

    /// <summary>Whether a request can leave the member out, for which the server then holds null.</summary>
    internal bool IsNullWhenLeftOut(PropertyInfo member)
    {
        try
        {
            return member.ReflectedType is { } type && profile.Options.GetTypeInfo(type) is { Kind: JsonTypeInfoKind.Object } info
                && !info.Properties.Any(p => (p.AttributeProvider as MemberInfo)?.Name == member.Name && HasToBeSent(p))
                && ConstructFromEmpty(type) is { } empty && member.GetValue(empty) is null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return false; // the effect cannot be observed
        }
    }

    private static JsonSerializerOptions WithoutRequired(JsonSerializerOptions options)
    {
        var copy = new JsonSerializerOptions(options);
        copy.TypeInfoResolver = (copy.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver()).WithAddedModifier(static info =>
        {
            // also those of the constructor parameters that RespectRequiredConstructorParameters asks for
            foreach (var member in info.Properties)
            {
                member.IsRequired = false;
            }
        });
        return copy;
    }

    /// <summary>
    /// The member's value in the object constructed from {} as JSON, or null when it is null — as the default of a union is, whose JSON is
    /// null — or cannot be read. Where the constructor takes no empty object (it refuses a null argument, say), the default of the
    /// parameter that the member is read into.
    /// </summary>
    private string? ConstructedMemberValue(JsonPropertyInfo prop, object? constructed)
    {
        try
        {
            var held = constructed is not null ? Conformance.DomainProjector.GetterOf(prop)?.Invoke(constructed) : prop.AssociatedParameter is { HasDefaultValue: true } parameter ? parameter.DefaultValue : null;
            return held is { } value && JsonSerializer.Serialize(value, value.GetType(), Conformance.MetadataFallback.OptionsFor(value.GetType(), profile.Options)) is not "null" and var json ? Trimmed(json, 80) : null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static string Trimmed(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    private TypeUse? MapPolymorphic(Type type, AnnotatedType? annotated, JsonPolymorphismOptions poly, WireDirection direction, string path)
    {
        if (poly.UnknownDerivedTypeHandling != JsonUnknownDerivedTypeHandling.FailSerialization)
        {
            bag.Error(TisiliaCodes.UnresolvedReference, "SV03", path, $"polymorphic type '{type}' uses UnknownDerivedTypeHandling.{poly.UnknownDerivedTypeHandling}; falling back to the base type loses information", [NeutralModelId(type)],
                "leave UnknownDerivedTypeHandling at FailSerialization and name every derived type with [JsonDerivedType(typeof(...), \"name\")]");
            return null;
        }

        // A type classifier takes the place of the discriminator when System.Text.Json reads the type: the derived type is the one the
        // application's code names for the payload, whatever $type says (JsonSerializer.TryReadMetadata, dotnet/runtime v11.0.0). It
        // has no part in writing.
        if (direction == WireDirection.ServerRead && profile.Options.GetTypeInfo(type).TypeClassifier is not null)
        {
            bag.Error(TisiliaCodes.UnresolvedReference, "SV03", path, $"polymorphic type '{type}' is read through a type classifier; the derived type the server reads is decided by the application's code, which the contract cannot describe", [NeutralModelId(type)],
                "read the type by its discriminator alone: remove the type classifier, or receive the request as a type without one");
            return null;
        }

        var discriminator = poly.TypeDiscriminatorPropertyName ?? "$type";
        var id = ModelId(type, annotated, direction);
        var variants = new List<UnionVariant>();
        var wireVariants = new List<TaggedVariant>();
        var deps = new List<string>();
        foreach (var derived in poly.DerivedTypes)
        {
            if (derived.TypeDiscriminator is null)
            {
                bag.Error(TisiliaCodes.TaggedUnionInvalid, "SV13", path, $"derived type '{derived.DerivedType}' of '{type}' has no discriminator; untagged derived types cannot be dispatched", [NeutralModelId(type)],
                    "give the derived type a discriminator: [JsonDerivedType(typeof(...), \"name\")]");
                return null;
            }

            if (derived.TypeDiscriminator is string { Length: 0 })
            {
                bag.Error(TisiliaCodes.TaggedUnionInvalid, "SV13", path, $"the discriminator of derived type '{derived.DerivedType}' of '{type}' is an empty string, and a contract names each variant by its discriminator", [NeutralModelId(type)],
                    "give the derived type a discriminator with a name: [JsonDerivedType(typeof(…), \"name\")]");
                return null;
            }

            DiscriminatorTag tag = derived.TypeDiscriminator switch
            {
                string s => new StringTag { Value = s },
                int i => new NumberTag { Text = i.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                _ => throw new InvalidOperationException("unexpected discriminator type"),
            };
            var tagText = derived.TypeDiscriminator is string ts ? ts : derived.TypeDiscriminator.ToString()!;
            var derivedInfo = profile.Options.GetTypeInfo(derived.DerivedType);
            // the variant's own model: the same derived type used directly (declared type Dog, no discriminator on the wire) is a
            // different model, and the base type may be one of its own variants
            // under the mapper's model scope like every other model: a profile with its own scope describes its variants itself
            var variantId = ModelPrefix + ProfileContext.IdPart(ModelPrefix, ProfileContext.IdText(CleanName(type, annotated)) + "." + tagText, "." + DirectionSuffix(direction), IdReserve) + "." + DirectionSuffix(direction);
            // [JsonDerivedType] names a derived type without annotations: where a type argument of the base type may be null, so may those of
            // a generic derived type
            var variant = derived.DerivedType == type ? annotated
                : annotated is null ? null
                : annotated.HoldsNull ? AnnotatedType.Unknown(derived.DerivedType) : AnnotatedType.Plain(derived.DerivedType);
            var variantTsName = Names.Variant(variantId, derived.DerivedType, variant, direction, derived.DerivedType == type ? tagText : null);
            var derivedUse = MapDerivedWithDiscriminator(type, derived.DerivedType, variant, derivedInfo, discriminator, tag, direction, path + "/" + derived.DerivedType.Name, variantId, variantTsName);
            if (derivedUse is null)
            {
                return null;
            }

            variants.Add(new UnionVariant { Tag = tagText, Use = derivedUse });
            deps.Add(derivedUse.CodecId);
            var codec = builder.GetCodec(derivedUse.CodecId)!;
            var cap = direction == WireDirection.ServerRead ? codec.Capabilities.Request : codec.Capabilities.Response;
            if (cap is null)
            {
                return Unsupported(type, path, $"derived type '{derived.DerivedType}' has no {DirectionSuffix(direction)} wire");
            }

            wireVariants.Add(new TaggedVariant { Tag = tag, Wire = cap.Wire });
        }

        if (direction == WireDirection.ServerWrite && !type.IsAbstract && !type.IsInterface && poly.DerivedTypes.All(d => d.DerivedType != type))
        {
            bag.Error(TisiliaCodes.TaggedUnionInvalid, "SV13", path, $"polymorphic type '{type}' is concrete but not one of its own derived types: System.Text.Json writes instances of '{type.Name}' without a discriminator, which the tagged union cannot decode", [NeutralModelId(type)],
                $"make '{type.Name}' abstract, or list it with [JsonDerivedType(typeof({type.Name}), \"…\")]");
            return null;
        }

        if (variants.Count == 0)
        {
            return Unsupported(type, path, $"polymorphic type '{type}' declares no derived types", "name every derived type with [JsonDerivedType(typeof(...), \"name\")], or leave out [JsonPolymorphic]");
        }

        builder.AddType(new Model { Id = id, TsName = Names.Object(id, type, annotated, direction), ClrIdentity = CleanName(type, annotated), Shape = new UnionShape { Variants = variants } });
        Documented.Add(new DocumentedType(id, type, []));
        var wireId = id + (direction == WireDirection.ServerRead ? ".read" : ".write");
        // a value written before is {"$ref": id} whichever variant it is; each variant's own wire carries its $id
        var unionInfo = profile.Options.GetTypeInfo(type);
        var unionReferences = direction == WireDirection.ServerRead ? ReadsReferenceMetadata(type, unionInfo, direction, referenceOnly: true) : WritesReferenceMetadata(type, unionInfo.Converter, direction, path);
        builder.AddWire(new Wire { Id = wireId, Direction = direction, Shape = new TaggedUnionWire { Discriminator = discriminator, Variants = wireVariants, ReferenceMetadata = unionReferences ? true : null } });
        return AddUnionCodec(type, annotated, id, new WireRef { WireId = wireId, Direction = direction }, deps);
    }

    /// <summary>The codec of a union in the direction of its wire, over the codecs of its cases.</summary>
    private TypeUse AddUnionCodec(Type type, AnnotatedType? annotated, string id, WireRef wire, IEnumerable<string> cases)
    {
        var direction = wire.Direction;
        var eqId = id + "." + DirectionSuffix(direction);
        builder.AddEquivalence(new Equivalence
        {
            Id = eqId,
            Version = "0.1.0",
            DomainTypeId = id,
            Scope = direction == WireDirection.ServerRead ? EquivalenceScope.Request : EquivalenceScope.Response,
            Grade = Grade.G2,
            DomainRuleId = Builtins.DomainRule("union"),
            DotnetOracle = new BuiltinImpl { Id = Builtins.OracleStructural },
            TypescriptOracle = new BuiltinImpl { Id = Builtins.OracleStructural },
            NormalizationId = Builtins.NormalizeIdentity,
            Preserved = ["variant", "member-values"],
            NotPreserved = ["reference-identity"],
        });
        var valueCap = new ValueCapability
        {
            Wire = wire,
            Implementation = new BuiltinImpl { Id = Builtins.CodecImpl("union", direction == WireDirection.ServerRead ? "encode" : "decode") },
            NullBehavior = NullBehavior.Reject,
            EquivalenceId = eqId,
            DomainRuleId = Builtins.DomainRule("union"),
        };
        builder.AddCodec(new Codec
        {
            Id = id + ".codec",
            TypeId = id,
            Origin = CodecOrigin.Builtin,
            BindingId = Builtins.BindingFor("union"),
            ValidateDomain = new BuiltinImpl { Id = Builtins.CodecImpl("union", "validate") },
            Capabilities = new Capabilities
            {
                Request = direction == WireDirection.ServerRead ? valueCap : null,
                Response = direction == WireDirection.ServerWrite ? valueCap : null,
                RequestInput = new InputCapability { Implementation = new BuiltinImpl { Id = Builtins.CodecImpl("union", "parse-input") }, InputKind = InputKind.JsonValue, EditorId = Builtins.EditorJson },
            },
            Dependencies = cases.Distinct(StringComparer.Ordinal).ToList(),
            ProfileIds = [],
        });
        RecordTypeScope(type, annotated);
        return new TypeUse { TypeId = id, CodecId = id + ".codec", SemanticNullable = false };
    }

    private const string OtherUnion = "make the cases derived types of one base, with [JsonDerivedType] and a discriminator for each, or give the union a converter of its own with a paired codec (TisiliaOptions.Codecs.AddPaired)";

    /// <summary>A case of a union: <paramref name="Json"/> has a wire for each kind of JSON the case is, and <paramref name="Form"/> is what its value is in the client.</summary>
    private sealed record UnionCase(Type Type, string Name, string Tag, TypeUse Use, IReadOnlyList<TokenBranch> Json, string Form);

    /// <summary>
    /// A C# union. Its JSON is that of the case it holds, and nothing in it names the case (JsonUnionConverter, dotnet/runtime v11.0.1), so the
    /// contract describes the unions whose cases are JSON of different kinds: by the kind System.Text.Json finds the case to read
    /// (JsonTypeInfo.BuildUnionValueTypeMap), and the client the case it is given. Of any other union it names the cases that are not told apart.
    /// </summary>
    private TypeUse? MapUnion(Type type, AnnotatedType? annotated, JsonTypeInfo info, WireDirection direction, string path, Position position, string variant)
    {
        var cases = new List<UnionCase>();
        foreach (var given in info.UnionCases)
        {
            if (MapCase(type, annotated, info, given.CaseType, direction, path, position) is not { } mapped)
            {
                return null;
            }

            cases.Add(mapped);
        }

        if (cases.Count == 0)
        {
            return Unsupported(type, path, $"union '{type}' has no cases", "give it a public constructor for each case");
        }

        if (UnionProblem(info, cases, direction) is var (problem, fix))
        {
            return Unsupported(type, path, $"union '{type}' {problem}", fix);
        }

        // what tells the cases apart is gone where references are kept: a list is an object then, and a value written before is {"$ref"} whatever it was
        if (cases.FirstOrDefault(c => profile.Options.GetTypeInfo(c.Type) is var held && (WritesReferenceMetadata(c.Type, held.Converter, direction, path) || ReadsReferenceMetadata(c.Type, held, direction))) is { } kept)
        {
            bag.Error(TisiliaCodes.ReferencePreserve, "SV20", path, $"union '{type}' has the case {kept.Name}, whose JSON has reference metadata under ReferenceHandler.Preserve, and its kind no longer tells the case", [NeutralModelId(type)],
                "leave ReferenceHandler.Preserve out of the options this position uses, or " + OtherUnion);
            return null;
        }

        var id = ModelId(type, annotated, direction, variant);
        var branches = cases.SelectMany(c => c.Json).ToList();
        var wire = new WireRef { WireId = id + (direction == WireDirection.ServerRead ? ".read" : ".write"), Direction = direction };
        // one kind of JSON is no choice: such a union has the wire of its only case, which is there unless the case holds the union
        var only = branches.Count == 1 && !_recursive.Contains(id) ? builder.GetWire(branches[0].Wire.WireId) : null;
        if (branches.Count == 1 && only is null)
        {
            return Unsupported(type, path, $"union '{type}' has the case {cases[0].Name} alone, which holds the union itself", $"use {cases[0].Name} in place of the union");
        }

        builder.AddWire(only is not null ? only with { Id = wire.WireId } : new Wire { Id = wire.WireId, Direction = direction, Shape = new TokenUnionWire { Branches = branches } });
        builder.AddType(new Model { Id = id, TsName = Names.Object(id, type, annotated, direction), ClrIdentity = CleanName(type, annotated), Shape = new UnionShape { Variants = [.. cases.Select(c => new UnionVariant { Tag = c.Tag, Use = c.Use })] } });
        Documented.Add(new DocumentedType(id, type, []));
        return AddUnionCodec(type, annotated, id, wire, cases.Select(c => c.Use.CodecId));
    }

    private UnionCase? MapCase(Type type, AnnotatedType? annotated, JsonTypeInfo info, Type given, WireDirection direction, string path, Position position)
    {
        var caseType = Nullable.GetUnderlyingType(given) ?? given;
        var name = TisiliaContractExporter.FriendlyName(caseType);
        path += "/" + name;
        if (UnionInfo(caseType) is not null)
        {
            // System.Text.Json reads no case that is a union either
            Unsupported(type, path, $"union '{type}' has the case {name}, which is a union itself: the JSON names neither its case nor that of the other", OtherUnion);
            return null;
        }

        var parameter = type.GetConstructors().Select(c => c.GetParameters()).FirstOrDefault(p => p.Length == 1 && p[0].ParameterType == given)?[0];
        var named = parameter is null ? null : annotated?.Member(parameter.Member, parameter);
        // the number handling of a union is its own, or that of the options: the one of a collection around it does not reach its cases
        // (JsonUnionConverter.OnTryRead). A number case is not asked for the "NaN" of a JSON string unless it reads numbers from strings
        // (GetSupportedJsonValueTypes of the number converters)
        var numbers = NumbersAt(caseType, owner: info);
        var asked = direction == WireDirection.ServerRead && NumberTypes.Contains(caseType) && !numbers.ReadFromString ? numbers with { NamedLiterals = false } : numbers;
        var use = Map(caseType, named, direction, path, isRoot: false, owner: asked == numbers ? info : null, holder: new Position(NumberTypes.Contains(caseType) ? asked : profile.Numbers, position.DateTime));
        if (use is null)
        {
            return null;
        }

        if (builder.WireOf(use, direction) is not { } wire)
        {
            Unsupported(type, path, $"the case {name} of union '{type}' has no {DirectionSuffix(direction)} wire", OtherUnion);
            return null;
        }

        // a type under construction, which has this union as a member, is known by its metadata alone
        var kind = builder.GetWire(wire.WireId) is null ? profile.Options.GetTypeInfo(caseType).Kind : JsonTypeInfoKind.None;
        var form = kind switch
        {
            JsonTypeInfoKind.None => UnionCases.ClientForm(use.TypeId, builder.GetType),
            JsonTypeInfoKind.Enumerable => "array",
            JsonTypeInfoKind.Dictionary => "map",
            _ => "object",
        };
        IReadOnlyList<TokenBranch>? json = kind != JsonTypeInfoKind.None ? [new TokenBranch { Token = kind == JsonTypeInfoKind.Enumerable ? JsonToken.Array : JsonToken.Object, Wire = wire }]
            : builder.GetWire(wire.WireId)!.Shape is TokenUnionWire several ? several.Branches
            : UnionCases.Tokens(builder.GetWire(wire.WireId)!.Shape) is [var token] ? [new TokenBranch { Token = token, Wire = wire }]
            : null;
        if (json is null || form is null)
        {
            Unsupported(type, path, $"union '{type}' has the case {name}, {(json is null ? "which is any JSON value" : "whose values are of more than one kind")}: nothing tells it from the other cases", OtherUnion);
            return null;
        }

        return new UnionCase(caseType, name, CleanName(caseType, named?.WithoutNullable()), use, json, form);
    }

    /// <summary>Why the cases of a union are not told apart, and what to do about it; null where they are.</summary>
    private (string Problem, string Fix)? UnionProblem(JsonTypeInfo info, IReadOnlyList<UnionCase> cases, WireDirection direction)
    {
        static string Listed(IReadOnlyList<UnionCase> some) => string.Join(", ", some.SkipLast(1).Select(c => c.Name)) + " and " + some[^1].Name;
        var reading = direction == WireDirection.ServerRead;
        foreach (var token in new[] { JsonToken.Number, JsonToken.String, JsonToken.Boolean, JsonToken.Array, JsonToken.Object })
        {
            var same = cases.Where(c => c.Json.Any(j => j.Token == token)).ToList();
            if (same.Count > 1)
            {
                var strict = token == JsonToken.String && same.Count(c => !NumberTypes.Contains(c.Type)) == 1;
                return ($"does not tell its cases {Listed(same)} apart: each is {(reading ? "read from" : "written as")} a JSON {token.ToString().ToLowerInvariant()}, and nothing in the JSON names the case",
                    strict ? "put [JsonNumberHandling(JsonNumberHandling.Strict)] on the union, so that its numbers are JSON numbers alone (the web defaults of ASP.NET Core read a number from a JSON string as well)" : OtherUnion);
            }
        }

        // a converter that is not System.Text.Json's own is asked for JSON of any kind (JsonConverter.GetSupportedJsonValueTypes)
        if (reading && cases.Count > 1 && cases.FirstOrDefault(c => !IsBuiltinConverter(profile.Options.GetTypeInfo(c.Type).Converter)) is { } own)
        {
            return ($"is not read by the kind of its JSON: its case {own.Name} has a converter of its own, which System.Text.Json takes to read JSON of any kind", OtherUnion);
        }

        if (reading && info.TypeClassifier is not null)
        {
            return ("is read through a type classifier: the case the server reads is decided by the application's code, which the contract cannot describe",
                "remove the type classifier, which cases of different JSON kinds do not need, or receive the request as a type without one");
        }

        if (cases.GroupBy(c => c.Form, StringComparer.Ordinal).FirstOrDefault(f => f.Count() > 1) is { } form)
        {
            return ($"does not tell its cases {Listed([.. form])} apart in the client: each is a {form.Key} in the client", OtherUnion);
        }

        // the client's own values are objects with a kind; the number, the string and the others need none
        return cases.FirstOrDefault(c => c.Form is not ("number" or "string" or "boolean" or "array" or "bytes" or "map" or "object")) is { } value && cases.FirstOrDefault(c => c.Form == "object" && HasKind(c.Type)) is { } kinded
            ? ($"does not tell its cases {Listed([value, kinded])} apart in the client, which knows a {value.Name} by its member 'kind': {kinded.Name} has one too", OtherUnion)
            : null;

        bool HasKind(Type type) => profile.Options.GetTypeInfo(type) is var held && (held.Properties.Any(p => p.Name == "kind") || held.PolymorphismOptions is { } derived
            && (derived.TypeDiscriminatorPropertyName == "kind" || derived.DerivedTypes.Any(d => d.DerivedType != type && HasKind(d.DerivedType))));
    }

    /// <summary>A derived type as an object model whose wire carries the discriminator as a required literal property (SV13/SV50).</summary>
    private TypeUse? MapDerivedWithDiscriminator(Type baseType, Type derivedType, AnnotatedType? annotated, JsonTypeInfo derivedInfo, string discriminator, DiscriminatorTag tag, WireDirection direction, string path, string variantId, string variantTsName)
    {
        var baseUse = MapObject(derivedType, annotated, derivedInfo, direction, path, variantId, variantTsName);
        if (baseUse is not null)
        {
            // the derived codec's runner adapter serializes and deserializes through the polymorphic base type: System.Text.Json
            // writes and reads the discriminator only when the declared type is the base
            RecordAdapter(baseUse, baseType, profile.Numbers);
        }

        if (baseUse is null)
        {
            return null;
        }

        var model = builder.GetType(baseUse.TypeId)!;
        var codec = builder.GetCodec(baseUse.CodecId)!;
        if (model.Shape is not ObjectShape shape || shape.Properties.Any(p => p.Name == discriminator))
        {
            return baseUse;
        }

        var suffix = direction == WireDirection.ServerRead ? ".read" : ".write";
        Contract.JsonValue literal = tag switch
        {
            StringTag s => new JsonStringValue { Value = s.Value },
            NumberTag n => new JsonNumberValue { Text = n.Text },
            _ => throw new InvalidOperationException(),
        };
        var litWireId = baseUse.TypeId + ".tag" + suffix;
        builder.AddWire(new Wire { Id = litWireId, Direction = direction, Shape = new LiteralWire { Value = literal } });
        var wireId = baseUse.TypeId + suffix;
        var wireNode = builder.BuildJson()["wires"]!.AsArray().First(w => w!["id"]!.GetValue<string>() == wireId)!;
        var objWire = JsonSerializer.Deserialize<Wire>(wireNode, TisiliaJson.Options)!;
        if (objWire.Shape is ObjectWire ow)
        {
            // System.Text.Json writes metadata first; the domain and the wire both carry the discriminator as a required member
            var wireProps = new List<WireProperty> { new() { Name = discriminator, Wire = new WireRef { WireId = litWireId, Direction = direction }, Presence = Presence.Required } };
            wireProps.AddRange(ow.Properties);
            builder.AddWire(objWire with { Shape = ow with { Properties = wireProps } });
        }

        var tagUse = tag is StringTag ? builder.Scalar("string") : builder.Scalar("int32");
        // no member has the discriminator, and it may be the only string (or strict integer) the profile writes
        RecordAdapter(tagUse, tag is StringTag ? typeof(string) : typeof(int), NumberProfile.Strict);
        var domainProps = new List<DomainProperty> { new() { Name = discriminator, Use = tagUse, Presence = Presence.Required } };
        domainProps.AddRange(shape.Properties);
        builder.AddType(model with { Shape = shape with { Properties = domainProps } });
        builder.AddCodec(codec with { Dependencies = codec.Dependencies.Append(tagUse.CodecId).Distinct(StringComparer.Ordinal).ToList() });
        return baseUse;
    }

    /// <summary>
    /// What decides whether System.Text.Json writes the member: the ignore condition that applies, or a ShouldSerialize predicate of the
    /// application's own, with the condition that predicate takes the place of. System.Text.Json expresses a declared
    /// <c>[JsonIgnore(Condition = …)]</c>, the member's or its type's, as a predicate of its own, in reflection and source-generated
    /// metadata alike; a type info modifier that sets ShouldSerialize replaces it, and one that sets null removes it, so the member is
    /// always written. The options' DefaultIgnoreCondition applies only to a member without a declared condition (dotnet/runtime
    /// v11.0.0, <c>JsonPropertyInfo.ShouldSerialize</c> and <c>DetermineIgnoreCondition</c>). Oracle:
    /// <c>tests/oracle/ShouldSerialize/observe.cs</c>.
    /// </summary>
    private static (IgnoreCondition Ignore, bool OwnPredicate, string? Replaced) WriteCondition(JsonPropertyInfo prop, Type owner)
    {
        var declared = DeclaredIgnoreCondition(prop, owner, out var onType);
        var condition = EffectiveIgnoreCondition(prop, declared);
        var own = prop.ShouldSerialize is { } predicate && predicate.Method.Module.Assembly != typeof(JsonPropertyInfo).Assembly;
        if (declared is null)
        {
            return own ? (IgnoreCondition.Never, true, condition == IgnoreCondition.Never ? null : $"the options' {condition}") : (condition, false, null);
        }

        // Always leaves the member without accessors, and WhenReading is no predicate: neither is a condition on writing
        if (declared is JsonIgnoreCondition.Always or JsonIgnoreCondition.WhenReading)
        {
            return (condition, own, null);
        }

        if (own)
        {
            return (IgnoreCondition.Never, true, onType is { } written ? $"[JsonIgnore(Condition = {written})] on its type" : $"[JsonIgnore(Condition = {declared})] on the member");
        }

        return (prop.ShouldSerialize is null ? IgnoreCondition.Never : condition, false, null);
    }

    /// <summary>
    /// The ignore condition a member declares: its own <c>[JsonIgnore]</c>, else the one on the type whose metadata holds the member —
    /// that type itself, not its base types — which is Never where it says WhenWritingNull and the member cannot be null, so it still
    /// takes the place of the options' condition (DefaultJsonTypeInfoResolver.CreatePropertyInfo, dotnet/runtime v11.0.0). Null when
    /// neither declares one, and for a member a type info modifier added. <paramref name="onType"/> is the type's condition as it is
    /// written, when that is the one that applies.
    /// </summary>
    private static JsonIgnoreCondition? DeclaredIgnoreCondition(JsonPropertyInfo prop, Type owner, out JsonIgnoreCondition? onType)
    {
        onType = null;
        if (prop.AttributeProvider is not { } member)
        {
            return null;
        }

        if (member.GetCustomAttributes(typeof(JsonIgnoreAttribute), inherit: true).OfType<JsonIgnoreAttribute>().FirstOrDefault() is { } attribute)
        {
            return attribute.Condition;
        }

        onType = owner.GetCustomAttributes(typeof(JsonIgnoreAttribute), inherit: false).OfType<JsonIgnoreAttribute>().FirstOrDefault()?.Condition;
        return onType == JsonIgnoreCondition.WhenWritingNull && prop.PropertyType.IsValueType && Nullable.GetUnderlyingType(prop.PropertyType) is null
            ? JsonIgnoreCondition.Never
            : onType;
    }

    private static IgnoreCondition EffectiveIgnoreCondition(JsonPropertyInfo prop, JsonIgnoreCondition? declared)
    {
        if (declared is { } condition)
        {
            return (IgnoreCondition)Enum.Parse(typeof(IgnoreCondition), condition.ToString());
        }

        // System.Text.Json (JsonPropertyInfo.DetermineIgnoreCondition, v11.0.0): the obsolete IgnoreNullValues skips null values of every
        // member whose type can be null on write (and ignores null tokens on read), unless the member configures its own condition
        var canBeNull = !prop.PropertyType.IsValueType || Nullable.GetUnderlyingType(prop.PropertyType) is not null;
#pragma warning disable SYSLIB0020 // the obsolete option is still honoured by System.Text.Json and must be described
        if (prop.Options.IgnoreNullValues && canBeNull)
#pragma warning restore SYSLIB0020
        {
            return IgnoreCondition.WhenWritingNull;
        }

        // the options' WhenWritingNull has no effect on a member that cannot be null: a response always has it
        return prop.Options.DefaultIgnoreCondition == JsonIgnoreCondition.WhenWritingNull && !canBeNull
            ? IgnoreCondition.Never
            : (IgnoreCondition)Enum.Parse(typeof(IgnoreCondition), prop.Options.DefaultIgnoreCondition.ToString());
    }

    private void RecordTypeScope(Type type, AnnotatedType? annotated = null, IReadOnlyList<string>? behaviorIds = null)
    {
        profile.AddScope(CleanName(type, annotated), ScopeKind.Type, null, null, false, Nullability.Unknown, Nullability.Unknown,
            profile.Options.PreferredObjectCreationHandling == JsonObjectCreationHandling.Populate ? ObjectCreationHandling.Populate : ObjectCreationHandling.Replace,
            (IgnoreCondition)Enum.Parse(typeof(IgnoreCondition), profile.Options.DefaultIgnoreCondition.ToString()), behaviorIds);
    }

    // ------------------------------------------------------------------ paired converters

    private TypeUse? MapPaired(Type type, Type converterType, string path, JsonConverter? converterInstance = null, NumberProfile? numbers = null)
    {
        if (!options.Codecs.TryGetPaired(type, converterType, out var reg))
        {
            Unbound.Add((converterType, type));
            if (options.Codecs.PairedFactoryProblem(type, converterType) is { } factoryProblem)
            {
                bag.Error(TisiliaCodes.MissingCapability, "SV05", path, $"custom converter factory '{converterType}' for '{type}' has no paired binding for it: {factoryProblem}", [type.FullName ?? type.Name],
                    "return the closed type's registration from the callback given to TisiliaOptions.Codecs.AddPairedFactory (ClrType = the type, ConverterType = the factory)");
                return null;
            }

            bag.Error(TisiliaCodes.MissingCapability, "SV05", path, $"custom converter '{converterType}' for '{type}' has no registered paired binding", [type.FullName ?? type.Name],
                "TisiliaOptions.Codecs.AddPaired(new PairedCodecRegistration { ClrType = ..., ConverterType = ..., ... })");
            return null;
        }

        // the schema's forms of ids and export names, reported once per registration with the registration's own field names
        if (PairedRegistrationRules.Problem(reg) is { } namingProblem)
        {
            if (_pairedRefused.Add(reg))
            {
                bag.Error(TisiliaCodes.SchemaViolation, "SV01", path, $"the paired registration of '{type}' (converter '{converterType}'): {namingProblem}", [type.FullName ?? type.Name],
                    "give the registration names in the contract's forms; the module's exports keep the names given here");
            }

            return null;
        }

        PairedBound.Add((reg, type));

        // SV15: the binding key includes the settings of the instance in effect. Another instance of the same
        // converter type (other constructor arguments, another profile) gets its own binding/codec ids and its own conformance
        // cases, so the TypeScript model/codec of one meaning is never shared with another (member-level instances: MapCore)
        var instance = converterInstance ?? EffectiveConverterInstance(type);
        var settings = reg.DescribeInstance is not null && instance is not null ? reg.DescribeInstance(instance) : null;
        // a type System.Text.Json treats as a number follows the position's number handling: the handling joins the binding settings and
        // the TypeScript codec's context, so another handling is another binding/codec
        var effectiveNumbers = reg.NumberHandling ? numbers ?? profile.Numbers : profile.Numbers;
        if (reg.NumberHandling && effectiveNumbers.Suffix.Length > 0)
        {
            var flags = effectiveNumbers.Suffix[1..];
            var baseSettings = settings ?? new PairedInstanceSettings(reg.SettingsText, reg.ConverterContext);
            settings = baseSettings with
            {
                SettingsText = baseSettings.SettingsText + "; numbers=" + flags,
                Context = [.. baseSettings.Context, new BindingContextEntry { Name = "numbers", Value = flags, Confidential = false }],
            };
        }

        var variant = settings is null || settings.SettingsText == reg.SettingsText ? "" : "." + VariantSuffix(settings.SettingsText);
        var codecId = reg.ModelId + ".codec" + variant;
        if (_pairedRegistered.Add(codecId))
        {
            RegisterPaired(reg, path, variant, settings, effectiveNumbers);
        }

        var pairedUse = new TypeUse { TypeId = reg.ModelId, CodecId = codecId, SemanticNullable = false };
        RecordAdapter(pairedUse, type, effectiveNumbers, reg, converterInstance);
        return pairedUse;
    }

    /// <summary>
    /// The model/codec of a route, query or header parameter of a paired type whose registration declares a parameter grammar
    /// (ASP.NET Core binds parameters with TryParse, not System.Text.Json, so no number handling applies: the strict codec).
    /// </summary>
    public (TypeUse Use, PairedCodecRegistration Registration)? PairedParameter(Type type, string path)
    {
        var registration = options.Codecs.PairedFor(type).FirstOrDefault(r => r.ParameterGrammarId is not null);
        if (registration is null)
        {
            // a type no JSON position has reached yet: the paired factory of the converter System.Text.Json would use for it binds it here
            var converter = EffectiveConverterType(profile.Options, type);
            if (!options.Codecs.HasPairedFactory(converter) || !options.Codecs.TryGetPaired(type, converter, out var expanded) || expanded.ParameterGrammarId is null)
            {
                return null;
            }

            registration = expanded;
        }

        var outer = builder.ActiveProfileId;
        builder.ActiveProfileId = profile.Profile.Id;
        try
        {
            var use = MapPaired(type, registration.ConverterType, path, numbers: NumberProfile.Strict);
            return use is null ? null : (use, registration);
        }
        finally
        {
            builder.ActiveProfileId = outer;
        }
    }

    /// <summary>The converter of a paired registration with a key capability that System.Text.Json uses for <paramref name="keyType"/> at type level; null otherwise.</summary>
    private Type? PairedKeyConverter(Type keyType)
    {
        var converter = EffectiveConverterType(profile.Options, keyType);
        return options.Codecs.TryGetPaired(keyType, converter, out var registration) && registration.Key is not null ? converter : null;
    }

    /// <summary>The converter instance System.Text.Json uses for the type in this profile (options list instance, factory product or the attribute-created instance).</summary>
    private JsonConverter? EffectiveConverterInstance(Type type)
    {
        try
        {
            return profile.Options.GetConverter(type);
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Eight hex digits of the settings digest: a stable, readable id suffix for a converter instance's binding/codec.</summary>
    private static string VariantSuffix(string settingsText)
    {
        var digest = TisiliaHash.Sha256OfBytes(System.Text.Encoding.UTF8.GetBytes(settingsText));
        var hex = digest.StartsWith("sha256:", StringComparison.Ordinal) ? digest["sha256:".Length..] : digest;
        return hex[..8];
    }

    private void RegisterPaired(PairedCodecRegistration reg, string path, string variant, PairedInstanceSettings? settings, NumberProfile numbers)
    {
        // referenced paired codecs first: their models/codecs/wires must exist before this shape and these wires point at them
        foreach (var dependency in reg.Dependencies)
        {
            if (options.Codecs.TryGetPaired(dependency, out var depReg))
            {
                MapPaired(dependency, depReg.ConverterType, path, numbers: numbers);
            }
            else if (!options.Codecs.PairedFor(dependency).Any() && EffectiveConverterType(profile.Options, dependency) is var dependencyConverter
                && options.Codecs.HasPairedFactory(dependencyConverter))
            {
                // a closed type of a paired factory that no position has reached yet: the factory binds it, or says why it cannot
                MapPaired(dependency, dependencyConverter, path, numbers: numbers);
            }
            else
            {
                var bound = options.Codecs.PairedFor(dependency).Count();
                bag.Error(TisiliaCodes.MissingCapability, "SV05", path, bound == 0
                    ? $"paired codec '{reg.ModelId}' depends on '{dependency}', which has no paired registration"
                    : $"paired codec '{reg.ModelId}' depends on '{dependency}', which is bound by {bound} converters; a dependency must resolve to exactly one registration", [reg.ModelId]);
            }
        }

        var artifacts = Files.Artifacts(reg.ModuleId, reg.Artifacts, path);
        var exports = new List<ModuleExport>
        {
            new() { Name = reg.DotnetConverterExport, Role = ExportRole.Codec, Targets = [ArtifactTarget.Dotnet] },
            new() { Name = reg.DomainRuleExport, Role = ExportRole.DomainRule, Targets = [ArtifactTarget.Dotnet, ArtifactTarget.Browser, ArtifactTarget.Node] },
        };
        if (!reg.BuiltinOracles)
        {
            exports.Add(new ModuleExport { Name = reg.DotnetOracleExport, Role = ExportRole.Oracle, Targets = [ArtifactTarget.Dotnet] });
            exports.Add(new ModuleExport { Name = reg.TypescriptOracleExport, Role = ExportRole.Oracle, Targets = [ArtifactTarget.Browser, ArtifactTarget.Node] });
        }
        void AddExport(string name, ExportRole role, params ArtifactTarget[] targets)
        {
            if (!exports.Any(e => e.Name == name))
            {
                exports.Add(new ModuleExport { Name = name, Role = role, Targets = targets });
            }
        }

        if (reg.Request is { } req)
        {
            AddExport(req.CodecExport, ExportRole.Codec, ArtifactTarget.Browser, ArtifactTarget.Node);
            AddExport(req.ValidateExport, ExportRole.Validator, ArtifactTarget.Browser, ArtifactTarget.Node);
            if (req.RequestInputExport is not null)
            {
                AddExport(req.RequestInputExport, ExportRole.RequestInput, ArtifactTarget.Browser);
            }
        }

        if (reg.Response is { } res)
        {
            AddExport(res.CodecExport, ExportRole.Codec, ArtifactTarget.Browser, ArtifactTarget.Node);
            AddExport(res.ValidateExport, ExportRole.Validator, ArtifactTarget.Browser, ArtifactTarget.Node);
        }

        if (reg.Key is { } keyExports)
        {
            AddExport(keyExports.EncodeKeyExport, ExportRole.KeyCodec, ArtifactTarget.Browser, ArtifactTarget.Node);
            AddExport(keyExports.DecodeKeyExport, ExportRole.KeyCodec, ArtifactTarget.Browser, ArtifactTarget.Node);
        }

        foreach (var grammar in reg.Grammars)
        {
            AddExport(grammar.ExportName, ExportRole.Grammar, ArtifactTarget.Browser, ArtifactTarget.Node);
            builder.AddBinding(new Binding
            {
                Id = grammar.Id,
                Kind = BindingKind.Grammar,
                Version = reg.ModuleVersion,
                Implementation = new ModuleImpl { ModuleId = reg.ModuleId, ExportName = grammar.ExportName },
                SettingsDigest = TisiliaHash.Sha256OfBytes(System.Text.Encoding.UTF8.GetBytes("grammar:" + grammar.Id)),
                DependencyIds = [],
                Context = [],
            });
        }

        // several registrations may share one module (a portable project is one module with an export per definition): merge exports
        var existingModule = builder.GetModule(reg.ModuleId);
        builder.AddModule(existingModule is null ? new Contract.Module
        {
            Id = reg.ModuleId,
            Version = reg.ModuleVersion,
            Abi = TisiliaJson.DraftVersion,
            Artifacts = artifacts,
            Exports = exports,
            DependencyIds = [],
            License = reg.License,
            NoticeFiles = [],
        } : existingModule with { Exports = existingModule.Exports.Concat(exports.Where(e => existingModule.Exports.All(x => x.Name != e.Name))).ToList() });
        var bindingId = reg.ModelId + ".converter" + variant;
        // a factory's product is bound per closed type: the closed type is part of the settings the binding fixes, so the closed
        // converters of one factory with one settings text are distinct scopes rather than one scope claimed twice (SV24)
        var settingsText = settings?.SettingsText ?? reg.SettingsText;
        var fromFactory = typeof(JsonConverterFactory).IsAssignableFrom(reg.ConverterType);
        builder.AddBinding(new Binding
        {
            Id = bindingId,
            Kind = fromFactory ? BindingKind.Factory : BindingKind.Converter,
            Version = reg.ModuleVersion,
            Implementation = new ModuleImpl { ModuleId = reg.ModuleId, ExportName = reg.DotnetConverterExport },
            SettingsDigest = TisiliaHash.Sha256OfBytes(System.Text.Encoding.UTF8.GetBytes(fromFactory ? "closed type: " + CleanName(reg.ClrType) + "\n" + settingsText : settingsText)),
            DependencyIds = [],
            Context = settings?.Context ?? reg.ConverterContext,
        });
        profile.AddConverterBinding(bindingId);
        var domainRuleId = reg.ModelId + ".domain-rule";
        builder.AddBinding(new Binding
        {
            Id = domainRuleId,
            Kind = BindingKind.DomainRule,
            Version = reg.ModuleVersion,
            Implementation = new ModuleImpl { ModuleId = reg.ModuleId, ExportName = reg.DomainRuleExport },
            SettingsDigest = TisiliaHash.Sha256OfBytes(System.Text.Encoding.UTF8.GetBytes("domain-rule:" + reg.ModelId)),
            DependencyIds = [],
            Context = [],
        });
        var factory = new ContractWireFactory(builder);
        var shape = reg.Shape(factory);
        builder.AddType(new Model { Id = reg.ModelId, TsName = Names.Given(reg.ModelId, reg.TsName, reg.ClrType), ClrIdentity = CleanName(reg.ClrType), Shape = shape });
        Documented.Add(new DocumentedType(reg.ModelId, reg.ClrType, []));
        RecordStandardAdapters(shape);
        ValueCapability? request = null;
        ValueCapability? response = null;
        InputCapability? input = null;
        foreach (var (dir, scope, suffix) in new[] { (reg.Request, EquivalenceScope.Request, "request"), (reg.Response, EquivalenceScope.Response, "response") })
        {
            if (dir is null)
            {
                continue;
            }

            var eqId = reg.ModelId + "." + suffix + variant;
            builder.AddEquivalence(new Equivalence
            {
                Id = eqId,
                Version = reg.ModuleVersion,
                DomainTypeId = reg.ModelId,
                Scope = scope,
                Grade = reg.Grade,
                DomainRuleId = domainRuleId,
                DotnetOracle = reg.BuiltinOracles ? new BuiltinImpl { Id = Builtins.OracleStructural } : new ModuleImpl { ModuleId = reg.ModuleId, ExportName = reg.DotnetOracleExport },
                TypescriptOracle = reg.BuiltinOracles ? new BuiltinImpl { Id = Builtins.OracleStructural } : new ModuleImpl { ModuleId = reg.ModuleId, ExportName = reg.TypescriptOracleExport },
                NormalizationId = Builtins.NormalizeIdentity,
                Preserved = reg.Preserved,
                NotPreserved = settings?.NotPreserved ?? reg.NotPreserved,
            });
            var cap = new ValueCapability
            {
                Wire = reg.NumberHandling && dir.NumberWire is { } numberWire ? numberWire(factory, numbers) : dir.Wire(factory),
                Implementation = new ModuleImpl { ModuleId = reg.ModuleId, ExportName = dir.CodecExport },
                NullBehavior = dir.NullBehavior,
                EquivalenceId = eqId,
                DomainRuleId = domainRuleId,
            };
            if (scope == EquivalenceScope.Request)
            {
                request = cap;
                if (dir.RequestInputExport is not null)
                {
                    input = new InputCapability { Implementation = new ModuleImpl { ModuleId = reg.ModuleId, ExportName = dir.RequestInputExport }, InputKind = InputKind.Text, EditorId = Builtins.EditorText };
                }
            }
            else
            {
                response = cap;
            }
        }

        KeyCapability? requestKey = null;
        KeyCapability? responseKey = null;
        if (reg.Key is { } key)
        {
            // System.Text.Json's property-name methods (ReadAsPropertyName/WriteAsPropertyName) of the converter: one key equivalence
            var keyEqId = reg.ModelId + ".key" + variant;
            builder.AddEquivalence(new Equivalence
            {
                Id = keyEqId,
                Version = reg.ModuleVersion,
                DomainTypeId = reg.ModelId,
                Scope = EquivalenceScope.Key,
                Grade = reg.Grade,
                DomainRuleId = domainRuleId,
                DotnetOracle = reg.BuiltinOracles ? new BuiltinImpl { Id = Builtins.OracleStructural } : new ModuleImpl { ModuleId = reg.ModuleId, ExportName = reg.DotnetOracleExport },
                TypescriptOracle = reg.BuiltinOracles ? new BuiltinImpl { Id = Builtins.OracleStructural } : new ModuleImpl { ModuleId = reg.ModuleId, ExportName = reg.TypescriptOracleExport },
                NormalizationId = Builtins.NormalizeIdentity,
                Preserved = reg.Preserved,
                NotPreserved = settings?.NotPreserved ?? reg.NotPreserved,
            });
            requestKey = new KeyCapability { Implementation = new ModuleImpl { ModuleId = reg.ModuleId, ExportName = key.EncodeKeyExport }, GrammarId = key.GrammarId, EquivalenceId = keyEqId, Collision = "reject" };
            responseKey = new KeyCapability { Implementation = new ModuleImpl { ModuleId = reg.ModuleId, ExportName = key.DecodeKeyExport }, GrammarId = key.ResponseGrammarId ?? key.GrammarId, EquivalenceId = keyEqId, Collision = "reject" };
        }

        var validate = reg.Response?.ValidateExport ?? reg.Request!.ValidateExport;
        var codecId = reg.ModelId + ".codec" + variant;
        // the same instance settings reached from another profile share the codec: the profile list is the union
        var profileIds = builder.GetCodec(codecId) is { } existingCodec
            ? existingCodec.ProfileIds.Append(profile.Profile.Id).Distinct(StringComparer.Ordinal).ToList()
            : [profile.Profile.Id];
        builder.AddCodec(new Codec
        {
            Id = codecId,
            TypeId = reg.ModelId,
            Origin = reg.Origin,
            BindingId = bindingId,
            ValidateDomain = new ModuleImpl { ModuleId = reg.ModuleId, ExportName = validate },
            Capabilities = new Capabilities { Request = request, Response = response, RequestKey = requestKey, ResponseKey = responseKey, RequestInput = input },
            Dependencies = ChildCodecIds(shape),
            ProfileIds = profileIds,
        });
    }

    // ------------------------------------------------------------------ behaviors

    private readonly Dictionary<string, string> _behaviors = new(StringComparer.Ordinal);

    /// <summary>Whether System.Text.Json treats the type as a collection or dictionary (its read-only policy does not apply to them).</summary>
    private bool IsCollectionType(Type type)
    {
        try
        {
            return profile.Options.GetTypeInfo(Nullable.GetUnderlyingType(type) ?? type).Kind is JsonTypeInfoKind.Enumerable or JsonTypeInfoKind.Dictionary;
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Whether System.Text.Json can populate a member of this type (collections and objects are reused; scalars never are).</summary>
    private bool CanPopulate(JsonPropertyInfo prop)
    {
        var type = prop.PropertyType;
        if (prop.Get is null || prop.CustomConverter is not null
            || (prop.Set is null && (type.IsValueType || (prop.AttributeProvider is FieldInfo ? profile.Options.IgnoreReadOnlyFields : profile.Options.IgnoreReadOnlyProperties))))
        {
            return false;
        }

        try
        {
            return profile.Options.GetTypeInfo(type).Kind is var kind && (kind == JsonTypeInfoKind.Object || (kind != JsonTypeInfoKind.None && !IsBuiltAnew(type)));
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>The collections that System.Text.Json always builds anew; the converter of every other has CanPopulate (dotnet/runtime v11.0.0).</summary>
    private static bool IsBuiltAnew(Type type)
    {
        var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        return type.IsArray || definition.Namespace is "System.Collections.Immutable" or "Microsoft.FSharp.Collections"
            || definition == typeof(System.Collections.IEnumerable) || definition == typeof(System.Collections.ICollection) || definition == typeof(IEnumerable<>)
            || definition == typeof(IReadOnlyCollection<>) || definition == typeof(IReadOnlyList<>) || definition == typeof(IReadOnlySet<>) || definition == typeof(IReadOnlyDictionary<,>)
            || definition == typeof(IAsyncEnumerable<>) || definition == typeof(Memory<>) || definition == typeof(ReadOnlyMemory<>);
    }

    /// <summary>Behavior kinds whose effect shows when the server writes (the projection then maps the response model); every other kind acts on the read side.</summary>
    private static bool IsWriteSide(BehaviorKind kind) => kind is BehaviorKind.ShouldSerialize or BehaviorKind.Getter;

    /// <summary>
    /// Records a registered behavior of a type or member: identity effects use the builtin identity
    /// implementation (or a module export when given), normalized effects add a projection with both implementations from the
    /// affected model to itself — the suite projects the generated value with it and both runners must agree —
    /// and opaque effects make the owner's equivalences G1 (the caller downgrades them).
    /// </summary>
    private string? RegisterBehavior(Type type, AnnotatedType? annotated, string? memberName, BehaviorRegistration reg, string pPath)
    {
        var clrPath = CleanName(type, annotated) + (memberName is null ? "" : "." + memberName);
        if (_behaviors.TryGetValue(clrPath, out var known))
        {
            return known;
        }

        var modelId = ModelId(type, annotated, IsWriteSide(reg.Kind) ? WireDirection.ServerWrite : WireDirection.ServerRead);
        var normalized = reg.Effect == BehaviorEffect.Normalized;
        if (normalized && (reg.ProjectionDotnetExport is null || reg.ProjectionTypescriptExport is null))
        {
            bag.Error(TisiliaCodes.BehaviorEffect, "SV19", pPath, $"behavior for '{clrPath}': effect 'normalized' requires projection exports for both .NET and TypeScript", [modelId],
                "set ProjectionDotnetExport and ProjectionTypescriptExport of the registration, or declare the effect opaque");
            return null;
        }

        if (reg.Effect != BehaviorEffect.Identity && (reg.ModuleId is null || reg.DotnetBehaviorExport is null))
        {
            bag.Error(TisiliaCodes.BehaviorEffect, "SV19", pPath, $"behavior for '{clrPath}': a {reg.Effect.ToString().ToLowerInvariant()} effect must name the module and .NET export that implements it; only an identity effect may use the builtin implementation", [modelId],
                "set ModuleId and DotnetBehaviorExport of the registration");
            return null;
        }

        Impl implementation = new BuiltinImpl { Id = Builtins.BehaviorIdentity };
        string? projectionId = null;
        if (reg.ModuleId is not null && reg.DotnetBehaviorExport is not null)
        {
            var module = builder.GetModule(reg.ModuleId);
            if (module is null)
            {
                // the files of a module are named by the paired codec that registers it, also when this export binds that codec later or
                // not at all: another operation, or another contract group, may be the one that uses it
                var codec = options.Codecs.Paired.FirstOrDefault(c => c.ModuleId == reg.ModuleId);
                if (codec is null && reg.Artifacts.Count == 0)
                {
                    bag.Error(TisiliaCodes.ModuleArtifact, "SV44", pPath, $"behavior for '{clrPath}': module '{reg.ModuleId}' is not registered by a paired codec and the registration declares no artifacts", [reg.ModuleId],
                        "list the files of the module in the Artifacts of the registration");
                    return null;
                }

                module = new Contract.Module
                {
                    Id = reg.ModuleId,
                    Version = codec?.ModuleVersion ?? reg.ModuleVersion,
                    Abi = TisiliaJson.DraftVersion,
                    Artifacts = Files.Artifacts(reg.ModuleId, codec?.Artifacts ?? reg.Artifacts, pPath),
                    Exports = [],
                    DependencyIds = [],
                    License = codec?.License ?? reg.License,
                    NoticeFiles = [],
                };
            }

            var exports = new List<ModuleExport>(module.Exports);
            void AddExport(string name, ExportRole role, params ArtifactTarget[] targets)
            {
                if (exports.All(e => e.Name != name))
                {
                    exports.Add(new ModuleExport { Name = name, Role = role, Targets = targets });
                }
            }

            AddExport(reg.DotnetBehaviorExport, ExportRole.Behavior, ArtifactTarget.Dotnet);
            if (normalized)
            {
                AddExport(reg.ProjectionDotnetExport!, ExportRole.Projection, ArtifactTarget.Dotnet);
                AddExport(reg.ProjectionTypescriptExport!, ExportRole.Projection, ArtifactTarget.Browser, ArtifactTarget.Node);
                projectionId = reg.ModuleId + ".projection." + ProfileContext.IdPart(reg.ModuleId + ".projection.", ProfileContext.IdText(clrPath), "", 0);
                builder.AddProjection(new Projection
                {
                    Id = projectionId,
                    Version = reg.ModuleVersion,
                    SourceTypeId = modelId,
                    TargetTypeId = modelId,
                    DotnetImplementation = new ModuleImpl { ModuleId = reg.ModuleId, ExportName = reg.ProjectionDotnetExport! },
                    TypescriptImplementation = new ModuleImpl { ModuleId = reg.ModuleId, ExportName = reg.ProjectionTypescriptExport! },
                    Preserved = reg.Preserved,
                    NotPreserved = reg.NotPreserved,
                });
            }

            builder.AddModule(module with { Exports = exports });
            implementation = new ModuleImpl { ModuleId = reg.ModuleId, ExportName = reg.DotnetBehaviorExport };
        }

        var behaviorId = profile.Profile.Id + ".behavior." + ProfileContext.IdPart(profile.Profile.Id + ".behavior.", ProfileContext.IdText(clrPath), "", 0);
        profile.AddBehavior(new Behavior
        {
            Id = behaviorId,
            Kind = reg.Kind,
            Effect = reg.Effect,
            Implementation = implementation,
            ProjectionId = projectionId,
            SettingsDigest = TisiliaHash.Sha256OfBytes(System.Text.Encoding.UTF8.GetBytes(reg.SettingsText)),
        });
        _behaviors[clrPath] = behaviorId;
        return behaviorId;
    }

    /// <summary>
    /// Runner adapters for every codec reachable from a paired shape: standard scalars, nullable wrappers of paired types and the
    /// array models a paired registration declares (their CLR type is <c>IReadOnlyList&lt;element&gt;</c>). The suite exercises each
    /// codec of the closure on its own, so each needs a CLR type and options to run with.
    /// </summary>
    private void RecordStandardAdapters(DomainShape shape)
    {
        foreach (var use in ChildUses(shape))
        {
            RecordUseAdapter(use, 0);
        }
    }

    private void RecordUseAdapter(TypeUse use, int depth)
    {
        if (depth > 32 || ClrTypeOfUse(use) is not { } clr)
        {
            return;
        }

        var nullable = use.SemanticNullable || use.CodecId.EndsWith(".nullable", StringComparison.Ordinal);
        RecordAdapter(use, nullable && clr.IsValueType ? typeof(Nullable<>).MakeGenericType(clr) : clr, NumberProfileOfCodecId(use.CodecId), PairedOf(use));
        if (builder.GetType(use.TypeId)?.Shape is ArrayShape array)
        {
            RecordUseAdapter(array.Element, depth + 1);
        }
    }

    /// <summary>
    /// The registration whose codec a model in a paired shape has. An array in such a shape has the builtin codec of its elements, whatever definition its model has
    /// of its own.
    /// </summary>
    private PairedCodecRegistration? PairedOf(TypeUse use)
        => builder.GetCodec(use.TypeId + ".codec")?.Origin == CodecOrigin.Builtin ? null : options.Codecs.Paired.FirstOrDefault(r => r.ModelId == use.TypeId);

    private Type? ClrTypeOfUse(TypeUse use)
    {
        if (use.TypeId.StartsWith(ContractBuilder.StdPrefix, StringComparison.Ordinal))
        {
            return ClrTypeOfScalar(use.TypeId[ContractBuilder.StdPrefix.Length..]);
        }

        if (PairedOf(use) is { } paired)
        {
            return paired.ClrType;
        }

        if (builder.GetType(use.TypeId)?.Shape is ArrayShape array && ClrTypeOfUse(array.Element) is { } element)
        {
            var elementClr = array.Element.SemanticNullable && element.IsValueType ? typeof(Nullable<>).MakeGenericType(element) : element;
            return typeof(IReadOnlyList<>).MakeGenericType(elementClr);
        }

        return null;
    }

    private static IEnumerable<TypeUse> ChildUses(DomainShape shape) => shape switch
    {
        ObjectShape o => o.Properties.Select(p => p.Use).Concat(o.Extension is CaptureExtension c ? [c.Value] : []),
        ArrayShape a => [a.Element],
        MapShape m => [m.Key, m.Value],
        BrandShape b => [b.Base],
        UnionShape u => u.Variants.Select(v => v.Use),
        _ => [],
    };

    /// <summary>Inverse of the builder's codec id suffix (<c>.codec[.r][w][n][.nullable]</c>).</summary>
    private static NumberProfile NumberProfileOfCodecId(string codecId)
    {
        var id = codecId.EndsWith(".nullable", StringComparison.Ordinal) ? codecId[..^".nullable".Length] : codecId;
        var marker = id.LastIndexOf(".codec", StringComparison.Ordinal);
        var suffix = marker < 0 ? "" : id[(marker + ".codec".Length)..].TrimStart('.');
        return new NumberProfile(suffix.Contains('r'), suffix.Contains('w'), suffix.Contains('n'));
    }

    public static Type? ClrTypeOfScalar(string name) => name switch
    {
        "string" => typeof(string),
        "boolean" => typeof(bool),
        "char" => typeof(char),
        "guid" => typeof(Guid),
        "bytes" => typeof(byte[]),
        "json-value" => typeof(JsonElement),
        "int8" => typeof(sbyte),
        "uint8" => typeof(byte),
        "int16" => typeof(short),
        "uint16" => typeof(ushort),
        "int32" => typeof(int),
        "uint32" => typeof(uint),
        "int64" => typeof(long),
        "uint64" => typeof(ulong),
        "decimal" => typeof(decimal),
        "float32" => typeof(float),
        "float64" => typeof(double),
        "date-only" => typeof(DateOnly),
        "time-only" => typeof(TimeOnly),
        // DateTime kinds reach a contract only through portable definitions (raw members are SV03); the runner reads them as DateTime
        "datetime" or "datetime-utc" or "datetime-unspecified" or "datetime-local-wire" => typeof(DateTime),
        "datetime-offset" => typeof(DateTimeOffset),
        "duration" => typeof(TimeSpan),
        _ => null,
    };

    private static IReadOnlyList<string> ChildCodecIds(DomainShape shape)
    {
        var ids = shape switch
        {
            ObjectShape o => o.Properties.Select(p => p.Use.CodecId).Concat(o.Extension is CaptureExtension c ? [c.Value.CodecId] : []),
            ArrayShape a => [a.Element.CodecId],
            MapShape m => [m.Key.CodecId, m.Value.CodecId],
            BrandShape b => [b.Base.CodecId],
            UnionShape u => u.Variants.Select(v => v.Use.CodecId),
            _ => [],
        };
        return ids.Distinct(StringComparer.Ordinal).ToList();
    }
}
