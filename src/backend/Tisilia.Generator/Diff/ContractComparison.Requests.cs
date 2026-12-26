using System.Text.Json.Nodes;
using Tisilia.Contract;
using Tisilia.Generator.Validation;

namespace Tisilia.Generator.Diff;

// What a request carries besides a JSON body: its route, its parameters and the fields of a form. A client generated from the old
// contract writes them, and the server of the new one reads them.
internal sealed partial class ContractComparison
{
    /// <summary>What a request for the old route is to the new one, and the parameters that have the same place in both, by their ids.</summary>
    private sealed record RouteFit(DiffSeverity? Severity, IReadOnlyList<string> Reasons, IReadOnlyDictionary<string, string>? SamePlace);

    /// <summary>Compares the method and the route; returns the parameters by their place in the route, null when the two routes have not the same places.</summary>
    private IReadOnlyDictionary<string, string>? CompareRoutes(string id, Operation a, Operation b)
    {
        var routes = RouteFitOf(a, b);
        if (a.Method == b.Method && routes.Severity is null)
        {
            return routes.SamePlace;
        }

        var severity = a.Method == b.Method ? routes.Severity!.Value : DiffSeverity.Breaking;
        var cause = $"{a.Method} {a.Route} → {b.Method} {b.Route}";
        var reasons = routes.Reasons.ToList();
        if (severity != DiffSeverity.Breaking && Rivals(a, b) is { Count: > 0 } rivals)
        {
            severity = DiffSeverity.Review;
            reasons.Add($"the server chooses differently between it and {Listed(rivals)} for a URL both match");
        }

        Add(severity, "route-changed", id, "", severity switch
        {
            DiffSeverity.Compatible => $"{cause}; the server takes a request for the old route: {string.Join(", ", reasons)}",
            DiffSeverity.Review => $"{cause}; {string.Join(", ", reasons)}",
            _ => cause,
        });
        return routes.SamePlace;
    }

    /// <summary>
    /// The routes a changed one stands to in another way than before: one of them now takes requests of the other, or both take the
    /// same ones, which the server refuses to choose between. A constraint that is gone can be all that told two routes apart.
    /// </summary>
    private List<string> Rivals(Operation a, Operation b)
    {
        var rivals = new List<string>();
        foreach (var other in @new.Index.Operations.Values.Where(o => o.Id != b.Id && o.Method == b.Method))
        {
            var was = old.Index.Operations.GetValueOrDefault(other.Id) ?? old.Index.Operations.Values.FirstOrDefault(o => o.Method == other.Method && o.Route == other.Route);
            if (Standing(b, other) is { } now && now != (was is not null && was.Method == a.Method ? Standing(a, was) : null))
            {
                rivals.Add($"{other.Method} {other.Route}");
            }
        }

        return rivals;
    }

    /// <summary>Whether the server tries the first route before the second (negative), after it (positive) or beside it (zero); null when no URL is known to match both.</summary>
    private static int? Standing(Operation first, Operation second)
    {
        if (first.RoutePlan is not { } a || second.RoutePlan is not { } b)
        {
            return null;
        }

        for (var i = 0; i < Math.Max(a.Segments.Count, b.Segments.Count); i++)
        {
            var (x, y) = (Part(a, i), Part(b, i));
            if (x is RouteParameter { CatchAll: not CatchAllKind.None } || y is RouteParameter { CatchAll: not CatchAllKind.None })
            {
                break;
            }

            if (i >= a.Segments.Count || i >= b.Segments.Count)
            {
                if ((x ?? y) is not RouteParameter { } left || !(left.Optional || left.HasDefault))
                {
                    return null;
                }
            }
            else if (x is RouteLiteral p && y is RouteLiteral q && !string.Equals(p.Value, q.Value, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return Math.Sign(string.CompareOrdinal(Order(a), Order(b)));

        // a segment of one part; null for one of several, and past the end
        static RoutePart? Part(RoutePlan plan, int i) => i < plan.Segments.Count && plan.Segments[i].Parts is [var only] ? only : null;

        // segment by segment, as ASP.NET Core orders them: text, a constrained parameter or several parts, a parameter, and a catch-all with and without a constraint
        static string Order(RoutePlan plan) => string.Concat(plan.Segments.Select(s => s.Parts switch
        {
            [RouteLiteral] => '1',
            [RouteParameter { CatchAll: CatchAllKind.None, Policies.Count: 0 }] => '3',
            [RouteParameter { CatchAll: not CatchAllKind.None } all] => all.Policies.Count > 0 ? '4' : '5',
            _ => '2',
        }));
    }

    /// <summary>
    /// Whether a URL written from the old route arrives at the new one with the values it was written with. The server matches the
    /// text of a route whatever its case, a URL holds the value of a parameter and not its name, and the two kinds of catch-all
    /// (<c>*</c> and <c>**</c>) differ only in the URLs the server itself writes; a constraint counts where a value of the
    /// parameter does not meet it.
    /// </summary>
    private RouteFit RouteFitOf(Operation a, Operation b)
    {
        if (a.RoutePlan is not { } before || b.RoutePlan is not { } after)
        {
            return new RouteFit(a.Route == b.Route ? null : DiffSeverity.Breaking, [], null);
        }

        var same = new Dictionary<string, string>(StringComparer.Ordinal);
        var reasons = new List<string>();
        var severity = DiffSeverity.Compatible;
        for (var i = 0; i < Math.Max(before.Segments.Count, after.Segments.Count); i++)
        {
            if (i >= before.Segments.Count && after.Segments[i].Parts is [RouteParameter added] && Omitted(added))
            {
                reasons.Add($"'{added.Name}' can be left out");
                continue;
            }

            if (i >= before.Segments.Count || i >= after.Segments.Count || before.Segments[i].Parts.Count != after.Segments[i].Parts.Count)
            {
                return new RouteFit(DiffSeverity.Breaking, [], null);
            }

            foreach (var (x, y) in before.Segments[i].Parts.Zip(after.Segments[i].Parts))
            {
                switch (x, y)
                {
                    case (RouteLiteral p, RouteLiteral q) when string.Equals(p.Value, q.Value, StringComparison.OrdinalIgnoreCase):
                        if (p.Value != q.Value)
                        {
                            reasons.Add("the case of its text does not count");
                        }

                        break;
                    case (RouteSeparator p, RouteSeparator q) when p.Value == q.Value:
                        break;
                    // a catch-all reads the value of one segment as a parameter of one does, and holds more
                    case (RouteParameter p, RouteParameter q) when p.CatchAll == CatchAllKind.None || q.CatchAll != CatchAllKind.None:
                        same[p.ParameterId] = q.ParameterId;
                        if (Worse(Parameters(p, q), severity) is { } worse)
                        {
                            severity = worse;
                        }

                        break;
                    default:
                        return new RouteFit(DiffSeverity.Breaking, [], null);
                }
            }
        }

        if (reasons.Count == 0 && a.Route != b.Route)
        {
            reasons.Add("it matches the same URLs");
        }

        return new RouteFit(reasons.Count == 0 ? null : severity, [.. reasons.Distinct(StringComparer.Ordinal)], same);

        DiffSeverity Parameters(RouteParameter p, RouteParameter q)
        {
            var parameter = a.Parameters.First(x => x.Id == p.ParameterId);
            // a value that arrives as another parameter of the old route is not the value that parameter had
            if (!string.Equals(p.Name, q.Name, StringComparison.OrdinalIgnoreCase)
                && (Variables(before).Any(v => string.Equals(v.Name, q.Name, StringComparison.OrdinalIgnoreCase)) || Variables(after).Any(v => string.Equals(v.Name, p.Name, StringComparison.OrdinalIgnoreCase))))
            {
                return DiffSeverity.Breaking;
            }

            if (p.Name != q.Name)
            {
                reasons.Add($"a URL does not hold the name of '{p.Name}', now '{q.Name}'");
            }

            if (p.CatchAll != q.CatchAll)
            {
                reasons.Add(p.CatchAll == CatchAllKind.None ? $"'{p.Name}' can now hold several segments" : $"'{p.Name}' is read the same way from both kinds of catch-all");
            }

            var left = parameter.Presence == Presence.Optional;
            if (Omitted(p) && !Omitted(q) && left)
            {
                return DiffSeverity.Breaking;
            }

            var constraints = Constraints(q).Except(Constraints(p), StringComparer.Ordinal).ToList();
            if (constraints.Any(c => !Meets(parameter, c)))
            {
                return DiffSeverity.Breaking;
            }

            if (constraints.Count > 0)
            {
                reasons.Add($"every value of '{p.Name}' meets {string.Join(" and ", constraints.Select(c => $"'{c}'"))}");
            }

            if (Constraints(p).Except(Constraints(q), StringComparer.Ordinal).ToList() is { Count: > 0 } gone)
            {
                reasons.Add($"'{p.Name}' no longer has to meet {string.Join(" and ", gone.Select(c => $"'{c}'"))}");
            }

            if ((Omitted(p) != Omitted(q) || p.Optional != q.Optional) && p.CatchAll == q.CatchAll)
            {
                reasons.Add(Omitted(q) ? $"'{p.Name}' can be left out" : $"{OldClient} always sends '{p.Name}'");
            }

            if (p.HasDefault && q.HasDefault && p.DefaultValue != q.DefaultValue)
            {
                reasons.Add($"the default of '{p.Name}' is '{q.DefaultValue}', was '{p.DefaultValue}'");
                return left ? DiffSeverity.Review : DiffSeverity.Compatible;
            }

            return DiffSeverity.Compatible;
        }

        static IEnumerable<RouteParameter> Variables(RoutePlan plan) => plan.Segments.SelectMany(s => s.Parts).OfType<RouteParameter>();

        static bool Omitted(RouteParameter p) => p.Optional || p.HasDefault || p.CatchAll != CatchAllKind.None;
    }

    /// <summary><paramref name="severity"/> when it is worse than <paramref name="than"/>: a breaking difference, then one to review.</summary>
    private static DiffSeverity? Worse(DiffSeverity severity, DiffSeverity than)
    {
        return Rank(severity) > Rank(than) ? severity : null;

        static int Rank(DiffSeverity s) => s switch { DiffSeverity.Breaking => 2, DiffSeverity.Review => 1, _ => 0 };
    }

    /// <summary>The constraints of a route parameter one by one: a policy can hold several (<c>int:min(1)</c>), and a colon inside parentheses is part of one.</summary>
    private static List<string> Constraints(RouteParameter parameter)
    {
        var constraints = new List<string>();
        foreach (var policy in parameter.Policies)
        {
            var (start, depth) = (0, 0);
            for (var i = 0; i <= policy.Length; i++)
            {
                if (i == policy.Length || (policy[i] == ':' && depth == 0))
                {
                    if (i > start)
                    {
                        constraints.Add(policy[start..i]);
                    }

                    start = i + 1;
                }
                else if (policy[i] == '(')
                {
                    depth++;
                }
                else if (policy[i] == ')' && depth > 0)
                {
                    depth--;
                }
            }
        }

        return constraints;
    }

    /// <summary>
    /// Whether every value a client writes for the parameter meets a constraint: the ones ASP.NET Core checks with the parser of a
    /// type, for the types whose text that parser reads.
    /// </summary>
    private bool Meets(Parameter parameter, string constraint)
    {
        // a value of a path has at least one character
        if (constraint == "required")
        {
            return true;
        }

        if (old.Index.Types[parameter.Use.TypeId].Shape is not PrimitiveShape primitive || Name(primitive.PrimitiveId) is not { } scalar)
        {
            return false;
        }

        return constraint switch
        {
            "int" => ScalarFit.Of(scalar, "int32", server: true).Fit == Fit.Read,
            "long" => ScalarFit.Of(scalar, "int64", server: true).Fit == Fit.Read,
            "decimal" => ScalarFit.Of(scalar, "decimal", server: true).Fit == Fit.Read,
            "float" => scalar == "float32" || ScalarFit.Of(scalar, "decimal", server: true).Fit == Fit.Read,
            "double" => scalar is "float32" or "float64" || ScalarFit.Of(scalar, "decimal", server: true).Fit == Fit.Read,
            "guid" => scalar == "guid",
            "bool" => scalar == "boolean",
            "datetime" => ScalarFit.Of(scalar, "datetime", server: true).Fit != Fit.Refused,
            _ => false,
        };
    }

    private void CompareParameters(string id, Operation a, Operation b, JsonObject rawA, JsonObject rawB, IReadOnlyDictionary<string, string>? samePlace)
    {
        // a value of the path is found by its place, and another by its name: of a query and a header, ignoring case
        var others = b.Parameters.ToList();
        var pairs = new Dictionary<string, Parameter>(StringComparer.Ordinal);
        foreach (var p in a.Parameters)
        {
            Pair(p, x => p.Location == ParameterLocation.Path && samePlace is not null ? samePlace.TryGetValue(p.Id, out var place) && x.Id == place : x.Name == p.Name);
        }

        foreach (var p in a.Parameters.Where(p => p.Location != ParameterLocation.Path && !pairs.ContainsKey(p.Id)))
        {
            Pair(p, x => string.Equals(x.Name, p.Name, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var p in a.Parameters)
        {
            if (pairs.TryGetValue(p.Id, out var np))
            {
                CompareParameter(id, p, np, Child(rawA, "parameters", p.Id), Child(rawB, "parameters", np.Id), sameId: Local(a, p.Id) == Local(b, np.Id));
            }
            else
            {
                Add(DiffSeverity.Review, "parameter-removed", id, "", $"parameter '{p.Name}' removed" + (p.Location == ParameterLocation.Path ? "" : "; the server ignores it when a client still sends it"));
            }
        }

        foreach (var np in others)
        {
            var required = np.Presence == Presence.Required;
            Add(required ? DiffSeverity.Breaking : DiffSeverity.Compatible, "parameter-added", id, "", $"parameter '{np.Name}' added ({(required ? "required" : "optional")})");
        }

        void Pair(Parameter p, Func<Parameter, bool> match)
        {
            if (others.FirstOrDefault(x => x.Location == p.Location && match(x)) is { } found)
            {
                pairs[p.Id] = found;
                others.Remove(found);
            }
        }
    }

    private void CompareParameter(string id, Parameter p, Parameter np, JsonObject rawA, JsonObject rawB, bool sameId)
    {
        var place = $"parameter '{p.Name}'";
        if (p.Name != np.Name)
        {
            Add(DiffSeverity.Compatible, "parameter-changed", id, "", $"parameter '{p.Name}' is now named '{np.Name}'; {(p.Location == ParameterLocation.Path ? NewCodeOnly : "the server ignores the case of the name")}");
        }

        var becameRequired = p.Presence == Presence.Optional && np.Presence == Presence.Required;
        if (becameRequired)
        {
            Add(DiffSeverity.Breaking, "parameter-required", id, "", $"parameter '{p.Name}' became required");
        }
        else if (p.Presence == Presence.Required && np.Presence == Presence.Optional)
        {
            Add(DiffSeverity.Compatible, "parameter-changed", id, "", $"parameter '{p.Name}' became optional");
        }

        var binder = @new.Index.Binders[np.BinderId];
        foreach (var finding in CompareText(p.Use, np.Use, place, definedOnly: binder.GrammarId == Builtins.Grammar("enum-name"), presenceSaid: becameRequired))
        {
            Add(finding.Severity, finding.Severity == DiffSeverity.Breaking ? "parameter-type-changed" : "parameter-changed", id, place, finding.Cause);
        }

        // two binders of one id are compared with the other records
        if (p.BinderId != np.BinderId)
        {
            foreach (var finding in BinderChanges(old.Index.Binders[p.BinderId], binder, nullSaid: p.Use.SemanticNullable != np.Use.SemanticNullable))
            {
                Add(finding.Severity, "parameter-changed", id, place, finding.Cause);
            }
        }

        CompareDefaults(id, "parameter-changed", place, p.Presence, rawA, rawB);
        // the id of a parameter holds its name and that of its operation, which rules read
        string[] read = [.. ParameterRead, "binderId", .. Defaults, .. sameId || p.Name != np.Name ? ["id"] : Array.Empty<string>()];
        AddRemainder(Remainder.Without(rawA, read), Remainder.Without(rawB, read), "parameter-changed", id, place);
    }

    private static readonly string[] Defaults = ["serverDefault", "hasServerDefault"];

    /// <summary>The default is what the server takes for a value that is left out: it means nothing to a client that always sends one.</summary>
    private void CompareDefaults(string id, string kind, string place, Presence presence, JsonObject rawA, JsonObject rawB)
    {
        foreach (var change in Defaults.Where(name => !Remainder.Same(rawA[name], rawB[name])).Select(name => Remainder.Describe(name, rawA[name], rawB[name])))
        {
            Add(presence == Presence.Optional ? DiffSeverity.Review : DiffSeverity.Compatible, kind, id, place, presence == Presence.Optional ? change : $"{change}; {OldClient} always sends the value");
        }
    }

    /// <summary>What two binders of a parameter say differently, apart from the type of its value and what goes with that type.</summary>
    private List<Finding> BinderChanges(Binder a, Binder b, bool nullSaid)
    {
        var findings = new List<Finding>();
        // the ids and the type are compared elsewhere
        var said = new List<string> { "id", "typeId" };
        if (a.Cardinality != b.Cardinality)
        {
            said.AddRange(["cardinality", "orderSensitive"]);
            findings.Add(b.Cardinality == Cardinality.Single ? new Finding(DiffSeverity.Breaking, "takes one value, took several")
                : a.Location == ParameterLocation.Header ? new Finding(DiffSeverity.Review, "now takes several values; the server splits the one a client sends at its commas")
                : new Finding(DiffSeverity.Compatible, "now takes several values, and one as well"));
        }

        if (a.NullPolicy != b.NullPolicy && a.NullPolicy != NullPolicy.Literal && b.NullPolicy != NullPolicy.Literal)
        {
            said.Add("nullPolicy");
            if (!nullSaid)
            {
                findings.Add(new Finding(DiffSeverity.Compatible, $"null is {(b.NullPolicy == NullPolicy.Omit ? "now" : "no longer")} a way to leave the value out; {NewCodeOnly}"));
            }
        }

        var typeChanged = a.TypeId != b.TypeId;
        if (a.EmptyPolicy != b.EmptyPolicy)
        {
            said.Add("emptyPolicy");
            // the texts a client of each policy sends: none but white space, any but the empty one, any
            if (!typeChanged)
            {
                findings.Add(Texts(a.EmptyPolicy) <= Texts(b.EmptyPolicy)
                    ? new Finding(DiffSeverity.Compatible, $"the server now also reads {(b.EmptyPolicy == EmptyPolicy.Allow ? "an empty text" : "white space alone")}")
                    : new Finding(DiffSeverity.Review, $"the server no longer reads {(b.EmptyPolicy == EmptyPolicy.RejectBlank ? "an empty text or white space alone" : "an empty text")} as a value"));
            }
        }

        if (a.GrammarId != b.GrammarId)
        {
            var (from, to) = (a.GrammarId, b.GrammarId);
            if (typeChanged && Builtins.TryGet(from, out _) && Builtins.TryGet(to, out _))
            {
                // the text goes with the type
                said.Add("grammarId");
            }
            else if (from == Builtins.Grammar("enum-name") && to == Builtins.KeyGrammar("enum"))
            {
                said.Add("grammarId");
                findings.Add(new Finding(DiffSeverity.Compatible, "the server now also reads a value without a member"));
            }
            else if (from == Builtins.KeyGrammar("enum") && to == Builtins.Grammar("enum-name"))
            {
                said.Add("grammarId");
                findings.Add(new Finding(DiffSeverity.Review, "the server now refuses a value without a member; whether one is ever sent is not in the contract"));
            }
        }

        // a builtin type is read by the parser of its type; one the application parses is for a reader to compare
        if (typeChanged && a.ServerAcceptanceId != Builtins.AcceptServerParsed && b.ServerAcceptanceId != Builtins.AcceptServerParsed)
        {
            said.Add("serverAcceptanceId");
        }

        string[] read = [.. said];
        findings.AddRange(Remainder.Differences(Remainder.Without(old.Record("binders", a.Id), read), Remainder.Without(@new.Record("binders", b.Id), read)).Select(c => new Finding(DiffSeverity.Review, "binder " + c)));
        return findings;

        static int Texts(EmptyPolicy policy) => policy switch { EmptyPolicy.RejectBlank => 0, EmptyPolicy.Reject => 1, _ => 2 };
    }

    private const string Multipart = "multipart/form-data";

    private void CompareFormBodies(string id, FormRequestBody a, FormRequestBody b, JsonObject rawA, JsonObject rawB)
    {
        if (a.MediaType != b.MediaType)
        {
            var cause = $"form media type {a.MediaType} → {b.MediaType}";
            // a server that reads a file accepts multipart alone; without one it reads both, unless the application names one
            var file = b.MediaType == Multipart && FormField.Descendants(b.Fields).Any(f => f.Kind == "file");
            Add(file ? DiffSeverity.Breaking : DiffSeverity.Review, "body-changed", id, "", file ? $"{cause}; the server reads a form with a file as {Multipart} alone" : $"{cause}; whether the server still reads the old one is not in the contract");
        }

        Presences(id, a.Presence, b.Presence);
        CompareFormFields(id, a.Fields, b.Fields, rawA, rawB, "form field");
        AddRemainder(Remainder.Without(rawA, "kind", "mediaType", "presence", "fields"), Remainder.Without(rawB, "kind", "mediaType", "presence", "fields"), "body-changed", id, "request body");
    }

    // The members of a form field that a rule below reads or that the comparison follows.
    private static readonly string[] FieldRead =
        ["name", "kind", "use", "keyUse", "repeated", "rejectBlank", "indexed", "fields", "enumDefinedOnly", "requestCulture", "serverParsed", "presence", .. Defaults];

    /// <summary>The fields of a form, or of an object in one, by their names: the server ignores their case.</summary>
    private void CompareFormFields(string id, IReadOnlyList<FormField> a, IReadOnlyList<FormField> b, JsonObject rawA, JsonObject rawB, string place)
    {
        var others = b.ToList();
        var pairs = new Dictionary<string, FormField>(StringComparer.Ordinal);
        foreach (var comparison in new[] { StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase })
        {
            foreach (var field in a.Where(f => !pairs.ContainsKey(f.Name)))
            {
                if (others.FirstOrDefault(n => string.Equals(n.Name, field.Name, comparison)) is { } found)
                {
                    pairs[field.Name] = found;
                    others.Remove(found);
                }
            }
        }

        foreach (var field in a)
        {
            var here = $"{place} '{field.Name}'";
            if (pairs.TryGetValue(field.Name, out var next))
            {
                CompareFormField(id, field, next, Field(rawA, field.Name), Field(rawB, next.Name), here);
            }
            else
            {
                Add(DiffSeverity.Review, "body-changed", id, "", $"{here} removed; the server ignores it when a client still sends it");
            }
        }

        foreach (var field in others)
        {
            var required = field.Presence == Presence.Required;
            Add(required ? DiffSeverity.Breaking : DiffSeverity.Compatible, "body-changed", id, "", $"{place} '{field.Name}' added ({(required ? "required" : "optional")})");
        }

        static JsonObject Field(JsonObject record, string name)
            => (record["fields"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(f => Text(f["name"]) == name) ?? [];
    }

    private void CompareFormField(string id, FormField a, FormField b, JsonObject rawA, JsonObject rawB, string here)
    {
        void Say(DiffSeverity severity, string cause) => Add(severity, "body-changed", id, here, cause);

        if (a.Name != b.Name)
        {
            Say(DiffSeverity.Compatible, $"is now named '{b.Name}'; the server ignores the case of the name");
        }

        if (a.Presence != b.Presence)
        {
            var required = b.Presence == Presence.Required;
            Say(required ? DiffSeverity.Breaking : DiffSeverity.Compatible, $"became {(required ? "required" : "optional")}");
        }

        if (a.Kind != b.Kind)
        {
            Say(DiffSeverity.Breaking, $"is now of the kind {b.Kind}, was {a.Kind}");
            return;
        }

        if (a.Indexed != b.Indexed)
        {
            Say(DiffSeverity.Breaking, b.Indexed ? "its items are now written with an index" : "its items are no longer written with an index");
        }
        else if (a.Repeated != b.Repeated)
        {
            Say(b.Repeated ? DiffSeverity.Compatible : DiffSeverity.Breaking, b.Repeated ? "now takes several values, and one as well" : "takes one value, took several");
        }

        if (a.RejectBlank != b.RejectBlank)
        {
            Say(b.RejectBlank ? DiffSeverity.Review : DiffSeverity.Compatible, b.RejectBlank ? "the server now reads a blank text as null" : "the server now also reads a blank text");
        }

        if (a.EnumDefinedOnly != b.EnumDefinedOnly)
        {
            Say(b.EnumDefinedOnly ? DiffSeverity.Review : DiffSeverity.Compatible, b.EnumDefinedOnly
                ? "the server now refuses a value without a member; whether one is ever sent is not in the contract" : "the server now also reads a value without a member");
        }

        if (a.ServerParsed != b.ServerParsed)
        {
            Say(DiffSeverity.Review, $"the server {(b.ServerParsed ? "now" : "no longer")} reads it with the type's own parser");
        }

        CompareCultures(a, b, Say);
        CompareDefaults(id, "body-changed", here, a.Presence, rawA, rawB);
        if (a.Use is not null && b.Use is not null)
        {
            AddFindings(CompareText(a.Use, b.Use, here, definedOnly: b.EnumDefinedOnly), "body-changed", id, here);
        }

        if (a.KeyUse is not null && b.KeyUse is not null)
        {
            AddFindings(CompareText(a.KeyUse, b.KeyUse, here + " key"), "body-changed", id, here);
        }

        if (a.Fields is not null && b.Fields is not null)
        {
            CompareFormFields(id, a.Fields, b.Fields, rawA, rawB, here + " field");
        }

        // every other member says how the client writes the field (the name of a root collection, the grammar of a module's text)
        foreach (var change in Remainder.Differences(Remainder.Without(rawA, FieldRead), Remainder.Without(rawB, FieldRead)))
        {
            Say(DiffSeverity.Breaking, change);
        }
    }

    /// <summary>
    /// A value the server reads with the culture of the request is written so that every culture reads it: a fraction as digits
    /// with an exponent, a date with a time. That text and the invariant one are not read the same way.
    /// </summary>
    private void CompareCultures(FormField a, FormField b, Action<DiffSeverity, string> say)
    {
        var scalar = a.Use is { } use && old.Index.Types[use.TypeId].Shape is PrimitiveShape primitive ? Name(primitive.PrimitiveId) : null;
        var written = scalar is "decimal" or "float32" or "float64" or "date-only";
        if (a.RequestCulture != b.RequestCulture)
        {
            var cause = $"the server {(b.RequestCulture ? "now" : "no longer")} reads it with the culture of the request";
            if (!written)
            {
                say(DiffSeverity.Compatible, $"{cause}; its text is the same in every culture");
            }
            else if (b.RequestCulture)
            {
                say(DiffSeverity.Review, $"{cause}, and {OldClient} writes the invariant text");
            }
            else
            {
                // .NET reads the exponent of a binary floating-point number, and neither that of a decimal nor the time of a date
                say(scalar is "float32" or "float64" ? DiffSeverity.Compatible : DiffSeverity.Breaking, cause);
            }
        }
        else if (a.RequestCulture && written && b.Use is { } next && @new.Index.Types[next.TypeId].Shape is PrimitiveShape read && Name(read.PrimitiveId) == "string")
        {
            say(DiffSeverity.Review, "the server now reads the text itself, in which a client writes a fraction with an exponent and a date with a time");
        }
    }
}
