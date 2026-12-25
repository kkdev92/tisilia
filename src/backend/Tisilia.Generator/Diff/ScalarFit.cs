using System.Numerics;
using Tisilia.Generator.Validation;

namespace Tisilia.Generator.Diff;

/// <summary>What the reading side makes of the values the writing side may write.</summary>
internal enum Fit
{
    /// <summary>It reads each of them, as the value that was written.</summary>
    Read,

    /// <summary>It reads each of them, and some as another value: rounded, or placed in another time zone.</summary>
    Altered,

    /// <summary>It refuses some of them.</summary>
    Refused,
}

/// <summary>
/// Whether one builtin scalar reads every value another writes. A value that one side writes and the other refuses is what breaks
/// a client, so the answer is about the whole range of the type and not about the values an API happens to use.
/// </summary>
internal static class ScalarFit
{
    private const string Rounds = "rounds the digits it cannot hold";

    /// <summary>
    /// The builtin names of two scalars, or of the grammars of their text (<c>int32</c>, <c>int32-string</c>, <c>float64-named</c>),
    /// written the same way: as the same kind of JSON token, or both as text. <paramref name="server"/>: the reader is the server,
    /// which reads a date and time as .NET does; a client keeps what the text says. The second value says how a value is altered.
    /// </summary>
    public static (Fit Fit, string How) Of(string written, string read, bool server)
    {
        // any text is a string, and any value a JSON value
        if (written == read || read is "string" or "json-value")
        {
            return (Fit.Read, "");
        }

        if (Builtins.TryGetIntegerRange(written, out var least, out var greatest))
        {
            return read switch
            {
                "decimal" => (Fit.Read, ""),
                // the integers a binary floating-point number holds one by one
                "float64" => Within(least, greatest, BigInteger.One << 53) ? (Fit.Read, "") : (Fit.Altered, Rounds),
                "float32" => Within(least, greatest, BigInteger.One << 24) ? (Fit.Read, "") : (Fit.Altered, Rounds),
                _ when Builtins.TryGetIntegerRange(read, out var from, out var to) && from <= least && greatest <= to => (Fit.Read, ""),
                _ => (Fit.Refused, ""),
            };
        }

        return (written, read) switch
        {
            // the text of a float32 is the shortest one that names it, and names the nearest float64 as well
            ("float32", "float64") => (Fit.Read, ""),
            ("decimal", "float64" or "float32") => (Fit.Altered, Rounds),
            // System.Text.Json reads the named literals wherever it reads numbers from strings
            ("float64-named", "float64-string") or ("float32-named", "float32-string") when server => (Fit.Read, ""),
            ("datetime-utc" or "datetime-unspecified" or "datetime-local-wire" or "date-only", "datetime") => (Fit.Read, ""),
            ("datetime-utc" or "datetime-local-wire", "datetime-offset") => (Fit.Read, ""),
            ("datetime-offset", "datetime") => server ? (Fit.Altered, "keeps the instant and not the offset") : (Fit.Read, ""),
            ("datetime" or "datetime-unspecified", "datetime-offset") when server => (Fit.Altered, "assumes an offset where the text has none"),
            ("time-only", "duration") => (Fit.Read, ""),
            _ when Number(written) is { } from && Number(read) is { } to => Of(from, to, server),
            _ => (Fit.Refused, ""),
        };
    }

    private static bool Within(BigInteger least, BigInteger greatest, BigInteger bound) => -bound <= least && greatest <= bound;

    /// <summary>The number a grammar writes in a JSON string: <c>int32</c> for <c>int32-string</c>; null for any other name.</summary>
    public static string? Number(string grammar)
        => grammar.EndsWith("-string", StringComparison.Ordinal) && Builtins.IsNumberTokenScalar(grammar[..^"-string".Length]) ? grammar[..^"-string".Length] : null;
}
