using System.Text.Json.Nodes;
using Tisilia.Contract;
using Tisilia.Generator.Validation;

namespace Tisilia.Generator.Diff;

internal sealed partial class ContractComparison
{
    // The members of each kind of wire that a rule below reads or that the walk follows. A kind that is not here has no rule, and
    // is compared as written.
    private static readonly Dictionary<string, string[]> WireRead = new(StringComparer.Ordinal)
    {
        ["literal"] = ["kind", "value"],
        ["null"] = ["kind"],
        ["boolean"] = ["kind"],
        ["string"] = ["kind", "grammarId"],
        ["number"] = ["kind", "grammarId"],
        ["lossless-json"] = ["kind", "grammarId"],
        ["array"] = ["kind", "element", "referenceMetadata"],
        ["object"] = ["kind", "properties", "additional", "referenceMetadata"],
        ["token-union"] = ["kind", "branches"],
        ["tagged-union"] = ["kind", "discriminator", "variants", "referenceMetadata"],
    };

    /// <summary>
    /// Two wires compared by what they are, not by their ids: the JSON a value is read or written as, at a place and, below a place
    /// no type owns, along a path from it. <paramref name="nullSaid"/>: the type said the value may now, or may no longer, be null.
    /// <paramref name="of"/>: the two versions of the enum the forms are of, whose integers the rules about an enum compare.
    /// </summary>
    private void Form(Walk walk, string oldId, string newId, string place, string path, bool nullSaid, (EnumShape Old, EnumShape New)? of = null)
    {
        var at = path.Length == 0 ? place : At(place, path);
        // the forms below a place no type owns are counted: forms that share their parts in many ways are not followed without end
        if (!walk.Forms.Add((oldId, newId, at)) || (path.Length > 0 && !walk.Spend(place)) || !walk.Open.Add((oldId, newId)))
        {
            return;
        }

        try
        {
            if (old.Index.Wires.TryGetValue(oldId, out var a) && @new.Index.Wires.TryGetValue(newId, out var b))
            {
                CompareForms(walk, (oldId, a.Shape), (newId, b.Shape), place, path, at, nullSaid, of);
            }
        }
        finally
        {
            walk.Open.Remove((oldId, newId));
        }
    }

    private void CompareForms(Walk walk, (string Id, WireShape Shape) a, (string Id, WireShape Shape) b, string place, string path, string at, bool nullSaid, (EnumShape Old, EnumShape New)? of)
    {
        // one of several forms by the first JSON token: a form on its own is the one for its token
        if ((a.Shape is TokenUnionWire || b.Shape is TokenUnionWire) && Branches(a) is { } before && Branches(b) is { } after)
        {
            TokenForms(walk, before, after, place, path, at, nullSaid, of);
            if (a.Shape is TokenUnionWire && b.Shape is TokenUnionWire)
            {
                Leftovers(walk, a.Id, b.Id, at);
            }

            return;
        }

        var changed = At(at, $"{walk.Verb} as {Describe(b.Shape)}, was {Describe(a.Shape)}");
        if (a.Shape.Kind != b.Shape.Kind)
        {
            // whoever reads any JSON value reads the other form as well
            walk.Add((walk.Reads ? b.Shape : a.Shape) is LosslessJsonWire ? Fit.Read : Fit.Refused, changed, "");
            return;
        }

        switch (a.Shape, b.Shape)
        {
            case (StringWire sa, StringWire sb) when sa.GrammarId != sb.GrammarId:
                Grammars(sa.GrammarId, sb.GrammarId);
                break;
            case (NumberWire na, NumberWire nb) when na.GrammarId != nb.GrammarId:
                if (of is { } e && Integer(na, e.Old) is { } before1 && Integer(nb, e.New) is { } after1 && before1 == Name(e.Old.UnderlyingPrimitiveId) && after1 == Name(e.New.UnderlyingPrimitiveId))
                {
                    // the integers of the enum on both sides: another type of them is said with the enum
                    if (before1 == after1)
                    {
                        walk.Compatible($"{changed}; both are the integers of the enum");
                    }
                }
                else
                {
                    Grammars(na.GrammarId, nb.GrammarId);
                }

                break;
            case (LiteralWire, LiteralWire):
            case (LosslessJsonWire, LosslessJsonWire):
                if (Describe(a.Shape) != Describe(b.Shape))
                {
                    walk.Breaking(changed);
                }

                break;
            case (ArrayWire aa, ArrayWire ab):
                References(walk, at, aa.ReferenceMetadata, ab.ReferenceMetadata);
                Form(walk, aa.Element.WireId, ab.Element.WireId, place, Step(path, "element"), nullSaid: false);
                break;
            case (ObjectWire oa, ObjectWire ob):
                ObjectForm(walk, place, path, oa, ob, said: null, followed: null, additionalFollowed: false);
                break;
            case (TaggedUnionWire ua, TaggedUnionWire ub):
                UnionForm(walk, place, path, ua, ub, said: null, followed: null);
                break;
        }

        Leftovers(walk, a.Id, b.Id, at);

        void Grammars(string before, string after)
        {
            var (from, to) = walk.Reads ? (Name(before), Name(after)) : (Name(after), Name(before));
            var (fit, how) = from is null || to is null ? (Fit.Refused, "") : ScalarFit.Of(from, to, walk.Reads);
            if (fit == Fit.Refused && walk.Reads && from is not null && ScalarFit.Number(from) is not null)
            {
                walk.Review($"{changed}; {NumbersAreNumbers}");
            }
            else
            {
                walk.Add(fit, changed, how);
            }
        }

        static string? Integer(NumberWire wire, EnumShape shape) => Name(wire.GrammarId) is { } name && name != "enum-number" ? name : Name(shape.UnderlyingPrimitiveId);
    }

    /// <summary>The forms of one value by its first JSON token, each compared with the one for that token on the other side.</summary>
    private void TokenForms(Walk walk, List<(JsonToken Token, string WireId)> before, List<(JsonToken Token, string WireId)> after, string place, string path, string at, bool nullSaid, (EnumShape Old, EnumShape New)? of)
    {
        var gone = before.Where(o => after.All(n => n.Token != o.Token) && !(nullSaid && o.Token == JsonToken.Null)).ToList();
        var came = after.Where(n => before.All(o => o.Token != n.Token) && !(nullSaid && n.Token == JsonToken.Null)).ToList();
        // a request loses a form the server read; a response gains a form the server writes: either is unknown to the other side
        Tokens(gone, "no longer", walk.Reads ? before : null);
        Tokens(came, "now also", walk.Reads ? null : after);
        foreach (var branch in before)
        {
            foreach (var match in after.Where(n => n.Token == branch.Token))
            {
                var findings = walk.Findings.Count;
                Form(walk, branch.WireId, match.WireId, place, path, nullSaid: false, of);
                if (gone.Count + came.Count > 0 && branch.Token == JsonToken.Number && of is not null)
                {
                    // that the forms of the enum changed is said: the integer is compared by the rules about the enum
                    walk.Findings.RemoveRange(findings, walk.Findings.Count - findings);
                }
            }
        }

        void Tokens(List<(JsonToken Token, string WireId)> forms, string what, List<(JsonToken Token, string WireId)>? written)
        {
            var index = walk.Reads ? old.Index : @new.Index;
            var seldom = written is null ? [] : forms.Select(f => (f.Token, Why: Seldom(index, written, f, walk.Reads, of is not null))).Where(f => f.Why is not null).ToList();
            var others = forms.Where(f => !seldom.Any(s => s.Token == f.Token)).ToList();
            if (others.Count > 0)
            {
                walk.Add(breaking: written is not null, At(at, $"{what} {walk.Verb} as {string.Join(", ", others.Select(f => Lower(f.Token)))}"));
            }

            foreach (var (token, why) in seldom)
            {
                walk.Review(At(at, $"{what} {walk.Verb} as {Lower(token)}, {why}"));
            }
        }
    }

    private const string NumbersAreNumbers = "a client generated from the old contract writes a number as a number";

    /// <summary>
    /// Why one of the forms a value is written in is not one a reader has to count on: an enum written by name is a number only for
    /// a value without a member, and a client writes a number as a number, also where the server reads one from a string. Null for
    /// any other form.
    /// </summary>
    private static string? Seldom(ContractIndex index, List<(JsonToken Token, string WireId)> written, (JsonToken Token, string WireId) form, bool request, bool isEnum)
        => index.Wires[form.WireId].Shape switch
        {
            NumberWire when isEnum && written.Any(f => f.Token == JsonToken.String) => "which stands for a value without a member",
            StringWire s when request && Name(s.GrammarId) is { } name && ScalarFit.Number(name) is not null && written.Any(f => f.Token == JsonToken.Number) => "and " + NumbersAreNumbers,
            _ => null,
        };

    /// <summary>The forms a wire takes by first JSON token; null for one that has no single first token (any JSON value).</summary>
    private static List<(JsonToken Token, string WireId)>? Branches((string Id, WireShape Shape) wire)
        => wire.Shape is TokenUnionWire union ? [.. union.Branches.Select(b => (b.Token, b.Wire.WireId))]
            : RootToken(wire.Shape) is { } token ? [(token, wire.Id)]
            : null;

    private static JsonToken? RootToken(WireShape shape) => shape switch
    {
        NullWire => JsonToken.Null,
        BooleanWire => JsonToken.Boolean,
        StringWire => JsonToken.String,
        NumberWire => JsonToken.Number,
        LiteralWire literal => literal.Value.Token,
        ArrayWire => JsonToken.Array,
        ObjectWire or TaggedUnionWire => JsonToken.Object,
        _ => null,
    };

    private static string Step(string path, string step) => path.Length == 0 ? step : path + ": " + step;

    private static string Tag(DiscriminatorTag tag) => tag switch
    {
        StringTag s => s.Value,
        NumberTag n => n.Text,
        _ => "",
    };

    /// <summary>The kind of JSON a wire is, with the grammar of a string or a number: what a reader of the diff tells two forms apart by.</summary>
    private static string Describe(WireShape shape) => shape switch
    {
        StringWire s => $"a string ({s.GrammarId})",
        NumberWire n => $"a number ({n.GrammarId})",
        LosslessJsonWire j => $"any JSON value ({j.GrammarId})",
        LiteralWire l => "the literal " + Literal(l.Value),
        TokenUnionWire t => "one of " + string.Join(", ", t.Branches.Select(b => Lower(b.Token))),
        NullWire => "null",
        BooleanWire => "a boolean",
        ArrayWire => "an array",
        ObjectWire => "an object",
        TaggedUnionWire => "an object with a discriminator",
        _ => shape.Kind,
    };

    private static string Literal(Contract.JsonValue value) => value switch
    {
        JsonStringValue s => "\"" + s.Value + "\"",
        JsonNumberValue n => n.Text,
        JsonBooleanValue b => b.Value ? "true" : "false",
        JsonNullValue => "null",
        _ => Json(value),
    };

    /// <summary>With reference metadata an object is <c>{"$id": …}</c> or <c>{"$ref": …}</c> and an array is an object: another JSON form.</summary>
    private static void References(Walk walk, string at, bool? a, bool? b)
    {
        if ((a == true) != (b == true))
        {
            walk.Breaking(At(at, $"reference metadata ($id, $ref) is {(b == true ? "now" : "no longer")} {walk.Verb}"));
        }
    }

    /// <summary>
    /// The properties of two JSON objects. <paramref name="said"/> is what the type's rule said of its own properties, which is not
    /// said again; <paramref name="followed"/> are the properties whose values the walk follows with their types.
    /// </summary>
    private void ObjectForm(Walk walk, string place, string path, ObjectWire a, ObjectWire b, Dictionary<string, Said>? said, HashSet<string>? followed, bool additionalFollowed)
    {
        var at = path.Length == 0 ? place : At(place, path);
        References(walk, at, a.ReferenceMetadata, b.ReferenceMetadata);
        foreach (var pa in a.Properties)
        {
            var pb = b.Properties.FirstOrDefault(p => p.Name == pa.Name);
            if (pb is null)
            {
                if (Is(said, pa.Name, Said.Removed))
                {
                    continue;
                }

                if (!walk.Reads)
                {
                    walk.Add(breaking: pa.Presence == Presence.Required, At(at, $"{(pa.Presence == Presence.Required ? "" : "optional ")}JSON property '{pa.Name}' removed"));
                }
                else if (b.Additional is RejectAdditional)
                {
                    walk.Breaking(At(at, $"JSON property '{pa.Name}' removed, and the server refuses a property it does not read"));
                }
                else
                {
                    walk.Review(At(at, $"JSON property '{pa.Name}' removed; the server ignores it when a client still sends it"));
                }

                continue;
            }

            if (pa.Presence != pb.Presence)
            {
                var required = pb.Presence == Presence.Required;
                if (!Is(said, pa.Name, required ? Said.NowRequired : Said.NowOptional))
                {
                    walk.Add(breaking: walk.Reads == required, At(at, $"JSON property '{pa.Name}' is now {(required ? "required" : "optional")}"));
                }
            }

            if (followed?.Contains(pa.Name) != true)
            {
                Form(walk, pa.Wire.WireId, pb.Wire.WireId, place, Step(path, $"JSON property '{pa.Name}'"), nullSaid: false);
            }
        }

        foreach (var pb in b.Properties.Where(p => !a.Properties.Any(x => x.Name == p.Name)))
        {
            if (Is(said, pb.Name, Said.Added))
            {
                continue;
            }

            var required = pb.Presence == Presence.Required;
            // a request without a property the server now requires is refused; so is a response with a property an old client refuses to see
            walk.Add(breaking: walk.Reads ? required : a.Additional is RejectAdditional, At(at, $"{(required ? "required" : "optional")} JSON property '{pb.Name}' added"));
        }

        if (!additionalFollowed && a.Additional is CaptureAdditional ca && b.Additional is CaptureAdditional cb)
        {
            Form(walk, ca.Wire.WireId, cb.Wire.WireId, place, Step(path, "additional properties"), nullSaid: false);
        }
    }

    private static bool Is(Dictionary<string, Said>? said, string name, Said what) => said is not null && said.TryGetValue(name, out var it) && it == what;

    /// <summary>The variants of two JSON objects told apart by a discriminator; <paramref name="said"/> and <paramref name="followed"/> as for an object.</summary>
    private void UnionForm(Walk walk, string place, string path, TaggedUnionWire a, TaggedUnionWire b, Dictionary<string, Said>? said, HashSet<string>? followed)
    {
        var at = path.Length == 0 ? place : At(place, path);
        References(walk, at, a.ReferenceMetadata, b.ReferenceMetadata);
        if (a.Discriminator != b.Discriminator)
        {
            walk.Breaking(At(at, $"the discriminator is '{b.Discriminator}', was '{a.Discriminator}'"));
        }

        foreach (var x in a.Variants)
        {
            var tag = Tag(x.Tag);
            if (b.Variants.FirstOrDefault(v => Tag(v.Tag) == tag) is not { } y)
            {
                if (!Is(said, tag, Said.Removed))
                {
                    walk.Add(breaking: walk.Reads, At(at, $"JSON variant '{tag}' removed"));
                }

                continue;
            }

            // "1" and 1 are different discriminator values
            if (x.Tag.GetType() != y.Tag.GetType())
            {
                walk.Breaking(At(at, $"the discriminator value of variant '{tag}' is now a {(y.Tag is StringTag ? "string" : "number")}"));
            }

            if (followed?.Contains(tag) != true)
            {
                Form(walk, x.Wire.WireId, y.Wire.WireId, place, Step(path, $"JSON variant '{tag}'"), nullSaid: false);
            }
        }

        foreach (var y in b.Variants.Where(v => !a.Variants.Any(x => Tag(x.Tag) == Tag(v.Tag))))
        {
            if (!Is(said, Tag(y.Tag), Said.Added))
            {
                walk.Add(breaking: !walk.Reads, At(at, $"JSON variant '{Tag(y.Tag)}' added"));
            }
        }
    }

    /// <summary>What two wires of one kind say apart from what the rules read: the policies of an object, the lengths of a string, a member the contract gained later.</summary>
    private void Leftovers(Walk walk, string oldId, string newId, string at, bool additionalSaid = false)
    {
        foreach (var change in WireLeftovers(oldId, newId))
        {
            // that the type keeps the properties it does not declare, or no longer does, was said
            if (!additionalSaid || !change.StartsWith(AdditionalProperties, StringComparison.Ordinal))
            {
                walk.Review(At(at, "JSON form " + change));
            }
        }
    }

    private const string AdditionalProperties = "additional properties ";

    private List<string> WireLeftovers(string oldId, string newId)
    {
        if (_wireLeftovers.TryGetValue((oldId, newId), out var known))
        {
            return known;
        }

        var ra = old.Record("wires", oldId);
        var rb = @new.Record("wires", newId);
        var sa = ra["shape"] as JsonObject ?? [];
        var sb = rb["shape"] as JsonObject ?? [];
        List<string> changes = [.. Remainder.Differences(Remainder.Without(ra, "id", "direction", "shape"), Remainder.Without(rb, "id", "direction", "shape"))];
        if (!Remainder.Same(sa["kind"], sb["kind"]))
        {
            // two kinds: the rule that compares the forms said so
        }
        else if (WireRead.TryGetValue(Text(sa["kind"]), out var read))
        {
            changes.AddRange(Remainder.Differences(Remainder.Without(sa, read), Remainder.Without(sb, read)));
            changes.AddRange(Remainder.Differences(Remainder.Without(sa["additional"] as JsonObject ?? [], "wire"), Remainder.Without(sb["additional"] as JsonObject ?? [], "wire")).Select(c => AdditionalProperties + c));
            changes.AddRange(ItemDifferences(sa["properties"], sb["properties"], "name", "property", ["name", "wire", "presence"]));
            changes.AddRange(ItemDifferences(sa["branches"], sb["branches"], "token", "branch", ["token", "wire"]));
            changes.AddRange(ItemDifferences(sa["variants"], sb["variants"], "tag", "variant", ["tag", "wire"]));
        }
        else
        {
            changes.AddRange(Remainder.Differences(sa, sb));
        }

        _wireLeftovers[(oldId, newId)] = changes;
        return changes;
    }

    /// <summary>
    /// What differs between two forms compared as they are written, wire by wire and whatever the ids of the wires: the first
    /// three places, each as <c>path old → new</c>; null when the two say the same. For a form the walk does not follow with a
    /// type, where no rule says what a difference means. The forms inside are compared with it, once in a walk.
    /// </summary>
    private string? WrittenDifference(Walk walk, string oldId, string newId)
    {
        var places = new List<string>();
        Wires(oldId, newId, "");
        return places.Count == 0 ? null
            : places.Count <= 3 ? string.Join("; ", places)
            : string.Join("; ", places.Take(3)) + $"; and {places.Count - 3} more";

        void Wires(string a, string b, string path)
        {
            // compared from another place of the walk, or being compared: a form that contains itself
            if (walk.Written.Add((a, b)))
            {
                Nodes(Remainder.Without(old.Record("wires", a), "id"), Remainder.Without(@new.Record("wires", b), "id"), path);
            }
        }

        void Nodes(JsonNode? x, JsonNode? y, string path)
        {
            switch (x, y)
            {
                case (JsonObject ox, JsonObject oy) when Named(ox) is { } inner && Named(oy) is { } other:
                    // a wire named by another: what the two say of it apart from its id, then the wire itself
                    Nodes(Remainder.Without(ox, "wireId"), Remainder.Without(oy, "wireId"), path);
                    Wires(inner, other, path);
                    break;
                case (JsonObject ox, JsonObject oy):
                    foreach (var name in ox.Select(p => p.Key).Union(oy.Select(p => p.Key), StringComparer.Ordinal).Order(StringComparer.Ordinal))
                    {
                        Nodes(ox[name], oy[name], path.Length == 0 ? name : path + "." + name);
                    }

                    break;
                case (JsonArray ax, JsonArray ay) when ax.Count == ay.Count:
                    for (var i = 0; i < ax.Count; i++)
                    {
                        Nodes(ax[i], ay[i], $"{path}[{i}]");
                    }

                    break;
                default:
                    if (!Remainder.Same(x, y))
                    {
                        places.Add($"{path} {Remainder.Text(x)} → {Remainder.Text(y)}");
                    }

                    break;
            }
        }

        static string? Named(JsonObject o) => o["wireId"] is { } id && id.GetValueKind() == System.Text.Json.JsonValueKind.String ? id.GetValue<string>() : null;
    }

    /// <summary>
    /// The XML a use is written as, without wire ids: element and attribute names, namespaces, order, nillable, repeated and default
    /// members and the text grammars. Any difference is a different document, so XML bodies compare it whole.
    /// </summary>
    private static string XmlWireText(ContractIndex index, TypeUse use, WireDirection direction)
    {
        var codec = index.Codecs[use.CodecId];
        var cap = direction == WireDirection.ServerRead ? codec.Capabilities.Request : codec.Capabilities.Response;
        var text = new System.Text.StringBuilder();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        Write(cap?.Wire.WireId);
        return text.ToString();

        void Write(string? wireId)
        {
            if (wireId is null || !index.Wires.TryGetValue(wireId, out var wire))
            {
                text.Append('?');
                return;
            }

            if (seen.TryGetValue(wireId, out var number))
            {
                text.Append('#').Append(number);
                return;
            }

            seen[wireId] = seen.Count;
            switch (wire.Shape)
            {
                case XmlTextWire t:
                    text.Append("text(").Append(t.GrammarId);
                    foreach (var n in t.Names ?? [])
                    {
                        text.Append(',').Append(n.Value).Append('=').Append(n.Name);
                    }

                    text.Append(')');
                    break;
                case XmlElementWire e:
                    text.Append("element(");
                    foreach (var (kind, member) in e.Attributes.Select(m => ("@", m)).Concat(e.Elements.Select(m => ("<", m))).Concat(e.Text is null ? [] : [("#", e.Text)]))
                    {
                        text.Append(kind).Append(member.Property).Append('|').Append(member.Name).Append('|').Append(member.Namespace).Append('|').Append(member.Presence)
                            .Append(member.Nillable == true ? "|nil" : "").Append(member.Repeated == true ? "|*" : "").Append(member.Default is null ? "" : "|=" + member.Default).Append(':');
                        Write(member.Wire.WireId);
                        text.Append(';');
                    }

                    text.Append(')');
                    break;
                case XmlItemsWire i:
                    text.Append("items(").Append(i.Item.Name).Append('|').Append(i.Item.Namespace).Append(i.Item.Nillable == true ? "|nil" : "").Append(':');
                    Write(i.Item.Wire.WireId);
                    text.Append(')');
                    break;
                default:
                    text.Append(wire.Shape.Kind);
                    break;
            }
        }
    }
}
