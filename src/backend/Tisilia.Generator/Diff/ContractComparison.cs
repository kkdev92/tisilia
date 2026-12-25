using System.Text.Json;
using System.Text.Json.Nodes;
using Tisilia.Contract;
using Tisilia.Generator.Canonical;

namespace Tisilia.Generator.Diff;

internal enum DiffSeverity
{
    Breaking,
    Compatible,
    Review,
}

/// <summary>One difference found in a value: how it counts, and what changed, said the same way wherever the type is used.</summary>
internal readonly record struct Finding(DiffSeverity Severity, string Cause);

/// <summary>
/// The comparison of two contracts. It reads every member of every record an operation reads or writes through: the members
/// with a rule are classified by it, and the others are compared as they are written, a difference being <c>review-required</c>.
/// What no operation uses is compared by id, and a difference there is <c>review-required</c> as well.
/// </summary>
internal sealed partial class ContractComparison(ContractSide old, ContractSide @new)
{
    // The members of each record that a rule below reads or that the comparison follows; every other member is compared as written.
    private static readonly string[] DocumentRead = [.. TisiliaHash.SortedRegistries, "semanticHash", "documentation"];
    private static readonly string[] OperationRead = ["id", "method", "route", "routePlan", "parameters", "requestBody", "responses"];
    private static readonly string[] ParameterRead = ["name", "location", "use", "presence"];

    private readonly List<DiffEntry> _breaking = [];
    private readonly List<DiffEntry> _compatible = [];
    private readonly List<DiffEntry> _review = [];

    public DiffResult Run()
    {
        foreach (var change in Remainder.Differences(Remainder.Without(old.Root, DocumentRead), Remainder.Without(@new.Root, DocumentRead)))
        {
            Add(DiffSeverity.Review, "contract-changed", old.Index.Document.ApiId, "", change);
        }

        var renamed = RenamedOperations();
        foreach (var (id, oldOp) in old.Index.Operations)
        {
            if (@new.Index.Operations.TryGetValue(id, out var newOp))
            {
                CompareOperation(oldOp, newOp);
            }
            else if (renamed.TryGetValue(id, out var other))
            {
                Add(DiffSeverity.Compatible, "operation-changed", id, "", $"operation is now named '{other.Id}'; {NewCodeOnly}");
                CompareOperation(oldOp, other);
            }
            else
            {
                Add(DiffSeverity.Breaking, "operation-removed", id, "", "operation removed");
            }
        }

        foreach (var id in @new.Index.Operations.Keys.Except(old.Index.Operations.Keys, StringComparer.Ordinal).Except(renamed.Values.Select(o => o.Id), StringComparer.Ordinal))
        {
            Add(DiffSeverity.Compatible, "operation-added", id, "", "operation added");
        }

        CompareRegistries();
        CompareUnused();
        return new DiffResult(old.Index.Document.SemanticHash, @new.Index.Document.SemanticHash, _breaking, _compatible, _review);
    }

    /// <summary>
    /// Lists one difference of the operation or record <paramref name="id"/>. The cause is the change itself, said the same way
    /// wherever it is found, and the place is where in the operation it was found; the message says both, unless one is given
    /// (the sentences entries had before they had a cause keep their wording).
    /// </summary>
    private void Add(DiffSeverity severity, string kind, string id, string place, string cause, string? message = null)
    {
        // a cause that starts with the place (a change to the body itself) names it: the place is not said twice
        if (cause.StartsWith(place, StringComparison.Ordinal))
        {
            place = "";
        }

        (severity switch
        {
            DiffSeverity.Breaking => _breaking,
            DiffSeverity.Compatible => _compatible,
            _ => _review,
        }).Add(new DiffEntry(kind, id, message ?? (place.Length == 0 ? cause : place + ": " + cause)) { Place = place, Cause = cause });
    }

    private void AddFindings(IEnumerable<Finding> findings, string kind, string id, string place)
    {
        foreach (var finding in findings)
        {
            Add(finding.Severity, kind, id, place, finding.Cause);
        }
    }

    private void AddRemainder(JsonObject a, JsonObject b, string kind, string id, string place)
    {
        foreach (var change in Remainder.Differences(a, b))
        {
            Add(DiffSeverity.Review, kind, id, place, change);
        }
    }

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, TisiliaJson.Options);

    private static string Lower<T>(T value)
        where T : struct, Enum
        => JsonSerializer.Serialize(value, TisiliaJson.Options).Trim('"');

    /// <summary>The record with the given id in a list of a record, as written (a parameter or a response of an operation).</summary>
    private static JsonObject Child(JsonObject record, string list, string id)
        => (record[list] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(o => o["id"] is { } v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() == id) ?? [];

    /// <summary>
    /// The operations of the old contract that the new one has under another id, by the old id. A request holds the method and the
    /// route of an operation and not its id: an operation that takes the requests of one that is gone is that one, renamed.
    /// </summary>
    private Dictionary<string, Operation> RenamedOperations()
    {
        var renamed = new Dictionary<string, Operation>(StringComparer.Ordinal);
        var added = @new.Index.Operations.Values.Where(o => !old.Index.Operations.ContainsKey(o.Id)).ToList();
        foreach (var sameRoute in new[] { true, false })
        {
            foreach (var gone in old.Index.Operations.Values.Where(o => !@new.Index.Operations.ContainsKey(o.Id) && !renamed.ContainsKey(o.Id)))
            {
                if (added.Find(o => o.Method == gone.Method && (sameRoute ? o.Route == gone.Route : RouteFitOf(gone, o).Severity != DiffSeverity.Breaking)) is { } other)
                {
                    renamed[gone.Id] = other;
                    added.Remove(other);
                }
            }
        }

        return renamed;
    }

    /// <summary>The id of a parameter or of a response case without that of its operation, which it starts with.</summary>
    private static string Local(Operation operation, string id) => id.StartsWith(operation.Id + ".", StringComparison.Ordinal) ? id[(operation.Id.Length + 1)..] : id;

    private void CompareOperation(Operation a, Operation b)
    {
        var id = a.Id;
        var samePlace = CompareRoutes(id, a, b);
        var rawA = old.Record("operations", a.Id);
        var rawB = @new.Record("operations", b.Id);
        // tags, pipeline bindings, the security policy: what they mean for a caller is not inferred here
        AddRemainder(Remainder.Without(rawA, OperationRead), Remainder.Without(rawB, OperationRead), "operation-changed", id, "");
        CompareParameters(id, a, b, rawA, rawB, samePlace);
        CompareRequestBody(id, a.RequestBody, b.RequestBody, rawA["requestBody"] as JsonObject ?? [], rawB["requestBody"] as JsonObject ?? []);
        CompareResponses(id, a, b, rawA, rawB);
    }

    private void CompareRequestBody(string id, RequestBody a, RequestBody b, JsonObject rawA, JsonObject rawB)
    {
        const string place = "request body";
        switch (a, b)
        {
            case (NoRequestBody, NoRequestBody):
                break;
            case (XmlRequestBody ox, XmlRequestBody nx):
            {
                CompareMediaTypes("body-changed", id, "", "XML request body media type", ox.MediaType, nx.MediaType);
                if (ox.Root != nx.Root)
                {
                    Add(DiffSeverity.Breaking, "body-changed", id, "", $"XML request body root element {XmlName(ox.Root)} → {XmlName(nx.Root)}");
                }

                Presences(id, ox.Presence, nx.Presence);
                if (nx.MaxDepth != ox.MaxDepth)
                {
                    Add(nx.MaxDepth < ox.MaxDepth ? DiffSeverity.Breaking : DiffSeverity.Compatible, "body-changed", id, "", $"XML request body depth the server reads {ox.MaxDepth} → {nx.MaxDepth}");
                }

                AddFindings(CompareXmlUse(ox.Use, nx.Use, WireDirection.ServerRead, place), "body-changed", id, place);
                AddRemainder(Remainder.Without(rawA, "kind", "mediaType", "root", "use", "presence", "maxDepth"), Remainder.Without(rawB, "kind", "mediaType", "root", "use", "presence", "maxDepth"), "body-changed", id, place);
                break;
            }

            case (NoRequestBody, XmlRequestBody nx):
                Add(nx.Presence == Presence.Required ? DiffSeverity.Breaking : DiffSeverity.Compatible, "body-added", id, "", "XML request body added");
                break;
            case (XmlRequestBody, NoRequestBody):
                Add(DiffSeverity.Review, "body-removed", id, "", "XML request body removed");
                break;
            case (XmlRequestBody, _):
            case (_, XmlRequestBody):
                Add(DiffSeverity.Breaking, "body-changed", id, "", "request body encoding changed");
                break;
            case (FormRequestBody oldForm, FormRequestBody newForm):
                CompareFormBodies(id, oldForm, newForm, rawA, rawB);
                break;
            case (NoRequestBody, FormRequestBody nf):
                Add(nf.Presence == Presence.Required ? DiffSeverity.Breaking : DiffSeverity.Compatible, "body-added", id, "", "form request body added");
                break;
            case (FormRequestBody, NoRequestBody):
                Add(DiffSeverity.Review, "body-removed", id, "", "form request body removed");
                break;
            case (FormRequestBody, _):
            case (_, FormRequestBody):
                Add(DiffSeverity.Breaking, "body-changed", id, "", "form request encoding changed");
                break;
            case (NoRequestBody, BinaryRequestBody nb):
                Add(nb.Presence == Presence.Required ? DiffSeverity.Breaking : DiffSeverity.Compatible, "body-added", id, "", "raw request body added");
                break;
            case (BinaryRequestBody, NoRequestBody):
                Add(DiffSeverity.Review, "body-removed", id, "", "raw request body removed");
                break;
            case (BinaryRequestBody ob, BinaryRequestBody nb):
                CompareMediaTypes("body-changed", id, "", "raw request media type", ob.MediaType, nb.MediaType);
                Presences(id, ob.Presence, nb.Presence);
                AddRemainder(Remainder.Without(rawA, "kind", "mediaType", "presence"), Remainder.Without(rawB, "kind", "mediaType", "presence"), "body-changed", id, place);
                break;
            case (BinaryRequestBody, JsonRequestBody):
            case (JsonRequestBody, BinaryRequestBody):
                Add(DiffSeverity.Breaking, "body-changed", id, "", "request body encoding changed");
                break;
            case (NoRequestBody, JsonRequestBody nb):
                Add(nb.Presence == Presence.Required ? DiffSeverity.Breaking : DiffSeverity.Compatible, "body-added", id, "", "request body added");
                break;
            case (JsonRequestBody, NoRequestBody):
                Add(DiffSeverity.Review, "body-removed", id, "", "request body removed");
                break;
            case (JsonRequestBody ob, JsonRequestBody nb):
                // the client sends the media type the contract names: a server that reads another refuses the old one
                CompareMediaTypes("body-changed", id, "", "request body media type", ob.MediaType, nb.MediaType);
                Presences(id, ob.Presence, nb.Presence);
                AddFindings(CompareUse(ob.Use, nb.Use, WireDirection.ServerRead, place), "body-changed", id, place);
                // the serializer profile the server reads it with
                AddRemainder(Remainder.Without(rawA, "kind", "mediaType", "use", "presence"), Remainder.Without(rawB, "kind", "mediaType", "use", "presence"), "body-changed", id, place);
                break;
        }
    }

    /// <summary>A body a request had to carry may now be left out; one it could leave out and now has to carry breaks the callers that left it out.</summary>
    private void Presences(string id, Presence a, Presence b)
    {
        if (a == Presence.Optional && b == Presence.Required)
        {
            Add(DiffSeverity.Breaking, "body-changed", id, "", "request body became required");
        }
        else if (a == Presence.Required && b == Presence.Optional)
        {
            Add(DiffSeverity.Compatible, "body-changed", id, "", "request body became optional");
        }
    }

    private static string XmlName(XmlElementName name) => name.Namespace is null ? name.Name : $"{{{name.Namespace}}}{name.Name}";
}
