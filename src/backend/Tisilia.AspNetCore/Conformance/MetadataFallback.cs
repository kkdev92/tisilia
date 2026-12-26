using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Tisilia.AspNetCore.Conformance;

/// <summary>
/// The metadata of an application, and after it that of any other type. A source generated context, which may be all the metadata that the application has, names what its
/// endpoints take and answer. It names neither the dictionary that the runner reads a key in, nor the list that it makes a collection of, nor the list that the
/// application puts in a member of an interface type.
/// </summary>
internal static class MetadataFallback
{
    private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> Extended = new();

    public static IJsonTypeInfoResolver ResolverOf(JsonSerializerOptions options) => JsonTypeInfoResolver.Combine(options.TypeInfoResolver, new DefaultJsonTypeInfoResolver());

    /// <summary>The options themselves where they have the type. Else a copy that has it: the keys, the items and the converters in it are still those of the application.</summary>
    public static JsonSerializerOptions OptionsFor(Type type, JsonSerializerOptions options) => options.TryGetTypeInfo(type, out _) ? options : Extended.GetValue(options, static own =>
    {
        var extended = new JsonSerializerOptions(own) { TypeInfoResolver = ResolverOf(own) };
        extended.MakeReadOnly();
        return extended;
    });
}
