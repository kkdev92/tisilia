using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Bindings;
using Tisilia.AspNetCore.Codecs;
using Tisilia.AspNetCore.Export;
using Tisilia.Generator.Canonical;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Diff;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// What the diff says of a change to an API, from the contracts the API exports before and after it. The one who reads a value
/// decides: the new server reads the request a client of the old contract writes, and that client reads what the new server
/// answers. A change breaks when the reader refuses a value the writer may write, and is compatible when it reads each of them.
/// </summary>
public sealed class ContractDiffCompatibilityTests(ContractDiffCompatibilityTests.Versions versions, ITestOutputHelper output) : IClassFixture<ContractDiffCompatibilityTests.Versions>
{
    public sealed record One<T>(T Value);

    public sealed record Name(string First);

    public sealed record FullName(string First, string? Last);

    public sealed class Sparse
    {
        public int Id { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Note { get; set; }
    }

    public sealed record Dense(int Id);

    public sealed class Open
    {
        public int Id { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? More { get; set; }
    }

    public sealed class OpenWithNote
    {
        public int Id { get; set; }

        public string? Note { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? More { get; set; }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record Closed(int Id);

    public sealed class Floats
    {
        public double Value { get; set; }
    }

    public sealed class NamedFloats
    {
        [JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)]
        public double Value { get; set; }
    }

    public sealed class StrictFloats
    {
        [JsonNumberHandling(JsonNumberHandling.Strict)]
        public double Value { get; set; }
    }

    public enum Two { Red, Green }

    public enum Three { Red, Green, Blue }

    public enum Renamed { Red, Verde }

    public enum Renumbered { Red, Green = 5 }

    [Flags]
    public enum TwoFlags { Red = 1, Green = 2 }

    public enum TwoNoFlags { Red = 1, Green = 2 }

    [JsonConverter(typeof(JsonStringEnumConverter<TwoNames>))]
    public enum TwoNames { Red, Green }

    [JsonConverter(typeof(JsonStringEnumConverter<ThreeNames>))]
    public enum ThreeNames { Red, Green, Blue }

    [JsonConverter(typeof(JsonStringEnumConverter<RenamedNames>))]
    public enum RenamedNames { Red, Verde }

    [JsonConverter(typeof(JsonStringEnumConverter<SameNames>))]
    public enum SameNames { Red, [JsonStringEnumMemberName("Green")] Verde }

    [JsonConverter(typeof(JsonStringEnumConverter<LoudNames>))]
    public enum LoudNames { Red, GREEN }

    [JsonConverter(typeof(JsonStringEnumConverter<LoudByAttribute>))]
    public enum LoudByAttribute { Red, [JsonStringEnumMemberName("GREEN")] Green }

    [JsonConverter(typeof(JsonStringEnumConverter<RenumberedNames>))]
    public enum RenumberedNames { Red, Green = 5 }

    [JsonConverter(typeof(OnlyNames<TwoOnlyNames>))]
    public enum TwoOnlyNames { Red, Green }

    [JsonConverter(typeof(OnlyNames<ThreeOnlyNames>))]
    public enum ThreeOnlyNames { Red, Green, Blue }

    [JsonConverter(typeof(OnlyNames<LoudOnlyNames>))]
    public enum LoudOnlyNames { Red, GREEN }

    public sealed class OnlyNames<T>() : JsonStringEnumConverter<T>(null, allowIntegerValues: false)
        where T : struct, Enum;

    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public union NumberOrText(int, string);

    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public union FlagTextOrNumber(bool, string, int);

    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public union NumberOrOptionalText(int, string?);

    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public union LongOrText(long, string);

    /// <summary>Reads its number from a JSON string as well, as the web defaults do.</summary>
    public union NumberOrFlag(int, bool);

    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public union StrictNumberOrFlag(int, bool);

    public union NameOrFlag(Name, bool);

    public union GivenOrFlag(Given, bool);

    public union FullNameOrFlag(FullName, bool);

    public sealed record Given(string First);

    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public union NumberAlone(int);

    public union NameAlone(Name);

    public union FullNameAlone(FullName);

    public union LinkOrFlag(Uri, bool);

    /// <summary>The contracts of one API and of the next version of it, in which one thing changed in each operation, and what the diff says of them.</summary>
    public sealed class Versions : IAsyncLifetime
    {
        private readonly List<Action<WebApplication>> _before = [];
        private readonly List<Action<WebApplication>> _after = [];

        public DiffResult Difference { get; private set; } = null!;

        public async ValueTask InitializeAsync()
        {
            Values();
            Requests();
            Forms();
            Responses();
            Difference = await CompareAsync(app => _before.ForEach(map => map(app)), app => _after.ForEach(map => map(app)));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        /// <summary>A value that one operation reads and another writes.</summary>
        private void Value<TBefore, TAfter>(string change)
        {
            Map<TBefore>(_before);
            Map<TAfter>(_after);

            void Map<T>(List<Action<WebApplication>> version) => version.Add(app =>
            {
                app.MapPost($"/{change}", ([FromBody] T value) => TypedResults.NoContent()).WithTisiliaOperation($"read.{change}");
                app.MapGet($"/{change}", () => TypedResults.Ok(default(T)!)).WithTisiliaOperation($"written.{change}");
            });
        }

        private void Operation(string change, Func<WebApplication, IEndpointConventionBuilder> before, Func<WebApplication, IEndpointConventionBuilder> after)
        {
            _before.Add(app => before(app).WithTisiliaOperation(change));
            _after.Add(app => after(app).WithTisiliaOperation(change));
        }

        private void Values()
        {
            Value<One<int>, One<long>>("int-to-long");
            Value<One<long>, One<int>>("long-to-int");
            Value<One<int>, One<double>>("int-to-double");
            Value<One<long>, One<double>>("long-to-double");
            Value<One<float>, One<double>>("float-to-double");
            Value<One<decimal>, One<double>>("decimal-to-double");
            Value<NamedFloats, StrictFloats>("named-floats-to-strict");
            Value<NamedFloats, Floats>("named-floats-to-any-text");
            Value<Floats, NamedFloats>("any-text-to-named-floats");
            Value<One<int>, One<string>>("int-to-string");
            Value<One<Guid>, One<DateOnly>>("guid-to-date");
            Value<One<DateOnly>, One<DateTime>>("date-to-datetime");
            Value<One<DateTime>, One<DateTimeOffset>>("datetime-to-offset");
            Value<One<DateTimeOffset>, One<DateTime>>("offset-to-datetime");
            Value<One<TimeOnly>, One<TimeSpan>>("time-to-duration");
            Value<One<JsonElement>, One<int>>("any-to-int");
            Value<One<int>, One<JsonElement>>("int-to-any");
            Value<One<int?>, One<int>>("null-to-none");
            Value<One<int>, One<int?>>("none-to-null");
            Value<Dictionary<Guid, int>, Dictionary<string, int>>("guid-keys-to-string");
            Value<Dictionary<string, int>, Dictionary<Guid, int>>("string-keys-to-guid");
            Value<Dictionary<Two, int>, Dictionary<Three, int>>("enum-keys-added");

            Value<One<Two>, One<Three>>("enum-added");
            Value<One<Three>, One<Two>>("enum-removed");
            Value<One<Two>, One<Renamed>>("enum-renamed");
            Value<One<Two>, One<Renumbered>>("enum-renumbered");
            Value<One<TwoNoFlags>, One<TwoFlags>>("enum-flags");
            Value<One<TwoFlags>, One<TwoNoFlags>>("enum-no-flags");
            Value<One<Two>, One<int>>("enum-to-int");
            Value<One<TwoNames>, One<ThreeNames>>("names-added");
            Value<One<ThreeNames>, One<TwoNames>>("names-removed");
            Value<One<TwoNames>, One<RenamedNames>>("names-renamed");
            Value<One<TwoNames>, One<SameNames>>("names-renamed-in-code");
            Value<One<TwoNames>, One<LoudNames>>("names-recased");
            Value<One<TwoNames>, One<LoudByAttribute>>("names-recased-by-attribute");
            Value<One<TwoNames>, One<RenumberedNames>>("names-renumbered");
            Value<One<TwoNames>, One<string>>("names-to-string");
            Value<One<TwoOnlyNames>, One<ThreeOnlyNames>>("only-names-added");
            Value<One<TwoOnlyNames>, One<LoudOnlyNames>>("only-names-recased");
            Value<One<TwoOnlyNames>, One<TwoNames>>("only-names-and-integers");

            Value<Name, FullName>("property-added");
            Value<Sparse, Dense>("optional-property-removed");
            Value<Open, OpenWithNote>("property-out-of-the-additional-ones");
            Value<Dense, Open>("additional-properties-kept");
            Value<Open, Closed>("additional-properties-refused");
            Value<Dense, Closed>("unknown-properties-refused");
            Value<One<Name>, One<Dense>>("another-type");

            Value<One<NumberOrText>, One<FlagTextOrNumber>>("case-added");
            Value<One<FlagTextOrNumber>, One<NumberOrText>>("case-removed");
            Value<One<NumberOrText>, One<LongOrText>>("case-widened");
            Value<One<NumberOrText>, One<NameOrFlag>>("cases-of-other-kinds");
            Value<One<NumberOrFlag>, One<StrictNumberOrFlag>>("case-no-longer-from-text");
            Value<One<NameOrFlag>, One<GivenOrFlag>>("case-renamed");
            Value<One<NameOrFlag>, One<FullNameOrFlag>>("case-with-another-property");
            Value<One<NumberOrText>, One<NumberOrOptionalText>>("case-now-null");
            Value<One<NumberOrOptionalText>, One<NumberOrText>>("case-no-longer-null");
            Value<One<NumberOrText?>, One<NumberOrOptionalText?>>("null-in-either");
            Value<One<int>, One<NumberOrFlag>>("number-now-a-case");
            Value<One<NumberOrFlag>, One<int>>("number-no-longer-a-case");
            Operation("read.object-now-a-case", ReadName, ReadUnion);
            Operation("written.object-now-a-case", WriteName, WriteUnion);
            Operation("read.object-no-longer-a-case", ReadUnion, ReadName);
            Operation("written.object-no-longer-a-case", WriteUnion, WriteName);
            Value<One<Name?>, One<NameOrFlag?>>("object-or-null-now-a-case");
            Value<One<Uri?>, One<LinkOrFlag?>>("link-or-null-now-a-case");
            Value<One<LinkOrFlag?>, One<Uri?>>("link-or-null-no-longer-a-case");
            Value<One<NumberAlone?>, One<NumberOrText?>>("case-added-beside-null");
            Value<One<NameAlone>, One<FullNameAlone>>("only-case-with-another-property");

            static IEndpointConventionBuilder ReadName(WebApplication app) => app.MapPost("/name", (Name name) => name.First);
            static IEndpointConventionBuilder ReadUnion(WebApplication app) => app.MapPost("/name", (NameOrFlag name) => name is Name ? "name" : "flag");
            static IEndpointConventionBuilder WriteName(WebApplication app) => app.MapGet("/name", () => new Name("Ada"));
            static IEndpointConventionBuilder WriteUnion(WebApplication app) => app.MapGet("/name", () => new NameOrFlag(true));
        }

        private void Requests()
        {
            Operation("route-renamed", a => a.MapGet("/route-renamed/{id}", (int id) => id), a => a.MapGet("/route-renamed/{key}", (int key) => key));
            Operation("route-recased", a => a.MapGet("/route-recased/{id}", (int id) => id), a => a.MapGet("/Route-Recased/{id}", (int id) => id));
            Operation("route-constrained", a => a.MapGet("/route-constrained/{id}", (int id) => id), a => a.MapGet("/route-constrained/{id:int}", (int id) => id));
            Operation("route-constrained-more", a => a.MapGet("/route-constrained-more/{id:int}", (int id) => id), a => a.MapGet("/route-constrained-more/{id:int:min(1)}", (int id) => id));
            Operation("route-freed", a => a.MapGet("/route-freed/{id:int:min(1)}", (int id) => id), a => a.MapGet("/route-freed/{id:int}", (int id) => id));
            Operation("route-optional", a => a.MapGet("/route-optional/{id}", (string id) => id), a => a.MapGet("/route-optional/{id?}", (string? id) => id ?? ""));
            Operation("route-no-longer-optional", a => a.MapGet("/route-no-longer-optional/{id?}", (string? id) => id ?? ""), a => a.MapGet("/route-no-longer-optional/{id}", (string id) => id));
            Operation("route-catch-all", a => a.MapGet("/route-catch-all/{id}", (string id) => id), a => a.MapGet("/route-catch-all/{*id}", (string id) => id));
            Operation("route-no-longer-catch-all", a => a.MapGet("/route-no-longer-catch-all/{*id}", (string id) => id), a => a.MapGet("/route-no-longer-catch-all/{id}", (string id) => id));
            Operation("route-longer", a => a.MapGet("/route-longer/{id}", (string id) => id), a => a.MapGet("/route-longer/{id}/{part?}", (string id, string? part) => id + part));
            Operation("route-swapped", a => a.MapGet("/route-swapped/{x}/{y}", (string x, string y) => x + y), a => a.MapGet("/route-swapped/{y}/{x}", (string x, string y) => x + y));
            Operation("route-default", a => a.MapGet("/route-default/{page=1}", (string page) => page), a => a.MapGet("/route-default/{page=2}", (string page) => page));
            Operation("route-moved", a => a.MapGet("/route-moved/{id}", (string id) => id), a => a.MapGet("/route-moved/v2/{id}", (string id) => id));
            // the constraint is all that tells the first route from the second
            Operation("route-with-a-rival", a => a.MapGet("/rivals/{id:int}", (int id) => id), a => a.MapGet("/rivals/{id}", (int id) => id));
            Operation("rival", a => a.MapGet("/rivals/{name}", (string name) => name), a => a.MapGet("/rivals/{name}", (string name) => name));

            Operation("query-widened", a => a.MapGet("/query-widened", (int id) => $"{id}"), a => a.MapGet("/query-widened", (long id) => $"{id}"));
            Operation("query-narrowed", a => a.MapGet("/query-narrowed", (long id) => $"{id}"), a => a.MapGet("/query-narrowed", (int id) => $"{id}"));
            Operation("query-recased", a => a.MapGet("/query-recased", ([FromQuery(Name = "id")] string id) => id), a => a.MapGet("/query-recased", ([FromQuery(Name = "ID")] string id) => id));
            Operation("query-several", a => a.MapGet("/query-several", (int id) => id), a => a.MapGet("/query-several", (int[] id) => id.Length));
            Operation("query-one", a => a.MapGet("/query-one", (int[] id) => id.Length), a => a.MapGet("/query-one", (int id) => id));
            Operation("query-default", a => a.MapGet("/query-default", (int size = 10) => size), a => a.MapGet("/query-default", (int size = 20) => size));
            Operation("query-optional", a => a.MapGet("/query-optional", (int id) => $"{id}"), a => a.MapGet("/query-optional", (int? id) => $"{id}"));
            Operation("query-removed", a => a.MapGet("/query-removed", (string q) => q), a => a.MapGet("/query-removed", () => ""));
            Operation("query-enum-added", a => a.MapGet("/query-enum-added", (TwoNames state) => state.ToString()), a => a.MapGet("/query-enum-added", (ThreeNames state) => state.ToString()));
            Operation("query-enum-renumbered", a => a.MapGet("/query-enum-renumbered", (Two state) => state.ToString()), a => a.MapGet("/query-enum-renumbered", (Renumbered state) => state.ToString()));
            Operation("header-several", a => a.MapGet("/header-several", ([FromHeader(Name = "x-tag")] string tag) => tag), a => a.MapGet("/header-several", ([FromHeader(Name = "x-tag")] string[] tag) => $"{tag.Length}"));
        }

        private void Forms()
        {
            Operation("form-field-added", a => a.MapPost("/form-field-added", ([FromForm] string name) => name).DisableAntiforgery(), a => a.MapPost("/form-field-added", ([FromForm] string name, [FromForm] string? note) => name + note).DisableAntiforgery());
            Operation("form-required-field-added", a => a.MapPost("/form-required-field-added", ([FromForm] string name) => name).DisableAntiforgery(), a => a.MapPost("/form-required-field-added", ([FromForm] string name, [FromForm] string note) => name + note).DisableAntiforgery());
            Operation("form-field-removed", a => a.MapPost("/form-field-removed", ([FromForm] string name, [FromForm] string note) => name + note).DisableAntiforgery(), a => a.MapPost("/form-field-removed", ([FromForm] string name) => name).DisableAntiforgery());
            Operation("form-field-optional", a => a.MapPost("/form-field-optional", ([FromForm] string name, [FromForm] int age) => name + age).DisableAntiforgery(), a => a.MapPost("/form-field-optional", ([FromForm] string name, [FromForm] int? age) => name + age).DisableAntiforgery());
            Operation("form-field-widened", a => a.MapPost("/form-field-widened", ([FromForm] int age) => $"{age}").DisableAntiforgery(), a => a.MapPost("/form-field-widened", ([FromForm] long age) => $"{age}").DisableAntiforgery());
            Operation("form-field-narrowed", a => a.MapPost("/form-field-narrowed", ([FromForm] long age) => $"{age}").DisableAntiforgery(), a => a.MapPost("/form-field-narrowed", ([FromForm] int age) => $"{age}").DisableAntiforgery());
            Operation("form-field-recased", a => a.MapPost("/form-field-recased", ([FromForm(Name = "name")] string name) => name).DisableAntiforgery(), a => a.MapPost("/form-field-recased", ([FromForm(Name = "Name")] string name) => name).DisableAntiforgery());
            Operation("form-file-added", a => a.MapPost("/form-file-added", ([FromForm] string name) => name).DisableAntiforgery(), a => a.MapPost("/form-file-added", ([FromForm] string name, IFormFile? photo) => name + photo?.Length).DisableAntiforgery());
            Operation("form-files", a => a.MapPost("/form-files", (IFormFile photo) => photo.Length).DisableAntiforgery(), a => a.MapPost("/form-files", (IFormFileCollection photo) => photo.Count).DisableAntiforgery());
        }

        private void Responses()
        {
            Operation("failure-removed", a => a.MapGet("/failure-removed", () => 1).ProducesProblem(404), a => a.MapGet("/failure-removed", () => 1));
            Operation("failure-added", a => a.MapGet("/failure-added", () => 1), a => a.MapGet("/failure-added", () => 1).ProducesProblem(404));
            Operation("success-added", a => a.MapGet("/success-added", Ok<int> () => TypedResults.Ok(1)), a => a.MapGet("/success-added", Results<Ok<int>, Accepted<int>> () => TypedResults.Ok(1)));
            Operation("success-removed", a => a.MapGet("/success-removed", Results<Ok<int>, Accepted<int>> () => TypedResults.Ok(1)), a => a.MapGet("/success-removed", Ok<int> () => TypedResults.Ok(1)));
            Operation("success-moved", a => a.MapGet("/success-moved", () => TypedResults.Ok(1)), a => a.MapGet("/success-moved", () => TypedResults.NoContent()));
            // the case of the problem has the id of the status alone, and gets one of its own when another body of the status is described
            Operation("failure-of-two-bodies", a => a.MapGet("/failure-of-two-bodies", () => 1).ProducesProblem(400), a => a.MapGet("/failure-of-two-bodies", () => 1).Produces<Name>(400).ProducesProblem(400));
            Operation("failure-of-one-body", a => a.MapGet("/failure-of-one-body", () => 1).Produces<Name>(400).ProducesProblem(400), a => a.MapGet("/failure-of-one-body", () => 1).ProducesProblem(400));
        }
    }

    /// <summary>The diff of the contracts of two applications, each of them with <paramref name="edit"/> made to it first: the version and its contract.</summary>
    private static async Task<DiffResult> CompareAsync(Action<WebApplication> before, Action<WebApplication> after, Action<string, JsonObject>? edit = null)
    {
        var folder = Directory.CreateTempSubdirectory("tisilia-diff-").FullName;
        try
        {
            var bag = new DiagnosticBag();
            var result = ContractDiff.Compare(await ExportAsync("before.json", before), await ExportAsync("after.json", after), bag);
            Assert.False(bag.HasErrors, string.Join("\n", bag.Items));
            return result!;
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        async Task<string> ExportAsync(string name, Action<WebApplication> map)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Services.AddTisilia(o =>
            {
                o.ApiId = "versions";
                o.Codecs.AddAdditionalCodecs(folder);
                // read and written by name alone, and held by name
                Type[] names = [typeof(TwoOnlyNames), typeof(ThreeOnlyNames), typeof(LoudOnlyNames)];
                Array.ForEach(names, type => o.Enums.Add(type, EnumDomain.Names));
            });
            await using var app = builder.Build();
            map(app);
            await app.StartAsync(TestContext.Current.CancellationToken);
            var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
            Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
            var contract = JsonNode.Parse(export.Text!)!.AsObject();
            edit?.Invoke(name, contract);
            contract["semanticHash"] = TisiliaHash.SemanticHash(contract);
            var path = Path.Combine(folder, name);
            await File.WriteAllTextAsync(path, contract.ToJsonString(), TestContext.Current.CancellationToken);
            return path;
        }
    }

    /// <summary>How the diff counts what changed in an operation, as its last line would, with everything it said of it.</summary>
    private (string Word, IReadOnlyList<string> Said) Of(string operation)
    {
        var all = new[] { ("breaking", versions.Difference.Breaking), ("review", versions.Difference.ReviewRequired), ("compatible", versions.Difference.Compatible) };
        var said = all.SelectMany(list => list.Item2.Where(e => e.Id == operation).Select(e => (Word: list.Item1, e.Message))).ToList();
        said.ForEach(entry => output.WriteLine($"{entry.Word}: {operation} — {entry.Message}"));
        return (said.Count == 0 ? "nothing" : said[0].Word, [.. said.Select(entry => $"{entry.Word}: {entry.Message}")]);
    }

    private const string Compatible = "compatible";
    private const string Review = "review";
    private const string Breaking = "breaking";

    [Theory]
    [InlineData("int-to-long", Compatible, Breaking, "type changed (tisilia.int32@0.1 → tisilia.int64@0.1); the server reads every value of the old one")]
    [InlineData("long-to-int", Breaking, Compatible, "type changed (tisilia.int64@0.1 → tisilia.int32@0.1); a client of the old contract reads every value of the new one")]
    [InlineData("int-to-double", Compatible, Breaking, "the server reads every value of the old one")]
    [InlineData("long-to-double", Review, Breaking, "the server reads every value of the old one, rounds the digits it cannot hold")]
    [InlineData("float-to-double", Compatible, Breaking, "the server reads every value of the old one")]
    [InlineData("decimal-to-double", Review, Breaking, "rounds the digits it cannot hold")]
    // a NaN is written in a string, where the server takes one
    [InlineData("named-floats-to-strict", Breaking, Compatible, "no longer read as string")]
    [InlineData("named-floats-to-any-text", Compatible, Compatible, "read as a string (tisilia.grammar.float64-string@0.1), was a string (tisilia.grammar.float64-named@0.1); the server reads every value of the old one")]
    [InlineData("any-text-to-named-floats", Review, Breaking, "read as a string (tisilia.grammar.float64-named@0.1), was a string (tisilia.grammar.float64-string@0.1); a client generated from the old contract writes a number as a number")]
    [InlineData("int-to-string", Breaking, Breaking, "type changed (tisilia.int32@0.1 → tisilia.string@0.1)")]
    [InlineData("guid-to-date", Breaking, Breaking, "type changed (tisilia.guid@0.1 → tisilia.date-only@0.1)")]
    [InlineData("date-to-datetime", Compatible, Breaking, "the server reads every value of the old one")]
    [InlineData("datetime-to-offset", Review, Compatible, "the server reads every value of the old one, assumes an offset where the text has none")]
    [InlineData("offset-to-datetime", Review, Breaking, "the server reads every value of the old one, keeps the instant and not the offset")]
    [InlineData("time-to-duration", Compatible, Breaking, "the server reads every value of the old one")]
    [InlineData("any-to-int", Breaking, Compatible, "a client of the old contract reads every value of the new one")]
    [InlineData("int-to-any", Compatible, Breaking, "the server reads every value of the old one")]
    [InlineData("null-to-none", Breaking, Compatible, "may no longer be null")]
    [InlineData("none-to-null", Compatible, Breaking, "may now be null")]
    [InlineData("guid-keys-to-string", Compatible, Breaking, "key: type changed (tisilia.guid@0.1 → tisilia.string@0.1); the server reads every value of the old one")]
    [InlineData("string-keys-to-guid", Breaking, Compatible, "key: type changed (tisilia.string@0.1 → tisilia.guid@0.1); a client of the old contract reads every value of the new one")]
    public void A_type_counts_by_whether_its_reader_takes_every_value_the_writer_may_write(string change, string read, string written, string says) => Counts(change, read, written, says);

    [Theory]
    [InlineData("enum-added", Compatible, Compatible, "member 'Blue' added")]
    [InlineData("enum-removed", Review, Compatible, "member 'Blue' removed; the server still reads its value 2, as one without a member")]
    [InlineData("enum-renamed", Review, Review, "member 'Green' is now named 'Verde'; its value 1 is written as before, if it still means the same")]
    [InlineData("enum-renumbered", Breaking, Breaking, "member 'Green' value 1 → 5")]
    [InlineData("enum-flags", Compatible, Compatible, "now a flags enum")]
    [InlineData("enum-no-flags", Review, Compatible, "no longer a flags enum; the server reads a combination of members as a value without a member")]
    [InlineData("enum-to-int", Compatible, Compatible, "type changed (enum ")]
    [InlineData("names-added", Compatible, Breaking, "member 'Blue' added, and a client of the old contract does not know its name")]
    [InlineData("names-removed", Breaking, Compatible, "member 'Blue' removed; the server no longer writes it")]
    [InlineData("names-renamed", Breaking, Breaking, "member 'Green' is now named 'Verde'")]
    [InlineData("names-renamed-in-code", Compatible, Compatible, "member 'Green' is now named 'Verde'; it is still read as 'Green'")]
    [InlineData("names-recased", Compatible, Compatible, "member 'Green' is now named 'GREEN'; the server reads a name ignoring case")]
    // System.Text.Json reads the name an attribute gives as it is written, and no longer the one in C#
    [InlineData("names-recased-by-attribute", Breaking, Compatible, "member 'Green' is written as 'GREEN', was 'Green'; the server still reads 'Green' if a naming policy gives the new name and not if an attribute does")]
    [InlineData("names-renumbered", Compatible, Compatible, "member 'Green' value 1 → 5; it is read by its name")]
    [InlineData("names-to-string", Review, Breaking, "the server reads every value of the old one, except one without a member, which is written as a number")]
    [InlineData("only-names-added", Compatible, Breaking, "member 'Blue' added, and a client of the old contract does not know its name")]
    [InlineData("only-names-recased", Compatible, Breaking, "member 'Green' is now named 'GREEN'; the server reads a name ignoring case")]
    [InlineData("only-names-and-integers", Compatible, Review, "integers without a member are now values")]
    [InlineData("enum-keys-added", Compatible, Breaking, "member 'Blue' added, and a client of the old contract does not know its name")]
    public void A_member_of_an_enum_counts_by_what_stands_for_it(string change, string read, string written, string says) => Counts(change, read, written, says);

    [Theory]
    [InlineData("property-added", Compatible, Compatible, "optional property 'last' added")]
    [InlineData("optional-property-removed", Review, Compatible, "optional property 'note' removed; a client of the old contract reads a value without it")]
    [InlineData("property-out-of-the-additional-ones", Review, Compatible, "optional property 'note' added; a client of the old contract may already send one as an additional property, with a value the server now refuses")]
    [InlineData("additional-properties-kept", Compatible, Compatible, "additional properties are now kept; a client of the old contract sends none")]
    [InlineData("additional-properties-refused", Breaking, Compatible, "additional properties are no longer kept, and the server refuses a property it does not know")]
    [InlineData("unknown-properties-refused", Review, Compatible, "JSON form additional properties kind \"ignore\" → \"reject\"")]
    [InlineData("another-type", Review, Breaking, "property 'first' removed")]
    public void A_property_counts_by_what_its_reader_does_without_it_or_with_it(string change, string read, string written, string says) => Counts(change, read, written, says);

    /// <summary>The JSON of a C# union names no case: a case is the one of its kind of JSON, whatever its type is named.</summary>
    [Theory]
    [InlineData("case-added", Compatible, Breaking, "variant 'System.Boolean' added, written as boolean")]
    [InlineData("case-removed", Breaking, Compatible, "variant 'System.Boolean' removed, which was read as boolean")]
    [InlineData("case-widened", Compatible, Breaking, "variant 'System.Int32': type changed (tisilia.int32@0.1 → tisilia.int64@0.1); the server reads every value of the old one")]
    [InlineData("cases-of-other-kinds", Breaking, Breaking, "variant 'System.String' removed, which was read as string")]
    [InlineData("case-no-longer-from-text", Review, Compatible, "no longer read as string, and a client generated from the old contract writes a number as a number")]
    [InlineData("case-renamed", Compatible, Compatible, "Given, was ")]
    [InlineData("case-with-another-property", Compatible, Compatible, "optional property 'last' added")]
    [InlineData("case-now-null", Compatible, Breaking, "may now be null")]
    [InlineData("case-no-longer-null", Breaking, Compatible, "may no longer be null")]
    [InlineData("null-in-either", Compatible, Compatible, "the C# type is ")]
    [InlineData("number-now-a-case", Compatible, Breaking, "variant 'System.Boolean' added, written as boolean")]
    [InlineData("number-no-longer-a-case", Breaking, Compatible, "variant 'System.Boolean' removed, which was read as boolean")]
    [InlineData("object-now-a-case", Compatible, Breaking, "variant 'System.Boolean' added, written as boolean")]
    [InlineData("object-no-longer-a-case", Breaking, Compatible, "variant 'System.Boolean' removed, which was read as boolean")]
    [InlineData("object-or-null-now-a-case", Compatible, Breaking, "variant 'System.Boolean' added, written as boolean")]
    [InlineData("link-or-null-now-a-case", Compatible, Breaking, "variant 'System.Boolean' added, written as boolean")]
    [InlineData("link-or-null-no-longer-a-case", Breaking, Compatible, "); compared case by case")]
    public void A_case_of_a_union_counts_by_the_kind_of_its_JSON(string change, string read, string written, string says) => Counts(change, read, written, says);

    /// <summary>The JSON of a union is that of its cases, and what one of them says of it is not said of the union again.</summary>
    [Theory]
    [InlineData("case-added", "boolean", 1)]
    [InlineData("case-removed", "boolean", 1)]
    [InlineData("only-case-with-another-property", "'last'", 1)]
    [InlineData("case-added-beside-null", " null", 0)]
    public void What_a_case_says_of_the_JSON_is_said_once(string change, string what, int times)
        => Assert.All(new[] { "read.", "written." }, side => Assert.Equal(times, Of(side + change).Said.Count(message => message.Contains(what, StringComparison.Ordinal))));

    /// <summary>The JSON of a union that a converter of the application writes need not be that of its cases: it is compared as the union has it.</summary>
    [Theory]
    [InlineData("wire", "read as a number (tisilia.grammar.int64@0.1), was a number (tisilia.grammar.int32@0.1); the server reads every value of the old one", "written as a number (tisilia.grammar.int64@0.1), was a number (tisilia.grammar.int32@0.1)")]
    [InlineData("any", "read as any JSON value (tisilia.json-rfc8259@0.1), was ", "written as any JSON value (tisilia.json-rfc8259@0.1), was ")]
    public async Task A_form_that_no_case_has_is_compared_as_the_union_has_it(string form, string read, string written)
    {
        static void Map(WebApplication app)
        {
            app.MapPost("/read", (NumberOrText value) => TypedResults.NoContent()).WithTisiliaOperation("read");
            app.MapGet("/written", () => TypedResults.Ok(new NumberOrText(1))).WithTisiliaOperation("written");
            // for the wires of a long and of any JSON value
            app.MapPost("/others", (One<long> value) => TypedResults.Ok(value)).WithTisiliaOperation("others");
        }

        var result = await CompareAsync(Map, Map, (name, contract) =>
        {
            foreach (var wire in name == "after.json" ? contract["wires"]!.AsArray().Where(w => ((string)w!["id"]!).Contains("NumberOrText", StringComparison.Ordinal)) : [])
            {
                if (form == "any")
                {
                    wire!["shape"] = new JsonObject { ["kind"] = "lossless-json", ["grammarId"] = "tisilia.json-rfc8259@0.1" };
                }
                else
                {
                    var number = wire!["shape"]!["branches"]![0]!["wire"]!;
                    number["wireId"] = ((string)number["wireId"]!).Replace("int32", "int64", StringComparison.Ordinal);
                }
            }
        });
        Assert.Contains(result.Compatible, e => e.Id == "read" && e.Message.Contains(read, StringComparison.Ordinal));
        Assert.Contains(result.Breaking, e => e.Id == "written" && e.Message.Contains(written, StringComparison.Ordinal));
    }

    private void Counts(string change, string read, string written, string says)
    {
        var (request, response) = (Of("read." + change), Of("written." + change));
        Assert.Equal((read, written), (request.Word, response.Word));
        Assert.Contains(request.Said.Concat(response.Said), message => message.Contains(says, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("route-renamed", Compatible, "GET /route-renamed/{id} → GET /route-renamed/{key}; the server takes a request for the old route: a URL does not hold the name of 'id', now 'key'")]
    [InlineData("route-recased", Compatible, "the server takes a request for the old route: the case of its text does not count")]
    [InlineData("route-constrained", Compatible, "the server takes a request for the old route: every value of 'id' meets 'int'")]
    [InlineData("route-constrained-more", Breaking, "GET /route-constrained-more/{id:int} → GET /route-constrained-more/{id:int:min(1)}")]
    [InlineData("route-freed", Compatible, "the server takes a request for the old route: 'id' no longer has to meet 'min(1)'")]
    [InlineData("route-optional", Compatible, "the server takes a request for the old route: 'id' can be left out")]
    [InlineData("route-no-longer-optional", Breaking, "breaking: GET /route-no-longer-optional/{id?} → GET /route-no-longer-optional/{id}")]
    [InlineData("route-catch-all", Compatible, "the server takes a request for the old route: 'id' can now hold several segments")]
    [InlineData("route-no-longer-catch-all", Breaking, "breaking: GET /route-no-longer-catch-all/{*id} → GET /route-no-longer-catch-all/{id}")]
    [InlineData("route-longer", Compatible, "the server takes a request for the old route: 'part' can be left out")]
    [InlineData("route-swapped", Breaking, "GET /route-swapped/{x}/{y} → GET /route-swapped/{y}/{x}")]
    [InlineData("route-default", Review, "the default of 'page' is '2', was '1'")]
    [InlineData("route-moved", Breaking, "GET /route-moved/{id} → GET /route-moved/v2/{id}")]
    [InlineData("route-with-a-rival", Review, "'id' no longer has to meet 'int', the server chooses differently between it and GET /rivals/{name} for a URL both match")]
    public void A_route_counts_by_where_a_URL_of_the_old_one_arrives(string change, string word, string says) => Counts(change, word, says);

    [Theory]
    [InlineData("query-widened", Compatible, "parameter 'id': type changed (tisilia.int32@0.1 → tisilia.int64@0.1); the server reads every value of the old one")]
    [InlineData("query-narrowed", Breaking, "parameter 'id': type changed (tisilia.int64@0.1 → tisilia.int32@0.1)")]
    [InlineData("query-recased", Compatible, "parameter 'id' is now named 'ID'; the server ignores the case of the name")]
    [InlineData("query-several", Compatible, "parameter 'id': now takes several values, and one as well")]
    [InlineData("query-one", Breaking, "parameter 'id': takes one value, took several")]
    [InlineData("query-default", Review, "parameter 'size': serverDefault.text \"10\" → \"20\"")]
    [InlineData("query-optional", Compatible, "parameter 'id' became optional")]
    [InlineData("query-removed", Review, "parameter 'q' removed; the server ignores it when a client still sends it")]
    [InlineData("query-enum-added", Compatible, "member 'Blue' added")]
    [InlineData("query-enum-renumbered", Compatible, "member 'Green' value 1 → 5; it is read by its name")]
    [InlineData("header-several", Review, "parameter 'x-tag': now takes several values; the server splits the one a client sends at its commas")]
    public void A_parameter_counts_by_the_text_a_client_writes(string change, string word, string says) => Counts(change, word, says);

    [Theory]
    [InlineData("form-field-added", Compatible, "form field 'note' added (optional)")]
    [InlineData("form-required-field-added", Breaking, "form field 'note' added (required)")]
    [InlineData("form-field-removed", Review, "form field 'note' removed; the server ignores it when a client still sends it")]
    [InlineData("form-field-optional", Compatible, "form field 'age': became optional")]
    [InlineData("form-field-widened", Compatible, "form field 'age': type changed (tisilia.int32@0.1 → tisilia.int64@0.1); the server reads every value of the old one")]
    [InlineData("form-field-narrowed", Breaking, "form field 'age': type changed (tisilia.int64@0.1 → tisilia.int32@0.1)")]
    [InlineData("form-field-recased", Compatible, "form field 'name': is now named 'Name'; the server ignores the case of the name")]
    // a minimal API with a file answers a URL-encoded form with 415
    [InlineData("form-file-added", Breaking, "form media type application/x-www-form-urlencoded → multipart/form-data; the server reads a form with a file as multipart/form-data alone")]
    [InlineData("form-files", Compatible, "form field 'photo': now takes several values, and one as well")]
    public void A_form_is_compared_field_by_field(string change, string word, string says) => Counts(change, word, says);

    [Fact]
    public async Task A_form_value_counts_by_whether_it_is_read_with_the_culture_of_the_request()
    {
        static void Form(WebApplication app) => app.MapPost("/form", ([FromForm] int count, [FromForm] double ratio, [FromForm] decimal price, [FromForm] DateOnly day) => "").DisableAntiforgery().WithTisiliaOperation("form");
        // as in the form of a controller, whose values MVC reads with that culture
        static Action<string, JsonObject> InMvc(string version) => (name, contract) =>
        {
            foreach (var field in name == version ? contract["operations"]![0]!["requestBody"]!["fields"]!.AsArray() : [])
            {
                field!["requestCulture"] = true;
            }
        };
        static string[] Fields(string cause, params string[] names) => [.. names.Select(name => $"body-changed form: form field '{name}': the server {cause}")];

        var (breaking, review, compatible) = Everything(await CompareAsync(Form, Form, InMvc("after.json")));
        Assert.Empty(breaking);
        Assert.Equal(Fields("now reads it with the culture of the request, and a client of the old contract writes the invariant text", "ratio", "price", "day"), review);
        Assert.Equal(Fields("now reads it with the culture of the request; its text is the same in every culture", "count"), compatible);

        // the client wrote a fraction with an exponent and a date with a time, which every culture reads: .NET reads the exponent of a
        // binary floating-point number without one too, and neither that of a decimal nor the time of a date
        (breaking, review, compatible) = Everything(await CompareAsync(Form, Form, InMvc("before.json")));
        Assert.Equal(Fields("no longer reads it with the culture of the request", "price", "day"), breaking);
        Assert.Empty(review);
        Assert.Equal([.. Fields("no longer reads it with the culture of the request; its text is the same in every culture", "count"), .. Fields("no longer reads it with the culture of the request", "ratio")], compatible);
    }

    [Theory]
    [InlineData("failure-removed", Compatible, "response case 'failure-removed.not-found' removed")]
    [InlineData("failure-added", Review, "response case 'failure-added.not-found' added; old clients classify it as unexpected-response")]
    [InlineData("success-added", Breaking, "response case 'success-added.accepted' added; old clients classify it as unexpected-response")]
    [InlineData("success-removed", Compatible, "response case 'success-removed.accepted' removed")]
    [InlineData("success-moved", Breaking, "response case 'success-moved.no-content' added; old clients classify it as unexpected-response")]
    [InlineData("failure-of-two-bodies", Review, "response case 'failure-of-two-bodies.bad-request': is now named 'failure-of-two-bodies.bad-request.problem'; only code generated from the new contract has it")]
    [InlineData("failure-of-one-body", Compatible, "response case 'failure-of-one-body.bad-request.problem': is now named 'failure-of-one-body.bad-request'; only code generated from the new contract has it")]
    public void A_response_case_is_the_one_a_client_picks_by_status_and_media_type(string change, string word, string says) => Counts(change, word, says);

    private void Counts(string change, string word, string says)
    {
        var (counted, said) = Of(change);
        Assert.Equal(word, counted);
        Assert.Contains(said, message => message.Contains(says, StringComparison.Ordinal));
    }

    [Fact]
    public void What_the_operations_say_is_not_said_again_of_the_records_they_share()
    {
        // every type of the two versions differs, and with them the serializer profile, the codecs and their equivalences
        var operations = versions.Difference.Breaking.Concat(versions.Difference.ReviewRequired).Where(e => e.Kind is "profile-changed" or "contract-changed" or "equivalence-changed" or "comparer-changed" or "binder-changed");
        Assert.Empty(operations.Select(e => $"{e.Kind} {e.Id}: {e.Message}"));
    }

    public static class V1
    {
        public sealed record Order(int Id, State State);

        public enum State { Draft, Paid }
    }

    public static class V2
    {
        public sealed record Order(int Id, State State, string? Note);

        public enum State { Draft, Paid, Sent }
    }

    /// <summary>The kinds and the messages of the entries of each list, for a diff that is to say this and nothing else.</summary>
    private (string[] Breaking, string[] Review, string[] Compatible) Everything(DiffResult result)
    {
        string[] Said(string word, IReadOnlyList<DiffEntry> entries)
        {
            foreach (var entry in entries)
            {
                output.WriteLine($"{word}: {entry.Kind} {entry.Id} — {entry.Message}");
            }

            return [.. entries.Select(e => $"{e.Kind} {e.Id}: {e.Message}")];
        }

        return (Said("breaking", result.Breaking), Said("review", result.ReviewRequired), Said("compatible", result.Compatible));
    }

    [Fact]
    public async Task An_operation_that_is_added_is_all_there_is_to_say_whatever_types_it_brings()
    {
        static void Orders(WebApplication app) => app.MapGet("/orders/{id}", (int id) => new V1.Order(id, V1.State.Draft)).WithTisiliaOperation("orders.get");
        var result = await CompareAsync(Orders, app =>
        {
            Orders(app);
            // a type of its own, the enum of the first operation in another place, and a text no operation read before
            app.MapGet("/names", ([FromQuery] V1.State state, Guid after) => new Dictionary<Guid, FullName>()).WithTisiliaOperation("names.list");
        });
        var (breaking, review, compatible) = Everything(result);
        Assert.Empty(breaking);
        Assert.Empty(review);
        Assert.Contains("operation-added names.list: operation added", compatible);
        Assert.DoesNotContain(compatible, message => message.Contains("orders.get", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_operation_that_reads_a_type_another_one_answers_with_leaves_nothing_to_review()
    {
        static void Orders(WebApplication app) => app.MapGet("/orders/{id}", (int id) => new V1.Order(id, V1.State.Draft)).WithTisiliaOperation("orders.get");
        var result = await CompareAsync(Orders, app =>
        {
            Orders(app);
            app.MapPost("/orders", (V1.Order order) => TypedResults.NoContent()).WithTisiliaOperation("orders.add");
        });
        var (breaking, review, _) = Everything(result);
        Assert.Empty(breaking);
        Assert.Empty(review);
    }

    [Fact]
    public async Task A_type_that_only_grows_leaves_nothing_to_review()
    {
        var result = await CompareAsync(
            app =>
            {
                app.MapGet("/orders/{id}", (int id) => new V1.Order(id, V1.State.Draft)).WithTisiliaOperation("orders.get");
                app.MapPost("/orders", (V1.Order order) => TypedResults.NoContent()).WithTisiliaOperation("orders.add");
            },
            app =>
            {
                app.MapGet("/orders/{id}", (int id) => new V2.Order(id, V2.State.Draft, null)).WithTisiliaOperation("orders.get");
                app.MapPost("/orders", (V2.Order order) => TypedResults.NoContent()).WithTisiliaOperation("orders.add");
            });
        var (breaking, review, compatible) = Everything(result);
        Assert.Empty(breaking);
        Assert.Empty(review);
        Assert.Contains(compatible, message => message.EndsWith("optional property 'note' added", StringComparison.Ordinal));
        Assert.Contains(compatible, message => message.EndsWith("member 'Sent' added", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_operation_that_is_renamed_is_compared_with_the_one_it_was()
    {
        var result = await CompareAsync(
            app => app.MapGet("/orders/{id}", (int id) => new One<int>(id)).WithTisiliaOperation("getOrder"),
            app => app.MapGet("/orders/{orderId}", (int orderId) => new One<long>(orderId)).WithTisiliaOperation("orders.get"));
        var (breaking, review, compatible) = Everything(result);
        Assert.EndsWith("property 'value': type changed (tisilia.int32@0.1 → tisilia.int64@0.1)", Assert.Single(breaking), StringComparison.Ordinal);
        Assert.StartsWith("response-changed getOrder: response case 'getOrder.ok': ", breaking[0], StringComparison.Ordinal);
        Assert.Empty(review);
        Assert.Contains("operation-changed getOrder: operation is now named 'orders.get'; only code generated from the new contract has it", compatible);
        // the ids of its parameters and response cases begin with its own: they are the same ones
        Assert.DoesNotContain(compatible, message => message.Contains("getOrder.ok' is now named", StringComparison.Ordinal) || message.Contains("removed", StringComparison.Ordinal) || message.Contains("added", StringComparison.Ordinal));
    }
}
