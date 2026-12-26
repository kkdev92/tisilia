using System.Text.Json.Nodes;
using Tisilia.Contract;
using Tisilia.Generator.Validation;

namespace Tisilia.Generator.Diff;

internal sealed partial class ContractComparison
{
    /// <summary>What the rule about a type's members said of one of them, for the rule about its JSON not to say the same thing again.</summary>
    private enum Said
    {
        Removed,
        Added,
        NowRequired,
        NowOptional,
    }

    /// <summary>What carries the values of a walk: what a difference in a type means depends on how its values are written.</summary>
    private enum Carrier
    {
        /// <summary>JSON. The walk has the wires of a place where the JSON follows the type; elsewhere a converter writes a form of its own.</summary>
        Json,

        /// <summary>An XML document, which is compared whole beside the types.</summary>
        Xml,

        /// <summary>The text of a URL, a header or a form field.</summary>
        Text,
    }

    private const string OldClient = "a client of the old contract";
    private const string NewCodeOnly = "only code generated from the new contract has it";

    /// <summary>That the values the writing side of the walk may write are all read, and by whom.</summary>
    private static string EveryValue(Walk walk) => walk.Reads ? "the server reads every value of the old one" : OldClient + " reads every value of the new one";

    /// <summary>
    /// One walk from a value an operation carries, in one direction. In a request a client generated from the old contract writes the
    /// value and the new server reads it; in a response the new server writes it and that client reads it. A difference breaks when
    /// the reading side refuses a value the writing side may write.
    /// </summary>
    private sealed class Walk(WireDirection direction, Carrier carrier)
    {
        /// <summary>The JSON forms compared at places no type owns. A contract an exporter writes stays far below it.</summary>
        private int _budget = 20_000;

        public WireDirection Direction => direction;

        /// <summary>True when the server reads the value (a request); false when it writes it (a response).</summary>
        public bool Reads => direction == WireDirection.ServerRead;

        public string Verb => Reads ? "read" : "written";

        public Carrier Carrier => carrier;

        /// <summary>The server refuses an enum value without a member (MVC, for a value that is not JSON).</summary>
        public bool DefinedOnly { get; init; }

        /// <summary>What is said of the value being left out covers what null means: a client leaves a value of a URL or a header out for null.</summary>
        public bool PresenceSaid { get; init; }

        public List<Finding> Findings { get; } = [];

        public HashSet<(string OldType, string OldCodec, string NewType, string NewCodec, bool Key, string? OldWire, string? NewWire, string Site)> Values { get; } = [];

        public HashSet<(string Old, string New, string At)> Forms { get; } = [];

        /// <summary>The forms being compared, outermost first: a form that contains itself is compared once.</summary>
        public HashSet<(string Old, string New)> Open { get; } = [];

        /// <summary>The forms compared as they are written, with the forms inside them: one inside another is not compared again.</summary>
        public HashSet<(string Old, string New)> Written { get; } = [];

        public void Breaking(string cause) => Findings.Add(new Finding(DiffSeverity.Breaking, cause));

        public void Compatible(string cause) => Findings.Add(new Finding(DiffSeverity.Compatible, cause));

        public void Review(string cause) => Findings.Add(new Finding(DiffSeverity.Review, cause));

        public void Add(bool breaking, string cause) => Findings.Add(new Finding(breaking ? DiffSeverity.Breaking : DiffSeverity.Compatible, cause));

        /// <summary>A difference that counts as the reading side takes the values: <paramref name="how"/> says what it makes of the altered ones.</summary>
        public void Add(Fit fit, string cause, string how)
        {
            switch (fit)
            {
                case Fit.Read:
                    Compatible($"{cause}; {EveryValue(this)}");
                    break;
                case Fit.Altered:
                    Review($"{cause}; {EveryValue(this)}, {how}");
                    break;
                default:
                    Breaking(cause);
                    break;
            }
        }

        /// <summary>False once the walk has compared as many forms as it will: what is left is for a reader, and is said so.</summary>
        public bool Spend(string place)
        {
            if (_budget > 0)
            {
                _budget--;
                return true;
            }

            Review($"{place}: its JSON form is shared in more places than are compared here; compare the two files");
            return false;
        }
    }

    // What two records say apart from what the walk follows depends on the two records alone: kept for the next place that uses them.
    private readonly Dictionary<(string Old, string New, bool Reads, bool Key, bool NullSaid), List<Finding>> _codecChanges = [];
    private readonly Dictionary<(string Old, string New), List<Finding>> _modelChanges = [];
    private readonly Dictionary<(string Old, string New), List<string>> _wireLeftovers = [];

    private static string At(string site, string what) => site.Length == 0 ? what : site + ": " + what;

    private static List<Finding> Distinct(List<Finding> findings) => [.. findings.Distinct()];

    private static string Text(JsonNode? node) => node is null ? "(none)" : node.GetValueKind() == System.Text.Json.JsonValueKind.String ? node.GetValue<string>() : node.ToJsonString();

    /// <summary>
    /// Every difference between two uses of a type in one direction: the value and its members, how it is converted, and the JSON
    /// it is read or written as.
    /// </summary>
    private List<Finding> CompareUse(TypeUse a, TypeUse b, WireDirection direction, string site)
    {
        var walk = new Walk(direction, Carrier.Json);
        Value(walk, a, b, site, key: false, CodecWires(a, b, direction));
        return Distinct(walk.Findings);
    }

    /// <summary>
    /// The same for a value a request carries as text, in its URL, a header or a form field. A builtin type is written there in its
    /// invariant text and an enum by the names of its members in C#, whatever their JSON is. A value of a module's type is written
    /// as the text its JSON holds, so it is compared as JSON is.
    /// </summary>
    private List<Finding> CompareText(TypeUse a, TypeUse b, string site, bool definedOnly = false, bool presenceSaid = false)
    {
        if (!Builtin(old, a) || !Builtin(@new, b))
        {
            return CompareUse(a, b, WireDirection.ServerRead, site);
        }

        var walk = new Walk(WireDirection.ServerRead, Carrier.Text) { DefinedOnly = definedOnly, PresenceSaid = presenceSaid };
        Value(walk, a, b, site, key: false, CodecWires(a, b, WireDirection.ServerRead));
        return Distinct(walk.Findings);

        static bool Builtin(ContractSide side, TypeUse use)
            => side.Index.Types[use.TypeId].Shape is PrimitiveShape or EnumShape && side.Index.Codecs[use.CodecId].Origin == CodecOrigin.Builtin;
    }

    /// <summary>
    /// The same for a value carried as XML. An XML document is its element and attribute names, their namespaces and order and the
    /// forms of their text, so the wires are compared whole: any difference is a different document.
    /// </summary>
    private List<Finding> CompareXmlUse(TypeUse a, TypeUse b, WireDirection direction, string site)
    {
        var walk = new Walk(direction, Carrier.Xml);
        // the document is compared first, as it is written: the forms of the members inside it are then not compared again
        var written = CodecWires(a, b, direction) is { } w ? WrittenDifference(walk, w.Old, w.New) : null;
        Value(walk, a, b, site, key: false, wires: null, formCompared: true);
        var findings = Distinct(walk.Findings);
        if (XmlWireText(old.Index, a, direction) != XmlWireText(@new.Index, b, direction))
        {
            if (!findings.Any(f => f.Severity == DiffSeverity.Breaking))
            {
                // a member the types call compatible is still another document
                findings.RemoveAll(f => f.Severity == DiffSeverity.Compatible);
                findings.Add(new Finding(DiffSeverity.Breaking, At(site, $"the XML it is {walk.Verb} as changed (element or attribute names, namespaces, order or text forms)")));
            }
        }
        else if (written is not null)
        {
            findings.Add(new Finding(DiffSeverity.Review, At(site, $"the XML it is {walk.Verb} as changed in what no rule reads: {written}")));
        }

        return findings;
    }

    /// <summary>The wires the two codecs read or write the value as in the direction; null when either has no such capability.</summary>
    private (string Old, string New)? CodecWires(TypeUse a, TypeUse b, WireDirection direction)
        => old.WireOf(old.Index.Codecs[a.CodecId], direction) is { } wa && @new.WireOf(@new.Index.Codecs[b.CodecId], direction) is { } wb ? (wa, wb) : null;

    /// <summary>
    /// The wires at a place of the JSON, when the value there is the one its own codec reads or writes: the type and the JSON are
    /// then followed together. Null when the JSON there is something else (a converter's own form), which is compared on its own.
    /// </summary>
    private (string Old, string New)? Following(Walk walk, TypeUse a, TypeUse b, (string Old, string New) wires)
        => CodecWires(a, b, walk.Direction) == wires ? wires : null;

    /// <summary>
    /// One value, in step through its type and through the JSON it is read or written as. <paramref name="wires"/> are the wires at
    /// this place of the JSON; null where the JSON is not known to follow the type (inside a converter's own form, in XML, for a
    /// dictionary key). The type is then compared on its own, and the form its codec declares as it is written, unless
    /// <paramref name="formCompared"/> says the caller compared that form.
    /// </summary>
    private void Value(Walk walk, TypeUse a, TypeUse b, string site, bool key, (string Old, string New)? wires, bool formCompared = false)
    {
        var ta = old.Index.Types[a.TypeId];
        var tb = @new.Index.Types[b.TypeId];
        var ca = old.Index.Codecs[a.CodecId];
        var cb = @new.Index.Codecs[b.CodecId];
        var type = $"type {a.TypeId}";
        // what differs inside a value made of members is said of its type; what differs in a single value, of the place that uses it
        var single = ta.Shape is PrimitiveShape or EnumShape or BrandShape;
        var label = single ? site : type;

        var nullSaid = a.SemanticNullable != b.SemanticNullable;
        if (nullSaid)
        {
            var cause = At(site, b.SemanticNullable ? "may now be null" : "may no longer be null");
            if (walk.Carrier != Carrier.Text)
            {
                // a request that may now be null is read as before; a response that may now be null is not
                walk.Add(breaking: walk.Reads != b.SemanticNullable, cause);
            }
            else if (!walk.PresenceSaid)
            {
                walk.Compatible($"{cause}; {OldClient} leaves the value out for null");
            }
        }

        // a type that is now one of the cases of a union, or the one that is left of them
        if (CaseNames(old, ta) != CaseNames(@new, tb) && !key && wires is { } json && CompareWithCases(walk, (a, ta), (b, tb), json, site, nullSaid))
        {
            return;
        }

        // another type altogether: there is nothing of the old one left to compare it with, and what counts is the values it has
        if (ta.Shape.Kind != tb.Shape.Kind)
        {
            var (fit, how) = TypeFit(walk, (a, ta), (b, tb), key, wires, nullSaid);
            walk.Add(fit, At(site, $"type changed ({ta.Shape.Kind} {a.TypeId} → {tb.Shape.Kind} {b.TypeId})"), how);
            return;
        }

        if (ta.Shape is PrimitiveShape pa && tb.Shape is PrimitiveShape pb && pa.PrimitiveId != pb.PrimitiveId)
        {
            var (fit, how) = TypeFit(walk, (a, ta), (b, tb), key, wires, nullSaid);
            walk.Add(fit, At(site, $"type changed ({pa.PrimitiveId} → {pb.PrimitiveId})"), how);
            return;
        }

        var converted = ca.Origin != cb.Origin || ca.BindingId != cb.BindingId;
        if (converted)
        {
            // another converter writes what it writes: the JSON and the rest of the codec are not compared with the old one's
            walk.Breaking(At(site, $"is converted by the {Lower(cb.Origin)} binding {cb.BindingId}, was the {Lower(ca.Origin)} binding {ca.BindingId}"));
            wires = null;
        }
        else if (wires is { } given && ta.Shape is not (PrimitiveShape or EnumShape) && CaseNames(old, ta) != false && CaseNames(@new, tb) != false)
        {
            // a nullable value is `null | wire`: the members are those of the wire inside
            wires = WithoutNull(walk, given, site, nullSaid);
        }

        if (!walk.Values.Add((a.TypeId, a.CodecId, b.TypeId, b.CodecId, key, wires?.Old, wires?.New, single ? site : "")))
        {
            return;
        }

        foreach (var change in converted ? [] : CodecChanges(ca, cb, walk.Reads, key, nullSaid))
        {
            walk.Findings.Add(change with { Cause = At(label, change.Cause) });
        }

        // the JSON here is not this codec's (a converter around it writes its own): the form the codec declares is still part of
        // what the operation uses, and no rule says what a difference in it means
        if (!converted && !key && !formCompared && wires is null && CodecWires(a, b, walk.Direction) is { } own && WrittenDifference(walk, own.Old, own.New) is { } difference)
        {
            walk.Review(At(label, $"the form its codec declares changed (it is compared apart from the form around it): {difference}"));
        }

        foreach (var change in ModelChanges(ta, tb))
        {
            walk.Findings.Add(change with { Cause = $"{type}: {change.Cause}" });
        }

        switch (ta.Shape, tb.Shape)
        {
            case (PrimitiveShape, PrimitiveShape):
                Json(walk, wires, site, nullSaid);
                break;
            case (EnumShape ea, EnumShape eb):
                CompareEnums(walk, type, ea, eb, EnumTextOf(walk, key, wires), walk.DefinedOnly);
                Json(walk, wires, site, nullSaid, (ea, eb));
                break;
            case (BrandShape ba, BrandShape bb):
            {
                if (ba.BrandId != bb.BrandId)
                {
                    walk.Breaking($"{type}: brand {ba.BrandId} → {bb.BrandId}");
                    wires = null;
                }

                // a brand is written as its base is
                var followed = wires is { } w ? Following(walk, ba.Base, bb.Base, w) : null;
                Value(walk, ba.Base, bb.Base, $"{type}: base", key, followed);
                if (followed is null)
                {
                    Json(walk, wires, site, nullSaid);
                }

                break;
            }

            case (ArrayShape aa, ArrayShape ab):
                CompareArrays(walk, type, aa, ab, wires, nullSaid);
                break;
            case (MapShape ma, MapShape mb):
                CompareMaps(walk, type, ma, mb, wires, nullSaid);
                break;
            case (UnionShape ua, UnionShape ub) when CaseNames(old, ta) == false && CaseNames(@new, tb) == false:
                CompareCases(walk, type, ua, ub, wires, nullSaid);
                break;
            case (UnionShape ua, UnionShape ub):
                CompareUnions(walk, type, ua, ub, wires, nullSaid);
                break;
            case (ObjectShape oa, ObjectShape ob):
                CompareObjects(walk, type, oa, ob, wires, nullSaid);
                break;
        }
    }

    /// <summary>
    /// What the reading side makes of the values of another type. Where the form a value is written in is not known (a converter of
    /// the application or of a module, or a form such a converter writes around it), it is taken for one the other side refuses.
    /// </summary>
    private (Fit Fit, string How) TypeFit(Walk walk, (TypeUse Use, Model Type) a, (TypeUse Use, Model Type) b, bool key, (string Old, string New)? wires, bool nullSaid)
    {
        if (old.Index.Codecs[a.Use.CodecId].Origin != CodecOrigin.Builtin || @new.Index.Codecs[b.Use.CodecId].Origin != CodecOrigin.Builtin)
        {
            return (Fit.Refused, "");
        }

        var (written, read) = walk.Reads ? (a.Type.Shape, b.Type.Shape) : (b.Type.Shape, a.Type.Shape);
        if (key || walk.Carrier != Carrier.Json)
        {
            return TextFit(written, read, walk.Reads, walk.DefinedOnly);
        }

        if (wires is not { } w)
        {
            return (Fit.Refused, "");
        }

        var (before, after) = (Forms(old, w.Old, a.Type.Shape), Forms(@new, w.New, b.Type.Shape));
        var (from, to) = walk.Reads ? (before, after) : (after, before);
        return FormsFit([.. from.Where(f => !(nullSaid && f.Token == JsonToken.Null))], to, written, read, walk.Reads);
    }

    /// <summary>Two types whose values are both texts: in a URL, a header or a form field, as the key of a dictionary, and in XML.</summary>
    private static (Fit Fit, string How) TextFit(DomainShape written, DomainShape read, bool server, bool definedOnly)
        => (written, read) switch
        {
            (PrimitiveShape w, PrimitiveShape r) when Name(w.PrimitiveId) is { } from && Name(r.PrimitiveId) is { } to => ScalarFit.Of(from, to, server),
            (EnumShape, PrimitiveShape r) when Name(r.PrimitiveId) == "string" => (Fit.Read, ""),
            // an enum is written by the names of its members, and read from its integers as well
            (PrimitiveShape w, EnumShape { AllowUndefinedInteger: true } r) when !definedOnly && Name(w.PrimitiveId) is { } from && Name(r.UnderlyingPrimitiveId) is { } to => ScalarFit.Of(from, to, server),
            _ => (Fit.Refused, ""),
        };

    /// <summary>
    /// The forms a value is written or read in: the first JSON token of each, null for any JSON value, and the builtin name of the
    /// grammar of a single value, which is empty for an object, an array and a grammar of a module. The integer of an enum is that of its type.
    /// </summary>
    private static List<(JsonToken? Token, string Grammar)> Forms(ContractSide side, string wireId, DomainShape type)
    {
        var shape = side.Index.Wires[wireId].Shape;
        return shape is TokenUnionWire union ? [.. union.Branches.Select(b => One(side.Index.Wires[b.Wire.WireId].Shape))] : [One(shape)];

        (JsonToken? Token, string Grammar) One(WireShape form) => (RootToken(form), form switch
        {
            StringWire s => Name(s.GrammarId) ?? "",
            NumberWire n => Name(n.GrammarId) is { } name && name != "enum-number" ? name : type is EnumShape of ? Name(of.UnderlyingPrimitiveId) ?? "" : "",
            _ => "",
        });
    }

    private static (Fit Fit, string How) FormsFit(List<(JsonToken? Token, string Grammar)> written, List<(JsonToken? Token, string Grammar)> read, DomainShape writer, DomainShape reader, bool server)
    {
        var result = (Fit: Fit.Read, How: "");
        foreach (var form in written)
        {
            var (fit, how) = One(form);
            if (fit == Fit.Refused && form.Token == JsonToken.Number && writer is EnumShape && written.Any(f => f.Token == JsonToken.String))
            {
                (fit, how) = (Fit.Altered, "except one without a member, which is written as a number");
            }
            else if (fit == Fit.Refused && server && form.Token == JsonToken.String && ScalarFit.Number(form.Grammar) is not null && written.Any(f => f.Token == JsonToken.Number))
            {
                (fit, how) = (Fit.Altered, "but no longer from a string, which a client generated from the old contract does not write");
            }

            if (fit > result.Fit)
            {
                result = (fit, how);
            }
        }

        return result;

        (Fit Fit, string How) One((JsonToken? Token, string Grammar) form)
        {
            foreach (var (token, grammar) in read)
            {
                if (token is null)
                {
                    return (Fit.Read, "");
                }

                if (token != form.Token)
                {
                    continue;
                }

                // null is null; two objects or two arrays of different kinds of types are not the same one
                return token == JsonToken.Null ? (Fit.Read, "")
                    : form.Grammar.Length == 0 || grammar.Length == 0 || (reader is EnumShape { AllowUndefinedInteger: false } && token == JsonToken.Number) ? (Fit.Refused, "")
                    : ScalarFit.Of(form.Grammar, grammar, server);
            }

            return (Fit.Refused, "");
        }
    }

    private void Json(Walk walk, (string Old, string New)? wires, string place, bool nullSaid, (EnumShape Old, EnumShape New)? of = null)
    {
        if (wires is not { } w)
        {
            return;
        }

        if (walk.Carrier != Carrier.Text)
        {
            Form(walk, w.Old, w.New, place, "", nullSaid, of);
            return;
        }

        // the JSON of its type, which is not how the value is written here
        var json = new Walk(walk.Direction, Carrier.Json);
        Form(json, w.Old, w.New, place, "", nullSaid, of);
        if (json.Findings.Count > 0)
        {
            walk.Compatible(At(place, "the JSON of its type changed, which is not how it is written here"));
        }
    }

    /// <summary>
    /// The wires of a value without its null (<c>null | wire</c>, two branches of which one is null). That the JSON gained or lost
    /// null is said here, unless the type said the value may now, or may no longer, be null.
    /// </summary>
    private (string Old, string New) WithoutNull(Walk walk, (string Old, string New) wires, string site, bool nullSaid)
    {
        var inner = (Old: old.Unwrapped(wires.Old), New: @new.Unwrapped(wires.New));
        var was = inner.Old != wires.Old;
        var now = inner.New != wires.New;
        if (was != now)
        {
            if (!nullSaid)
            {
                // a request that may now be null is read as before; a response that may now be null is not
                walk.Add(breaking: walk.Reads != now, At(site, now ? $"now also {walk.Verb} as null" : $"no longer {walk.Verb} as null"));
            }
        }
        else if (was)
        {
            // what the two `null | wire` say apart from the wire inside
            Leftovers(walk, wires.Old, wires.New, site);
            if (old.Index.Wires[wires.Old].Shape is TokenUnionWire ua && @new.Index.Wires[wires.New].Shape is TokenUnionWire ub)
            {
                Form(walk, ua.Branches.First(x => x.Token == JsonToken.Null).Wire.WireId, ub.Branches.First(x => x.Token == JsonToken.Null).Wire.WireId, site, "", nullSaid: false);
            }
        }

        return inner;
    }

    /// <summary>The members of a codec that say how it converts in this direction, other than its wire: compared as written.</summary>
    private List<Finding> CodecChanges(Codec ca, Codec cb, bool reads, bool key, bool nullSaid)
    {
        if (_codecChanges.TryGetValue((ca.Id, cb.Id, reads, key, nullSaid), out var known))
        {
            return known;
        }

        var changes = new List<Finding>();
        var a = CodecView(old.Record("codecs", ca.Id), reads, key);
        var b = CodecView(@new.Record("codecs", cb.Id), reads, key);
        var name = (reads ? "request" : "response") + (key ? "Key" : "");
        var capabilityA = a["capabilities"]?[name] as JsonObject ?? [];
        var capabilityB = b["capabilities"]?[name] as JsonObject ?? [];
        if (key)
        {
            // the text a key is written as: another grammar is another key, unless it reads every text of the other
            var ga = capabilityA["grammarId"];
            var gb = capabilityB["grammarId"];
            if (!Remainder.Same(ga, gb))
            {
                var (written, read) = reads ? (ga, gb) : (gb, ga);
                var fits = Name(Text(written)) is { } from && Name(Text(read)) is { } to && ScalarFit.Of(from, to, server: reads).Fit == Fit.Read;
                changes.Add(new Finding(fits ? DiffSeverity.Compatible : DiffSeverity.Breaking, $"{(reads ? "read" : "written")} as {Text(gb)}, was {Text(ga)}"));
            }

            capabilityA.Remove("grammarId");
            capabilityB.Remove("grammarId");
        }

        // what is equal of two values is named by an id that carries the type's: what the two records say of it is compared
        changes.AddRange(EquivalenceChanges(capabilityA["equivalenceId"], capabilityB["equivalenceId"]).Select(c => new Finding(DiffSeverity.Review, "equivalence " + c)));
        capabilityA.Remove("equivalenceId");
        capabilityB.Remove("equivalenceId");
        if (nullSaid)
        {
            // a codec that lets null through goes with a value that may be null
            capabilityA.Remove("nullBehavior");
            capabilityB.Remove("nullBehavior");
        }

        changes.AddRange(Remainder.Differences(a, b).Select(c => new Finding(DiffSeverity.Review, "codec " + c)));
        // the codecs it says it is built on, apart from the codecs of its type's members, which the walk follows
        var builtOnA = BuiltOn(old, ca);
        var builtOnB = BuiltOn(@new, cb);
        if (!builtOnA.SequenceEqual(builtOnB, StringComparer.Ordinal))
        {
            changes.Add(new Finding(DiffSeverity.Review, $"codec dependencies other than its members' codecs: [{string.Join(", ", builtOnA)}] → [{string.Join(", ", builtOnB)}]"));
        }

        _codecChanges[(ca.Id, cb.Id, reads, key, nullSaid)] = changes;
        return changes;
    }

    /// <summary>What two equivalences say differently, apart from their ids and the type each is for.</summary>
    private IEnumerable<string> EquivalenceChanges(JsonNode? a, JsonNode? b)
        => Remainder.Same(a, b) ? [] : Remainder.Differences(Remainder.Without(old.Record("equivalences", Text(a)), "id", "domainTypeId"), Remainder.Without(@new.Record("equivalences", Text(b)), "id", "domainTypeId"));

    /// <summary>The dependencies a codec declares beyond the codecs of the members of its type.</summary>
    private static List<string> BuiltOn(ContractSide side, Codec codec)
    {
        IEnumerable<TypeUse> members = side.Index.Types.GetValueOrDefault(codec.TypeId)?.Shape switch
        {
            ObjectShape obj => obj.Properties.Select(p => p.Use).Concat(obj.Extension is CaptureExtension capture ? [capture.Value] : []),
            ArrayShape array => [array.Element],
            MapShape map => [map.Key, map.Value],
            BrandShape brand => [brand.Base],
            UnionShape union => union.Variants.Select(v => v.Use),
            _ => [],
        };
        return [.. codec.Dependencies.Except(members.Select(m => m.CodecId), StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    private static JsonObject CodecView(JsonObject record, bool reads, bool key)
    {
        // its id and type are the ones walked; origin and binding have a rule, and so have the dependencies. The profiles are
        // those of every use of the codec in the contract, and say nothing about this one
        var view = Remainder.Without(record, "id", "typeId", "origin", "bindingId", "dependencies", "profileIds");
        if (view["capabilities"] is JsonObject capabilities)
        {
            // the capabilities of the other direction and of the other position say nothing about this use
            var kept = key ? (reads ? "requestKey" : "responseKey") : (reads ? "request" : "response");
            foreach (var name in capabilities.Select(p => p.Key).ToList())
            {
                // what a request is typed into (the input of an API explorer) belongs to the values a request carries
                if (name != kept && !(name == "requestInput" && reads && !key))
                {
                    capabilities.Remove(name);
                }
            }

            (capabilities[kept] as JsonObject)?.Remove("wire");
        }

        return view;
    }

    private void CompareArrays(Walk walk, string type, ArrayShape a, ArrayShape b, (string Old, string New)? wires, bool nullSaid)
    {
        (string Old, string New)? element = null;
        if (wires is { } w)
        {
            if (old.Index.Wires[w.Old].Shape is ArrayWire wa && @new.Index.Wires[w.New].Shape is ArrayWire wb)
            {
                References(walk, type, wa.ReferenceMetadata, wb.ReferenceMetadata);
                Leftovers(walk, w.Old, w.New, type);
                element = Following(walk, a.Element, b.Element, (wa.Element.WireId, wb.Element.WireId));
                if (element is null)
                {
                    Form(walk, wa.Element.WireId, wb.Element.WireId, type, "element", nullSaid: false);
                }
            }
            else
            {
                Form(walk, w.Old, w.New, type, "", nullSaid);
            }
        }

        Value(walk, a.Element, b.Element, $"{type}: element", key: false, element);
    }

    private void CompareMaps(Walk walk, string type, MapShape a, MapShape b, (string Old, string New)? wires, bool nullSaid)
    {
        // a key is written as the text of the key capability of its codec, not as a JSON value: it has no wire
        Value(walk, a.Key, b.Key, $"{type}: key", key: true, wires: null);
        (string Old, string New)? value = null;
        if (wires is { } w)
        {
            // a map is an object whose properties are its entries
            if (old.Index.Wires[w.Old].Shape is ObjectWire wa && @new.Index.Wires[w.New].Shape is ObjectWire wb)
            {
                if (wa.Additional is CaptureAdditional xa && wb.Additional is CaptureAdditional xb)
                {
                    value = Following(walk, a.Value, b.Value, (xa.Wire.WireId, xb.Wire.WireId));
                }

                ObjectForm(walk, type, "", wa, wb, said: null, followed: null, additionalFollowed: value is not null);
                Leftovers(walk, w.Old, w.New, type);
            }
            else
            {
                Form(walk, w.Old, w.New, type, "", nullSaid);
            }
        }

        Value(walk, a.Value, b.Value, $"{type}: value", key: false, value);
    }

    private void CompareUnions(Walk walk, string type, UnionShape a, UnionShape b, (string Old, string New)? wires, bool nullSaid)
    {
        var wa = wires is { } w1 ? old.Index.Wires[w1.Old].Shape as TaggedUnionWire : null;
        var wb = wires is { } w2 ? @new.Index.Wires[w2.New].Shape as TaggedUnionWire : null;
        var said = new Dictionary<string, Said>(StringComparer.Ordinal);
        var followed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in a.Variants)
        {
            if (b.Variants.FirstOrDefault(x => x.Tag == v.Tag) is not { } next)
            {
                walk.Add(breaking: walk.Reads, $"{type}: variant '{v.Tag}' removed");
                said[v.Tag] = Said.Removed;
                continue;
            }

            (string Old, string New)? child = null;
            if (wa?.Variants.FirstOrDefault(x => Tag(x.Tag) == v.Tag) is { } xa && wb?.Variants.FirstOrDefault(x => Tag(x.Tag) == v.Tag) is { } xb)
            {
                child = Following(walk, v.Use, next.Use, (xa.Wire.WireId, xb.Wire.WireId));
                if (child is not null)
                {
                    followed.Add(v.Tag);
                }
            }

            Value(walk, v.Use, next.Use, $"{type}: variant '{v.Tag}'", key: false, child);
        }

        foreach (var v in b.Variants.Where(v => !a.Variants.Any(x => x.Tag == v.Tag)))
        {
            walk.Add(breaking: !walk.Reads, $"{type}: variant '{v.Tag}' added");
            said[v.Tag] = Said.Added;
        }

        if (wa is not null && wb is not null)
        {
            UnionForm(walk, type, "", wa, wb, said, followed);
            Leftovers(walk, wires!.Value.Old, wires.Value.New, type);
        }
        else
        {
            Json(walk, wires, type, nullSaid);
        }
    }

    /// <summary>Whether the JSON of a union names the case it holds, with a discriminator; null for a type that is no union.</summary>
    private static bool? CaseNames(ContractSide side, Model type) => type.Shape is UnionShape ? UnionCases.Named(side.Index, type.Id) : null;

    /// <summary>
    /// The cases of a union whose JSON is that of the case it holds: the kind of the JSON tells the case, and nothing in it names one. A case that went
    /// and one of its kind that came are then one case, whose type changed. Null is no case: the union says whether it may be null.
    /// </summary>
    private void CompareCases(Walk walk, string type, UnionShape a, UnionShape b, (string Old, string New)? wires, bool nullSaid)
    {
        var before = wires is { } w1 ? Branches((w1.Old, old.Index.Wires[w1.Old].Shape)) : null;
        var after = wires is { } w2 ? Branches((w2.New, @new.Index.Wires[w2.New].Shape)) : null;
        // the forms of the JSON that are compared, or said to come or go, with their case
        var saidBefore = new HashSet<JsonToken>();
        var saidAfter = new HashSet<JsonToken>();
        var came = b.Variants.Where(n => a.Variants.All(o => o.Tag != n.Tag)).ToList();
        foreach (var v in a.Variants)
        {
            var (wire, kinds) = CaseForm(old, v, before, walk.Direction);
            var next = b.Variants.FirstOrDefault(n => n.Tag == v.Tag) ?? came.FirstOrDefault(n => UnionCases.Kind(n.Use.TypeId, @new.Type) == UnionCases.Kind(v.Use.TypeId, old.Type));
            if (next is null)
            {
                saidBefore.UnionWith(wire is null ? [] : kinds);
                walk.Add(breaking: walk.Reads, $"{type}: variant '{v.Tag}' removed, which was {walk.Verb} as {Listed(kinds)}");
                continue;
            }

            came.Remove(next);
            var (nextWire, nextKinds) = CaseForm(@new, next, after, walk.Direction);
            (string, string)? followed = wire is not null && nextWire is not null ? (wire, nextWire) : null;
            saidBefore.UnionWith(followed is null ? [] : kinds);
            saidAfter.UnionWith(followed is null ? [] : nextKinds);
            var findings = walk.Findings.Count;
            Value(walk, v.Use, next.Use, $"{type}: variant '{v.Tag}'", key: false, followed);
            if (v.Tag != next.Tag && walk.Findings.Count == findings)
            {
                walk.Compatible($"{type}: variant '{v.Tag}' is now '{next.Tag}', which the JSON does not name");
            }
        }

        foreach (var v in came)
        {
            var (wire, kinds) = CaseForm(@new, v, after, walk.Direction);
            saidAfter.UnionWith(wire is null ? [] : kinds);
            walk.Add(breaking: !walk.Reads, $"{type}: variant '{v.Tag}' added, {walk.Verb} as {Listed(kinds)}");
        }

        if (before is null || after is null)
        {
            Json(walk, wires, type, nullSaid);
            return;
        }

        // what no case says: null, and a form that a converter writes for a case
        TokenForms(walk, [.. before.Where(f => !saidBefore.Contains(f.Token))], [.. after.Where(f => !saidAfter.Contains(f.Token))], type, "", type, nullSaid, of: null);
        Leftovers(walk, wires!.Value.Old, wires.Value.New, type);

        static string Listed(List<JsonToken> kinds) => kinds.Count == 0 ? "any JSON value" : string.Join(", ", kinds.Select(k => Lower(k)));
    }

    /// <summary>The kinds of JSON that the codec of a case reads or writes, and its wire where the JSON of the union has these forms as that codec has them.</summary>
    private static (string? Wire, List<JsonToken> Kinds) CaseForm(ContractSide side, UnionVariant v, List<(JsonToken Token, string WireId)>? union, WireDirection direction)
        => side.WireOf(side.Index.Codecs[v.Use.CodecId], direction) is { } own && Branches((own, side.Index.Wires[own].Shape)) is { } forms
            ? (union is not null && forms.All(f => union.Any(u => u.Token == f.Token && side.SameWire(u.WireId, f.WireId))) ? own : null, [.. forms.Select(f => f.Token)])
            : (null, []);

    /// <summary>
    /// A union whose JSON names no case, and on the other side another type: a value of that type is compared as the only case of a union. False where
    /// the values of the other type are of no single kind, or a converter of the application writes the union, whose cases do not say what its JSON is.
    /// </summary>
    private bool CompareWithCases(Walk walk, (TypeUse Use, Model Type) a, (TypeUse Use, Model Type) b, (string Old, string New) wires, string site, bool nullSaid)
    {
        if ((CaseNames(old, a.Type) != false && CaseNames(@new, b.Type) != false) || Cases(old, a, wires.Old) is not { } before || Cases(@new, b, wires.New) is not { } after)
        {
            return false;
        }

        walk.Compatible(At(site, $"type changed ({a.Type.Shape.Kind} {a.Use.TypeId} → {b.Type.Shape.Kind} {b.Use.TypeId}); compared case by case"));
        CompareCases(walk, $"type {(CaseNames(old, a.Type) == false ? a : b).Use.TypeId}", before, after, wires, nullSaid);
        return true;

        UnionShape? Cases(ContractSide side, (TypeUse Use, Model Type) value, string wire)
        {
            if (CaseNames(side, value.Type) == false)
            {
                return side.Index.Codecs[value.Use.CodecId].Origin == CodecOrigin.Builtin ? (UnionShape)value.Type.Shape : null;
            }

            // null is said of the value: its only case has the codec of the forms without it
            var forms = Branches((wire, side.Index.Wires[wire].Shape))?.Where(f => f.Token != JsonToken.Null).ToList();
            var codec = forms is null || UnionCases.Kind(value.Use.TypeId, side.Type) is null ? null
                : side.Index.CodecsByType[value.Use.TypeId].FirstOrDefault(c => side.WireOf(c, walk.Direction) is { } own && Branches((own, side.Index.Wires[own].Shape))?.SequenceEqual(forms) == true);
            return codec is null ? null : new UnionShape { Variants = [new UnionVariant { Tag = value.Type.ClrIdentity ?? value.Type.Id, Use = value.Use with { CodecId = codec.Id, SemanticNullable = false } }] };
        }
    }

    private void CompareObjects(Walk walk, string type, ObjectShape a, ObjectShape b, (string Old, string New)? wires, bool nullSaid)
    {
        var wa = wires is { } w1 ? old.Index.Wires[w1.Old].Shape as ObjectWire : null;
        var wb = wires is { } w2 ? @new.Index.Wires[w2.New].Shape as ObjectWire : null;
        // the JSON is an object on both sides: what is done with a property it does not declare is then known
        var known = wa is not null && wb is not null;
        var said = new Dictionary<string, Said>(StringComparer.Ordinal);
        var followed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pa in a.Properties)
        {
            var pb = b.Properties.FirstOrDefault(p => p.Name == pa.Name);
            if (pb is null)
            {
                said[pa.Name] = Said.Removed;
                if (!walk.Reads)
                {
                    if (pa.Presence == Presence.Optional)
                    {
                        walk.Compatible($"{type}: optional property '{pa.Name}' removed; {OldClient} reads a value without it");
                    }
                    else
                    {
                        walk.Breaking($"{type}: property '{pa.Name}' removed");
                    }
                }
                else if (!known)
                {
                    walk.Review($"{type}: property '{pa.Name}' removed");
                }
                else if (wb!.Additional is RejectAdditional)
                {
                    walk.Breaking($"{type}: property '{pa.Name}' removed, and the server refuses a property it does not read");
                }
                else if (wb.Additional is CaptureAdditional)
                {
                    walk.Review($"{type}: property '{pa.Name}' removed; the server keeps it among the additional properties when a client still sends it");
                }
                else
                {
                    walk.Review($"{type}: property '{pa.Name}' removed; the server ignores it when a client still sends it");
                }

                continue;
            }

            if (pa.Presence != pb.Presence)
            {
                var required = pb.Presence == Presence.Required;
                said[pa.Name] = required ? Said.NowRequired : Said.NowOptional;
                // a request must now carry what became required; a response may now lack what became optional
                walk.Add(breaking: walk.Reads == required, $"{type}: property '{pa.Name}' is now {(required ? "required" : "optional")}");
            }

            (string Old, string New)? child = null;
            if (wa?.Properties.FirstOrDefault(p => p.Name == pa.Name) is { } xa && wb?.Properties.FirstOrDefault(p => p.Name == pa.Name) is { } xb)
            {
                child = Following(walk, pa.Use, pb.Use, (xa.Wire.WireId, xb.Wire.WireId));
                if (child is not null)
                {
                    followed.Add(pa.Name);
                }
            }

            Value(walk, pa.Use, pb.Use, $"{type}: property '{pa.Name}'", key: false, child);
        }

        foreach (var pb in b.Properties.Where(p => !a.Properties.Any(x => x.Name == p.Name)))
        {
            said[pb.Name] = Said.Added;
            var required = pb.Presence == Presence.Required;
            if (walk.Reads && !required && a.Extension is CaptureExtension)
            {
                walk.Review($"{type}: optional property '{pb.Name}' added; {OldClient} may already send one as an additional property, with a value the server now refuses");
            }
            else if (walk.Reads)
            {
                walk.Add(breaking: required, $"{type}: {(required ? "required" : "optional")} property '{pb.Name}' added");
            }
            else if (known && wa!.Additional is RejectAdditional)
            {
                walk.Breaking($"{type}: property '{pb.Name}' added, and a client of the old contract refuses a property it does not know");
            }
            else
            {
                walk.Compatible($"{type}: property '{pb.Name}' added");
            }
        }

        var additionalFollowed = false;
        var ea = a.Extension as CaptureExtension;
        var eb = b.Extension as CaptureExtension;
        if (ea is not null && eb is not null)
        {
            var child = wa?.Additional is CaptureAdditional xa && wb?.Additional is CaptureAdditional xb ? Following(walk, ea.Value, eb.Value, (xa.Wire.WireId, xb.Wire.WireId)) : null;
            additionalFollowed = child is not null;
            Value(walk, ea.Value, eb.Value, $"{type}: additional properties", key: false, child);
        }
        else if (ea is not null || eb is not null)
        {
            ExtensionChanged(walk, type, now: eb is not null, known ? walk.Reads ? wb!.Additional : wa!.Additional : null);
        }

        if (known)
        {
            ObjectForm(walk, type, "", wa!, wb!, said, followed, additionalFollowed);
            Leftovers(walk, wires!.Value.Old, wires.Value.New, type, additionalSaid: (ea is null) != (eb is null));
        }
        else
        {
            // a converter that writes the type as something else than an object of its properties
            Json(walk, wires, type, nullSaid);
        }
    }

    /// <summary>
    /// A type that keeps the properties it does not declare, or no longer does. <paramref name="reader"/> is what the reading side
    /// does with a property it does not know; null where the JSON is a converter's own.
    /// </summary>
    private static void ExtensionChanged(Walk walk, string type, bool now, AdditionalPolicy? reader)
    {
        var cause = $"{type}: additional properties are {(now ? "now" : "no longer")} kept";
        if (reader is null)
        {
            walk.Breaking(cause);
        }
        else if (now != walk.Reads)
        {
            // the server no longer reads them, or now writes them: whoever does not keep them refuses or ignores them
            if (reader is RejectAdditional)
            {
                walk.Breaking($"{cause}, and {(walk.Reads ? "the server" : OldClient)} refuses a property it does not know");
            }
            else if (walk.Reads)
            {
                walk.Review($"{cause}; the server ignores the ones a client still sends");
            }
            else
            {
                walk.Compatible($"{cause}; {OldClient} ignores the ones it does not know");
            }
        }
        else
        {
            walk.Compatible($"{cause}; {(walk.Reads ? OldClient + " sends none" : OldClient + " reads a value without them")}");
        }
    }

    // The members of each kind of type that a rule above reads or that the walk follows.
    private static readonly Dictionary<string, string[]> ShapeRead = new(StringComparer.Ordinal)
    {
        ["primitive"] = ["kind", "primitiveId"],
        ["enum"] = ["kind", "underlyingPrimitiveId", "flags", "allowUndefinedInteger", "nameDomain", "members"],
        ["object"] = ["kind", "properties", "extension"],
        ["array"] = ["kind", "element"],
        ["map"] = ["kind", "key", "value"],
        ["brand"] = ["kind", "brandId", "base"],
        ["union"] = ["kind", "variants"],
    };

    /// <summary>
    /// The names of a type, which nothing a client sends or receives carries, and the members no rule reads (a map's comparer, how
    /// captured properties collide), compared as written.
    /// </summary>
    private List<Finding> ModelChanges(Model ta, Model tb)
    {
        if (_modelChanges.TryGetValue((ta.Id, tb.Id), out var known))
        {
            return known;
        }

        var a = old.Record("types", ta.Id);
        var b = @new.Record("types", tb.Id);
        var sa = a["shape"] as JsonObject ?? [];
        var sb = b["shape"] as JsonObject ?? [];
        var read = ShapeRead.GetValueOrDefault(ta.Shape.Kind, ["kind"]);
        var ea = sa["extension"] as JsonObject ?? [];
        var eb = sb["extension"] as JsonObject ?? [];
        // an extension that came or went was said by the rule; one that stayed is compared without the value the walk follows
        var extension = Remainder.Same(ea["kind"], eb["kind"]) ? Remainder.Differences(Remainder.Without(ea, "kind", "value"), Remainder.Without(eb, "kind", "value")).Select(c => "additional properties " + c) : [];
        List<Finding> changes = [];
        if (ta.TsName != tb.TsName)
        {
            changes.Add(new Finding(DiffSeverity.Compatible, $"named {tb.TsName} in TypeScript, was {ta.TsName}; {NewCodeOnly}"));
        }

        if (ta.ClrIdentity != tb.ClrIdentity)
        {
            changes.Add(new Finding(DiffSeverity.Compatible, $"the C# type is {tb.ClrIdentity}, was {ta.ClrIdentity}; what is sent and received does not name it"));
        }

        if (ta.Shape is MapShape ma && tb.Shape is MapShape mb && SameComparer(ma, mb))
        {
            sa = Remainder.Without(sa, "comparerId");
            sb = Remainder.Without(sb, "comparerId");
        }

        IEnumerable<string> asWritten =
        [
            .. Remainder.Differences(Remainder.Without(a, "id", "shape", "tsName", "clrIdentity"), Remainder.Without(b, "id", "shape", "tsName", "clrIdentity")),
            .. Remainder.Differences(Remainder.Without(sa, read), Remainder.Without(sb, read)),
            .. extension,
            .. ItemDifferences(sa["properties"], sb["properties"], "name", "property", ["name", "use", "presence"]),
            .. ItemDifferences(sa["members"], sb["members"], "name", "member", ["name", "value", "serializedName"]),
            .. ItemDifferences(sa["variants"], sb["variants"], "tag", "variant", ["tag", "use"]),
        ];
        changes.AddRange(asWritten.Select(c => new Finding(DiffSeverity.Review, c)));
        _modelChanges[(ta.Id, tb.Id)] = changes;
        return changes;
    }

    /// <summary>The comparer of a dictionary goes with the type of its key: another key has another, and one under another id may say the same.</summary>
    private bool SameComparer(MapShape a, MapShape b)
    {
        if (a.ComparerId == b.ComparerId || a.Key.TypeId != b.Key.TypeId)
        {
            return true;
        }

        var ca = old.Record("comparers", a.ComparerId);
        var cb = @new.Record("comparers", b.ComparerId);
        return Remainder.Same(Remainder.Without(ca, "id", "equivalenceId"), Remainder.Without(cb, "id", "equivalenceId")) && !EquivalenceChanges(ca["equivalenceId"], cb["equivalenceId"]).Any();
    }

    /// <summary>For the items both lists have (by the member that names them): the members of each that no rule reads, compared as written.</summary>
    private static IEnumerable<string> ItemDifferences(JsonNode? a, JsonNode? b, string key, string noun, string[] read)
    {
        if (a is not JsonArray listA || b is not JsonArray listB)
        {
            yield break;
        }

        foreach (var itemA in listA.OfType<JsonObject>())
        {
            var name = itemA[key];
            if (listB.OfType<JsonObject>().FirstOrDefault(o => Remainder.Same(o[key], name)) is not { } itemB)
            {
                continue;
            }

            foreach (var change in Remainder.Differences(Remainder.Without(itemA, read), Remainder.Without(itemB, read)))
            {
                yield return $"{noun} {Text(name)}: {change}";
            }
        }
    }
}
