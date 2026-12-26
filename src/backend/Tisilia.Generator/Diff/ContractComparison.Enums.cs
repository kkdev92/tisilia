using Tisilia.Contract;
using Tisilia.Generator.Validation;

namespace Tisilia.Generator.Diff;

internal sealed partial class ContractComparison
{
    /// <summary>What stands for a member where a value of an enum is written. A value without a member is an integer in each of them.</summary>
    [Flags]
    private enum EnumText
    {
        /// <summary>Its value: the JSON of an enum without a string converter.</summary>
        Number = 1,

        /// <summary>The name the serializer writes: the JSON of an enum with one, and the keys of a dictionary.</summary>
        JsonName = 2,

        /// <summary>The name of the member in C#: a URL, a header and a form field.</summary>
        ClrName = 4,

        /// <summary>One of them, and the contract does not say which: inside a form a converter writes, and in XML.</summary>
        Unknown = Number | JsonName | ClrName,
    }

    /// <summary>What stands for a member in the values the writing side of the walk writes.</summary>
    private EnumText EnumTextOf(Walk walk, bool key, (string Old, string New)? wires)
    {
        if (walk.Carrier == Carrier.Text)
        {
            return EnumText.ClrName;
        }

        // the keys of a dictionary are names, with and without a string converter
        if (key)
        {
            return EnumText.JsonName;
        }

        if (wires is not { } w)
        {
            return EnumText.Unknown;
        }

        var written = walk.Reads ? old.Index.Wires[old.Unwrapped(w.Old)].Shape : @new.Index.Wires[@new.Unwrapped(w.New)].Shape;
        return written switch
        {
            NumberWire => EnumText.Number,
            StringWire => EnumText.JsonName,
            // the names, and a number for a value without one
            TokenUnionWire union when union.Branches.Any(b => b.Token == JsonToken.String) => EnumText.JsonName,
            TokenUnionWire => EnumText.Number,
            _ => EnumText.Unknown,
        };
    }

    /// <summary>
    /// What two versions of an enum mean for the values written as <paramref name="written"/>: a member is the same one where what
    /// stands for it is the same. <paramref name="definedOnly"/>: the reading server refuses a value without a member.
    /// </summary>
    private static void CompareEnums(Walk walk, string type, EnumShape a, EnumShape b, EnumText written, bool definedOnly)
    {
        var reader = walk.Reads ? b : a;
        CompareUnderlyingTypes(walk, type, a, b, written);
        if (a.Flags != b.Flags)
        {
            var cause = $"{type}: {(b.Flags ? "now" : "no longer")} a flags enum";
            if (written == EnumText.Unknown || (definedOnly && !b.Flags) || (!walk.Reads && !a.AllowUndefinedInteger))
            {
                walk.Breaking(cause);
            }
            else if (walk.Reads && !b.Flags)
            {
                walk.Review($"{cause}; the server reads a combination of members as a value without a member");
            }
            else
            {
                walk.Compatible($"{cause}; {(walk.Reads ? "the server" : OldClient)} reads a combination of members with and without it");
            }
        }

        if (a.AllowUndefinedInteger != b.AllowUndefinedInteger)
        {
            var cause = $"{type}: integers without a member are {(b.AllowUndefinedInteger ? "now" : "no longer")} values";
            if (reader.AllowUndefinedInteger)
            {
                walk.Compatible(cause);
            }
            else if ((written & EnumText.Number) != 0)
            {
                walk.Breaking(cause);
            }
            else
            {
                walk.Review($"{cause}; {(walk.Reads ? "the server" : OldClient)} refuses one, and whether one is ever written is not in the contract");
            }
        }

        // the names or the integers are what a client holds, and what its own contract says of the wire is compared with the wire
        if ((a.NameDomain == true) != (b.NameDomain == true))
        {
            walk.Compatible($"{type}: its values are now {(b.NameDomain == true ? "the names" : "the integers")}; {NewCodeOnly}");
        }

        var renamed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in a.Members)
        {
            if (b.Members.FirstOrDefault(x => x.Name == m.Name) is { } n)
            {
                CompareMembers(walk, type, m, n, written, reader);
            }
            else if (b.Members.FirstOrDefault(x => x.Value == m.Value && !renamed.Contains(x.Name) && !a.Members.Any(o => o.Name == x.Name)) is { } other)
            {
                renamed.Add(other.Name);
                Renamed(m, other);
            }
            else if (!walk.Reads)
            {
                walk.Compatible($"{type}: member '{m.Name}' removed; the server no longer writes it");
            }
            else if (written == EnumText.Number && b.AllowUndefinedInteger)
            {
                walk.Review($"{type}: member '{m.Name}' removed; the server still reads its value {m.Value}, {(b.Members.FirstOrDefault(x => x.Value == m.Value) is { } alias ? $"which is '{alias.Name}'" : "as one without a member")}");
            }
            else
            {
                walk.Breaking($"{type}: member '{m.Name}' removed");
            }
        }

        foreach (var n in b.Members.Where(n => !renamed.Contains(n.Name) && !a.Members.Any(m => m.Name == n.Name)))
        {
            var cause = $"{type}: member '{n.Name}' added";
            // a client that takes any integer of the underlying type already holds the new member's value
            if (walk.Reads || (written == EnumText.Number && reader.AllowUndefinedInteger))
            {
                walk.Compatible(cause);
            }
            else
            {
                walk.Breaking(written == EnumText.JsonName ? $"{cause}, and {OldClient} does not know its name" : cause);
            }
        }

        void Renamed(EnumMember before, EnumMember after)
        {
            var cause = $"{type}: member '{before.Name}' is now named '{after.Name}'";
            if (written == EnumText.Number)
            {
                // nothing on the wire changes; that the number still means the same is not in the contract
                walk.Review($"{cause}; its value {before.Value} is written as before, if it still means the same");
            }
            else if (written == EnumText.JsonName)
            {
                var (fit, how) = NameFit(walk, before, after, reader);
                walk.Findings.Add(new Finding(fit, $"{cause}{(how.Length == 0 ? "" : "; " + how)}"));
            }
            else
            {
                walk.Breaking(cause);
            }
        }
    }

    private static string JsonName(EnumMember member) => member.SerializedName ?? member.Name;

    /// <summary>
    /// Whether the reading side takes the name the other side writes for the member. A client that holds the values of an enum looks
    /// a name up as written and then ignoring case, and one that holds the names as written alone. System.Text.Json (v11.0.0,
    /// <c>EnumConverter</c>) reads the name of a member in C# ignoring case, also beside the one a naming policy gives it, and a
    /// name <c>[JsonStringEnumMemberName]</c> gives as written, instead of the one in C#.
    /// </summary>
    private static (DiffSeverity Fit, string How) NameFit(Walk walk, EnumMember before, EnumMember after, EnumShape reader)
    {
        var (written, read) = walk.Reads ? (before, after) : (after, before);
        if (JsonName(written) == JsonName(read))
        {
            return (DiffSeverity.Compatible, $"it is still {walk.Verb} as '{JsonName(written)}'");
        }

        var alone = reader.Members.Count(x => Same(JsonName(x), JsonName(written))) <= 1;
        if (alone && !walk.Reads && reader.NameDomain != true && Same(JsonName(read), JsonName(written)))
        {
            return (DiffSeverity.Compatible, $"{OldClient} reads a name ignoring case");
        }

        if (alone && walk.Reads && Same(read.Name, JsonName(written)))
        {
            return read.SerializedName is null
                ? (DiffSeverity.Compatible, "the server reads a name ignoring case")
                : (DiffSeverity.Breaking, $"the server still reads '{JsonName(written)}' if a naming policy gives the new name and not if an attribute does, and which of them does is not in the contract");
        }

        return (DiffSeverity.Breaking, "");

        static bool Same(string x, string y) => string.Equals(x, y, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A member both versions have, by its name in C#: its value matters where numbers are written, and its other name where names are.</summary>
    private static void CompareMembers(Walk walk, string type, EnumMember m, EnumMember n, EnumText written, EnumShape reader)
    {
        if (n.Value != m.Value)
        {
            var cause = $"{type}: member '{m.Name}' value {m.Value} → {n.Value}";
            if ((written & EnumText.Number) != 0)
            {
                walk.Breaking(cause);
            }
            else
            {
                walk.Compatible($"{cause}; it is {walk.Verb} by its name");
            }
        }

        if (JsonName(n) != JsonName(m))
        {
            var cause = $"{type}: member '{m.Name}' is written as '{JsonName(n)}', was '{JsonName(m)}'";
            if (written == EnumText.JsonName)
            {
                var (fit, how) = NameFit(walk, m, n, reader);
                walk.Findings.Add(new Finding(fit, $"{cause}{(how.Length == 0 ? "" : "; " + how)}"));
            }
            else if ((written & EnumText.JsonName) != 0)
            {
                walk.Breaking(cause);
            }
            else
            {
                walk.Compatible($"{cause}; it is {walk.Verb} as its {(written == EnumText.Number ? "value" : "name in C#")} here");
            }
        }
        else if (n.SerializedName != m.SerializedName)
        {
            // the name of the member itself, written out or not
            walk.Compatible($"{type}: member '{m.Name}' is still written as '{JsonName(n)}'");
        }
    }

    private static void CompareUnderlyingTypes(Walk walk, string type, EnumShape a, EnumShape b, EnumText written)
    {
        if (a.UnderlyingPrimitiveId == b.UnderlyingPrimitiveId)
        {
            return;
        }

        var cause = $"{type}: underlying type {a.UnderlyingPrimitiveId} → {b.UnderlyingPrimitiveId}";
        var (writer, reader) = walk.Reads ? (a, b) : (b, a);
        // without other values than its members, whose values are compared one by one
        if (!writer.AllowUndefinedInteger || Fits(writer, reader))
        {
            walk.Compatible($"{cause}; {EveryValue(walk)}");
        }
        else if ((written & EnumText.Number) != 0)
        {
            walk.Breaking(cause);
        }
        else
        {
            walk.Review($"{cause}; only a value without a member can be out of range, and whether one is ever written is not in the contract");
        }

        static bool Fits(EnumShape writer, EnumShape reader)
            => Name(writer.UnderlyingPrimitiveId) is { } from && Name(reader.UnderlyingPrimitiveId) is { } to && ScalarFit.Of(from, to, server: true).Fit == Fit.Read;
    }

    /// <summary>The name of a builtin scalar or grammar (<c>int32</c> of <c>tisilia.int32@0.1</c>); null for an id that is not a builtin one.</summary>
    private static string? Name(string id) => Builtins.TryGet(id, out var entry) ? entry.Name : null;
}
