using System.Globalization;
using System.Text;
using Tisilia.Contract;
using Tisilia.Documents;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Validation;

namespace Tisilia.Generator.Portable;

/// <summary>Naming and scalar tables shared by the C# and TypeScript portable generators.</summary>
public static class PortableModel
{
    public const string TsArtifactSuffix = ".portable.js";

    /// <summary>The license the contract names for the module of a project.</summary>
    public static string License(PortableProject project) => project.License ?? "MIT";

    /// <summary>C# namespace of a project: dotted id segments in PascalCase (<c>demo.portable</c> → <c>Demo.Portable</c>).</summary>
    public static string Namespace(string projectId) => string.Join(".", projectId.Split('.', StringSplitOptions.RemoveEmptyEntries).Select(Pascal));

    public static string Pascal(string raw)
    {
        var sb = new StringBuilder();
        var upper = true;
        foreach (var c in raw)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                sb.Append(upper ? char.ToUpperInvariant(c) : c);
                upper = false;
            }
            else
            {
                upper = true;
            }
        }

        var s = sb.ToString();
        return s.Length == 0 || char.IsAsciiDigit(s[0]) ? "P" + s : s;
    }

    public static string Camel(string raw)
    {
        var p = Pascal(raw);
        return char.ToLowerInvariant(p[0]) + p[1..];
    }

    /// <summary>The converter class of a definition, in the namespace of the definition's project.</summary>
    internal static string ConverterName(PortableDefinition definition) => Pascal(definition.Id.Split('.').Last()) + "PortableConverter";

    /// <summary>The class that holds the registrations of a project.</summary>
    internal static string RegistrationsName(string projectId) => Pascal(projectId) + "Registrations";

    private static readonly HashSet<string> CsKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock", "long", "namespace", "new", "null", "object", "operator", "out", "override", "params", "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while",
    };

    public static string CsIdentifier(string raw)
    {
        var p = Pascal(raw);
        return CsKeywords.Contains(p) ? "@" + p : p;
    }

    /// <summary>The members a C# record has of its own: those of every object, and those the compiler writes.</summary>
    private static readonly string[] RecordMembers =
        ["Clone", "Deconstruct", "EqualityContract", "Equals", "GetHashCode", "GetType", "MemberwiseClone", "PrintMembers", "ReferenceEquals", "ToString"];

    /// <summary>
    /// The record member of each property, which is its name in PascalCase. A name that the record has already (of its own, as its type name, or from an earlier
    /// property) gets an underscore.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> MemberNames(Model model, IEnumerable<DomainProperty> properties)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var taken = new HashSet<string>(RecordMembers, StringComparer.Ordinal) { Pascal(model.TsName) };
        foreach (var property in properties)
        {
            var name = CsIdentifier(property.Name);
            while (!taken.Add(name))
            {
                name += "_";
            }

            names[property.Name] = name;
        }

        return names;
    }

    public static string ScalarName(string primitiveId) => primitiveId.StartsWith(Builtins.Prefix, StringComparison.Ordinal) && primitiveId.EndsWith("@0.1", StringComparison.Ordinal) ? primitiveId[Builtins.Prefix.Length..^4] : primitiveId;

    public static string? CsScalarType(string scalar) => scalar switch
    {
        "string" => "string",
        "boolean" => "bool",
        "char" => "char",
        "guid" => "System.Guid",
        "bytes" => "byte[]",
        "json-value" => "System.Text.Json.JsonElement",
        "int8" => "sbyte",
        "uint8" => "byte",
        "int16" => "short",
        "uint16" => "ushort",
        "int32" => "int",
        "uint32" => "uint",
        "int64" => "long",
        "uint64" => "ulong",
        "decimal" => "decimal",
        "float32" => "float",
        "float64" => "double",
        "date-only" => "System.DateOnly",
        "time-only" => "System.TimeOnly",
        "datetime" or "datetime-utc" or "datetime-unspecified" or "datetime-local-wire" => "System.DateTime",
        "datetime-offset" => "System.DateTimeOffset",
        "duration" => "System.TimeSpan",
        _ => null,
    };

    public static bool IsCsValueType(string scalar) => scalar is not ("string" or "bytes");

    /// <summary>Every builtin scalar: the self-contained TypeScript module carries exact parsers/writers for all of them (ported from the runtime primitives).</summary>
    public static readonly string[] TsSupportedScalars = Builtins.ScalarNames;

    /// <summary>The types that the declarations of every module name: a model of one of these names would be taken for the type.</summary>
    internal static readonly string[] TsDeclaredTypes =
    [
        "PortableCodecContext", "PortableJsonValue", "PortableDecimal", "PortableDateOnly", "PortableTimeOnly", "PortableDateTime", "PortableDateTimeUtc",
        "PortableDateTimeUnspecified", "PortableDateTimeLocalWire", "PortableDateTimeOffset", "PortableDuration", "Uint8Array",
    ];

    /// <summary>TypeScript domain type of a scalar; object-shaped domains (decimal, dates, durations, JSON values) are the runtime's kind-tagged records, declared in the module's .d.ts under a <c>Portable</c> prefix.</summary>
    public static string TsScalarType(string scalar) => scalar switch
    {
        "string" or "guid" or "char" => "string",
        "boolean" => "boolean",
        "bytes" => "Uint8Array",
        "int8" or "uint8" or "int16" or "uint16" or "int32" or "uint32" or "float32" or "float64" => "number",
        "int64" or "uint64" => "bigint",
        "decimal" => "PortableDecimal",
        "json-value" => "PortableJsonValue",
        "date-only" => "PortableDateOnly",
        "time-only" => "PortableTimeOnly",
        "datetime" => "PortableDateTime",
        "datetime-utc" => "PortableDateTimeUtc",
        "datetime-unspecified" => "PortableDateTimeUnspecified",
        "datetime-local-wire" => "PortableDateTimeLocalWire",
        "datetime-offset" => "PortableDateTimeOffset",
        "duration" => "PortableDuration",
        _ => "unknown",
    };

    /// <summary>The union model a variant object model belongs to and its tag, or null when the model is not a variant.</summary>
    public static (Model Union, string Tag)? VariantOf(LoadedPortableProject project, string modelId)
    {
        foreach (var model in project.Models.Values)
        {
            if (model.Shape is UnionShape union && union.Variants.FirstOrDefault(v => v.Use.TypeId == modelId) is { } variant)
            {
                return (model, variant.Tag);
            }
        }

        return null;
    }

    /// <summary>The discriminator member name of a union model: recorded from its tagged-union programs, else the first property of its first variant.</summary>
    public static string? DiscriminatorOf(LoadedPortableProject project, string unionModelId)
    {
        if (project.Discriminators.TryGetValue(unionModelId, out var recorded))
        {
            return recorded;
        }

        return project.Models.GetValueOrDefault(unionModelId)?.Shape is UnionShape u && u.Variants.Count > 0 && project.Models.GetValueOrDefault(u.Variants[0].Use.TypeId)?.Shape is ObjectShape os && os.Properties.Count > 0
            ? os.Properties[0].Name
            : null;
    }

    /// <summary>
    /// Whether the text can only be the name of a type in C# source: identifiers, '.', '::', ',', '?' and brackets that close in it.
    /// The CLR type of a definition goes into the source as it is (typeof, a base type, a signature), where a quote, a brace, a line
    /// break or a bracket that closes the one around it would be code. Whether there is such a type is for the compiler.
    /// </summary>
    public static bool IsCsTypeName(string s)
    {
        var closing = new Stack<char>();
        foreach (var c in s)
        {
            switch (c)
            {
                case '<':
                    closing.Push('>');
                    break;
                case '[':
                    closing.Push(']');
                    break;
                case '(':
                    closing.Push(')');
                    break;
                case '>' or ']' or ')':
                    if (!closing.TryPop(out var expected) || expected != c)
                    {
                        return false;
                    }

                    break;
                case '.' or ':' or ',' or '?' or '@' or ' ':
                    break;
                default:
                    if (!char.IsLetterOrDigit(c) && char.GetUnicodeCategory(c) is not (UnicodeCategory.LetterNumber or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.ConnectorPunctuation))
                    {
                        return false;
                    }

                    break;
            }
        }

        return closing.Count == 0;
    }

    /// <summary>
    /// Text of a project inside a generated <c>///</c> comment: on one line, with the characters XML reserves escaped. What follows a
    /// line break in it would be code.
    /// </summary>
    public static string CommentText(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            sb.Append(c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                _ => EndsLine(c) ? " " : c.ToString(),
            });
        }

        return sb.ToString();
    }

    /// <summary>A control character or a line or paragraph separator: C# ends a line at CR, LF, NEL (U+0085), LS and PS.</summary>
    private static bool EndsLine(char c) => char.IsControl(c) || c == (char)0x2028 || c == (char)0x2029;

    public static string Quote(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in s)
        {
            switch (c)
            {
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                default:
                    if (EndsLine(c))
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        return sb.Append('"').ToString();
    }

    /// <summary>Resolves the model of a definition direction's domain, or null for std scalar domains.</summary>
    public static Model? DomainModel(LoadedPortableProject project, string domainTypeId) => project.Models.GetValueOrDefault(domainTypeId);

    /// <summary>The definition owning a model id (its request/response domain), searching the import closure.</summary>
    public static LoadedDefinition? DefinitionOfModel(LoadedPortableProject project, string modelId)
        => project.DefinitionsById.Values.FirstOrDefault(d => (d.Definition.Request?.DomainTypeId ?? d.Definition.Response?.DomainTypeId) == modelId || d.Definition.Response?.DomainTypeId == modelId);

    /// <summary>The definition whose converter reads and writes a model that a program of <paramref name="current"/> describes: its own model is its own.</summary>
    internal static LoadedDefinition? DefinitionOfModel(LoadedPortableProject project, string modelId, LoadedDefinition current)
        => current.DomainTypeId == modelId ? current : DefinitionOfModel(project, modelId);

    /// <summary>The definition a ref points at (request/response domain of that definition).</summary>
    public static LoadedDefinition? Ref(LoadedPortableProject project, string definitionId) => project.DefinitionsById.GetValueOrDefault(definitionId);

    /// <summary>The builtin scalar of a std type or of a primitive model, or null for any other type.</summary>
    internal static string? ScalarOf(LoadedPortableProject project, string typeId)
        => typeId.StartsWith("std.", StringComparison.Ordinal) ? typeId["std.".Length..]
            : project.Models.GetValueOrDefault(typeId)?.Shape is PrimitiveShape primitive ? ScalarName(primitive.PrimitiveId) : null;

    /// <summary>The program of a definition in one direction.</summary>
    internal static Program? ProgramOf(LoadedDefinition? definition, bool request) => (request ? definition?.Definition.Request : definition?.Definition.Response)?.Program;

    /// <summary>
    /// The type a definition registers in the contract: the model of its domain. A definition over a builtin scalar registers a type of its own, under its id: the
    /// builtin scalar has a codec already, which every other member of that type uses.
    /// </summary>
    internal static string TypeIdOf(LoadedDefinition definition) => definition.DomainTypeId.StartsWith("std.", StringComparison.Ordinal) ? definition.Definition.Id : definition.DomainTypeId;

    /// <summary>Whether a type is an object or union model: these have records of their own, and a codec the contract refers to by the model's id.</summary>
    internal static bool IsRecord(LoadedPortableProject project, string typeId) => project.Models.GetValueOrDefault(typeId)?.Shape is ObjectShape or UnionShape;

    /// <summary>
    /// The JSON tokens a program reads or writes at its root: one for most nodes, several for a null next to a value, a token union and any JSON value. None when a
    /// ref leads to no program of this direction.
    /// </summary>
    internal static IReadOnlyList<JsonToken> Tokens(LoadedPortableProject project, Program program, bool request, HashSet<string>? passed = null)
    {
        switch (program)
        {
            case ScalarOp scalar:
                return scalar.Representation == ScalarRepresentation.String ? [JsonToken.String] : ScalarName(scalar.ScalarId) switch
                {
                    "boolean" => [JsonToken.Boolean],
                    "json-value" => [JsonToken.Null, JsonToken.Boolean, JsonToken.Number, JsonToken.String, JsonToken.Array, JsonToken.Object],
                    var name when Builtins.IsNumberTokenScalar(name) => [JsonToken.Number],
                    _ => [JsonToken.String],
                };
            case ObjectOp or TaggedUnionOp:
                return [JsonToken.Object];
            case ArrayOp:
                return [JsonToken.Array];
            case NullableOp nullable:
                return [JsonToken.Null, .. Tokens(project, nullable.Value, request, passed)];
            case TokenUnionOp union:
                return [.. union.Branches.Select(b => b.Token)];
            case RefOp reference:
                passed ??= new HashSet<string>(StringComparer.Ordinal);
                return passed.Add(reference.DefinitionId) && ProgramOf(Ref(project, reference.DefinitionId), request) is { } named ? Tokens(project, named, request, passed) : [];
            default:
                return [];
        }
    }

    /// <summary>Visits every ref of a program, and every object and union model that it describes below its own domain, with the node that stands there.</summary>
    internal static void WalkNested(LoadedPortableProject project, Program program, string domainTypeId, Action<Program, string> visit, bool root = true)
    {
        if (program is RefOp || !root && program is ObjectOp or TaggedUnionOp)
        {
            visit(program, domainTypeId);
        }

        switch (program, project.Models.GetValueOrDefault(domainTypeId)?.Shape)
        {
            case (NullableOp nullable, _):
                WalkNested(project, nullable.Value, domainTypeId, visit, root);
                break;
            case (TokenUnionOp union, _):
                foreach (var branch in union.Branches)
                {
                    WalkNested(project, branch.Node, domainTypeId, visit, root);
                }

                break;
            case (ArrayOp array, ArrayShape shape):
                WalkNested(project, array.Element, shape.Element.TypeId, visit, root: false);
                break;
            case (ObjectOp obj, ObjectShape shape):
                foreach (var member in obj.Members)
                {
                    if (shape.Properties.FirstOrDefault(p => p.Name == member.Name) is { } property)
                    {
                        WalkNested(project, member.Node, property.Use.TypeId, visit, root: false);
                    }
                }

                break;
            case (TaggedUnionOp tagged, UnionShape shape):
                foreach (var branch in tagged.Branches)
                {
                    if (shape.Variants.FirstOrDefault(v => v.Tag == branch.Tag) is { } variant)
                    {
                        WalkNested(project, branch.Node, variant.Use.TypeId, visit, root: false);
                    }
                }

                break;
        }
    }

    /// <summary>The object and union models in the shape of a model, looked for through its arrays, with the place that holds each.</summary>
    internal static IEnumerable<(string ModelId, string Where)> ModelsInShape(LoadedPortableProject project, string modelId)
    {
        var uses = project.Models.GetValueOrDefault(modelId)?.Shape switch
        {
            ObjectShape o => o.Properties.Select(p => (p.Use, $"property '{p.Name}'")),
            ArrayShape a => [(a.Element, "the element")],
            _ => [],
        };
        foreach (var (use, where) in uses)
        {
            var typeId = use.TypeId;
            while (project.Models.GetValueOrDefault(typeId)?.Shape is ArrayShape array)
            {
                typeId = array.Element.TypeId;
            }

            if (IsRecord(project, typeId))
            {
                yield return (typeId, where);
            }
        }
    }

    public static void Unsupported(DiagnosticBag bag, string path, string message, string definitionId)
        => bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", path, message, [definitionId]);
}
