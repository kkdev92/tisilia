using System.Text.Json.Nodes;
using Tisilia.Generator.Canonical;

namespace Tisilia.Generator.Diff;

/// <summary>
/// The members of a contract record that no comparison rule reads, compared as they are written. A member the contract gains
/// later is one of them until a rule reads it, so a change to it is reported instead of passed over.
/// </summary>
internal static class Remainder
{
    /// <summary>A copy of <paramref name="record"/> without the named members: the ones a rule reads, or a walk follows.</summary>
    public static JsonObject Without(JsonObject record, params ReadOnlySpan<string> members)
    {
        var copy = (JsonObject)record.DeepClone();
        foreach (var member in members)
        {
            copy.Remove(member);
        }

        return copy;
    }

    /// <summary>True when the two say the same in canonical JSON; most are equal as they are, which is seen without writing them out.</summary>
    public static bool Same(JsonNode? a, JsonNode? b) => JsonNode.DeepEquals(a, b) || Jcs.SerializeToString(a) == Jcs.SerializeToString(b);

    /// <summary>One line for each member that differs between the two records: where in it, and from what to what.</summary>
    public static IEnumerable<string> Differences(JsonObject a, JsonObject b)
    {
        foreach (var name in Names(a, b))
        {
            if (!Same(a[name], b[name]))
            {
                yield return Describe(name, a[name], b[name]);
            }
        }
    }

    /// <summary>The values that differ under <paramref name="path"/>, the first three of them, each as <c>path old → new</c>.</summary>
    public static string Describe(string path, JsonNode? a, JsonNode? b)
    {
        var leaves = new List<string>();
        Leaves(path, a, b, leaves);
        return leaves.Count <= 3 ? string.Join("; ", leaves) : string.Join("; ", leaves.Take(3)) + $"; and {leaves.Count - 3} more";
    }

    private static IEnumerable<string> Names(JsonObject a, JsonObject b)
        => a.Select(p => p.Key).Concat(b.Select(p => p.Key)).Distinct(StringComparer.Ordinal);

    private static void Leaves(string path, JsonNode? a, JsonNode? b, List<string> into)
    {
        if (a is JsonObject oa && b is JsonObject ob)
        {
            foreach (var name in Names(oa, ob))
            {
                if (!Same(oa[name], ob[name]))
                {
                    Leaves(path + "." + name, oa[name], ob[name], into);
                }
            }

            return;
        }

        // lists of one length are compared place by place; a list that grew or shrank is shown whole
        if (a is JsonArray aa && b is JsonArray ab && aa.Count == ab.Count)
        {
            for (var i = 0; i < aa.Count; i++)
            {
                if (!Same(aa[i], ab[i]))
                {
                    Leaves($"{path}[{i}]", aa[i], ab[i], into);
                }
            }

            return;
        }

        into.Add($"{path} {Text(a)} → {Text(b)}");
    }

    /// <summary>A value as it is written, cut short when it is long; <c>(none)</c> for a member that is not there.</summary>
    public static string Text(JsonNode? node)
    {
        if (node is null)
        {
            return "(none)";
        }

        var text = Jcs.SerializeToString(node);
        if (text.Length <= 60)
        {
            return text;
        }

        // a text that is cut keeps the quote that closes it
        return text[0] == '"' ? text[..58] + "…\"" : text[..59] + "…";
    }
}
