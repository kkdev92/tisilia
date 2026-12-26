using System.Text.Json.Nodes;
using Tisilia.Contract;
using Tisilia.Generator.Canonical;
using Tisilia.Generator.Validation;

namespace Tisilia.Generator.Diff;

/// <summary>
/// One of the two contracts of a comparison: the index the rules read, and the document as it was written, from which the
/// comparison takes the members no rule reads.
/// </summary>
internal sealed class ContractSide
{
    private readonly Dictionary<(string Registry, string Id), JsonObject> _records = [];

    public ContractSide(JsonObject root, ContractIndex index)
    {
        Root = root;
        Index = index;
        foreach (var registry in TisiliaHash.SortedRegistries)
        {
            foreach (var record in (root[registry] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (record["id"] is { } id && id.GetValueKind() == System.Text.Json.JsonValueKind.String)
                {
                    _records.TryAdd((registry, id.GetValue<string>()), record);
                }
            }
        }
    }

    public JsonObject Root { get; }

    public ContractIndex Index { get; }

    /// <summary>The record as written; an empty object for an id the registry does not have.</summary>
    public JsonObject Record(string registry, string id) => _records.TryGetValue((registry, id), out var record) ? record : [];

    public IEnumerable<string> Ids(string registry) => _records.Keys.Where(k => k.Registry == registry).Select(k => k.Id);

    /// <summary>The wire a codec reads or writes a value as in the direction; null when the codec has no such capability.</summary>
    public string? WireOf(Codec codec, WireDirection direction)
        => (direction == WireDirection.ServerRead ? codec.Capabilities.Request : codec.Capabilities.Response)?.Wire.WireId;

    /// <summary>
    /// The wire of a value without its null: a nullable value is <c>null | wire</c>, two branches of which one is null, and the
    /// rules about the value's own form apply to the other.
    /// </summary>
    public string Unwrapped(string wireId)
        => Index.Wires.TryGetValue(wireId, out var wire) && wire.Shape is TokenUnionWire { Branches.Count: 2 } union && union.Branches.Count(b => b.Token == JsonToken.Null) == 1
            ? union.Branches.First(b => b.Token != JsonToken.Null).Wire.WireId
            : wireId;

    /// <summary>Whether two wires are the same form, whatever their ids.</summary>
    public bool SameWire(string a, string b) => a == b || Remainder.Same(Remainder.Without(Record("wires", a), "id"), Remainder.Without(Record("wires", b), "id"));

    public Model? Type(string id) => Index.Types.GetValueOrDefault(id);

    public bool Has((string Registry, string Id) key) => _records.ContainsKey(key);

    public IEnumerable<(string Registry, string Id)> Keys => _records.Keys;

    /// <summary>
    /// What the operations read or write through, in the direction they do. The types of the values they carry and of the
    /// members of those values; of the codec of each, the members all its uses share (the part <c>""</c>) and the capability
    /// of the use (<c>request</c> or <c>response</c>, the key capability for the key of a dictionary, and what a request is
    /// typed into); and the wire that capability names, with the wires inside it. The comparison of the operations follows
    /// exactly these: the rest of the types, the wires and the codecs is compared by id.
    /// </summary>
    public IReadOnlySet<(string Registry, string Id, string Part)> Used => _used ??= FindUsed();

    private HashSet<(string Registry, string Id, string Part)>? _used;

    private HashSet<(string Registry, string Id, string Part)> FindUsed()
    {
        var used = new HashSet<(string Registry, string Id, string Part)>();
        var seen = new HashSet<(string TypeId, string CodecId, WireDirection Direction, bool Key)>();
        foreach (var operation in Index.Operations.Values)
        {
            foreach (var parameter in operation.Parameters)
            {
                Use(parameter.Use, WireDirection.ServerRead, key: false);
            }

            switch (operation.RequestBody)
            {
                case JsonRequestBody json:
                    Use(json.Use, WireDirection.ServerRead, key: false);
                    break;
                case XmlRequestBody xml:
                    Use(xml.Use, WireDirection.ServerRead, key: false);
                    break;
                case FormRequestBody form:
                    Fields(form.Fields);
                    break;
            }

            foreach (var response in operation.Responses)
            {
                var use = response.Body switch
                {
                    JsonResponseBody json => json.Use,
                    TextResponseBody text => text.Use,
                    SseResponseBody sse => sse.Use,
                    XmlResponseBody xml => xml.Use,
                    _ => null,
                };
                if (use is not null)
                {
                    Use(use, WireDirection.ServerWrite, key: false);
                }
            }
        }

        return used;

        void Fields(IReadOnlyList<FormField> fields)
        {
            foreach (var field in fields)
            {
                if (field.Use is not null)
                {
                    Use(field.Use, WireDirection.ServerRead, key: false);
                }

                if (field.KeyUse is not null)
                {
                    Use(field.KeyUse, WireDirection.ServerRead, key: false);
                }

                if (field.Fields is not null)
                {
                    Fields(field.Fields);
                }
            }
        }

        void Use(TypeUse use, WireDirection direction, bool key)
        {
            if (!seen.Add((use.TypeId, use.CodecId, direction, key)))
            {
                return;
            }

            var reads = direction == WireDirection.ServerRead;
            used.Add(("codecs", use.CodecId, ""));
            used.Add(("codecs", use.CodecId, key ? (reads ? "requestKey" : "responseKey") : (reads ? "request" : "response")));
            if (reads && !key)
            {
                used.Add(("codecs", use.CodecId, "requestInput"));
            }

            // a key is the text of its key capability: it has no wire
            if (!key && Index.Codecs.TryGetValue(use.CodecId, out var codec) && WireOf(codec, direction) is { } wire)
            {
                Wire(wire);
            }

            used.Add(("types", use.TypeId, ""));
            switch (Index.Types.GetValueOrDefault(use.TypeId)?.Shape)
            {
                case ObjectShape obj:
                    foreach (var property in obj.Properties)
                    {
                        Use(property.Use, direction, key: false);
                    }

                    if (obj.Extension is CaptureExtension capture)
                    {
                        Use(capture.Value, direction, key: false);
                    }

                    break;
                case ArrayShape array:
                    Use(array.Element, direction, key: false);
                    break;
                case MapShape map:
                    Use(map.Key, direction, key: true);
                    Use(map.Value, direction, key: false);
                    break;
                case BrandShape brand:
                    Use(brand.Base, direction, key);
                    break;
                case UnionShape union:
                    foreach (var variant in union.Variants)
                    {
                        Use(variant.Use, direction, key: false);
                    }

                    break;
            }
        }

        // a wire names the wires inside it by `wireId`, whatever its kind
        void Wire(string id)
        {
            if (!used.Add(("wires", id, "")))
            {
                return;
            }

            var pending = new Stack<JsonNode>();
            pending.Push(Record("wires", id));
            while (pending.TryPop(out var node))
            {
                if (node is JsonObject o)
                {
                    if (o["wireId"] is { } inner && inner.GetValueKind() == System.Text.Json.JsonValueKind.String)
                    {
                        Wire(inner.GetValue<string>());
                    }

                    foreach (var (_, member) in o)
                    {
                        if (member is not null)
                        {
                            pending.Push(member);
                        }
                    }
                }
                else if (node is JsonArray a)
                {
                    foreach (var item in a)
                    {
                        if (item is not null)
                        {
                            pending.Push(item);
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// The records no operation refers to, directly or through another record. A text anywhere in a record that is the id of a
    /// record counts as a reference to it, so a record is never taken for unreferenced because of how it is referred to.
    /// </summary>
    public Dictionary<(string Registry, string Id), JsonObject> Unreferenced()
    {
        var byId = _records.Keys.ToLookup(k => k.Id, StringComparer.Ordinal);
        var reached = new HashSet<(string Registry, string Id)>();
        var pending = new Stack<JsonNode>();
        foreach (var key in _records.Keys.Where(k => k.Registry == "operations"))
        {
            reached.Add(key);
            pending.Push(_records[key]);
        }

        while (pending.TryPop(out var node))
        {
            switch (node)
            {
                case JsonObject o:
                    foreach (var (_, member) in o)
                    {
                        if (member is not null)
                        {
                            pending.Push(member);
                        }
                    }

                    break;
                case JsonArray a:
                    foreach (var item in a)
                    {
                        if (item is not null)
                        {
                            pending.Push(item);
                        }
                    }

                    break;
                default:
                    if (node.GetValueKind() == System.Text.Json.JsonValueKind.String)
                    {
                        foreach (var key in byId[node.GetValue<string>()])
                        {
                            if (reached.Add(key))
                            {
                                pending.Push(_records[key]);
                            }
                        }
                    }

                    break;
            }
        }

        return _records.Where(p => !reached.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value);
    }
}
