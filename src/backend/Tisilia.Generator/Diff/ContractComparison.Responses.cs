using System.Text.Json.Nodes;
using Tisilia.Contract;
using Tisilia.Generator.Validation;

namespace Tisilia.Generator.Diff;

// What an operation answers with. The server of the new contract writes it, and a client generated from the old one reads it.
internal sealed partial class ContractComparison
{
    private static readonly string[] ResponseRead = ["id", "status", "body", "hydration", "exposedHeaders"];

    /// <summary>
    /// The response cases of an operation. A client picks the case of an answer by its status and media type, so the cases for one
    /// answer are one case, whatever their ids: an id also says which of several bodies of a status is described, and changes when
    /// another one is. What is left is paired by id: the case was given another status or another body.
    /// </summary>
    private void CompareResponses(string id, Operation a, Operation b, JsonObject rawA, JsonObject rawB)
    {
        var others = b.Responses.ToList();
        var pairs = new Dictionary<string, Response>(StringComparer.Ordinal);
        foreach (var r in a.Responses)
        {
            Pair(r, x => x.Status == r.Status && Media(x.Body) == Media(r.Body));
        }

        foreach (var r in a.Responses.Where(r => !pairs.ContainsKey(r.Id)))
        {
            Pair(r, x => Local(b, x.Id) == Local(a, r.Id));
        }

        foreach (var r in a.Responses)
        {
            var place = $"response case '{r.Id}'";
            if (pairs.TryGetValue(r.Id, out var nr))
            {
                if (Local(a, r.Id) != Local(b, nr.Id))
                {
                    Add(DiffSeverity.Compatible, "response-changed", id, place, $"is now named '{nr.Id}'; {NewCodeOnly}");
                }

                CompareResponse(id, place, r, nr, Child(rawA, "responses", r.Id), Child(rawB, "responses", nr.Id));
            }
            else if (Succeeds(r) && !b.Responses.Any(Succeeds))
            {
                Add(DiffSeverity.Breaking, "response-removed", id, place, "response case removed, and the new contract has no successful one", $"{place} removed, and the new contract has no successful one");
            }
            else
            {
                // an answer that no longer comes: a client reads the others as before
                Add(DiffSeverity.Compatible, "response-removed", id, place, "response case removed", $"{place} removed");
            }
        }

        foreach (var nr in others)
        {
            // a failure can come undeclared, from the server or from what stands before it, and stays a failure; a success a client
            // does not know is one it had
            var place = $"response case '{nr.Id}'";
            const string unexpected = "response case added; old clients classify it as unexpected-response";
            if (Succeeds(nr) && !a.Responses.Any(Succeeds))
            {
                const string first = unexpected + ", as they did any success: the old contract has none";
                Add(DiffSeverity.Review, "response-added", id, place, first, $"response case '{nr.Id}'{first["response case".Length..]}");
            }
            else
            {
                Add(Succeeds(nr) ? DiffSeverity.Breaking : DiffSeverity.Review, "response-added", id, place, unexpected, $"response case '{nr.Id}'{unexpected["response case".Length..]}");
            }
        }

        void Pair(Response r, Func<Response, bool> match)
        {
            if (others.FirstOrDefault(match) is { } found)
            {
                pairs[r.Id] = found;
                others.Remove(found);
            }
        }

        // a 206 answers a request for a range, which a client sends when its contract has one
        static bool Succeeds(Response r) => r.Status is >= 200 and < 300 and not 206;
    }

    private void CompareResponse(string id, string place, Response r, Response nr, JsonObject rawA, JsonObject rawB)
    {
        if (r.Status != nr.Status)
        {
            Add(DiffSeverity.Breaking, "response-changed", id, place, $"status {r.Status} → {nr.Status}");
        }

        if (r.Body.Kind == nr.Body.Kind)
        {
            CompareResponseBody(id, place, r.Body, nr.Body, rawA["body"] as JsonObject ?? [], rawB["body"] as JsonObject ?? []);
        }
        else if (r.Body is BinaryResponseBody && Media(r.Body) == Media(nr.Body))
        {
            Add(DiffSeverity.Compatible, "response-changed", id, place, $"body {r.Body.Kind} → {nr.Body.Kind}; {OldClient} takes the bytes, whatever they hold");
        }
        else
        {
            Add(DiffSeverity.Breaking, "response-changed", id, place, $"body {r.Body.Kind} → {nr.Body.Kind}");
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
        AddRemainder(Remainder.Without(rawA, ResponseRead), Remainder.Without(rawB, ResponseRead), "response-changed", id, place);
    }

    private void CompareResponseBody(string id, string place, ResponseBody a, ResponseBody b, JsonObject rawA, JsonObject rawB)
    {
        if (rawA["mediaType"] is { } oldMedia && rawB["mediaType"] is { } newMedia)
        {
            // a client picks the case of a response by its media type: a server that answers with another one is not understood
            CompareMediaTypes("response-changed", id, place, "media type", oldMedia.GetValue<string>(), newMedia.GetValue<string>());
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
                if (os.DataFormat != ns.DataFormat)
                {
                    Add(DiffSeverity.Breaking, "response-changed", id, place, $"the events' data is written as {ns.DataFormat}, was {os.DataFormat}");
                    read = ["kind", "mediaType", "use", "dataFormat", "profileId"];
                }

                AddFindings(CompareUse(os.Use, ns.Use, WireDirection.ServerWrite, "event data"), "response-changed", id, place);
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

    /// <summary>What a client tells the bodies of one status apart by: the media type without its parameters; null for no body.</summary>
    private static string? Media(ResponseBody body) => body switch
    {
        JsonResponseBody json => Essence(json.MediaType),
        TextResponseBody text => Essence(text.MediaType),
        BinaryResponseBody binary => Essence(binary.MediaType),
        XmlResponseBody xml => Essence(xml.MediaType),
        SseResponseBody sse => Essence(sse.MediaType),
        _ => null,
    };

    private static string Essence(string mediaType) => HttpRules.ParseMediaType(mediaType)?.Essence ?? mediaType;

    /// <summary>Another media type is another body for the server that reads it and for the client that picks a case by it; other parameters of one are not.</summary>
    private void CompareMediaTypes(string kind, string id, string place, string what, string a, string b)
    {
        if (Essence(a) != Essence(b))
        {
            Add(DiffSeverity.Breaking, kind, id, place, $"{what} {a} → {b}");
        }
        else if (a != b)
        {
            Add(DiffSeverity.Compatible, kind, id, place, $"{what} {a} → {b}; it is the same one with other parameters");
        }
    }
}
