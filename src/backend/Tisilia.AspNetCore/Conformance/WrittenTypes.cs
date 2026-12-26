using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Tisilia.Documents;
using Tisilia.Generator.Conformance;

namespace Tisilia.AspNetCore.Conformance;

/// <summary>
/// Lets the runner make values of the types System.Text.Json writes and does not read: a read-only or frozen collection, a query, the values of a dictionary, a
/// collection of the application that is made from its items, an object that is made from another one. A server answers with them, so a response round trip needs one.
/// A C# union is one of them where its cases are read from JSON of one kind, so it is made from the number and the value of its case.
/// </summary>
internal sealed class WrittenTypes(JsonSerializerOptions source) : JsonConverterFactory
{
    private readonly ConcurrentDictionary<Type, bool> _own = new();

    /// <summary>The unions, and the collections: their items are read as a list or a dictionary, and the collection is made of them in a way its type offers.</summary>
    public override bool CanConvert(Type typeToConvert) => _own.GetOrAdd(typeToConvert, type => Info(type)?.Kind switch
    {
        JsonTypeInfoKind.Union => true,
        JsonTypeInfoKind.Enumerable when typeof(IEnumerable).IsAssignableFrom(type) => NeverReads(type, "[]"),
        JsonTypeInfoKind.Dictionary => NeverReads(type, "{}"),
        _ => false,
    });

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
    {
        var info = Info(typeToConvert)!;
        if (info.Kind == JsonTypeInfoKind.Union)
        {
            return (JsonConverter)Activator.CreateInstance(typeof(UnionConverter<>).MakeGenericType(typeToConvert), info)!;
        }

        return (JsonConverter)Activator.CreateInstance(info.Kind == JsonTypeInfoKind.Dictionary
            ? typeof(MapConverter<,,>).MakeGenericType(typeToConvert, info.KeyType!, info.ElementType!)
            : typeof(ListConverter<,>).MakeGenericType(typeToConvert, info.ElementType!))!;
    }

    /// <summary>
    /// The metadata of a type in the domain options. An object the serializer cannot create — it has several constructors and none is marked, or a parameter that is no
    /// member — is made without its constructor, and its members are set. A number handling belongs to the serializer's own converters, which refuse it on another one.
    /// </summary>
    public void Modify(JsonTypeInfo typeInfo)
    {
        if (CanConvert(typeInfo.Type))
        {
            typeInfo.NumberHandling = null;
        }
        else if (typeInfo is { Kind: JsonTypeInfoKind.Object, CreateObject: null, Type: { IsAbstract: false, IsValueType: false } type } && NeverReads(type, "{}"))
        {
            typeInfo.CreateObject = () => RuntimeHelpers.GetUninitializedObject(type);
        }

        foreach (var property in typeInfo.Properties.Where(p => p.CustomConverter is null && CanConvert(Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType)))
        {
            (property.NumberHandling, property.ObjectCreationHandling) = (null, null);
        }
    }

    private JsonTypeInfo? Info(Type type)
    {
        try
        {
            return source.GetTypeInfo(type);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Whether the serializer refuses the type itself, which it does before it looks at any member or item.</summary>
    private bool NeverReads(Type type, string json)
    {
        try
        {
            JsonSerializer.Deserialize(json, type, source);
            return false;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
            return TypeRefusal.Of(e) is null;
        }
        catch (Exception)
        {
            // a member that is required, or a constructor that does not take what is missing: the serializer creates the type
            return false;
        }
    }

    /// <summary>[number of the case, its value], as <see cref="DomainFactory"/> writes it, and null for the case that may be null (the default of a union without one).</summary>
    private sealed class UnionConverter<TUnion>(JsonTypeInfo info) : JsonConverter<TUnion>
    {
        public override bool HandleNull => true;

        public override TUnion? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                return info.UnionCases.FirstOrDefault(c => c.IsNullable) is { } nullable ? (TUnion)info.UnionConstructor!(nullable.CaseType, null) : default;
            }

            using var document = JsonDocument.ParseValue(ref reader);
            var type = info.UnionCases[document.RootElement[0].GetInt32()].CaseType;
            return (TUnion)info.UnionConstructor!(type, document.RootElement[1].Deserialize(type, options));
        }

        public override void Write(Utf8JsonWriter writer, TUnion value, JsonSerializerOptions options) => throw new NotSupportedException("domain options only read");
    }

    /// <summary>A way to make a collection of items; <paramref name="Alone"/> when it needs nothing but the items.</summary>
    private sealed record Way<TItem>(Func<List<TItem>, object> Make, bool Alone = true);

    private abstract class CollectionConverter<TCollection, TItem> : JsonConverter<TCollection>
    {
        private delegate TCollection Builder(ReadOnlySpan<TItem> items);

        private readonly List<Way<TItem>> _ways;

        protected CollectionConverter() => _ways = [.. Ways()];

        protected abstract List<TItem> ReadItems(ref Utf8JsonReader reader, JsonSerializerOptions options);

        /// <summary>The items as collections of the framework that are of the wanted type: what the type itself is, or a constructor of it takes.</summary>
        protected abstract IEnumerable<Func<List<TItem>, object>> Shapes(Type wanted);

        /// <summary>Whether a collection has the items it was made of, in their order where it says something.</summary>
        protected abstract bool Has(IEnumerable<TItem> collection, List<TItem> items);

        /// <summary>The method that takes one item, for a type that is filled after it is made.</summary>
        protected abstract Action<object, TItem>? Adder(Type collection);

        public override TCollection Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var items = ReadItems(ref reader, options);
            string? refusal = null;
            object? changed = null;
            foreach (var way in _ways)
            {
                try
                {
                    var made = way.Make(items);
                    if (Holds(made, items))
                    {
                        return (TCollection)made;
                    }

                    // a bag, and any collection that has the last item first: the items go in the other way round
                    var turned = items.AsEnumerable().Reverse().ToList();
                    if (Holds(made, turned) && way.Make(turned) is var right && Holds(right, items))
                    {
                        return (TCollection)right;
                    }

                    changed ??= made;
                }
                catch (Exception e) when (e is not RunnerFailureException)
                {
                    // what is filled in for the other parameters may be nothing the type takes, which says nothing about the items
                    refusal ??= way.Alone ? TypeRefusal.Of(e) ?? $"{e.GetType().Name}@{DomainProjector.CleanName(typeof(TCollection))}" : null;
                }
            }

            // no way holds the items: where one refused them, the type does not take them; a type that changes them is what the comparison is for
            return refusal is null && changed is not null ? (TCollection)changed
                : throw (refusal is not null
                    ? new RunnerFailureException(RunnerFailureCode.InvalidInput, RunnerProtocol.RefusedValue + refusal)
                    : new RunnerFailureException(RunnerFailureCode.Contract, $"{RunnerProtocol.UnsupportedType}@{DomainProjector.CleanName(typeof(TCollection))}"));
        }

        public override void Write(Utf8JsonWriter writer, TCollection value, JsonSerializerOptions options) => throw new NotSupportedException("domain options only read");

        private bool Holds(object collection, List<TItem> items) => Has(((IEnumerable)collection).Cast<TItem>().Take(items.Count + 1), items);

        /// <summary>The first of the collections that a value of the wanted type can be, if any.</summary>
        protected static IEnumerable<Func<List<TItem>, object>> First(Type wanted, params IEnumerable<(Type Type, Func<List<TItem>, object> Make)> shapes)
            => shapes.Where(shape => wanted.IsAssignableFrom(shape.Type)).Select(shape => shape.Make).Take(1);

        private IEnumerable<Way<TItem>> Ways()
        {
            var type = typeof(TCollection);
            foreach (var itself in Shapes(type))
            {
                yield return new Way<TItem>(itself);
            }

            if (type.IsAbstract)
            {
                yield break;
            }

            foreach (var constructor in type.GetConstructors().OrderBy(c => c.GetParameters().Length))
            {
                var parameters = constructor.GetParameters();
                foreach (var (taken, shape) in parameters.Where(p => p.ParameterType != typeof(object)).SelectMany(p => Shapes(p.ParameterType).Select(shape => (p, shape))))
                {
                    yield return new Way<TItem>(items => constructor.Invoke(BindingFlags.DoNotWrapExceptions, null, [.. parameters.Select(p => p == taken ? shape(items) : Filler(p))], null), Alone: parameters.Length == 1);
                }
            }

            if (type.GetCustomAttribute<CollectionBuilderAttribute>() is { } attribute && BuilderOf(attribute, type) is { } builder)
            {
                yield return new Way<TItem>(items => builder(CollectionsMarshal.AsSpan(items))!);
            }

            if (type.GetConstructor(Type.EmptyTypes) is { } empty && Adder(type) is { } add)
            {
                yield return new Way<TItem>(items =>
                {
                    var made = empty.Invoke(BindingFlags.DoNotWrapExceptions, null, null, null);
                    items.ForEach(item => add(made, item));
                    return made;
                });
            }
        }

        private static Builder? BuilderOf(CollectionBuilderAttribute attribute, Type type) => attribute.BuilderType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name == attribute.MethodName && m.IsGenericMethodDefinition == type.IsGenericType)
            .Select(m => m.IsGenericMethodDefinition && m.GetGenericArguments().Length == type.GetGenericArguments().Length ? m.MakeGenericMethod(type.GetGenericArguments()) : m)
            .Where(m => !m.ContainsGenericParameters && m.GetParameters() is [{ ParameterType: var items }] && items == typeof(ReadOnlySpan<TItem>) && m.ReturnType == type)
            .Select(m => m.CreateDelegate<Builder>()).FirstOrDefault();

        /// <summary>Something for a parameter that is not the items, such as the number and the size of a page: the wire has none of it.</summary>
        private static object? Filler(ParameterInfo parameter)
        {
            var type = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;
            return parameter.HasDefaultValue && parameter.DefaultValue is { } value ? value
                : type == typeof(string) ? ""
                : !type.IsValueType ? null
                : (type.IsPrimitive && type != typeof(bool)) || type == typeof(decimal) ? Convert.ChangeType(1, type, CultureInfo.InvariantCulture)
                : RuntimeHelpers.GetUninitializedObject(type);
        }
    }

    private sealed class ListConverter<TCollection, TItem> : CollectionConverter<TCollection, TItem>
    {
        protected override List<TItem> ReadItems(ref Utf8JsonReader reader, JsonSerializerOptions options) => JsonSerializer.Deserialize<List<TItem>>(ref reader, options)!;

        protected override IEnumerable<Func<List<TItem>, object>> Shapes(Type wanted) => First(wanted,
            (typeof(List<TItem>), items => items),
            (typeof(TItem[]), items => items.ToArray()),
            (typeof(HashSet<TItem>), items => items.ToHashSet()),
            (typeof(ObservableCollection<TItem>), items => new ObservableCollection<TItem>(items)),
            (typeof(EnumerableQuery<TItem>), items => new EnumerableQuery<TItem>(items)),
            (typeof(IOrderedEnumerable<TItem>), items => items.OrderBy(_ => 0)),
            (typeof(ImmutableArray<TItem>), items => items.ToImmutableArray()),
            (typeof(ImmutableList<TItem>), items => items.ToImmutableList()),
            (typeof(FrozenSet<TItem>), items => items.ToFrozenSet())).Concat(Dictionaries(wanted));

        protected override bool Has(IEnumerable<TItem> collection, List<TItem> items)
            => collection.SequenceEqual(items, typeof(TItem).IsValueType ? null : EqualityComparer<TItem>.Create((a, b) => ReferenceEquals(a, b)));

        protected override Action<object, TItem>? Adder(Type collection)
            => collection.GetMethod("Add", [typeof(TItem)]) is { } add ? (made, item) => add.Invoke(made, BindingFlags.DoNotWrapExceptions, null, [item], null) : null;

        /// <summary>A dictionary with the items as its values, or as its keys, which is what the collections of its values and of its keys are made of.</summary>
        private static IEnumerable<Func<List<TItem>, object>> Dictionaries(Type wanted)
        {
            if (!wanted.IsGenericType || (wanted.GetGenericTypeDefinition() != typeof(Dictionary<,>) && wanted.GetGenericTypeDefinition() != typeof(SortedDictionary<,>)))
            {
                yield break;
            }

            var (key, value) = (wanted.GetGenericArguments()[0], wanted.GetGenericArguments()[1]);
            if (value == typeof(TItem))
            {
                yield return items => Dictionary(items, (_, i) => key == typeof(Guid) ? new Guid(i, 0, 0, new byte[8]) : key.IsEnum ? Enum.ToObject(key, i) : Convert.ChangeType(i, key, CultureInfo.InvariantCulture), (item, _) => item);
            }

            if (key == typeof(TItem))
            {
                yield return items => Dictionary(items, (item, _) => item!, (_, _) => value.IsValueType ? RuntimeHelpers.GetUninitializedObject(value) : null);
            }

            object Dictionary(List<TItem> items, Func<TItem, int, object> keyOf, Func<TItem, int, object?> valueOf)
            {
                var dictionary = (IDictionary)Activator.CreateInstance(wanted)!;
                for (var i = 0; i < items.Count; i++)
                {
                    dictionary.Add(keyOf(items[i], i), valueOf(items[i], i));
                }

                return dictionary;
            }
        }
    }

    private sealed class MapConverter<TCollection, TKey, TValue> : CollectionConverter<TCollection, KeyValuePair<TKey, TValue>> where TKey : notnull
    {
        protected override List<KeyValuePair<TKey, TValue>> ReadItems(ref Utf8JsonReader reader, JsonSerializerOptions options) => [.. JsonSerializer.Deserialize<Dictionary<TKey, TValue>>(ref reader, options)!];

        protected override IEnumerable<Func<List<KeyValuePair<TKey, TValue>>, object>> Shapes(Type wanted) => First(wanted,
            (typeof(Dictionary<TKey, TValue>), items => new Dictionary<TKey, TValue>(items)),
            (typeof(List<KeyValuePair<TKey, TValue>>), items => items),
            (typeof(KeyValuePair<TKey, TValue>[]), items => items.ToArray()),
            (typeof(ConcurrentDictionary<TKey, TValue>), items => new ConcurrentDictionary<TKey, TValue>(items)),
            (typeof(ImmutableDictionary<TKey, TValue>), items => items.ToImmutableDictionary()),
            (typeof(FrozenDictionary<TKey, TValue>), items => items.ToFrozenDictionary()));

        // the order of the entries says nothing, and the comparison looks at what they are
        protected override bool Has(IEnumerable<KeyValuePair<TKey, TValue>> collection, List<KeyValuePair<TKey, TValue>> items) => collection.Count() == items.Count;

        protected override Action<object, KeyValuePair<TKey, TValue>>? Adder(Type collection)
            => collection.GetMethod("Add", [typeof(TKey), typeof(TValue)]) is { } add ? (made, item) => add.Invoke(made, BindingFlags.DoNotWrapExceptions, null, [item.Key, item.Value], null) : null;
    }
}
