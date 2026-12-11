using System.Text.Json.Nodes;
using Tisilia.Contract;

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

    /// <summary>One walk from a value an operation carries, in one direction.</summary>
    private sealed class Walk(WireDirection direction)
    {
        /// <summary>The JSON forms compared at places no type owns. A contract an exporter writes stays far below it.</summary>
        private int _budget = 20_000;

        public WireDirection Direction => direction;

        /// <summary>True when the server reads the value (a request); false when it writes it (a response).</summary>
        public bool Reads => direction == WireDirection.ServerRead;

        public string Verb => Reads ? "read" : "written";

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
    private readonly Dictionary<(string Old, string New, bool Reads, bool Key), List<Finding>> _codecChanges = [];
    private readonly Dictionary<(string Old, string New), List<string>> _modelChanges = [];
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
        var walk = new Walk(direction);
        Value(walk, a, b, site, key: false, CodecWires(a, b, direction));
        return Distinct(walk.Findings);
    }

    /// <summary>
    /// The same for a value carried as XML. An XML document is its element and attribute names, their namespaces and order and the
    /// forms of their text, so the wires are compared whole: any difference is a different document.
    /// </summary>
    private List<Finding> CompareXmlUse(TypeUse a, TypeUse b, WireDirection direction, string site)
    {
        var walk = new Walk(direction);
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
            walk.Breaking(At(site, b.SemanticNullable ? "may now be null" : "may no longer be null"));
        }

        // another type altogether: there is nothing of the old one to compare it with
        if (ta.Shape.Kind != tb.Shape.Kind)
        {
            walk.Breaking(At(site, $"type changed ({ta.Shape.Kind} {a.TypeId} → {tb.Shape.Kind} {b.TypeId})"));
            return;
        }

        if (ta.Shape is PrimitiveShape pa && tb.Shape is PrimitiveShape pb && pa.PrimitiveId != pb.PrimitiveId)
        {
            walk.Breaking(At(site, $"type changed ({pa.PrimitiveId} → {pb.PrimitiveId})"));
            return;
        }

        var converted = ca.Origin != cb.Origin || ca.BindingId != cb.BindingId;
        if (converted)
        {
            // another converter writes what it writes: the JSON and the rest of the codec are not compared with the old one's
            walk.Breaking(At(site, $"is converted by the {Lower(cb.Origin)} binding {cb.BindingId}, was the {Lower(ca.Origin)} binding {ca.BindingId}"));
            wires = null;
        }
        else if (wires is { } given && ta.Shape is not (PrimitiveShape or EnumShape))
        {
            // a nullable value is `null | wire`: the members are those of the wire inside
            wires = WithoutNull(walk, given, site, nullSaid);
        }

        if (!walk.Values.Add((a.TypeId, a.CodecId, b.TypeId, b.CodecId, key, wires?.Old, wires?.New, single ? site : "")))
        {
            return;
        }

        foreach (var change in converted ? [] : CodecChanges(ca, cb, walk.Reads, key))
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
            walk.Review($"{type}: {change}");
        }

        switch (ta.Shape, tb.Shape)
        {
            case (PrimitiveShape, PrimitiveShape):
                Json(walk, wires, site, nullSaid);
                break;
            case (EnumShape ea, EnumShape eb):
                // an enum whose values differ in a breaking way is written differently for that reason
                if (!CompareEnums(walk, type, ea, eb))
                {
                    Json(walk, wires, site, nullSaid);
                }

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
            case (UnionShape ua, UnionShape ub):
                CompareUnions(walk, type, ua, ub, wires, nullSaid);
                break;
            case (ObjectShape oa, ObjectShape ob):
                CompareObjects(walk, type, oa, ob, wires, nullSaid);
                break;
        }
    }

    private void Json(Walk walk, (string Old, string New)? wires, string place, bool nullSaid)
    {
        if (wires is { } w)
        {
            Form(walk, w.Old, w.New, place, "", nullSaid);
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
    private List<Finding> CodecChanges(Codec ca, Codec cb, bool reads, bool key)
    {
        if (_codecChanges.TryGetValue((ca.Id, cb.Id, reads, key), out var known))
        {
            return known;
        }

        var changes = new List<Finding>();
        var a = CodecView(old.Record("codecs", ca.Id), reads, key);
        var b = CodecView(@new.Record("codecs", cb.Id), reads, key);
        if (key)
        {
            // the text a key is written as: another grammar is another key
            var name = reads ? "requestKey" : "responseKey";
            var ga = a["capabilities"]?[name]?["grammarId"];
            var gb = b["capabilities"]?[name]?["grammarId"];
            if (!Remainder.Same(ga, gb))
            {
                changes.Add(new Finding(DiffSeverity.Breaking, $"{(reads ? "read" : "written")} as {Text(gb)}, was {Text(ga)}"));
            }

            (a["capabilities"]?[name] as JsonObject)?.Remove("grammarId");
            (b["capabilities"]?[name] as JsonObject)?.Remove("grammarId");
        }

        changes.AddRange(Remainder.Differences(a, b).Select(c => new Finding(DiffSeverity.Review, "codec " + c)));
        // the codecs it says it is built on, apart from the codecs of its type's members, which the walk follows
        var builtOnA = BuiltOn(old, ca);
        var builtOnB = BuiltOn(@new, cb);
        if (!builtOnA.SequenceEqual(builtOnB, StringComparer.Ordinal))
        {
            changes.Add(new Finding(DiffSeverity.Review, $"codec dependencies other than its members' codecs: [{string.Join(", ", builtOnA)}] → [{string.Join(", ", builtOnB)}]"));
        }

        _codecChanges[(ca.Id, cb.Id, reads, key)] = changes;
        return changes;
    }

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
        // its id and type are the ones walked; origin and binding have a rule, and so have the dependencies
        var view = Remainder.Without(record, "id", "typeId", "origin", "bindingId", "dependencies");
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
                walk.Breaking($"{type}: variant '{v.Tag}' removed");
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
            walk.Breaking($"{type}: variant '{v.Tag}' added");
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

    /// <summary>True when a difference breaks: the enum's JSON form then differs for that reason, and is not compared again.</summary>
    private static bool CompareEnums(Walk walk, string type, EnumShape a, EnumShape b)
    {
        var before = walk.Findings.Count;
        if (a.UnderlyingPrimitiveId != b.UnderlyingPrimitiveId)
        {
            walk.Breaking($"{type}: underlying type {a.UnderlyingPrimitiveId} → {b.UnderlyingPrimitiveId}");
        }

        if (a.Flags != b.Flags)
        {
            walk.Breaking($"{type}: {(b.Flags ? "now" : "no longer")} a flags enum");
        }

        if (a.AllowUndefinedInteger != b.AllowUndefinedInteger)
        {
            walk.Breaking($"{type}: integers without a member are {(b.AllowUndefinedInteger ? "now" : "no longer")} values");
        }

        // the domain is the integers or the names: a client holding one never holds the other
        if ((a.NameDomain == true) != (b.NameDomain == true))
        {
            walk.Breaking($"{type}: its values are now {(b.NameDomain == true ? "the names" : "the integers")}");
        }

        foreach (var m in a.Members)
        {
            var n = b.Members.FirstOrDefault(x => x.Name == m.Name);
            if (n is null)
            {
                walk.Breaking($"{type}: member '{m.Name}' removed");
            }
            else if (n.Value != m.Value)
            {
                walk.Breaking($"{type}: member '{m.Name}' value {m.Value} → {n.Value}");
            }
            else if (n.SerializedName != m.SerializedName)
            {
                walk.Breaking($"{type}: member '{m.Name}' is written as '{n.SerializedName ?? n.Name}', was '{m.SerializedName ?? m.Name}'");
            }
        }

        var breaks = walk.Findings.Count > before;
        foreach (var n in b.Members.Where(n => !a.Members.Any(m => m.Name == n.Name)))
        {
            // a client that takes any integer of the underlying type already holds the new member's value
            if (a.AllowUndefinedInteger)
            {
                walk.Compatible($"{type}: member '{n.Name}' added");
            }
            else
            {
                walk.Breaking($"{type}: member '{n.Name}' added");
                breaks = true;
            }
        }

        return breaks;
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
                    walk.Breaking($"{type}: property '{pa.Name}' removed");
                }
                else if (!known)
                {
                    walk.Review($"{type}: property '{pa.Name}' removed");
                }
                else if (wb!.Additional is RejectAdditional)
                {
                    walk.Breaking($"{type}: property '{pa.Name}' removed, and the server refuses a property it does not read");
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
            if (walk.Reads)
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
            walk.Breaking($"{type}: additional properties are {(eb is null ? "no longer" : "now")} kept");
        }

        if (known)
        {
            ObjectForm(walk, type, "", wa!, wb!, said, followed, additionalFollowed);
            Leftovers(walk, wires!.Value.Old, wires.Value.New, type);
        }
        else
        {
            // a converter that writes the type as something else than an object of its properties
            Json(walk, wires, type, nullSaid);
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

    /// <summary>The members of a type no rule reads (its names, a map's comparer, how captured properties collide): compared as written.</summary>
    private List<string> ModelChanges(Model ta, Model tb)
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
        List<string> changes =
        [
            .. Remainder.Differences(Remainder.Without(a, "id", "shape"), Remainder.Without(b, "id", "shape")),
            .. Remainder.Differences(Remainder.Without(sa, read), Remainder.Without(sb, read)),
            .. extension,
            .. ItemDifferences(sa["properties"], sb["properties"], "name", "property", ["name", "use", "presence"]),
            .. ItemDifferences(sa["members"], sb["members"], "name", "member", ["name", "value", "serializedName"]),
            .. ItemDifferences(sa["variants"], sb["variants"], "tag", "variant", ["tag", "use"]),
        ];
        _modelChanges[(ta.Id, tb.Id)] = changes;
        return changes;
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
