using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tisilia.AspNetCore.Conformance;

/// <summary>What a type of the application throws when it is given a value it does not take, told apart from what System.Text.Json and the converters throw.</summary>
internal static class TypeRefusal
{
    private static readonly Assembly Serializer = typeof(JsonSerializer).Assembly;
    private static readonly Assembly Framework = typeof(object).Assembly;
    private static readonly Assembly Runner = typeof(TypeRefusal).Assembly;

    /// <summary>
    /// <c>&lt;exception&gt;@&lt;type&gt;</c> when a constructor or an accessor of the application threw as System.Text.Json built a value, or null when the serializer or a
    /// converter refused. The serializer (v11.0.0) lets what such code throws through, but for a NotSupportedException: it throws one with the path
    /// of the value, around the one that was thrown (JsonConverter&lt;T&gt;.ReadCore) — and around one of its own, which nothing threw.
    /// </summary>
    public static string? Of(Exception exception)
    {
        var thrown = exception is NotSupportedException { InnerException: { } inner } ? inner : exception;
        if (thrown is JsonException or RunnerFailureException)
        {
            return null;
        }

        MethodBase? called = null;
        var accessor = false;
        // from the frame that threw outwards, up to the serializer
        foreach (var method in new StackTrace(thrown).GetFrames().Select(frame => frame.GetMethod()))
        {
            if (method?.DeclaringType is not { } declaring)
            {
                // the serializer calls constructors and accessors through dynamic methods, which no type declares
                accessor = true;
            }
            else if (declaring.Assembly == Serializer || declaring.Assembly == Runner)
            {
                break;
            }
            else if (declaring.Assembly != Framework && (called is null || method is ConstructorInfo || method.Name.StartsWith("set_", StringComparison.Ordinal)))
            {
                // the outermost constructor or accessor is the one the serializer asked for; what it calls may be of another type
                called = method;
            }
        }

        return called is null ? accessor ? thrown.GetType().Name : null
            : typeof(JsonConverter).IsAssignableFrom(called.DeclaringType) ? null
            : thrown.GetType().Name + "@" + DomainProjector.CleanName(called.DeclaringType!);
    }
}
