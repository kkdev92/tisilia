using System.Text.Json.Nodes;
using Tisilia.Contract;

namespace Tisilia.Generator.Diff;

// The records an operation names by their ids, which are compared whole, and what no operation uses.
internal sealed partial class ContractComparison
{
    /// <summary>Registries whose records are compared whole, by id: an operation refers to them by id, and what a change means is for a reader to say.</summary>
    private static readonly (string Registry, string Kind, string Noun)[] WholeRegistries =
    [
        ("profiles", "profile-changed", "serializer profile"),
        ("bindings", "binding-changed", "binding"),
        ("modules", "module-changed", "module"),
        ("equivalences", "equivalence-changed", "equivalence"),
        ("projections", "projection-changed", "projection"),
        ("comparers", "comparer-changed", "comparer"),
        ("binders", "binder-changed", "parameter binder"),
        ("resultAdapters", "result-adapter-changed", "result adapter"),
    ];

    private void CompareRegistries()
    {
        foreach (var (registry, kind, noun) in WholeRegistries)
        {
            foreach (var id in old.Ids(registry))
            {
                var a = old.Record(registry, id);
                var b = @new.Record(registry, id);
                if (b.Count == 0 || Remainder.Same(a, b))
                {
                    continue;
                }

                if (registry == "profiles")
                {
                    CompareProfiles(id, a, b);
                    continue;
                }

                var what = string.Join("; ", Remainder.Differences(a, b));
                var message = kind switch
                {
                    "binding-changed" => "converter/normalization/comparer binding changed; meaning may differ even if the TypeScript type is unchanged: " + what,
                    // the contract guard compares the semantic hash, which covers a module's version and leaves its files out
                    "module-changed" when !ModuleFiles(a).SequenceEqual(ModuleFiles(b)) => "module files changed; evidence must be re-evaluated"
                        + (Remainder.Same(a["version"], b["version"]) ? ", and the module needs another version if it reads or writes a value differently, as the semantic hash covers its version and not its files: " : ": ") + what,
                    _ => $"{noun} changed: {what}",
                };
                Add(DiffSeverity.Review, kind, id, "", message);
            }
        }

        // told apart the way evidence does: by target and digest, wherever the file lies
        static IEnumerable<string> ModuleFiles(JsonObject module)
            => (module["artifacts"] as JsonArray ?? []).Select(file => $"{file?["target"]} {file?["digest"]}").Order(StringComparer.Ordinal);
    }

    // The members of a serializer scope that repeat what the contract says of the type or of the member itself.
    private static readonly string[] ScopeOfType =
        ["id", "kind", "clrPath", "readCodecId", "writeCodecId", "readRequired", "getterNullable", "setterNullable", "effectiveIgnoreCondition", "presenceWrapper"];

    /// <summary>
    /// A serializer profile. It has a scope for each type it converts and for each member of one, so a change to a type is one to
    /// the profile as well. A scope of a type or a member that one contract alone has came or went with it. What a scope repeats of
    /// its type is compared where an operation carries the type, and is said here in one line. The options of the serializer and
    /// what the application does in the accessors of a type are for a reader.
    /// </summary>
    private void CompareProfiles(string id, JsonObject a, JsonObject b)
    {
        var review = Remainder.Differences(Remainder.Without(a, "scopes", "behaviors", "fingerprint"), Remainder.Without(b, "scopes", "behaviors", "fingerprint")).ToList();
        var repeated = new List<string>();
        var (scopesA, scopesB) = (Scopes(a), Scopes(b));
        var (typesA, typesB) = (TypesByPath(old), TypesByPath(@new));
        // the behaviors of the scopes that are settled below
        var behaviors = new HashSet<string>(StringComparer.Ordinal);
        var settled = false;
        foreach (var key in scopesA.Keys.Union(scopesB.Keys).OrderBy(k => k.Path, StringComparer.Ordinal))
        {
            if (!scopesA.TryGetValue(key, out var x) || !scopesB.TryGetValue(key, out var y))
            {
                var scope = x ?? scopesB[key];
                behaviors.UnionWith(Behaviors(scope));
                if (typesA.Contains(key.Path) != typesB.Contains(key.Path))
                {
                    settled = true;
                }
                else if (Behaviors(scope).Any())
                {
                    review.Add($"the scope of {key.Path} was {(x is null ? "added" : "removed")}");
                }
                else
                {
                    repeated.Add(key.Path);
                }
            }
            else if (!Remainder.Same(x, y))
            {
                var changes = Remainder.Differences(Remainder.Without(x, ScopeOfType), Remainder.Without(y, ScopeOfType)).Select(c => $"{key.Path}: {c}").ToList();
                if (changes.Count > 0)
                {
                    behaviors.UnionWith(Behaviors(x).Union(Behaviors(y)));
                    review.AddRange(changes);
                }
                else if (Carried(old, typesA[key.Path]) && Carried(@new, typesB[key.Path]))
                {
                    repeated.Add(key.Path);
                }
                else
                {
                    review.AddRange(Remainder.Differences(x, y).Select(c => $"{key.Path}: {c}"));
                }
            }
        }

        var (behaviorsA, behaviorsB) = (Records(a, "behaviors"), Records(b, "behaviors"));
        foreach (var behavior in behaviorsA.Keys.Union(behaviorsB.Keys).Order(StringComparer.Ordinal))
        {
            var (x, y) = (behaviorsA.GetValueOrDefault(behavior), behaviorsB.GetValueOrDefault(behavior));
            if (x is not null && y is not null)
            {
                review.AddRange(Remainder.Differences(x, y).Select(c => $"behavior {behavior}: {c}"));
            }
            else if (!behaviors.Contains(behavior))
            {
                review.Add($"behavior {behavior} was {(x is null ? "added" : "removed")}");
            }
        }

        if (review.Count == 0 && repeated.Count == 0 && !settled)
        {
            // the order of its lists, or the fingerprint of what is the same otherwise
            review.AddRange(Remainder.Differences(a, b));
        }

        if (review.Count > 0)
        {
            Add(DiffSeverity.Review, "profile-changed", id, "", "serializer profile changed; wire/HTTP cases may differ: " + Listed(review, "; "));
        }

        if (repeated.Count > 0)
        {
            Add(DiffSeverity.Compatible, "profile-changed", id, "", $"serializer profile changed with the types it converts, which are compared where an operation carries them: {Listed(repeated)}");
        }

        static Dictionary<(string Kind, string Path), JsonObject> Scopes(JsonObject profile)
            => (profile["scopes"] as JsonArray ?? []).OfType<JsonObject>().GroupBy(s => (Text(s["kind"]), Text(s["clrPath"]))).ToDictionary(g => g.Key, g => g.First());

        static Dictionary<string, JsonObject> Records(JsonObject profile, string list)
            => (profile[list] as JsonArray ?? []).OfType<JsonObject>().GroupBy(r => Text(r["id"]), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        static IEnumerable<string> Behaviors(JsonObject scope) => (scope["behaviorIds"] as JsonArray ?? []).Select(Text);

        static bool Carried(ContractSide side, IEnumerable<string> types) => types.Any(type => side.Used.Contains(("types", type, "")));
    }

    /// <summary>The types a scope names by its path: a type by its name in C#, a member by that and its name in JSON.</summary>
    private static ILookup<string, string> TypesByPath(ContractSide side)
        => side.Index.Types.Values
            .SelectMany(type => type.Shape is ObjectShape shape ? shape.Properties.Select(p => (Path: $"{type.ClrIdentity}.{p.Name}", type.Id)).Prepend((Path: type.ClrIdentity, type.Id)) : [(Path: type.ClrIdentity, type.Id)])
            .ToLookup(t => t.Path, t => t.Id, StringComparer.Ordinal);

    /// <summary>The first five of a list, and how many there are besides.</summary>
    private static string Listed(List<string> items, string separator = ", ")
        => items.Count <= 5 ? string.Join(separator, items) : string.Join(separator, items.Take(5)) + $" and {items.Count - 5} more";

    /// <summary>
    /// What the comparison of the operations does not reach. No operation reads or writes anything through it, so nothing a client
    /// sends or receives depends on it; it is still part of the contract and of its hash, and what was added, removed or changed
    /// there is said.
    /// </summary>
    private void CompareUnused()
    {
        var unreferencedOld = old.Unreferenced();
        var unreferencedNew = @new.Unreferenced();
        var whole = WholeRegistries.Select(r => r.Registry).ToHashSet(StringComparer.Ordinal);
        var unused = new List<string>();
        var profiles = new List<string>();
        var matching = new List<string>();
        foreach (var key in old.Keys.Union(@new.Keys).Where(k => k.Registry != "operations").OrderBy(k => k.Registry, StringComparer.Ordinal).ThenBy(k => k.Id, StringComparer.Ordinal))
        {
            if (!old.Has(key) || !@new.Has(key))
            {
                // a record one contract has comes or goes with what refers to it, and is said there: unless nothing does
                if ((old.Has(key) ? unreferencedOld : unreferencedNew).ContainsKey(key))
                {
                    if (key.Registry == "bindings" && key.Id.EndsWith(NameMatching, StringComparison.Ordinal))
                    {
                        // a serializer profile has it without naming it: it comes and goes with the profile
                        if (old.Has(("profiles", key.Id[..^NameMatching.Length])) && @new.Has(("profiles", key.Id[..^NameMatching.Length])))
                        {
                            matching.Add(key.Id);
                        }
                    }
                    else if (!CameWithItsType(key))
                    {
                        unused.Add($"{key.Registry} '{key.Id}'");
                    }
                }

                continue;
            }

            // the records of these registries that both contracts have were compared whole
            if (whole.Contains(key.Registry))
            {
                continue;
            }

            var (a, b) = (old.Record(key.Registry, key.Id), @new.Record(key.Registry, key.Id));
            if (key.Registry == "codecs" && !Remainder.Same(a["profileIds"], b["profileIds"]))
            {
                profiles.Add(key.Id);
            }

            // of a record both have: the parts no operation reads or writes through in one contract or in the other
            foreach (var (part, before, after) in Parts(key.Registry, a, b))
            {
                var used = old.Used.Contains((key.Registry, key.Id, part)) && @new.Used.Contains((key.Registry, key.Id, part));
                if (!used && !Remainder.Same(before, after))
                {
                    unused.Add(part.Length == 0 ? $"{key.Registry} '{key.Id}'" : $"{key.Registry} '{key.Id}' ({part})");
                }
            }
        }

        if (unused.Count > 0)
        {
            Add(DiffSeverity.Compatible, "contract-changed", old.Index.Document.ApiId, "", $"records, or parts of them, that no operation uses were added, removed or changed: {Listed(unused)}");
        }

        if (matching.Count > 0)
        {
            Add(DiffSeverity.Review, "contract-changed", old.Index.Document.ApiId, "", $"how a serializer profile matches the names of properties was added or removed: {Listed(matching)}");
        }

        if (profiles.Count > 0)
        {
            // the profile a body is read or written with is named by the operation, and compared there
            Add(DiffSeverity.Compatible, "contract-changed", old.Index.Document.ApiId, "", $"codecs are used with other serializer profiles than before, which changes nothing where they were used: {Listed(profiles)}");
        }
    }

    private const string NameMatching = ".name-matching";

    /// <summary>What is equal of the values of a type is written for both directions, whichever the type is used in: it comes and goes with the type.</summary>
    private bool CameWithItsType((string Registry, string Id) key)
    {
        if (key.Registry != "equivalences")
        {
            return false;
        }

        var type = ("types", Text((old.Has(key) ? old : @new).Record(key.Registry, key.Id)["domainTypeId"]));
        return old.Has(key) ? !@new.Has(type) : !old.Has(type);
    }

    /// <summary>
    /// The parts a record is used by: a type and a wire are used whole; a codec by the members all its uses share and, one by
    /// one, by its capabilities (a request, a response, a key), each of which only some uses read.
    /// </summary>
    private static IEnumerable<(string Part, JsonNode? Before, JsonNode? After)> Parts(string registry, JsonObject a, JsonObject b)
    {
        if (registry != "codecs")
        {
            yield return ("", a, b);
            yield break;
        }

        yield return ("", Remainder.Without(a, "capabilities", "profileIds"), Remainder.Without(b, "capabilities", "profileIds"));
        var capabilitiesA = a["capabilities"] as JsonObject ?? [];
        var capabilitiesB = b["capabilities"] as JsonObject ?? [];
        foreach (var name in capabilitiesA.Select(p => p.Key).Union(capabilitiesB.Select(p => p.Key), StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            yield return (name, capabilitiesA[name], capabilitiesB[name]);
        }
    }
}
