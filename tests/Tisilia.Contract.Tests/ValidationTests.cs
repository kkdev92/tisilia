using System.Text.Json.Nodes;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Validation;
using Xunit;

namespace Tisilia.Contract.Tests;

public class ValidationTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("-9223372036854775808", false)]
    [InlineData("-9007199254740992", false)]
    [InlineData("-9007199254740991", true)]
    [InlineData("9007199254740991", true)]
    [InlineData("9007199254740992", false)]
    public void Control_number_boundaries_are_diagnosed_without_overflow(string number, bool valid)
    {
        var bag = new DiagnosticBag();
        TisiliaSchemas.ParseStrict("{\"n\":" + number + "}", bag);
        Assert.Equal(!valid, bag.Items.Any(d => d.Code == TisiliaCodes.UnsafeControlNumber));
    }

    private static (LoadedContract? Loaded, DiagnosticBag Diagnostics) Load(JsonObject root)
    {
        var bag = new DiagnosticBag();
        var loaded = ContractLoader.Load(root.ToJsonString(TisiliaJson.Options), bag);
        return (loaded, bag);
    }

    private (ContractIndex? Index, DiagnosticBag Diagnostics) ValidateAll(JsonObject root, bool verifyHashes = true)
    {
        var (loaded, bag) = Load(root);
        if (loaded is null)
        {
            return (null, bag);
        }

        var index = SemanticValidator.Validate(loaded, bag, verifyHashes);
        foreach (var d in bag.Items)
        {
            output.WriteLine(d.ToString());
        }

        return (index, bag);
    }

    [Fact]
    public void Sample_contract_is_structurally_and_semantically_valid()
    {
        var (index, bag) = ValidateAll(SampleContracts.UsersApiJson());
        Assert.Empty(bag.Items);
        Assert.NotNull(index);
        Assert.Equal(2, index!.Operations.Count);
    }

    [Theory]
    [InlineData("authorization")]
    [InlineData("Proxy-Authorization")]
    [InlineData("cookie")]
    [InlineData("COOKIE2")]
    [InlineData("Set-Cookie")]
    [InlineData("set-cookie2")]
    public void Credential_response_headers_cannot_be_exposed_even_for_server_only_cases(string header)
    {
        foreach (var hydration in new[] { "browser-safe", "server-only" })
        {
            var root = SampleContracts.UsersApiJson();
            var response = root["operations"]![0]!["responses"]![0]!;
            response["hydration"] = hydration;
            response["exposedHeaders"] = new JsonArray(header);
            var (_, bag) = ValidateAll(root, verifyHashes: false);
            var diagnostic = Assert.Single(bag.Items, d => d.Code == TisiliaCodes.SecretExposure);
            Assert.Equal("SV36", diagnostic.Rule);
            Assert.EndsWith("/responses/0/exposedHeaders/0", diagnostic.Path, StringComparison.Ordinal);
            Assert.Contains(header, diagnostic.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("ETag")]
    [InlineData("Retry-After")]
    [InlineData("X-Correlation-ID")]
    [InlineData("X-Continuation-Token")]
    [InlineData("Content-Length")]
    [InlineData("Connection")]
    public void Noncredential_response_metadata_headers_remain_valid(string header)
    {
        var root = SampleContracts.UsersApiJson();
        root["operations"]![0]!["responses"]![0]!["exposedHeaders"] = new JsonArray(header);
        var (index, bag) = ValidateAll(root, verifyHashes: false);
        Assert.False(bag.HasErrors);
        Assert.NotNull(index);
    }

    [Theory]
    [InlineData("invalid header")]
    [InlineData("ETag\r\nX-Injected")]
    [InlineData("ETag: injected")]
    [InlineData("*")]
    public void Invalid_or_wildcard_exposed_response_header_names_are_rejected(string header)
    {
        var root = SampleContracts.UsersApiJson();
        root["operations"]![0]!["responses"]![0]!["exposedHeaders"] = new JsonArray(header);
        var (_, bag) = ValidateAll(root, verifyHashes: false);
        Assert.Contains(bag.Items, d => d.Code == TisiliaCodes.UnsafeRouteOrHeader && d.Rule == "SV32");
    }

    [Fact]
    public void Unknown_field_is_rejected_by_schema()
    {
        var root = SampleContracts.UsersApiJson();
        root["extra"] = 1;
        var (_, bag) = Load(root);
        Assert.Contains(bag.Items, d => d.Code == TisiliaCodes.SchemaViolation);
    }

    [Theory]
    [InlineData("application/octet-stream", "PUT", false)]
    [InlineData("image/png", "PUT", false)]
    [InlineData("application/json", "PUT", false)]
    [InlineData("application/octet-stream", "GET", true)]
    [InlineData("application/octet-stream", "HEAD", true)]
    [InlineData("*/*", "PUT", true)]
    [InlineData("multipart/form-data", "PUT", true)]
    [InlineData("application/x-www-form-urlencoded", "PUT", true)]
    [InlineData("text/event-stream", "PUT", true)]
    [InlineData("text/plain; charset=utf-8", "PUT", true)]
    public void Raw_uploads_validate_media_and_fetch_body_rules(string media, string method, bool invalid)
    {
        var root = SampleContracts.UsersApiJson();
        var op = root["operations"]![1]!;
        op["method"] = method;
        op["requestBody"] = new JsonObject { ["kind"] = "binary", ["mediaType"] = media, ["presence"] = "required" };
        var (_, bag) = ValidateAll(root, verifyHashes: false);
        Assert.Equal(invalid, bag.HasErrors);
        if (invalid) { Assert.Contains(bag.Items, d => d.Code == TisiliaCodes.MediaTypeInvalid || d.Code == TisiliaCodes.BodyOnGetOrHead); }
    }

    [Fact]
    public void Old_draft_version_is_rejected_before_schema()
    {
        var root = SampleContracts.UsersApiJson();
        root["version"] = "0.2";
        var (loaded, bag) = Load(root);
        Assert.Null(loaded);
        Assert.Contains(bag.Items, d => d.Code == TisiliaCodes.FormatOrVersion);
    }

    [Theory]
    [InlineData("valid", false)]
    [InlineData("urlencoded-file", true)]
    [InlineData("duplicate", true)]
    [InlineData("header-injection", true)]
    [InlineData("value-without-type", true)]
    [InlineData("get", true)]
    public void Form_contracts_reject_ambiguous_or_unsafe_bindings(string change, bool invalid)
    {
        var root = SampleContracts.UsersApiJson();
        var field = new JsonObject { ["name"] = "file", ["kind"] = "file", ["repeated"] = false, ["presence"] = "required" };
        var fields = new JsonArray(field);
        root["operations"]![1]!["requestBody"] = new JsonObject { ["kind"] = "form", ["mediaType"] = change == "urlencoded-file" ? "application/x-www-form-urlencoded" : "multipart/form-data", ["presence"] = "required", ["fields"] = fields };
        if (change == "duplicate") { fields.Add(field.DeepClone()); }
        if (change == "header-injection") { field["name"] = "file\r\nX: yes"; }
        if (change == "value-without-type") { field["kind"] = "value"; }
        if (change == "get") { root["operations"]![1]!["method"] = "GET"; }
        Assert.Equal(invalid, ValidateAll(root, verifyHashes: false).Diagnostics.HasErrors);
    }

    [Fact]
    public void Non_safe_control_numbers_are_rejected()
    {
        var root = SampleContracts.UsersApiJson();
        root["operations"]![0]!["responses"]![0]!["status"] = JsonNode.Parse("200.0");
        var (_, bag) = Load(root);
        Assert.Contains(bag.Items, d => d.Code == TisiliaCodes.UnsafeControlNumber);
    }

    [Fact]
    public void Duplicate_json_names_are_rejected()
    {
        var text = SampleContracts.UsersApiJson().ToJsonString(TisiliaJson.Options);
        text = text.Replace("\"apiId\":", "\"apiId\":\"x\",\"apiId\":", StringComparison.Ordinal);
        var bag = new DiagnosticBag();
        Assert.Null(ContractLoader.Load(text, bag));
        Assert.Contains(bag.Items, d => d.Code == TisiliaCodes.InvalidJson);
    }

    [Theory]
    [InlineData("SV02 duplicate id", "/types/1/id", "std.guid", TisiliaCodes.DuplicateId)]
    [InlineData("SV02 reserved prefix", "/operations/0/id", "tisilia.users.get", TisiliaCodes.ReservedId)]
    [InlineData("SV03 unresolved type", "/operations/0/parameters/0/use/typeId", "missing.type", TisiliaCodes.UnresolvedReference)]
    [InlineData("SV03 unresolved builtin", "/operations/0/security/authPolicyId", "tisilia.auth.future@0.1", TisiliaCodes.UnresolvedReference)]
    [InlineData("SV04 codec type mismatch", "/operations/0/parameters/0/use/codecId", "std.int64.codec.r", TisiliaCodes.CodecTypeMismatch)]
    [InlineData("SV17 max depth", "/profiles/0/options/maxDepthEffective", "32", TisiliaCodes.MaxDepth)]
    [InlineData("SV26 GET with body", "/operations/1/method", "GET", TisiliaCodes.BodyOnGetOrHead)]
    [InlineData("SV27 204 with body", "/operations/0/responses/0/status", "204", TisiliaCodes.BodylessStatusMismatch)]
    [InlineData("SV30 route mismatch", "/operations/0/route", "/users/{userId:guid}", TisiliaCodes.ParameterRouteMismatch)]
    [InlineData("SV30 catch-all", "/operations/0/route", "/users/{*id}", TisiliaCodes.ParameterRouteMismatch)]
    [InlineData("SV32 unsafe route", "/operations/0/route", "/users/{id:guid}?x=1", TisiliaCodes.UnsafeRouteOrHeader)]
    [InlineData("SV33 redirect status", "/operations/0/responses/1/status", "302", TisiliaCodes.RedirectStatus)]
    [InlineData("SV49 enum member out of range", "/types/0/shape", "{\"kind\":\"enum\",\"underlyingPrimitiveId\":\"tisilia.int8@0.1\",\"flags\":false,\"allowUndefinedInteger\":true,\"members\":[{\"name\":\"A\",\"value\":\"300\"}]}", TisiliaCodes.EnumInvalid)]
    public void Negative_probes_report_the_expected_code(string label, string pointer, string replacementJson, string expectedCode)
    {
        output.WriteLine(label);
        var root = SampleContracts.UsersApiJson();
        SetPointer(root, pointer, replacementJson);
        var (_, bag) = ValidateAll(root, verifyHashes: false);
        Assert.Contains(bag.Items, d => d.Code == expectedCode);
    }

    [Theory]
    [InlineData("demo.UserResponse.write", "the response reaches wire 'demo.UserResponse.write', which says the server writes reference metadata")]
    [InlineData("demo.UserPutRequest.read", "the request body reaches wire 'demo.UserPutRequest.read', which says the server reads reference metadata")]
    public void Reference_metadata_is_only_on_wires_of_bodies_under_Preserve(string wireId, string expected)
    {
        // the sample's profile does not preserve references: neither its response nor its request body can carry the metadata
        var root = SampleContracts.UsersApiJson();
        var wire = root["wires"]!.AsArray().Single(w => w!["id"]!.GetValue<string>() == wireId)!;
        wire["shape"]!["referenceMetadata"] = true;
        var (_, bag) = ValidateAll(root, verifyHashes: false);
        Assert.Contains(bag.Items, d => d.Code == TisiliaCodes.ReferencePreserve && d.Message.Contains(expected, StringComparison.Ordinal));

        // under a profile that preserves references, both are the wire of what the server writes or reads
        foreach (var profile in root["profiles"]!.AsArray())
        {
            profile!["options"]!["referenceHandling"] = "Preserve";
        }

        (_, bag) = ValidateAll(root, verifyHashes: false);
        Assert.DoesNotContain(bag.Items, d => d.Code == TisiliaCodes.ReferencePreserve);
    }

    [Theory]
    // a parameter's regex constraint may hold '?', '#', "://" and escaped braces (the ASP.NET Core routing documentation's example)
    [InlineData(@"/users/{id:regex(^\d{{3}}-\d{{2}}-\d{{4}}$)}")]
    [InlineData(@"/users/{id:regex(^\d+(\.\d+)?$)}")]
    [InlineData(@"/users/{id:regex(^https?://x#y$)}")]
    [InlineData("/users/{{literal}}/{id:guid}")]
    public void Route_constraints_are_not_literal_text(string route)
    {
        var root = SampleContracts.UsersApiJson();
        RouteTestContracts.SetRoute(root["operations"]![0]!, route);
        var (_, bag) = ValidateAll(root, verifyHashes: false);
        Assert.DoesNotContain(bag.Items, d => d.Rule is "SV30" or "SV32");
    }

    [Theory]
    [InlineData("/users/{id:guid}/a?b", "SV32")]
    [InlineData("/users/{id:guid}#x", "SV32")]
    [InlineData("/users/{id:guid}/http://x", "SV01")]
    public void Unsafe_literal_route_text_is_rejected_for_that_reason(string route, string rule)
    {
        var root = SampleContracts.UsersApiJson();
        RouteTestContracts.SetRoute(root["operations"]![0]!, route);
        var (_, bag) = ValidateAll(root, verifyHashes: false);
        Assert.Contains(bag.Items, d => d.Rule == rule);
        // an optional parameter's '?' is not a query: the error names the parameter, not an unsafe route
        Assert.DoesNotContain(bag.Items, d => d.Message.Contains("display route differs", StringComparison.Ordinal));
    }

    [Fact]
    public void IgnoreNullValues_with_non_never_condition_is_rejected()
    {
        var root = SampleContracts.UsersApiJson();
        root["profiles"]![0]!["options"]!["ignoreNullValues"] = true;
        root["profiles"]![0]!["options"]!["defaultIgnoreCondition"] = "WhenWritingNull";
        var (_, bag) = ValidateAll(root, verifyHashes: false);
        Assert.Contains(bag.Items, d => d.Code == TisiliaCodes.IgnoreCondition && d.Rule == "SV18");
    }

    [Fact]
    public void Same_status_and_media_is_ambiguous_but_different_media_is_not()
    {
        var root = SampleContracts.UsersApiJson();
        root["operations"]![0]!["responses"]![1]!["status"] = 200;
        var (_, bagDifferentMedia) = ValidateAll(root, verifyHashes: false);
        Assert.DoesNotContain(bagDifferentMedia.Items, d => d.Code == TisiliaCodes.AmbiguousResponseCase);
        root["operations"]![0]!["responses"]![1]!["body"]!["mediaType"] = "application/json";
        var (_, bagSameMedia) = ValidateAll(root, verifyHashes: false);
        Assert.Contains(bagSameMedia.Items, d => d.Code == TisiliaCodes.AmbiguousResponseCase);
        // an empty body is told from JSON, which is never empty
        root["operations"]![0]!["responses"]![1]!["body"] = new JsonObject { ["kind"] = "none" };
        root["operations"]![0]!["responses"]![1]!["resultAdapterId"] = root["operations"]![0]!["responses"]![0]!["resultAdapterId"]!.GetValue<string>();
        var (_, bagBodyless) = ValidateAll(root, verifyHashes: false);
        Assert.DoesNotContain(bagBodyless.Items, d => d.Code == TisiliaCodes.AmbiguousResponseCase);
        // and not from a text, which can be empty
        root["operations"]![0]!["responses"]![0]!["body"] = new JsonObject { ["kind"] = "text", ["mediaType"] = "text/plain", ["use"] = new JsonObject { ["typeId"] = "tisilia.string", ["codecId"] = "tisilia.string", ["semanticNullable"] = false } };
        var (_, bagEmptyText) = ValidateAll(root, verifyHashes: false);
        Assert.Contains(bagEmptyText.Items, d => d.Code == TisiliaCodes.AmbiguousResponseCase && d.Message.Contains("has a bodyless case and a text, file or event stream case", StringComparison.Ordinal));
    }

    [Fact]
    public void Hash_mismatch_is_reported_after_semantic_change()
    {
        var root = SampleContracts.UsersApiJson();
        root["operations"]![0]!["tags"] = new JsonArray("changed");
        var (_, bag) = ValidateAll(root);
        Assert.Contains(bag.Items, d => d.Code == TisiliaCodes.HashMismatch && d.Path == "/semanticHash");
    }

    [Fact]
    public void Missing_response_capability_is_reported()
    {
        // Use the request-only Money codec in a response position.
        var root = SampleContracts.UsersApiJson();
        root["operations"]![0]!["responses"]![0]!["body"]!["use"] = new JsonObject { ["typeId"] = "demo.MoneyRequest", ["codecId"] = "demo.MoneyRequest.codec", ["semanticNullable"] = false };
        var (_, bag) = ValidateAll(root, verifyHashes: false);
        Assert.Contains(bag.Items, d => d.Code == TisiliaCodes.MissingCapability && d.Rule == "SV05");
    }

    [Fact]
    public void Nullable_response_wire_requires_nullable_public_type()
    {
        var root = SampleContracts.UsersApiJson();
        // UserResponse.nickname uses the non-nullable string codec; point the wire at the or-null wire without changing the public type.
        var wires = root["wires"]!.AsArray();
        var write = wires.First(w => w!["id"]!.GetValue<string>() == "demo.UserResponse.write")!;
        var prop = write["shape"]!["properties"]!.AsArray().First(p => p!["name"]!.GetValue<string>() == "nickname")!;
        prop["wire"]!["wireId"] = "std.string.write.or-null";
        var (_, bag) = ValidateAll(root, verifyHashes: false);
        Assert.Contains(bag.Items, d => d.Code == TisiliaCodes.NullabilityMismatch);
    }

    [Fact]
    public void Non_productive_recursion_is_rejected()
    {
        var b = SampleContracts.UsersApi();
        // Node { next: Node (required, non-null) } can never terminate.
        b.AddType(new Model
        {
            Id = "demo.Loop",
            TsName = "Loop",
            ClrIdentity = "Demo.Loop",
            Shape = new ObjectShape
            {
                Properties = [new DomainProperty { Name = "next", Use = new TypeUse { TypeId = "demo.Loop", CodecId = "demo.Loop.codec", SemanticNullable = false }, Presence = Presence.Required }],
                Extension = new NoExtension(),
            },
        });
        b.AddWire(new Wire
        {
            Id = "demo.Loop.write",
            Direction = WireDirection.ServerWrite,
            Shape = new ObjectWire
            {
                Properties = [new WireProperty { Name = "next", Wire = new WireRef { WireId = "demo.Loop.write", Direction = WireDirection.ServerWrite }, Presence = Presence.Required }],
                Additional = new IgnoreAdditional(),
                DuplicatePolicyId = Builtins.DuplicatesReject,
                NameMatchingId = Builtins.NamesOrdinal,
            },
        });
        b.AddEquivalence(new Equivalence
        {
            Id = "demo.Loop.response",
            Version = "0.1.0",
            DomainTypeId = "demo.Loop",
            Scope = EquivalenceScope.Response,
            Grade = Grade.G2,
            DomainRuleId = Builtins.DomainRule("object"),
            DotnetOracle = new BuiltinImpl { Id = Builtins.OracleStructural },
            TypescriptOracle = new BuiltinImpl { Id = Builtins.OracleStructural },
            NormalizationId = Builtins.NormalizeIdentity,
            Preserved = ["structure"],
            NotPreserved = [],
        });
        b.AddCodec(new Codec
        {
            Id = "demo.Loop.codec",
            TypeId = "demo.Loop",
            Origin = CodecOrigin.Builtin,
            BindingId = Builtins.BindingFor("object"),
            ValidateDomain = new BuiltinImpl { Id = Builtins.CodecImpl("object", "validate") },
            Capabilities = new Capabilities
            {
                Response = new ValueCapability
                {
                    Wire = new WireRef { WireId = "demo.Loop.write", Direction = WireDirection.ServerWrite },
                    Implementation = new BuiltinImpl { Id = Builtins.CodecImpl("object", "decode") },
                    NullBehavior = NullBehavior.Reject,
                    EquivalenceId = "demo.Loop.response",
                    DomainRuleId = Builtins.DomainRule("object"),
                },
            },
            Dependencies = ["demo.Loop.codec"],
            ProfileIds = [],
        });
        var (_, bag) = ValidateAll(b.BuildJson());
        Assert.Contains(bag.Items, d => d.Code == TisiliaCodes.NonProductiveRecursion && d.RelatedIds.Contains("demo.Loop"));
        Assert.Contains(bag.Items, d => d.Code == TisiliaCodes.NonProductiveRecursion && d.RelatedIds.Contains("demo.Loop.write"));
    }

    [Fact]
    public void Finite_recursion_through_optional_member_is_accepted()
    {
        var b = SampleContracts.UsersApi();
        var self = new TypeUse { TypeId = "demo.Tree", CodecId = "demo.Tree.codec", SemanticNullable = false };
        var children = b.ArrayOf("demo.TreeList", "TreeList", "System.Collections.Generic.List<Demo.Tree>", self);
        // The array is created before the Tree type exists; register the tree afterwards with the array as a child.
        b.ObjectOf("demo.Tree", "Tree", "Demo.Tree",
        [
            new Generator.Building.PropertySpec("name", b.Scalar("string"), Presence.Required, Presence.Required, Presence.Required),
            new Generator.Building.PropertySpec("children", children, Presence.Required, Presence.Required, Presence.Required),
        ], Builtins.NamesOrdinal, Builtins.DuplicatesReject);
        var (index, bag) = ValidateAll(b.BuildJson());
        Assert.DoesNotContain(bag.Items, d => d.Severity == DiagnosticSeverity.Error);
        Assert.NotNull(index);
    }

    [Theory]
    [InlineData("text/plain", false)]
    [InlineData("text/html", false)]
    [InlineData("text/csv; charset=utf-8", false)]
    [InlineData("text/event-stream", true)] // SSE: an unbounded stream, not supported
    [InlineData("text/json", true)] // a JSON body, not text
    [InlineData("text/plain; charset=iso-8859-1", true)] // text bodies are UTF-8
    [InlineData("application/xml", true)]
    public void Text_bodies_are_utf8_text_types_other_than_sse_and_json(string mediaType, bool rejected)
    {
        var b = SampleContracts.UsersApi();
        b.AddOperation(new Operation
        {
            Id = "users.page",
            Method = HttpMethodKind.GET,
            Route = "/users/page",
            Tags = ["users"],
            Parameters = [],
            RequestBody = new NoRequestBody(),
            Responses = [new Response { Id = "users.page.ok", Status = 200, Body = new TextResponseBody { MediaType = mediaType, Use = b.Scalar("string") }, ResultAdapterId = b.StandardResultAdapter(ResultAdapterKind.Text), Hydration = Hydration.ServerOnly, ExposedHeaders = [] }],
            PipelineBindingIds = [],
            Security = new Security { AuthPolicyId = Builtins.AuthAnonymous, RequestExecution = RequestExecution.BrowserAllowed, Redaction = new Redaction { Default = "mask", Rules = [] }, RequestHeaderAllowlist = [], CsrfPolicyId = Builtins.CsrfNone },
        });
        var (_, bag) = ValidateAll(b.BuildJson(), verifyHashes: false);
        Assert.Equal(rejected, bag.Items.Any(d => d.Rule == "SV29" && d.Code == TisiliaCodes.MediaTypeInvalid));
        Assert.Equal(rejected, bag.HasErrors);
    }

    [Theory]
    [InlineData("application/json", "application/json", null)]
    [InlineData("Application/JSON; Charset=\"UTF-8\"", "application/json", "utf-8")]
    [InlineData("text/plain;", "text/plain", null)] // RFC 9110 §5.6.6: parameters = *( OWS ";" OWS [ parameter ] )
    [InlineData("text/plain; ; charset=utf-8", "text/plain", "utf-8")]
    [InlineData("application/problem+json;charset=utf-8", "application/problem+json", "utf-8")]
    [InlineData("application/json; profile=\"a;b\"; charset=utf-8", "application/json", "utf-8")] // a quoted-string may hold ";"
    [InlineData("text/plain; title=\"say \\\"hi\\\"\"; charset=UTF-8", "text/plain", "utf-8")] // and quoted-pairs
    [InlineData("text/plain ;; charset=utf-8 ; ", "text/plain", "utf-8")]
    [InlineData("text/plain; charset=utf-8; charset=latin1", "text/plain", "utf-8")] // the first occurrence wins
    public void Media_types_parse_as_rfc_9110_defines_them(string value, string essence, string? charset)
    {
        var media = HttpRules.ParseMediaType(value);
        Assert.NotNull(media);
        Assert.Equal(essence, media.Essence);
        Assert.Equal(charset, media.Charset);
    }

    [Theory]
    [InlineData("text")]
    [InlineData("/json")]
    [InlineData("text/")]
    [InlineData("te xt/plain")]
    [InlineData("text/plain; charset")]
    [InlineData("text/plain; charset = utf-8")] // RFC 9110 §5.6.6: no whitespace around "="
    [InlineData("text/plain; charset= utf-8")]
    [InlineData("text / plain")]
    [InlineData("text/plain; title=\"open")] // an unterminated quoted-string
    [InlineData("text/plain; =utf-8")]
    [InlineData("text/plain; charset=")]
    [InlineData("text/plain; charset=utf 8")]
    [InlineData("text/plain charset=utf-8")]
    public void Malformed_media_types_do_not_parse(string value) => Assert.Null(HttpRules.ParseMediaType(value));

    private static void SetPointer(JsonObject root, string pointer, string replacementJson)
    {
        var segments = pointer.Split('/').Skip(1).Select(s => s.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)).ToArray();
        JsonNode current = root;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            current = current is JsonArray arr ? arr[int.Parse(segments[i], System.Globalization.CultureInfo.InvariantCulture)]! : current[segments[i]]!;
        }

        JsonNode? replacement;
        try
        {
            replacement = JsonNode.Parse(replacementJson);
        }
        catch (System.Text.Json.JsonException)
        {
            replacement = System.Text.Json.Nodes.JsonValue.Create(replacementJson);
        }

        var last = segments[^1];
        if (current is JsonArray array)
        {
            array[int.Parse(last, System.Globalization.CultureInfo.InvariantCulture)] = replacement;
        }
        else
        {
            current[last] = replacement;
        }
    }
}
