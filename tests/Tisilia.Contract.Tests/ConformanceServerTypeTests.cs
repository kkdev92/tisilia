using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Bindings;
using Tisilia.AspNetCore.Conformance;
using Tisilia.AspNetCore.Export;
using Tisilia.Generator.Closure;
using Tisilia.Generator.Conformance;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// The suite asks of a server what its types can do: System.Text.Json (v11.0.0) reads a body without a discriminator as the base type where that
/// can be created, a set holds an item once, a constructor may refuse a value, and a collection may be there to be written alone. An application
/// that has such types agrees with its contract, and one that does something else than its contract says still fails.
/// </summary>
public sealed partial class ConformanceServerTypeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-server-types-" + Guid.NewGuid().ToString("N"));

    public ConformanceServerTypeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task A_base_type_that_can_be_created_passes_the_suite()
    {
        await using var app = await StartAsync(MapUnions);
        // what System.Text.Json does with a body that names no variant: the base type, listed among its own derived types or not
        Assert.Equal("""{"kind":"animal","name":"Rex"}""", await PostAsync(app, "/animals", """{"name":"Rex"}"""));
        Assert.Equal("\"Visit\"", await PostAsync(app, "/visits", """{"room":"1"}"""));
        Assert.Equal("""{"kind":"notice","text":"x"}""", await PostAsync(app, "/notices", """{"kind":"unheard-of","text":"x"}"""));

        var export = Export(app);
        await SuiteRun.PassesAsync(_dir, export);
    }

    /// <summary>What the server reads as its base type is no claim of the suite, which lists it; every other invalid body of the type is still one.</summary>
    [Fact]
    public async Task Bodies_that_name_no_variant_are_invalid_requests_where_the_server_refuses_them()
    {
        await using var app = await StartAsync(MapUnions);
        var export = Export(app);
        var (suite, _) = await SuiteRun.RunAsync(_dir, export);
        string[] Reasons(string type, RunnerTarget target) => [.. suite.Cases.OfType<NegativeWireCase>().Where(c => c.Target == target && Reads(c.CodecId, type)).Select(c => c.Reason).Order(StringComparer.Ordinal)];
        bool Reads(string codecId, string type) => export.Index!.Types[export.Index.Codecs[codecId].TypeId] is { Shape: UnionShape } model && model.ClrIdentity.EndsWith("+" + type, StringComparison.Ordinal)
            && !codecId.EndsWith(".nullable", StringComparison.Ordinal);
        Assert.Equal(["array-token", "missing-discriminator", "string-token", "unknown-tag"], Reasons(nameof(Beast), RunnerTarget.Dotnet));
        Assert.Equal(["array-token", "string-token", "unknown-tag"], Reasons(nameof(Animal), RunnerTarget.Dotnet));
        Assert.Equal(["array-token", "string-token", "unknown-tag"], Reasons(nameof(Visit), RunnerTarget.Dotnet));
        Assert.Equal(["array-token", "string-token"], Reasons(nameof(Notice), RunnerTarget.Dotnet));
        // the server writes the discriminator of every variant, so the client's decoder refuses a response without one whatever the base type is
        Assert.Equal(["array-token", "missing-discriminator", "string-token", "unknown-tag"], Reasons(nameof(Animal), RunnerTarget.Node));

        Assert.All(suite.LeftOut!, entry => Assert.Equal(RunnerProtocol.ReadAsBaseType, entry.Reason));
        Assert.Equal(1, Assert.Single(suite.LeftOut!, entry => Reads(entry.CodecId, nameof(Animal))).Cases);
        Assert.Equal(2, Assert.Single(suite.LeftOut!, entry => Reads(entry.CodecId, nameof(Notice))).Cases);
        Assert.DoesNotContain(suite.LeftOut!, entry => entry.CodecId.Contains(nameof(Beast), StringComparison.Ordinal));
    }

    /// <summary>The discriminator of the contract is <c>kind</c>; to this server it is a member it does not know, and no body names a variant.</summary>
    [Theory]
    [InlineData("animals")]
    [InlineData("beasts")]
    [InlineData("visits")]
    public async Task A_server_that_reads_another_discriminator_fails_the_suite(string operation)
    {
        await using var app = await StartAsync(MapUnions);
        var server = ServedWith(Export(app), json => json.TypeInfoResolver = new DefaultJsonTypeInfoResolver().WithAddedModifier(type =>
        {
            if (type.PolymorphismOptions is { } polymorphism)
            {
                polymorphism.TypeDiscriminatorPropertyName = "sort";
            }
        }));
        Assert.Contains(await SuiteRun.FailuresAsync(_dir, server, operations: operation), f => f.StartsWith("request.", StringComparison.Ordinal));
    }

    /// <summary>A body that names the base type is a claim like any other, although the server reads the base type from it: this server takes a member that the contract refuses.</summary>
    [Fact]
    public async Task A_server_that_takes_more_in_a_body_that_names_the_base_type_fails_the_suite()
    {
        await using var app = await StartAsync(MapUnions, json => json.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow);
        var export = Export(app);
        Assert.Empty(await SuiteRun.FailuresAsync(_dir, export, operations: "animals"));
        var failures = await SuiteRun.FailuresAsync(_dir, ServedWith(export, json => json.UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip), operations: "animals");
        Assert.Contains(failures, f => f.StartsWith("negative.dotnet.", StringComparison.Ordinal) && f.Contains(".animal.", StringComparison.Ordinal) && f.Contains("unknown-member", StringComparison.Ordinal));
    }

    /// <summary>The export of an application, for a server that reads and writes with other options than its contract says.</summary>
    private static ExportResult ServedWith(ExportResult export, Action<JsonSerializerOptions> change)
    {
        var changed = new Dictionary<JsonSerializerOptions, JsonSerializerOptions>(ReferenceEqualityComparer.Instance);
        var adapters = new RunnerAdapterTable();
        foreach (var adapter in export.Adapters!.CodecIds.SelectMany(id => export.Index!.Profiles.Keys.Select(profile => export.Adapters.Find(id, profile)).OfType<RunnerAdapter>()))
        {
            if (!changed.TryGetValue(adapter.Options, out var options))
            {
                options = changed[adapter.Options] = new JsonSerializerOptions(adapter.Options);
                change(options);
            }

            adapters.Add(adapter with { Options = options });
        }

        return export with { Adapters = adapters };
    }

    private static void MapUnions(WebApplication app)
    {
        app.MapPost("/animals", (Animal value) => TypedResults.Ok(value)).WithTisiliaOperation("animals");
        app.MapPost("/beasts", (Beast value) => TypedResults.Ok(value)).WithTisiliaOperation("beasts");
        app.MapPost("/visits", (Visit value) => TypedResults.Ok(value.GetType().Name)).WithTisiliaOperation("visits");
        app.MapPost("/notices", (Notice value) => TypedResults.Ok(value)).WithTisiliaOperation("notices");
    }

    /// <summary>
    /// The type of the items has one model in a request and another in a response, so the set of a response has a codec that no request has. The
    /// suite gives a set or a stack one item in both, and a list more than one.
    /// </summary>
    [Fact]
    public async Task Sets_and_stacks_of_objects_pass_the_suite()
    {
        await using var app = await StartAsync(app =>
        {
            app.MapGet("/tags", () => TypedResults.Ok(new Tagged([], new HashSet<Tag>(), new(), [], new HashSet<Tag>(), []))).WithTisiliaOperation("tags");
            app.MapPost("/tags", (Tagged value) => TypedResults.Ok(value)).WithTisiliaOperation("echo");
            app.MapGet("/groups", () => TypedResults.Ok(new List<HashSet<Tag>>())).WithTisiliaOperation("groups");
        });
        var export = Export(app);
        await SuiteRun.PassesAsync(_dir, export);

        var values = SuiteBuilder.Build(export.Index!, ContractClosure.Compute(export.Index!, ["tags"]), new SuiteOptions()).Cases.OfType<ResponseRoundTripCase>()
            .Select(c => c.Domain).OfType<JsonObjectValue>().Where(value => DomainAst.Entry(value, "ordered") is not null).ToList();
        Assert.NotEmpty(values);
        int Most(string member) => values.Max(value => (DomainAst.Entry(value, member) as JsonArrayValue)?.Items.Count ?? 0);
        Assert.Equal([1, 1, 1, 1, 1], new[] { "tags", "items", "recent", "fixed", "known" }.Select(Most));
        Assert.True(Most("ordered") >= 2);
    }

    /// <summary>The members may be null in a response, whatever their annotations say, and no value of these types has one: their code refuses it.</summary>
    [Fact]
    public async Task Response_values_that_the_types_of_the_server_refuse_are_left_out()
    {
        await using var app = await StartAsync(app =>
        {
            app.MapGet("/order", () => TypedResults.Ok(new Order("a", "b", [], 1, new Address { City = "c" }))).WithTisiliaOperation("order");
            app.MapGet("/orders", () => TypedResults.Ok(new List<Order>())).WithTisiliaOperation("orders");
            app.MapGet("/places", () => TypedResults.Ok(new HashSet<Address>())).WithTisiliaOperation("places");
            app.MapGet("/reading", () => TypedResults.Ok(new Reading(1))).WithTisiliaOperation("reading");
        });
        var export = Export(app);
        await SuiteRun.PassesAsync(_dir, export);

        var (suite, _) = await SuiteRun.RunAsync(_dir, export, operations: "reading");
        var left = Assert.Single(suite.LeftOut!, entry => !entry.CodecId.EndsWith(".nullable", StringComparison.Ordinal));
        Assert.StartsWith(RunnerProtocol.RefusedValue + nameof(ArgumentOutOfRangeException) + "@", left.Reason, StringComparison.Ordinal);
        Assert.EndsWith(nameof(Reading), left.Reason, StringComparison.Ordinal);
        Assert.Equal(15, left.Cases + suite.Cases.OfType<ResponseRoundTripCase>().Count(c => c.CodecId == left.CodecId));
    }

    [Fact]
    public async Task A_request_that_the_contract_allows_and_the_server_refuses_fails_the_suite()
    {
        await using var app = await StartAsync(app => app.MapPost("/labels", (Label value) => TypedResults.NoContent()).WithTisiliaOperation("labels"));
        var failures = await SuiteRun.FailuresAsync(_dir, Export(app));
        Assert.Contains(failures, f => f.StartsWith("request.", StringComparison.Ordinal) && f.Contains(nameof(ArgumentNullException), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_type_that_refuses_every_value_fails_the_suite()
    {
        await using var app = await StartAsync(app => app.MapGet("/code", () => TypedResults.Ok(new Code("ABC-1"))).WithTisiliaOperation("code"));
        var failure = Assert.Single(await SuiteRun.FailuresAsync(_dir, Export(app)));
        Assert.StartsWith("response.", failure, StringComparison.Ordinal);
        Assert.Contains(nameof(FormatException), failure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Collections_that_are_only_written_pass_the_suite()
    {
        await using var app = await StartAsync(app =>
        {
            app.MapGet("/written", () => TypedResults.Ok(Written.Sample())).WithTisiliaOperation("written");
            app.MapGet("/own", () => TypedResults.Ok(Own.Sample())).WithTisiliaOperation("own");
            app.MapGet("/query", () => new List<Tag> { new("a", 1) }.AsQueryable()).WithTisiliaOperation("query");
            app.MapGet("/sorted", () => new List<Tag> { new("a", 1) }.OrderBy(tag => tag.Rank)).WithTisiliaOperation("sorted");
            app.MapGet("/values", () => new Dictionary<int, Tag> { [7] = new("a", 1) }.Values).WithTisiliaOperation("values");
            app.MapGet("/keys", () => new Dictionary<string, string> { ["a"] = "b" }.Keys).WithTisiliaOperation("keys");
        });
        Assert.Equal("""{"list":[{"name":"a","rank":1}],"byName":{"a":{"name":"a","rank":1}},"set":[{"name":"a","rank":1}],"bag":[2,1],"frozen":["x"],"frozenByName":{"x":1},"numbers":["7"]}""", await GetAsync(app, "/written"));
        Assert.Equal("""{"page":[{"name":"a","rank":1}],"paged":[2,1],"filled":[1,2],"built":[1,2],"settings":{"a":1},"latest":[2,1]}""", await GetAsync(app, "/own"));
        await SuiteRun.PassesAsync(_dir, Export(app));
    }

    [Fact]
    public async Task Objects_that_are_only_written_pass_the_suite()
    {
        await using var app = await StartAsync(app =>
        {
            app.MapGet("/card", () => TypedResults.Ok(new Card(new Tag("a", 1)))).WithTisiliaOperation("card");
            app.MapGet("/ticket", () => TypedResults.Ok(new Ticket(new Tag("a", 1)))).WithTisiliaOperation("ticket");
        });
        Assert.Equal("""{"name":"a","tags":[{"name":"a","rank":1}]}""", await GetAsync(app, "/card"));
        Assert.Equal("""{"name":"a","rank":1}""", await GetAsync(app, "/ticket"));
        await SuiteRun.PassesAsync(_dir, Export(app));
    }

    [Fact]
    public async Task A_collection_the_runner_cannot_make_fails_with_the_name_of_its_type()
    {
        await using var app = await StartAsync(app => app.MapGet("/sealed", () => TypedResults.Ok(SealedOff.Sample())).WithTisiliaOperation("sealed"));
        Assert.Equal("[1,2]", await GetAsync(app, "/sealed"));
        var failures = await SuiteRun.FailuresAsync(_dir, Export(app));
        Assert.NotEmpty(failures);
        Assert.All(failures, f => Assert.Contains(nameof(SealedOff), f[f.IndexOf(": ", StringComparison.Ordinal)..], StringComparison.Ordinal));
    }

    /// <summary>What the server writes is not what it was given: the suite says so, as it does of a setter that changes a value.</summary>
    [Fact]
    public async Task A_collection_that_changes_its_items_fails_the_suite()
    {
        await using var app = await StartAsync(app => app.MapGet("/first", () => TypedResults.Ok(new FirstOnly([1, 2]))).WithTisiliaOperation("first"));
        Assert.Contains(await SuiteRun.FailuresAsync(_dir, Export(app)), f => f.StartsWith("response.", StringComparison.Ordinal) && f.Contains("mismatch", StringComparison.Ordinal));
    }

    /// <summary>
    /// The runner reads and writes a key in a dictionary, and makes a collection that is only written of a list. The metadata of an application without reflection
    /// (a source generated context alone, as in the template for Native AOT) names neither.
    /// </summary>
    [Fact]
    public async Task An_application_with_a_source_generated_context_alone_passes_the_suite()
    {
        await using var app = await StartAsync(app =>
        {
            app.MapPost("/keyed", (Keyed value) => TypedResults.Ok(value)).WithTisiliaOperation("keyed");
            app.MapGet("/written", () => TypedResults.Ok(Written.Sample())).WithTisiliaOperation("written");
        }, json => json.TypeInfoResolver = ServerTypesContext.Default);
        Assert.Null(ServerTypesContext.Default.GetTypeInfo(typeof(Dictionary<Level, int>)));
        Assert.Null(ServerTypesContext.Default.GetTypeInfo(typeof(List<Tag>)));

        var export = Export(app);
        var (suite, results) = await SuiteRun.RunAsync(_dir, export);
        Assert.All(results, result => Assert.True(result.Status == CaseStatus.Passed, result.Id + ": " + result.Message));
        foreach (var direction in new[] { true, false })
        {
            Assert.Equal("DateOnly Guid Int32 Level String", string.Join(' ', suite.Cases.OfType<KeyRoundTripCase>().Where(c => c.RequestDirection == direction)
                .Select(c => export.Index!.Types[export.Index.Codecs[c.CodecId].TypeId].ClrIdentity.Split('.', '+')[^1]).Distinct().Order(StringComparer.Ordinal)));
        }
    }

    /// <summary>
    /// System.Text.Json reads these members and writes none of them. What the server made of a request is still there to be compared, by the getter that the type keeps
    /// to itself.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Members_with_a_getter_that_is_not_public_are_compared(bool generated)
    {
        await using var app = await StartAsync(app =>
        {
            app.MapPost("/sign-in", (SignIn value) => TypedResults.NoContent()).WithTisiliaOperation("sign-in");
            app.MapPost("/marked", (Marked value) => TypedResults.NoContent()).WithTisiliaOperation("marked");
            app.MapPost("/sealed", (Sealed value) => TypedResults.NoContent()).WithTisiliaOperation("sealed");
        }, generated ? json => json.TypeInfoResolver = ServerTypesContext.Default : null);
        var export = Export(app);
        Assert.Equal(["code", "name", "password", "pin", "secret"], MembersOf(export, nameof(SignIn)));
        Assert.Equal(Grade.G2, GradeOfRequests(export, nameof(SignIn)));
        await SuiteRun.PassesAsync(_dir, export, operations: "sign-in");

        // the setter of one stores something else, and the getter of another throws: the comparison sees both
        Assert.Contains(await SuiteRun.FailuresAsync(_dir, export, operations: "marked"), f => f.StartsWith("request.", StringComparison.Ordinal) && f.Contains("mismatch", StringComparison.Ordinal));
        Assert.Contains(await SuiteRun.FailuresAsync(_dir, export, operations: "sealed"), f => f.Contains("internal.InvalidOperationException", StringComparison.Ordinal));
    }

    /// <summary>A member with a setter alone: nothing but the type knows what became of the value, so the request claims no round trip, and neither does one that holds the type.</summary>
    [Fact]
    public async Task A_member_without_a_getter_claims_no_round_trip()
    {
        await using var app = await StartAsync(app => app.MapPost("/resets", (ResetRequest value) => TypedResults.Ok(value.Reset.Matches("a"))).WithTisiliaOperation("resets"));
        Assert.Equal("true", await PostAsync(app, "/resets", """{"reset":{"name":"x","password":"a"},"attempt":1}"""));

        var export = Export(app);
        var warning = Assert.Single(export.Diagnostics.Items, d => d.Rule == "SV19");
        Assert.Contains($"'{nameof(Reset)}' takes {nameof(Reset.Password)} but has no getter for it", warning.Message, StringComparison.Ordinal);
        foreach (var type in new[] { nameof(Reset), nameof(ResetRequest) })
        {
            Assert.Equal((Grade.G1, true), (GradeOfRequests(export, type), RequestEquivalence(export, type).NotPreserved.Contains("member-value:password")));
        }

        var (suite, results) = await SuiteRun.RunAsync(_dir, export);
        Assert.All(results, result => Assert.True(result.Status == CaseStatus.Passed, result.Id + ": " + result.Message));
        Assert.Contains(suite.NotApplicable, entry => entry.EquivalenceId == RequestEquivalence(export, nameof(Reset)).Id && entry.Reason == "grade-g1-no-round-trip-claim");
        // an invalid body is still refused
        Assert.Contains(suite.Cases.OfType<NegativeWireCase>(), c => c.Target == RunnerTarget.Dotnet && export.Index!.Codecs[c.CodecId].Capabilities.Request?.EquivalenceId == RequestEquivalence(export, nameof(Reset)).Id);
    }

    /// <summary>The claim is that of the type wherever the type is: an item, a value, behind a discriminator. A registration does not show the value either, and an opaque one says so.</summary>
    [Theory]
    [InlineData(null, null, 1)]
    [InlineData(BehaviorEffect.Identity, nameof(InCash.Till), 1)]
    [InlineData(BehaviorEffect.Opaque, nameof(InCash.Till), 0)]
    [InlineData(BehaviorEffect.Opaque, null, 0)]
    public async Task A_type_without_a_getter_lowers_the_claim_of_those_that_hold_it(BehaviorEffect? registered, string? member, int warnings)
    {
        await using var app = await StartAsync(app =>
        {
            app.MapPost("/payments", (List<Payment> value) => TypedResults.Ok(value.Count)).WithTisiliaOperation("payments");
            app.MapPost("/cards", (Dictionary<string, ByCard> value) => TypedResults.Ok(value.Count)).WithTisiliaOperation("cards");
        }, tisilia: o =>
        {
            if (registered is { } effect)
            {
                o.Behaviors.Add(new BehaviorRegistration
                {
                    ClrType = typeof(InCash),
                    MemberName = member,
                    Kind = member is null ? BehaviorKind.Other : BehaviorKind.Setter,
                    Effect = effect,
                    ModuleId = "server-types.till",
                    Artifacts = [new ModuleArtifactSpec(ArtifactTarget.Dotnet, "bin/ServerTypes.dll", "sha256:" + new string('c', 64))],
                    DotnetBehaviorExport = "Till",
                    SettingsText = "keeps the till",
                });
            }
        });
        var export = Export(app);
        Assert.Equal(warnings, export.Diagnostics.Items.Count(d => d.Rule == "SV19"));
        Assert.Equal((Grade.G2, Grade.G1, Grade.G1), (GradeOfRequests(export, nameof(ByCard)), GradeOfRequests(export, nameof(InCash)), GradeOfRequests(export, nameof(Payment))));
        await SuiteRun.PassesAsync(_dir, export);
    }

    /// <summary>A type info modifier that takes the getter from the serializer, so that no response has the member, does not take it from the type.</summary>
    [Fact]
    public async Task Members_that_a_modifier_changes_are_compared()
    {
        // two members are in no response, and the third has another name in the JSON
        var resolver = new DefaultJsonTypeInfoResolver().WithAddedModifier(static info =>
        {
            foreach (var member in info.Properties.Where(p => p.Name is "name" or "note"))
            {
                member.Get = null;
            }

            foreach (var member in info.Properties.Where(p => p.Name == "rank"))
            {
                member.Name = "place";
            }
        });
        await using var app = await StartAsync(app => app.MapPost("/noted", (Noted value) => TypedResults.Ok(value)).WithTisiliaOperation("noted"), json => json.TypeInfoResolver = resolver, o => o.Resolvers.Add(new ResolverRegistration
        {
            Matches = r => ReferenceEquals(r, resolver),
            Id = "server-types.resolver.names",
            ModuleId = "server-types.names",
            Artifacts = [new ModuleArtifactSpec(ArtifactTarget.Dotnet, "bin/ServerTypes.dll", "sha256:" + new string('c', 64))],
            DotnetExport = "Names",
            SettingsText = "no response has a name, and the rank is a place",
        }));
        Assert.Equal("""{"place":1}""", await PostAsync(app, "/noted", """{"name":"a","note":"b","place":1}"""));
        var export = Export(app);
        Assert.Empty(export.Diagnostics.Items);
        Assert.Equal(["name", "note", "place"], MembersOf(export, nameof(Noted)));
        Assert.Equal(Grade.G2, GradeOfRequests(export, nameof(Noted)));
        await SuiteRun.PassesAsync(_dir, export);
    }

    private static Equivalence RequestEquivalence(ExportResult export, string type) => Assert.Single(RequestEquivalences(export, type));

    /// <summary>A type may have an equivalence of its own and one behind a discriminator.</summary>
    private static Grade GradeOfRequests(ExportResult export, string type) => Assert.Single(RequestEquivalences(export, type).Select(e => e.Grade).Distinct());

    private static IEnumerable<Equivalence> RequestEquivalences(ExportResult export, string type)
        => export.Index!.Equivalences.Values.Where(e => e.Scope == EquivalenceScope.Request && export.Index.Types[e.DomainTypeId].ClrIdentity.EndsWith("+" + type, StringComparison.Ordinal));

    private static IEnumerable<string> MembersOf(ExportResult export, string type)
        => ((ObjectShape)export.Index!.Types.Values.First(t => t.ClrIdentity.EndsWith("+" + type, StringComparison.Ordinal)).Shape).Properties.Select(p => p.Name).Order(StringComparer.Ordinal);

    private static async Task<string> PostAsync(WebApplication app, string path, string json)
    {
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var response = await client.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));
        Assert.Equal(200, (int)response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<string> GetAsync(WebApplication app, string path)
    {
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        return await client.GetStringAsync(path);
    }

    private static async Task<WebApplication> StartAsync(Action<WebApplication> map, Action<JsonSerializerOptions>? json = null, Action<TisiliaOptions>? tisilia = null)
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(o => json?.Invoke(o.SerializerOptions));
        builder.Services.AddTisilia(o => { o.ApiId = "server-types"; tisilia?.Invoke(o); });
        var app = builder.Build();
        map(app);
        await app.StartAsync();
        return app;
    }

    private static ExportResult Export(WebApplication app)
    {
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        return export;
    }

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
    [JsonDerivedType(typeof(Animal), "animal")]
    [JsonDerivedType(typeof(Dog), "dog")]
    public class Animal
    {
        public string Name { get; set; } = "";
    }

    public sealed class Dog : Animal
    {
        public int Age { get; set; }
    }

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
    [JsonDerivedType(typeof(Cat), "cat")]
    [JsonDerivedType(typeof(Bird), "bird")]
    public abstract class Beast
    {
        public string Name { get; set; } = "";
    }

    public sealed class Cat : Beast
    {
        public int Lives { get; set; }
    }

    public sealed class Bird : Beast
    {
        public bool Flies { get; set; }
    }

    /// <summary>Read and never written: a response would need the type among its own derived types.</summary>
    [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
    [JsonDerivedType(typeof(Checkup), "checkup")]
    [JsonDerivedType(typeof(Surgery), "surgery")]
    public class Visit
    {
        public string Room { get; set; } = "";
    }

    public sealed class Checkup : Visit
    {
        public int Minutes { get; set; }
    }

    public sealed class Surgery : Visit
    {
        public string Surgeon { get; set; } = "";
    }

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind", IgnoreUnrecognizedTypeDiscriminators = true)]
    [JsonDerivedType(typeof(Notice), "notice")]
    [JsonDerivedType(typeof(Alarm), "alarm")]
    public class Notice
    {
        public string Text { get; set; } = "";
    }

    public sealed class Alarm : Notice
    {
        public int Level { get; set; }
    }

    public sealed record Tag(string Name, int Rank);

    public sealed class Noted
    {
        [JsonInclude]
        public string Note = "";

        public string Name { get; set; } = "";

        public int Rank { get; set; }
    }

    public enum Level
    {
        Low,

        [JsonStringEnumMemberName("top")]
        High,
    }

    public sealed record Keyed(Dictionary<string, string> ByName, Dictionary<int, Tag> ByNumber, Dictionary<Guid, bool> ById, Dictionary<DateOnly, decimal> ByDay, Dictionary<Level, Tag?> ByLevel);

    public class Account
    {
        public string Secret { private get; set; } = "";
    }

    public sealed class SignIn : Account
    {
        public string Name { get; set; } = "";

        public string Password { private get; set; } = "";

        public int Pin { internal get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
        public string? Code { get; set; }
    }

    public sealed class Marked
    {
        public string Text { private get; set => field = value + "!"; } = "";
    }

    public sealed class Sealed
    {
        public string Text { private get => throw new InvalidOperationException("sealed: " + field); set; } = "";
    }

    public sealed class Reset
    {
        private string _password = "";

        public string Name { get; set; } = "";

        public string Password { set => _password = value; }

        public bool Matches(string password) => _password == password;
    }

    public sealed record ResetRequest(Reset Reset, int Attempt);

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
    [JsonDerivedType(typeof(ByCard), "card")]
    [JsonDerivedType(typeof(InCash), "cash")]
    public abstract class Payment
    {
        public string Payer { private get; set; } = "";
    }

    public sealed class ByCard : Payment
    {
        public string Number { private get; set; } = "";
    }

    public sealed class InCash : Payment
    {
        private int _till;

        public int Till { set => _till = value; }

        internal bool Open => _till > 0;
    }

    [JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true)]
    [JsonSerializable(typeof(Keyed))]
    [JsonSerializable(typeof(Written))]
    [JsonSerializable(typeof(SignIn))]
    [JsonSerializable(typeof(Marked))]
    [JsonSerializable(typeof(Sealed))]
    internal sealed partial class ServerTypesContext : JsonSerializerContext;

    public sealed record Tagged(HashSet<Tag> Tags, ISet<Tag> Items, Stack<Tag> Recent, ImmutableHashSet<Tag> Fixed, IReadOnlySet<Tag> Known, List<Tag> Ordered);

    public sealed class Order
    {
        public Order(string id, string customer, IReadOnlyList<Line> lines, int number, Address address)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            ArgumentException.ThrowIfNullOrEmpty(customer);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);
            if (lines.Any(line => line.Text.Length == 0))
            {
                throw new InvalidOperationException("a line has a text");
            }

            (Id, Customer, Lines, Number, Address) = (id, customer, lines, number, address ?? throw new NotSupportedException("an order has an address"));
        }

        public string Id { get; }

        public string Customer { get; }

        public IReadOnlyList<Line> Lines { get; }

        public int Number { get; }

        public Address Address { get; }
    }

    public sealed record Line(string Text, int Count);

    public sealed class Address
    {
        public string City { get; init => field = value ?? throw new ArgumentNullException(nameof(value)); } = "";

        // a set asks for it, and a city that is null has none
        public override int GetHashCode() => City.GetHashCode(StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is Address other && other.City == City;
    }

    public sealed class Reading
    {
        public Reading(double value) => Value = value is >= 0 and <= 1000 ? value : throw new ArgumentOutOfRangeException(nameof(value));

        public double Value { get; }
    }

    /// <summary>The annotation says that a name may be null, and the constructor says that it may not.</summary>
    public sealed class Label
    {
        public Label(string? name, int size)
        {
            ArgumentNullException.ThrowIfNull(name);
            (Name, Size) = (name, size);
        }

        public string? Name { get; }

        public int Size { get; }
    }

    public sealed class Code
    {
        public Code(string text) => Text = text is { Length: 5 } && text[3] == '-' ? text : throw new FormatException("a code is three letters, a hyphen and a digit");

        public string Text { get; }
    }

    public sealed record Written(ReadOnlyCollection<Tag> List, ReadOnlyDictionary<string, Tag> ByName, ReadOnlySet<Tag> Set, ConcurrentBag<int> Bag, FrozenSet<string> Frozen,
        FrozenDictionary<string, int> FrozenByName, [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] ReadOnlyCollection<int> Numbers)
    {
        public static Written Sample()
        {
            var tag = new Tag("a", 1);
            return new Written(new([tag]), new(new Dictionary<string, Tag> { ["a"] = tag }), new(new HashSet<Tag> { tag }), new([1, 2]), new[] { "x" }.ToFrozenSet(),
                new Dictionary<string, int> { ["x"] = 1 }.ToFrozenDictionary(), new([7]));
        }
    }

    /// <summary>Collections of the application's own, each made in another way: from its items, from its items and more, one by one, by a builder.</summary>
    public sealed record Own(Page<Tag> Page, PagedList<int> Paged, Filled Filled, Built Built, Settings Settings, Latest Latest)
    {
        public static Own Sample() => new(new([new("a", 1)]), new([2, 1], 2, 1, 10), new() { 1, 2 }, [1, 2], new(new Dictionary<string, int> { ["a"] = 1 }), new([1, 2]));
    }

    public sealed class Page<T>(IReadOnlyList<T> items) : IEnumerable<T>
    {
        public IEnumerator<T> GetEnumerator() => items.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public sealed class PagedList<T> : List<T>
    {
        public PagedList(T[] items, int count, int page, int size)
        {
            AddRange(items);
            (Pages, Number) = (count / size, page);
        }

        public int Pages { get; }

        public int Number { get; }
    }

    public sealed class Filled : IEnumerable<int>
    {
        private readonly List<int> _items = [];

        public void Add(int item) => _items.Add(item);

        public IEnumerator<int> GetEnumerator() => _items.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [CollectionBuilder(typeof(Built), nameof(Create))]
    public sealed class Built : IEnumerable<int>
    {
        private readonly int[] _items;

        private Built(int[] items) => _items = items;

        public static Built Create(ReadOnlySpan<int> items) => new(items.ToArray());

        public IEnumerator<int> GetEnumerator() => ((IEnumerable<int>)_items).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public sealed class Settings(IDictionary<string, int> entries) : IReadOnlyDictionary<string, int>
    {
        public int this[string key] => entries[key];

        public IEnumerable<string> Keys => entries.Keys;

        public IEnumerable<int> Values => entries.Values;

        public int Count => entries.Count;

        public bool ContainsKey(string key) => entries.ContainsKey(key);

        public bool TryGetValue(string key, out int value) => entries.TryGetValue(key, out value);

        public IEnumerator<KeyValuePair<string, int>> GetEnumerator() => entries.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>The last item comes first.</summary>
    public sealed class Latest(IEnumerable<int> items) : IEnumerable<int>
    {
        private readonly List<int> _items = [.. items.Reverse()];

        public IEnumerator<int> GetEnumerator() => _items.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public sealed class SealedOff : IEnumerable<int>
    {
        private SealedOff()
        {
        }

        public static SealedOff Sample() => new();

        public IEnumerator<int> GetEnumerator() => new List<int> { 1, 2 }.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public sealed class FirstOnly(int[] items) : IEnumerable<int>
    {
        public IEnumerator<int> GetEnumerator() => items.Take(1).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>Made of what the application has: its constructor takes no member of it.</summary>
    public sealed class Card
    {
        public Card(Tag tag) => (Name, Tags) = (tag.Name, [tag]);

        public string Name { get; set; }

        public List<Tag> Tags { get; set; }
    }

    public sealed record Ticket(string Name, int Rank)
    {
        public Ticket(Tag tag)
            : this(tag.Name, tag.Rank)
        {
        }
    }
}
