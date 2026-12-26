using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Tisilia.AspNetCore.Bindings;
using Tisilia.Contract;
using Tisilia.Documents;
using Tisilia.Generator.Conformance;
using Tisilia.Generator.Validation;
using JsonValue = Tisilia.Contract.JsonValue;

namespace Tisilia.AspNetCore.Conformance;

/// <summary>
/// Trusted factory that builds CLR values from projected domain ASTs. It is deliberately not the
/// HTTP body reader: the AST is rewritten by the contract model (extension entries inlined, discriminators first, the names a name-domain
/// enum holds as their values) and deserialized with a copy of the profile options in which paired types are constructed by their
/// registration's <c>Construct</c> delegate, enums are read from their integers whatever their converter reads, numbers/named
/// literals are accepted in their canonical AST forms, and the types System.Text.Json only writes are made too (<see cref="WrittenTypes"/>).
/// </summary>
public sealed class DomainFactory(ContractIndex index, IReadOnlyCollection<PairedCodecRegistration> paired)
{
    private readonly ConditionalWeakTable<JsonSerializerOptions, Dictionary<string, JsonSerializerOptions>> _domainOptions = new();
    private readonly Dictionary<(Type Clr, Type Converter), PairedCodecRegistration> _byConverter = paired.ToDictionary(p => (p.ClrType, p.ConverterType), p => p);
    private readonly HashSet<string> _pairedModels = paired.Select(p => p.ModelId).ToHashSet(StringComparer.Ordinal);

    public object? Construct(JsonValue domain, TypeUse use, RunnerAdapter adapter)
    {
        var text = DomainAst.ToJsonText(Rewrite(domain, use));
        var options = DomainOptions(adapter);
        try
        {
            return JsonSerializer.Deserialize(text, adapter.ClrType, options);
        }
        catch (JsonException e)
        {
            throw new RunnerFailureException(RunnerFailureCode.InvalidInput, "factory.construct", e.Path ?? "");
        }
        catch (Exception e) when (TypeRefusal.Of(e) is { } refusal)
        {
            // the server has no such value: its own code does not take it
            throw new RunnerFailureException(RunnerFailureCode.InvalidInput, RunnerProtocol.RefusedValue + refusal);
        }
        catch (NotSupportedException e)
        {
            throw new RunnerFailureException(RunnerFailureCode.Contract, RunnerProtocol.UnsupportedType + (NamedType(e.Message) is { } type ? "@" + type : ""));
        }
        catch (InvalidOperationException)
        {
            throw new RunnerFailureException(RunnerFailureCode.Contract, "factory.invalid-metadata");
        }
    }

    /// <summary>The type that a message of System.Text.Json names: "… Type 'Shop.Order'. Path: …", "The collection type 'Shop.Lines' is abstract, …".</summary>
    private static string? NamedType(string message)
    {
        const string Before = "ype '";
        var start = message.IndexOf(Before, StringComparison.Ordinal);
        var end = start < 0 ? -1 : message.IndexOf('\'', start + Before.Length);
        return end < 0 ? null : message[(start + Before.Length)..end];
    }

    /// <summary>
    /// Domain AST → the JSON the domain options understand (model-driven, lossless for everything else). What a paired registration's
    /// <c>Project</c> wrote goes to its <c>Construct</c> as it is.
    /// </summary>
    private JsonValue Rewrite(JsonValue value, TypeUse use)
    {
        if (value is JsonNullValue || _pairedModels.Contains(use.TypeId) || !index.Types.TryGetValue(use.TypeId, out var model))
        {
            return value;
        }

        switch (model.Shape)
        {
            case ObjectShape shape when value is JsonObjectValue obj:
            {
                var entries = new List<(string, JsonValue)>();
                foreach (var entry in obj.Entries)
                {
                    var prop = shape.Properties.FirstOrDefault(p => p.Name == entry.Name);
                    if (prop is not null)
                    {
                        entries.Add((entry.Name, Rewrite(entry.Value, prop.Use)));
                    }
                    else if (shape.Extension is CaptureExtension capture && entry.Name == shape.ExtensionProperty && entry.Value is JsonObjectValue ext)
                    {
                        entries.AddRange(ext.Entries.Select(e => (e.Name, Rewrite(e.Value, capture.Value))));
                    }
                    else
                    {
                        entries.Add((entry.Name, entry.Value));
                    }
                }

                return DomainAst.Object(entries);
            }

            case ArrayShape a when value is JsonArrayValue arr:
                return DomainAst.Array(arr.Items.Select(i => Rewrite(i, a.Element)));
            case MapShape m when value is JsonObjectValue mobj:
                return DomainAst.Object(mobj.Entries.Select(e => (Rewrite(DomainAst.String(e.Name), m.Key) is { } key && DomainProjector.KeyText(key) is { } text ? text : e.Name, Rewrite(e.Value, m.Value))));
            case EnumShape { NameDomain: true } names when value is JsonStringValue name:
                return names.Members.FirstOrDefault(e => (e.SerializedName ?? e.Name) == name.Value) is { } member ? DomainAst.Number(member.Value) : value;
            case BrandShape b:
                return Rewrite(value, b.Base);
            case UnionShape u when value is JsonObjectValue uo:
            {
                foreach (var variant in u.Variants)
                {
                    var vm = index.Types[variant.Use.TypeId];
                    if (vm.Shape is ObjectShape vs && vs.Properties.Count > 0 && DomainAst.Entry(uo, vs.Properties[0].Name) is { } tagValue && TagText(tagValue) == variant.Tag)
                    {
                        var rewritten = (JsonObjectValue)Rewrite(value, variant.Use);
                        // System.Text.Json requires the discriminator first unless AllowOutOfOrderMetadataProperties is set
                        var discriminator = vs.Properties[0].Name;
                        var ordered = rewritten.Entries.Where(e => e.Name == discriminator).Concat(rewritten.Entries.Where(e => e.Name != discriminator)).Select(e => (e.Name, e.Value));
                        return DomainAst.Object(ordered);
                    }
                }

                return value;
            }

            default:
                return value;
        }
    }

    private static string? TagText(JsonValue value) => value switch
    {
        JsonStringValue s => s.Value,
        JsonNumberValue n => n.Text,
        _ => null,
    };

    /// <summary>
    /// Domain options per profile options and per root registration: type-level registrations (the converter System.Text.Json
    /// uses for the type) construct every value of their type, member-level ones are swapped in per property, and the codec
    /// being run constructs its own root value even when another converter binds the same CLR type at type level.
    /// </summary>
    private JsonSerializerOptions DomainOptions(RunnerAdapter adapter)
    {
        var perRoot = _domainOptions.GetValue(adapter.Options, _ => new Dictionary<string, JsonSerializerOptions>(StringComparer.Ordinal));
        var key = adapter.Paired?.ModelId ?? "";
        lock (perRoot)
        {
            if (!perRoot.TryGetValue(key, out var options))
            {
                options = BuildDomainOptions(adapter.Options, adapter.Paired);
                perRoot[key] = options;
            }

            return options;
        }
    }

    private JsonSerializerOptions BuildDomainOptions(JsonSerializerOptions source, PairedCodecRegistration? root)
    {
        var o = new JsonSerializerOptions(source)
        {
            NumberHandling = source.NumberHandling | JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };
        var written = new WrittenTypes(source);
        o.Converters.Insert(0, written);
        var typeLevel = paired.Where(p => IsTypeLevel(source, p)).ToList();
        // before the application's own converters, which may read names alone; after the paired ones, which are inserted before it
        o.Converters.Insert(0, new EnumDomainConverterFactory(typeLevel.Select(p => p.ClrType).ToHashSet()));
        foreach (var reg in typeLevel)
        {
            if (reg.Construct is not null && reg != root)
            {
                o.Converters.Insert(0, new PairedDomainConverterFactory(reg));
            }
        }

        if (root?.Construct is not null)
        {
            // first: the root value of this codec is built by its own registration whatever binds the type elsewhere
            o.Converters.Insert(0, new PairedDomainConverterFactory(root));
        }

        o.TypeInfoResolver = (source.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver()).WithAddedModifier(SwapMemberConverters).WithAddedModifier(written.Modify);
        o.MakeReadOnly(populateMissingResolver: true);
        return o;
    }

    /// <summary>True when the registration's converter is the one System.Text.Json uses for the type itself (options list or type attribute), not only for some members.</summary>
    private static bool IsTypeLevel(JsonSerializerOptions source, PairedCodecRegistration reg)
        => Export.ClrTypeMapper.EffectiveConverterType(source, reg.ClrType) == reg.ConverterType;

    /// <summary>
    /// Member-level converters take precedence over options converters; swap them for the domain converter of that (type, converter)
    /// registration, and take the one of an enum without a registration away, so that the member is read as the options read its type.
    /// </summary>
    private void SwapMemberConverters(JsonTypeInfo typeInfo)
    {
        foreach (var prop in typeInfo.Properties)
        {
            if (Export.ClrTypeMapper.NamedConverter(prop) is not { } converter)
            {
                continue;
            }

            var type = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            if (_byConverter.TryGetValue((type, converter.GetType()), out var reg))
            {
                prop.CustomConverter = reg.Construct is null ? prop.CustomConverter : new PairedDomainConverterFactory(reg);
            }
            else if (type.IsEnum)
            {
                prop.CustomConverter = null;
            }
        }
    }
}

/// <summary>Reads an enum, as a value and as a property name, from the integer the contract holds for it; all but the paired ones.</summary>
internal sealed class EnumDomainConverterFactory(IReadOnlySet<Type> paired) : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum && !paired.Contains(typeToConvert);

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
        => (JsonConverter)Activator.CreateInstance(typeof(EnumDomainConverter<>).MakeGenericType(typeToConvert))!;
}

internal sealed class EnumDomainConverter<T> : JsonConverter<T> where T : struct, Enum
{
    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return document.RootElement.ValueKind switch
        {
            JsonValueKind.Number => Parse(document.RootElement.GetRawText()),
            JsonValueKind.String => Parse(document.RootElement.GetString()!),
            _ => throw new JsonException("an enum is built from its integer"),
        };
    }

    public override T ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => Parse(reader.GetString()!);

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => throw new NotSupportedException("domain options only read");

    private static T Parse(string text)
    {
        var underlying = Enum.GetUnderlyingType(typeof(T));
        try
        {
            return (T)Enum.ToObject(typeof(T), Convert.ChangeType(decimal.Parse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture), underlying, CultureInfo.InvariantCulture));
        }
        catch (Exception e) when (e is FormatException or OverflowException)
        {
            throw new JsonException("not an integer of the enum's underlying type");
        }
    }
}

/// <summary>Creates the domain converter for a paired CLR type (and its Nullable form).</summary>
public sealed class PairedDomainConverterFactory(PairedCodecRegistration registration) : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert) => typeToConvert == registration.ClrType || Nullable.GetUnderlyingType(typeToConvert) == registration.ClrType;

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
    {
        if (Nullable.GetUnderlyingType(typeToConvert) is { } inner)
        {
            return (JsonConverter)Activator.CreateInstance(typeof(NullablePairedDomainConverter<>).MakeGenericType(inner), registration)!;
        }

        return (JsonConverter)Activator.CreateInstance(typeof(PairedDomainConverter<>).MakeGenericType(typeToConvert), registration)!;
    }
}

public sealed class PairedDomainConverter<T>(PairedCodecRegistration registration) : JsonConverter<T>
{
    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var ast = DomainAst.FromElement(document.RootElement);
        try
        {
            return (T)registration.Construct!(ast);
        }
        catch (Exception e)
        {
            // the registration takes less than the TypeScript domain rule of its module, whatever it throws: a finding, and not a value to leave out
            throw new JsonException("paired domain factory rejected the value: " + e.GetType().Name);
        }
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        if (registration.Project is null)
        {
            throw new NotSupportedException("paired registration has no Project delegate");
        }

        DomainAst.WriteTo(writer, registration.Project(value!));
    }
}

public sealed class NullablePairedDomainConverter<T>(PairedCodecRegistration registration) : JsonConverter<T?> where T : struct
{
    private readonly PairedDomainConverter<T> _inner = new(registration);

    public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.TokenType == JsonTokenType.Null ? null : _inner.Read(ref reader, typeof(T), options);

    public override void Write(Utf8JsonWriter writer, T? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            _inner.Write(writer, value.Value, options);
        }
    }
}
