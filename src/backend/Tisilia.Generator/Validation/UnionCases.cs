using Tisilia.Contract;
using Tisilia.Generator.Conformance;
using Tisilia.Generator.Portable;

namespace Tisilia.Generator.Validation;

/// <summary>
/// Tells the cases of a union apart. Each case of a polymorphic type carries its discriminator, as its first member. In a union whose JSON is that of the case it holds — a C# union, or
/// one that a converter of the application writes — nothing names the case: the kind of the value does, and no two cases are of one kind.
/// </summary>
public static class UnionCases
{
    /// <summary>The kinds of the JSON that a wire writes or reads; null for a wire of any JSON value.</summary>
    public static IReadOnlyList<JsonToken>? Tokens(WireShape shape) => shape switch
    {
        NullWire => [JsonToken.Null],
        BooleanWire => [JsonToken.Boolean],
        NumberWire => [JsonToken.Number],
        StringWire => [JsonToken.String],
        LiteralWire literal => [literal.Value.Token],
        ArrayWire => [JsonToken.Array],
        ObjectWire or TaggedUnionWire => [JsonToken.Object],
        TokenUnionWire union => [.. union.Branches.Select(b => b.Token)],
        _ => null,
    };

    /// <summary>
    /// What a value of a type is in the client: a JavaScript type, one of the runtime's own values, a map or another object. The runtime tells the cases of a union apart by it
    /// (<c>untaggedUnionCodec</c>). Null where the values are of any JSON, or of several forms.
    /// </summary>
    public static string? ClientForm(string typeId, Func<string, Model?> type)
    {
        switch (type(typeId)?.Shape)
        {
            case PrimitiveShape primitive:
                return PortableModel.ScalarName(primitive.PrimitiveId) switch
                {
                    "string" or "char" or "guid" => "string",
                    "datetime" or "datetime-utc" or "datetime-unspecified" or "datetime-local-wire" => "datetime",
                    "json-value" => null,
                    var own and ("boolean" or "decimal" or "bytes" or "date-only" or "time-only" or "datetime-offset" or "duration") => own,
                    _ => "number",
                };
            case EnumShape named:
                return named.NameDomain == true ? "string" : "number";
            case ArrayShape:
                return "array";
            case MapShape:
                return "map";
            case ObjectShape:
                return "object";
            case BrandShape brand:
                return ClientForm(brand.Base.TypeId, type);
            case UnionShape union:
            {
                // a polymorphic type: each of its cases is an object
                var forms = union.Variants.Select(v => ClientForm(v.Use.TypeId, type)).Distinct().ToList();
                return forms is ["object"] ? "object" : null;
            }

            default:
                return null;
        }
    }

    /// <summary>The kind of the values that a conformance suite has for a type (<see cref="DomainAst"/>); null as for <see cref="ClientForm"/>.</summary>
    public static JsonToken? Kind(string typeId, Func<string, Model?> type) => ClientForm(typeId, type) switch
    {
        null => null,
        "number" or "decimal" => JsonToken.Number,
        "boolean" => JsonToken.Boolean,
        "array" => JsonToken.Array,
        "map" or "object" => JsonToken.Object,
        _ => JsonToken.String,
    };

    /// <summary>Whether a discriminator in the JSON names the case of a union: a polymorphic type, or a union that the registration of a paired codec describes so.</summary>
    public static bool Named(ContractIndex index, string typeId) => (index.CodecsByType.GetValueOrDefault(typeId) ?? []).SelectMany(c => new[] { c.Capabilities.Request, c.Capabilities.Response })
        .Any(c => c is not null && index.Wires.GetValueOrDefault(c.Wire.WireId)?.Shape is TaggedUnionWire);

    /// <summary>The case that a value of a conformance suite is of: the one of its kind, and of several objects the one whose discriminator it has. Null where it is of none.</summary>
    public static UnionVariant? Of(UnionShape union, JsonValue value, Func<string, Model?> type)
        => union.Variants.Where(v => Kind(v.Use.TypeId, type) == value.Token).ToList() is [var only] ? only
            : union.Variants.FirstOrDefault(v => value is JsonObjectValue members && type(v.Use.TypeId)?.Shape is ObjectShape { Properties: [var discriminator, ..] }
                && DomainAst.Entry(members, discriminator.Name) switch { JsonStringValue s => s.Value, JsonNumberValue n => n.Text, _ => null } == v.Tag);
}
