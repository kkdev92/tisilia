using System.Globalization;
using Tisilia.Contract;
using Tisilia.Generator.Building;

namespace Tisilia.AspNetCore.Export;

/// <summary>
/// The TypeScript names of an export's models (SV52). A model is named after its CLR type, and the names are given when every model is
/// known, so that none depends on the order of the operations. Types that would share a name all get the part of their declaring type or
/// namespace that tells them apart (<c>Orders.Item</c> and <c>Billing.Item</c>: <c>OrdersItemResponse</c>, <c>BillingItemResponse</c>).
/// Where no part does, all but the first get a number: two models of one type, or <c>Order</c> next to <c>OrderResponse</c>.
/// Collections are named after their items; those of the same items are numbered in the order of their first use.
/// </summary>
internal sealed class TypeNames(ContractBuilder builder)
{
    /// <summary>
    /// A model named after a type. <see cref="Form"/> makes its name of the type's name and a number (1 for none), <see cref="NextForm"/>
    /// that of a further model of the same enum. <see cref="Later"/> orders the models of one type: its own form comes first.
    /// </summary>
    private sealed record Named(string ModelId, Type Type, AnnotatedType? Annotated, int Later, Func<string, int, string> Form)
    {
        /// <summary>What the name has after the type's: the discriminator of a base type that is a variant of its own union.</summary>
        public string Tag { get; init; } = "";

        public Func<string, int, string>? NextForm { get; init; }

        /// <summary>An enum's model that only keys of dictionaries use.</summary>
        public bool ForKeys { get; init; }

        public string BaseName(IReadOnlyDictionary<Type, string>? apart = null) => TypeNames.BaseName(Type, Annotated, apart) + Tag;
    }

    private readonly Dictionary<string, Named> _named = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Name, Type Type)> _given = new(StringComparer.Ordinal);
    private readonly List<(string ModelId, Func<string> Name, string Again)> _collections = [];
    private readonly HashSet<string> _unnamedCollections = new(StringComparer.Ordinal);

    // ------------------------------------------------------------------ the models; each returns a name that stands until Name gives the final one

    /// <summary>An object or a union: the type's name with the direction after it (<c>OrderRequest</c>), which a type may already end with.</summary>
    public string Object(string modelId, Type type, AnnotatedType? annotated, WireDirection direction)
        => Add(new Named(modelId, type, annotated, Later(modelId), (name, number) => Directed(name, Suffix(direction), number)));

    /// <summary>A derived type as a variant of a union, apart from the type used directly; <paramref name="tag"/> for the base type itself.</summary>
    public string Variant(string modelId, Type type, AnnotatedType? annotated, WireDirection direction, string? tag)
        => Add(new Named(modelId, type, annotated, 2 + Later(modelId), (name, number) => Directed(name, Suffix(direction), number)) { Tag = tag is null ? "" : TagName(tag) });

    /// <summary>
    /// An enum: the type's name for its first model, with the form after it for another (a member written by a JsonStringEnumConverter:
    /// <c>Status</c>, <c>StatusName</c>). The names of keys never take the type's name, which is the values'.
    /// </summary>
    public string Enum(string modelId, Type type, bool stringForm, bool otherNames, bool forKeys)
    {
        static string Names(string name, int number) => Numbered(name + "Name", number);
        if (_named.TryGetValue(modelId, out var known) && (forKeys || !known.ForKeys))
        {
            return known.Form(known.BaseName(), 1);
        }

        var model = new Named(modelId, type, null, (otherNames ? 2 : 0) + Later(modelId), forKeys ? Names : Numbered)
        {
            NextForm = stringForm ? Names : static (name, number) => Numbered(name + "Number", number),
            ForKeys = forKeys,
        };
        _named[modelId] = model;
        return model.Form(model.BaseName(), 1);
    }

    /// <summary>A class or, without a direction, an enum in XML bodies: a model apart from the type's JSON one.</summary>
    public string Xml(string modelId, Type type, WireDirection? direction)
        => Add(new Named(modelId, type, null, 0, (name, number) => Numbered(name + "Xml" + (direction is { } d ? Suffix(d) : ""), number)));

    /// <summary>The model of a registered codec: the registration names it.</summary>
    public string Given(string modelId, string name, Type type)
    {
        _given.TryAdd(modelId, (name, type));
        return name;
    }

    public string Array(string modelId, string itemId, AnnotatedType? item, WireDirection direction)
        => Collection(modelId, () => Capitalize(NameOf(itemId, "Item")) + OrNull(item) + "Array", Suffix(direction));

    public string Map(string modelId, string valueId, AnnotatedType? value, WireDirection direction)
        => Collection(modelId, () => Capitalize(NameOf(valueId, "Value")) + OrNull(value) + "Map", Suffix(direction));

    /// <summary>A collection of any JSON values, which has a name of its own.</summary>
    public string JsonNodes(string modelId, string name, WireDirection direction) => Collection(modelId, () => name, Suffix(direction));

    public string XmlArray(string modelId, string itemId, WireDirection direction)
        => Collection(modelId, () => Capitalize(XmlStem(NameOf(itemId, "Item"))) + "XmlArray" + Suffix(direction), "");

    // ------------------------------------------------------------------ the names

    /// <summary>Gives every model its name.</summary>
    public void Name()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Take(string modelId, Func<int, string> name)
        {
            var number = 1;
            while (!taken.Add(name(number)))
            {
                number++;
            }

            builder.NameType(modelId, name(number));
        }

        // a codec's registration and its module say what their models are called
        taken.UnionWith(builder.Types.Where(t => t.Shape is not PrimitiveShape && !_named.ContainsKey(t.Id) && !_given.ContainsKey(t.Id) && !_unnamedCollections.Contains(t.Id)).Select(t => t.TsName));
        foreach (var (modelId, given) in _given.OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            Take(modelId, number => Numbered(given.Name, number));
        }

        var groups = _named.Values.Where(n => builder.HasType(n.ModelId)).OrderBy(n => n.ModelId, StringComparer.Ordinal)
            .GroupBy(n => n.Form(n.BaseName(), 1), StringComparer.OrdinalIgnoreCase).ToLookup(g => g.Count() == 1 && !taken.Contains(g.Key));
        foreach (var alone in groups[true])
        {
            Take(alone.First().ModelId, _ => alone.Key);
        }

        var shared = groups[false].SelectMany(group =>
        {
            var apart = TellApart(group.Select(n => n.Type).Concat(_given.Values.Where(g => string.Equals(g.Name, group.Key, StringComparison.OrdinalIgnoreCase)).Select(g => g.Type)));
            return group.Select(n => (Model: n, Base: n.BaseName(apart)));
        });
        foreach (var same in shared.GroupBy(s => s.Model.Form(s.Base, 1), StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.Ordinal).ToList())
        {
            var types = new HashSet<Type>();
            foreach (var (model, name) in same
                .OrderBy(s => s.Base == s.Model.BaseName() ? 0 : 1) // the types' own names before those with something in front
                .ThenBy(s => string.Equals(s.Base, same.Key, StringComparison.OrdinalIgnoreCase) ? 0 : 1) // OrderResponse before Order
                .ThenBy(s => s.Model.Later).ThenBy(s => s.Model.ModelId, StringComparer.Ordinal))
            {
                var form = types.Add(model.Type) ? model.Form : model.NextForm ?? model.Form;
                Take(model.ModelId, number => form(name, number));
            }
        }

        foreach (var (modelId, name, again) in _collections.Where(c => builder.HasType(c.ModelId)))
        {
            var first = name();
            Take(modelId, number => number == 1 ? first : Numbered(first + again, number - 1));
            _unnamedCollections.Remove(modelId);
        }
    }

    /// <summary>
    /// What goes in front of the names of the types and of the type arguments in them: for different types of one name the nearest parts of
    /// their declaring types and namespaces that tell them apart, without a part that all of them have.
    /// </summary>
    private static Dictionary<Type, string> TellApart(IEnumerable<Type> types)
    {
        var apart = new Dictionary<Type, string>();
        foreach (var same in types.SelectMany(Definitions).Distinct().GroupBy(SimpleName, StringComparer.OrdinalIgnoreCase))
        {
            var paths = same.Select(t => (Type: t, Parts: PathOf(t).ToArray())).ToList();
            var depth = Enumerable.Range(0, paths.Max(p => p.Parts.Length) + 1)
                .MaxBy(d => paths.Select(p => string.Join('.', p.Parts.Take(d))).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            foreach (var (type, parts) in paths)
            {
                bool Differs(string part, int at) => paths.Any(p => !string.Equals(p.Parts.ElementAtOrDefault(at), part, StringComparison.OrdinalIgnoreCase));
                apart[type] = string.Concat(parts.Take(depth).Where(Differs).Reverse().Select(Capitalize));
            }
        }

        return apart;
    }

    /// <summary>The type definitions whose names make up a type's: its own and those of its arguments.</summary>
    private static IEnumerable<Type> Definitions(Type type)
        => type.IsArray ? Definitions(type.GetElementType()!) : type.GetGenericArguments().SelectMany(Definitions).Prepend(Definition(type));

    private static Type Definition(Type type) => type.IsGenericType ? type.GetGenericTypeDefinition() : type;

    /// <summary>The declaring types and the parts of the namespace, the nearest first.</summary>
    private static IEnumerable<string> PathOf(Type type)
    {
        for (var outer = type.DeclaringType; outer is not null; outer = outer.DeclaringType)
        {
            yield return SimpleName(outer);
        }

        foreach (var part in (type.Namespace ?? "").Split('.', StringSplitOptions.RemoveEmptyEntries).Reverse())
        {
            yield return AsciiNamePart(part);
        }
    }

    // ------------------------------------------------------------------ parts of names

    /// <summary>
    /// The stem of a type's TypeScript name; <paramref name="annotated"/> marks the types inside it that may be null (<c>PageOfStringOrNull</c>),
    /// <paramref name="apart"/> has what goes in front of a type's own name.
    /// </summary>
    internal static string BaseName(Type type, AnnotatedType? annotated = null, IReadOnlyDictionary<Type, string>? apart = null)
    {
        string Inner(Type inner, int index) => annotated?.Arguments[index] is { } part ? BaseName(inner, part, apart) + OrNull(part) : BaseName(inner, null, apart);
        if (type.IsArray)
        {
            return Inner(type.GetElementType()!, 0) + "Array";
        }

        if (ClrTypeMapper.IsAnonymous(type))
        {
            var names = type.GetProperties().Select(p => Capitalize(new string(p.Name.Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').ToArray()))).ToList();
            return "Anonymous" + string.Concat(names.Take(4)) + (names.Count > 4 ? "And" + (names.Count - 4).ToString(CultureInfo.InvariantCulture) + "More" : "");
        }

        // closed generic DTOs (Page<User>, Page<Order>) are different models: their arguments are part of the TypeScript name
        var arguments = type.IsGenericType && !type.IsGenericTypeDefinition ? "Of" + string.Join("And", type.GetGenericArguments().Select(Inner)) : "";
        var s = apart?.GetValueOrDefault(Definition(type)) + SimpleName(type) + arguments;
        return s.Length == 0 || char.IsAsciiDigit(s[0]) ? "T" + s : s;
    }

    private static string SimpleName(Type type)
    {
        var tick = type.Name.IndexOf('`', StringComparison.Ordinal);
        return AsciiNamePart(tick >= 0 ? type.Name[..tick] : type.Name);
    }

    /// <summary>
    /// A name part for a TypeScript name, which the contract schema restricts to ASCII (<c>^[A-Za-z_$][A-Za-z0-9_$]*$</c>): ASCII letters, digits and
    /// underscores stay, any other identifier character becomes its code point (<c>商品</c> → <c>U5546U54C1</c>) — one name per CLR name, decodable,
    /// never a collision of two different names; everything else is dropped.
    /// </summary>
    private static string AsciiNamePart(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '_')
            {
                sb.Append(c);
            }
            else if (c > 0x7f && Tisilia.Generator.TypeScript.TsNames.IsIdentifierPart(c))
            {
                sb.Append('U').Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            }
        }

        return sb.ToString();
    }

    /// <summary>A discriminator value as a TypeScript identifier part ("dog" → "Dog", "2" → "2").</summary>
    private static string TagName(string tag)
    {
        var s = AsciiNamePart(new string(tag.Where(char.IsLetterOrDigit).ToArray()));
        return s.Length == 0 ? "Variant" : Capitalize(s);
    }

    /// <summary>The name with the direction after it, once: <c>Order</c> and <c>OrderResponse</c> are both <c>OrderResponse</c>, the number before the direction.</summary>
    private static string Directed(string name, string suffix, int number)
    {
        var stem = name.EndsWith(suffix, StringComparison.Ordinal) ? name[..^suffix.Length] : name;
        // a type that is called Response has nothing in front of it to number
        return stem.Length == 0 ? Numbered(suffix, number)
            : Numbered(number > 1 && char.IsAsciiDigit(stem[^1]) ? stem + "_" : stem, number) + suffix;
    }

    private static string Numbered(string name, int number) => number == 1 ? name : name + number.ToString(CultureInfo.InvariantCulture);

    private static string Suffix(WireDirection direction) => direction == WireDirection.ServerRead ? "Request" : "Response";

    private static string OrNull(AnnotatedType? item) => item is { MayBeNull: true } ? "OrNull" : "";

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>A model's name without the XML suffix and the number an element model carries (<c>LineXmlResponse2</c> → <c>Line</c>).</summary>
    private static string XmlStem(string name) => System.Text.RegularExpressions.Regex.Replace(name, "Xml(?:Request|Response)?[0-9]*$", "") is { Length: > 0 } stem ? stem : name;

    // ------------------------------------------------------------------ records

    private string Add(Named model)
    {
        _named.TryAdd(model.ModelId, model);
        return model.Form(model.BaseName(), 1);
    }

    private string Collection(string modelId, Func<string> name, string again)
    {
        if (_unnamedCollections.Add(modelId))
        {
            _collections.Add((modelId, name, again));
        }

        return name();
    }

    /// <summary>The models of JSON options that describe types otherwise than the application's are numbered after the application's.</summary>
    private int Later(string modelId) => modelId.StartsWith(builder.ApiId + ".profile.", StringComparison.Ordinal) ? 1 : 0;

    /// <summary>The name of a model; the fallback for a collection that holds itself.</summary>
    private string NameOf(string modelId, string fallback) => _unnamedCollections.Contains(modelId) ? fallback : builder.GetType(modelId)?.TsName ?? fallback;
}
