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
    // a parameter is found by its name and location; a response case by its id
    private static readonly string[] ParameterRead = ["name", "location", "use", "presence"];
    private static readonly string[] ResponseRead = ["id", "status", "body", "hydration", "exposedHeaders"];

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

    private readonly List<DiffEntry> _breaking = [];
    private readonly List<DiffEntry> _compatible = [];
    private readonly List<DiffEntry> _review = [];

    public DiffResult Run()
    {
        foreach (var change in Remainder.Differences(Remainder.Without(old.Root, DocumentRead), Remainder.Without(@new.Root, DocumentRead)))
        {
            Add(DiffSeverity.Review, "contract-changed", old.Index.Document.ApiId, "", change);
        }

        foreach (var (id, oldOp) in old.Index.Operations)
        {
            if (!@new.Index.Operations.TryGetValue(id, out var newOp))
            {
                Add(DiffSeverity.Breaking, "operation-removed", id, "", "operation removed");
                continue;
            }

            CompareOperation(id, oldOp, newOp);
        }

        foreach (var id in @new.Index.Operations.Keys.Except(old.Index.Operations.Keys, StringComparer.Ordinal))
        {
            Add(DiffSeverity.Compatible, "operation-added", id, "", "operation added");
        }

        CompareRegistries();
        CompareUnused();
        return new DiffResult(old.Index.Document.SemanticHash, @new.Index.Document.SemanticHash, _breaking, _compatible, _review);
    }

    /// <summary>
    /// What the comparison of the operations does not reach. No operation reads or writes anything through it, and it is still
    /// part of the contract and of its hash: what was added, removed or changed there is said, for a reader to say what it is for.
    /// </summary>
    private void CompareUnused()
    {
        var unreferencedOld = old.Unreferenced();
        var unreferencedNew = @new.Unreferenced();
        var whole = WholeRegistries.Select(r => r.Registry).ToHashSet(StringComparer.Ordinal);
        var unused = new List<string>();
        foreach (var key in old.Keys.Union(@new.Keys).Where(k => k.Registry != "operations").OrderBy(k => k.Registry, StringComparer.Ordinal).ThenBy(k => k.Id, StringComparer.Ordinal))
        {
            if (!old.Has(key) || !@new.Has(key))
            {
                // a record one contract has comes or goes with what refers to it, and is said there: unless nothing does
                if ((old.Has(key) ? unreferencedOld : unreferencedNew).ContainsKey(key))
                {
                    unused.Add($"{key.Registry} '{key.Id}'");
                }

                continue;
            }

            // the records of these registries that both contracts have were compared whole
            if (whole.Contains(key.Registry))
            {
                continue;
            }

            // of a record both have: the parts no operation reads or writes through in one contract or in the other
            foreach (var (part, before, after) in Parts(key.Registry, old.Record(key.Registry, key.Id), @new.Record(key.Registry, key.Id)))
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
            var listed = unused.Count <= 5 ? string.Join(", ", unused) : string.Join(", ", unused.Take(5)) + $" and {unused.Count - 5} more";
            Add(DiffSeverity.Review, "contract-changed", old.Index.Document.ApiId, "", $"records, or parts of them, that no operation uses were added, removed or changed: {listed}");
        }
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

        yield return ("", Remainder.Without(a, "capabilities"), Remainder.Without(b, "capabilities"));
        var capabilitiesA = a["capabilities"] as JsonObject ?? [];
        var capabilitiesB = b["capabilities"] as JsonObject ?? [];
        foreach (var name in capabilitiesA.Select(p => p.Key).Union(capabilitiesB.Select(p => p.Key), StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            yield return (name, capabilitiesA[name], capabilitiesB[name]);
        }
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

    private void CompareOperation(string id, Operation a, Operation b)
    {
        if (a.Method != b.Method || a.Route != b.Route || Json(a.RoutePlan) != Json(b.RoutePlan))
        {
            Add(DiffSeverity.Breaking, "route-changed", id, "", $"{a.Method} {a.Route} → {b.Method} {b.Route}");
        }

        var rawA = old.Record("operations", id);
        var rawB = @new.Record("operations", id);
        // tags, pipeline bindings, the security policy: what they mean for a caller is not inferred here
        AddRemainder(Remainder.Without(rawA, OperationRead), Remainder.Without(rawB, OperationRead), "operation-changed", id, "");
        CompareParameters(id, a, b, rawA, rawB);
        CompareRequestBody(id, a.RequestBody, b.RequestBody, rawA["requestBody"] as JsonObject ?? [], rawB["requestBody"] as JsonObject ?? []);
        CompareResponses(id, a, b, rawA, rawB);
    }

    private void CompareParameters(string id, Operation a, Operation b, JsonObject rawA, JsonObject rawB)
    {
        foreach (var p in a.Parameters)
        {
            var np = b.Parameters.FirstOrDefault(x => x.Name == p.Name && x.Location == p.Location);
            if (np is null)
            {
                Add(DiffSeverity.Compatible, "parameter-removed", id, "", $"parameter '{p.Name}' removed (clients may still send it only if the server ignores it — review)");
                Add(DiffSeverity.Review, "parameter-removed", id, "", $"parameter '{p.Name}' removed");
                continue;
            }

            var place = $"parameter '{p.Name}'";
            if (p.Presence == Presence.Optional && np.Presence == Presence.Required)
            {
                Add(DiffSeverity.Breaking, "parameter-required", id, "", $"parameter '{p.Name}' became required");
            }
            else if (p.Presence == Presence.Required && np.Presence == Presence.Optional)
            {
                Add(DiffSeverity.Compatible, "parameter-changed", id, "", $"parameter '{p.Name}' became optional");
            }

            foreach (var finding in CompareUse(p.Use, np.Use, WireDirection.ServerRead, place))
            {
                Add(finding.Severity, finding.Severity == DiffSeverity.Breaking ? "parameter-type-changed" : "parameter-changed", id, place, finding.Cause);
            }

            // the binder it is written with, the default the server uses when it is left out
            AddRemainder(Remainder.Without(Child(rawA, "parameters", p.Id), ParameterRead), Remainder.Without(Child(rawB, "parameters", np.Id), ParameterRead), "parameter-changed", id, place);
        }

        foreach (var np in b.Parameters.Where(x => !a.Parameters.Any(p => p.Name == x.Name && p.Location == x.Location)))
        {
            var required = np.Presence == Presence.Required;
            Add(required ? DiffSeverity.Breaking : DiffSeverity.Compatible, "parameter-added", id, "", $"parameter '{np.Name}' added ({(required ? "required" : "optional")})");
        }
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
                if (ox.MediaType != nx.MediaType)
                {
                    Add(DiffSeverity.Breaking, "body-changed", id, "", $"XML request body media type {ox.MediaType} → {nx.MediaType}");
                }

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
            {
                // every member of a form and of its fields says how the client writes it: any difference is a different request
                if (!Remainder.Same(rawA, rawB))
                {
                    Add(DiffSeverity.Breaking, "body-changed", id, "", "form field or encoding contract changed: " + Remainder.Describe("form", rawA, rawB));
                }

                CompareFormFields(id, oldForm.Fields, newForm.Fields, "form field");
                break;
            }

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
                if (ob.MediaType != nb.MediaType)
                {
                    Add(DiffSeverity.Breaking, "body-changed", id, "", $"raw request media type {ob.MediaType} → {nb.MediaType}");
                }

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
                if (ob.MediaType != nb.MediaType)
                {
                    Add(DiffSeverity.Breaking, "body-changed", id, "", $"request body media type {ob.MediaType} → {nb.MediaType}");
                }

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

    /// <summary>The values of the fields both forms have, at every depth: the fields themselves were compared as written.</summary>
    private void CompareFormFields(string id, IReadOnlyList<FormField> a, IReadOnlyList<FormField> b, string place)
    {
        foreach (var field in a)
        {
            if (b.FirstOrDefault(n => n.Name == field.Name) is not { } next)
            {
                continue;
            }

            var here = $"{place} '{field.Name}'";
            if (field.Use is not null && next.Use is not null)
            {
                AddFindings(CompareUse(field.Use, next.Use, WireDirection.ServerRead, here), "body-changed", id, here);
            }

            if (field.KeyUse is not null && next.KeyUse is not null)
            {
                AddFindings(CompareUse(field.KeyUse, next.KeyUse, WireDirection.ServerRead, here + " key"), "body-changed", id, here);
            }

            if (field.Fields is not null && next.Fields is not null)
            {
                CompareFormFields(id, field.Fields, next.Fields, here + " field");
            }
        }
    }

    private void CompareResponses(string id, Operation a, Operation b, JsonObject rawA, JsonObject rawB)
    {
        foreach (var r in a.Responses)
        {
            var nr = b.Responses.FirstOrDefault(x => x.Id == r.Id);
            var place = $"response case '{r.Id}'";
            if (nr is null)
            {
                Add(DiffSeverity.Breaking, "response-removed", id, place, "response case removed", $"{place} removed");
                continue;
            }

            var rawR = Child(rawA, "responses", r.Id);
            var rawN = Child(rawB, "responses", nr.Id);
            if (r.Status != nr.Status)
            {
                Add(DiffSeverity.Breaking, "response-changed", id, place, $"status {r.Status} → {nr.Status}");
            }

            if (r.Body.Kind != nr.Body.Kind)
            {
                Add(DiffSeverity.Breaking, "response-changed", id, place, $"body {r.Body.Kind} → {nr.Body.Kind}");
            }
            else
            {
                CompareResponseBody(id, place, r.Body, nr.Body, rawR["body"] as JsonObject ?? [], rawN["body"] as JsonObject ?? []);
            }

            if (r.Hydration != nr.Hydration)
            {
                Add(DiffSeverity.Review, "hydration-changed", id, place, "hydration changed", $"{place} hydration changed");
            }

            // Header names are case-insensitive and their order has no meaning. A removed header can break a caller's
            // concurrency/retry handling; newly exposed values also enter browser-safe hydration envelopes and need review.
            var oldHeaders = r.ExposedHeaders.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var newHeaders = nr.ExposedHeaders.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var header in oldHeaders.Except(newHeaders, StringComparer.OrdinalIgnoreCase).Select(h => h.ToLowerInvariant()).Order(StringComparer.Ordinal))
            {
                var cause = $"no longer exposes header '{header}'";
                Add(DiffSeverity.Breaking, "response-header-removed", id, place, cause, $"{place} {cause}");
            }

            foreach (var header in newHeaders.Except(oldHeaders, StringComparer.OrdinalIgnoreCase).Select(h => h.ToLowerInvariant()).Order(StringComparer.Ordinal))
            {
                var cause = $"exposes header '{header}'; review its data and browser-safe hydration policy";
                Add(DiffSeverity.Review, "response-header-added", id, place, cause, $"{place} {cause}");
            }

            // the result adapter that writes it
            AddRemainder(Remainder.Without(rawR, ResponseRead), Remainder.Without(rawN, ResponseRead), "response-changed", id, place);
        }

        foreach (var nr in b.Responses.Where(x => !a.Responses.Any(r => r.Id == x.Id)))
        {
            const string cause = "response case added; old clients classify it as unexpected-response";
            Add(DiffSeverity.Review, "response-added", id, $"response case '{nr.Id}'", cause, $"response case '{nr.Id}' added; old clients classify it as unexpected-response");
        }
    }

    private void CompareResponseBody(string id, string place, ResponseBody a, ResponseBody b, JsonObject rawA, JsonObject rawB)
    {
        // a client picks the case of a response by its status and media type: a server that answers with another type is not understood
        if (rawA["mediaType"] is { } oldMedia && rawB["mediaType"] is { } newMedia && !Remainder.Same(oldMedia, newMedia))
        {
            Add(DiffSeverity.Breaking, "response-changed", id, place, $"media type {oldMedia.GetValue<string>()} → {newMedia.GetValue<string>()}");
        }

        const string site = "response body";
        string[] read = ["kind", "mediaType", "use"];
        switch (a, b)
        {
            case (JsonResponseBody oj, JsonResponseBody nj):
                AddFindings(CompareUse(oj.Use, nj.Use, WireDirection.ServerWrite, site), "response-changed", id, place);
                break;
            case (TextResponseBody ot, TextResponseBody nt):
                AddFindings(CompareUse(ot.Use, nt.Use, WireDirection.ServerWrite, site), "response-changed", id, place);
                break;
            case (SseResponseBody os, SseResponseBody ns):
                if (os.DataFormat != ns.DataFormat || os.ProfileId != ns.ProfileId)
                {
                    Add(DiffSeverity.Breaking, "response-changed", id, place, "the format or the serializer profile of the events' data changed");
                }

                AddFindings(CompareUse(os.Use, ns.Use, WireDirection.ServerWrite, "event data"), "response-changed", id, place);
                read = ["kind", "mediaType", "use", "dataFormat", "profileId"];
                break;
            case (XmlResponseBody ox, XmlResponseBody nx):
                if (ox.Root != nx.Root)
                {
                    Add(DiffSeverity.Breaking, "response-changed", id, place, $"root element {XmlName(ox.Root)} → {XmlName(nx.Root)}");
                }

                AddFindings(CompareXmlUse(ox.Use, nx.Use, WireDirection.ServerWrite, site), "response-changed", id, place);
                read = ["kind", "mediaType", "use", "root"];
                break;
        }

        // the serializer profile of a JSON body, whether an event stream resumes
        AddRemainder(Remainder.Without(rawA, read), Remainder.Without(rawB, read), "response-changed", id, place);
    }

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

                var what = string.Join("; ", Remainder.Differences(a, b));
                var message = kind switch
                {
                    "profile-changed" => "serializer profile changed; wire/HTTP cases may differ: " + what,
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
}
