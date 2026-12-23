using System.Collections;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Bindings;
using Tisilia.AspNetCore.Conformance;
using Tisilia.AspNetCore.Export;
using Tisilia.Documents;
using Tisilia.Generator.Closure;
using Tisilia.Generator.Conformance;
using Tisilia.Generator.Validation;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// The items of JSON collections follow the C# annotations where the application asks for it (<c>TisiliaOptions.Collections</c>).
/// System.Text.Json reads and writes a null item whatever the annotation says, and has no option that refuses one (learn.microsoft.com
/// "Respect nullable annotations", limitations), so without the declaration every item of a reference type may be null.
/// </summary>
public sealed partial class CollectionNullabilityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-collection-nulls-" + Guid.NewGuid().ToString("N"));

    public CollectionNullabilityTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task Without_the_option_every_item_of_a_reference_type_may_be_null()
    {
        await using var app = await StartAsync(respect: false, app =>
        {
            app.MapPost("/everything", (Everything value) => TypedResults.Ok(value)).WithTisiliaOperation("everything");
            app.MapGet("/entry", Entry () => new Question()).WithTisiliaOperation("entry");
        });
        var index = Export(app).Index!;
        foreach (var use in new[] { Body(index, "everything"), Result(index, "everything") })
        {
            var members = Members(index, use);
            Assert.Equal("string?[]", members["plain"]);
            Assert.Equal("string?[]", members["nulls"]);
            Assert.Equal("string?[]?[]", members["nested"]);
            Assert.Equal("{string?}", members["labels"]);
            Assert.Equal("Int32[]", members["counts"]);
        }

        // one CLR type is one model, named as before
        var strings = index.Types.Values.Where(t => t.ClrIdentity == "System.Collections.Generic.List<System.String>").ToList();
        Assert.Equal(["collection-nulls.System.Collections.Generic.List_System.String_.request", "collection-nulls.System.Collections.Generic.List_System.String_.response"], strings.Select(t => t.Id).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(index.Types.Values, t => t.ClrIdentity.Contains('?', StringComparison.Ordinal) || t.TsName.Contains("OrNull", StringComparison.Ordinal));
        // a '?' that is no annotation: the discriminator of a variant
        Assert.Equal("collection-nulls.Tisilia.Contract.Tests.CollectionNullabilityTests_Entry.what_.response", ((UnionShape)index.Types[Result(index, "entry").TypeId].Shape).Variants.Single().Use.TypeId);
    }

    [Fact]
    public async Task A_member_is_read_as_its_constructor_parameter_says_and_written_as_the_property_says()
    {
        await using var app = await StartAsync(respect: true, app => app.MapPost("/cleaned", (Cleaned value) => TypedResults.Ok(value)).WithTisiliaOperation("cleaned"));
        var index = Export(app).Index!;
        Assert.Equal(("string?[]", "string[]"), (Members(index, Body(index, "cleaned"))["names"], Members(index, Result(index, "cleaned"))["names"]));
    }

    [Fact]
    public async Task Items_and_dictionary_values_may_be_null_where_the_code_says_so()
    {
        await using var app = await StartAsync(respect: true, app => app.MapPost("/everything", (Everything value) => TypedResults.Ok(value)).WithTisiliaOperation("everything"));
        var index = Export(app).Index!;
        var expected = new Dictionary<string, string>
        {
            ["plain"] = "string[]",
            ["nulls"] = "string?[]",
            ["array"] = "string?[]",
            ["nested"] = "string?[][]",
            ["lists"] = "string[]?[]",
            ["innerNulls"] = "string?[][]",
            ["labels"] = "{string}",
            ["notes"] = "{string?}",
            ["groups"] = "{string?[]}",
            ["counts"] = "Int32[]",
            ["gaps"] = "Int32?[]",
            ["rows"] = "Row[]",
            ["holes"] = "Row?[]",
            ["page"] = "PageOfString",
            ["nullPage"] = "PageOfStringOrNull",
            ["tags"] = "string?[]",
            ["plainTags"] = "string[]",
            ["matrix"] = "string?[][]",
            ["pair"] = "KeyValuePairOfStringAndListOfStringOrNull",
            ["fixed"] = "string[]",
            ["set"] = "string?[]",
        };
        foreach (var use in new[] { Body(index, "everything"), Result(index, "everything") })
        {
            Assert.Equal(expected, Members(index, use));
        }

        // T is what the place that names the page says; T? may be null whatever it says
        var page = Members(index, Named(index, "PageOfStringResponse"));
        Assert.Equal(("string[]", "string?[]", "string[][]"), (page["items"], page["optional"], page["nested"]));
        var nullPage = Members(index, Named(index, "PageOfStringOrNullResponse"));
        Assert.Equal(("string?[]", "string?[]", "string?[][]"), (nullPage["items"], nullPage["optional"], nullPage["nested"]));
        Assert.Equal("{string?[]}", "{" + Members(index, Named(index, "KeyValuePairOfStringAndListOfStringOrNullResponse"))["value"] + "}");

        // the name without a marker is the one of the type without null, in whatever order the two are mapped
        Assert.Equal("System.Collections.Generic.List<System.String>", index.Types.Values.Single(t => t.TsName == "StringArray").ClrIdentity);
        Assert.Contains(index.Types.Values, t => t.TsName == "StringOrNullArray" && t.ClrIdentity.EndsWith("System.String?>", StringComparison.Ordinal));
        // one CLR type with the ? in two places: two models with two ids
        Assert.Equal(["System.Collections.Generic.List<System.Collections.Generic.List<System.String>?>", "System.Collections.Generic.List<System.Collections.Generic.List<System.String?>>"],
            index.Types.Values.Where(t => t.Id.EndsWith(".request", StringComparison.Ordinal) && t.ClrIdentity.StartsWith("System.Collections.Generic.List<System.Collections.Generic.List<", StringComparison.Ordinal))
                .Select(t => t.ClrIdentity).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Items_whose_annotation_cannot_be_read_may_be_null()
    {
        var resolver = new DefaultJsonTypeInfoResolver().WithAddedModifier(info =>
        {
            if (info.Type == typeof(Unread))
            {
                var added = info.CreateJsonPropertyInfo(typeof(List<string>), "added");
                added.Get = _ => new List<string>();
                info.Properties.Add(added);
            }
        });
        await using var app = await StartAsync(respect: true, app => app.MapGet("/unread", () => TypedResults.Ok(new Unread())).WithTisiliaOperation("unread"), o => o.TypeInfoResolver = resolver, o => o.Resolvers.Add(new ResolverRegistration
        {
            Matches = r => ReferenceEquals(r, resolver),
            Id = "collection-nulls.resolver.added",
            ModuleId = "collection-nulls.added",
            Artifacts = [new ModuleArtifactSpec(ArtifactTarget.Dotnet, "bin/Added.dll", "sha256:" + new string('c', 64))],
            DotnetExport = "Added",
            SettingsText = "adds a member to Unread",
        }));
        var index = Export(app).Index!;
        var members = Members(index, Result(index, "unread"));
        // code without annotations, a collection type of the application that implements the interface itself, and an interface that only inherits it
        Assert.Equal("string?[]", Members(index, Member(index, Result(index, "unread"), "old"))["names"]);
        Assert.Equal("string?[]", members["bag"]);
        Assert.Equal("string?[]", members["custom"]);
        // a member that a type info modifier added
        Assert.Equal("string?[]", members["added"]);
        // what the interfaces of a .NET collection name is readable, and so is what a derived type closes its base with
        Assert.Equal("string?[][]", members["lookup"]);
        Assert.Equal("string?[]", Members(index, Member(index, Result(index, "unread"), "derived"))["items"]);
        Assert.Equal("string[]", Members(index, Member(index, Result(index, "unread"), "plainDerived"))["items"]);
    }

    [Fact]
    public async Task A_body_takes_the_annotations_of_the_parameter_or_the_return_type_that_names_it()
    {
        await using var app = await StartAsync(respect: true, app =>
        {
            app.MapPost("/value", ([FromBody] List<string?> names) => names.Count).WithTisiliaOperation("value");
            app.MapPost("/plain", ([FromBody] List<string> names) => names.Count).WithTisiliaOperation("plain");
            app.MapPost("/parameters", ([AsParameters] NamesParameters parameters) => parameters.Names.Count).WithTisiliaOperation("parameters");
            app.MapGet("/returned", List<string?> () => [null]).WithTisiliaOperation("returned");
            app.MapGet("/task", async Task<List<string?>> () => { await Task.Yield(); return [null]; }).WithTisiliaOperation("task");
            app.MapGet("/ok", Ok<List<string?>> () => TypedResults.Ok(new List<string?>())).WithTisiliaOperation("ok");
            app.MapGet("/results", Results<Ok<Dictionary<string, string?>>, NotFound> () => TypedResults.NotFound()).WithTisiliaOperation("results");
            app.MapGet("/two", Results<Ok<List<string>>, BadRequest<List<string?>>> () => TypedResults.Ok(new List<string>())).WithTisiliaOperation("two");
            app.MapGet("/method", Handlers.Names).WithTisiliaOperation("method");
            app.MapGet("/events", ServerSentEventsResult<List<string?>> () => TypedResults.ServerSentEvents(Handlers.Events())).WithTisiliaOperation("events");
            // the compiler records what it infers of a lambda's value, and nothing for the argument of a generic method
            app.MapGet("/inferred", () => new List<string?> { null }).WithTisiliaOperation("inferred");
            app.MapGet("/argument", () => TypedResults.Ok(new List<string?>())).WithTisiliaOperation("argument");
            app.MapGet("/metadata", () => Results.Ok(new List<string>())).Produces<List<string>>().WithTisiliaOperation("metadata");
            // it records nothing at all of an anonymous type, and none can be declared as the return type
            app.MapGet("/anonymous", () => new { Names = new List<string?> { null } }).WithTisiliaOperation("anonymous");
            app.MapGet("/anonymous/list", () => TypedResults.Ok(new[] { new { Names = new List<string> { "a" } } })).WithTisiliaOperation("anonymous.list");
            app.MapControllers();
        }, controllers: true);
        var index = Export(app).Index!;
        Assert.Equal(("string?[]", "string[]", "string?[]"), (Text(index, Body(index, "value")), Text(index, Body(index, "plain")), Text(index, Body(index, "parameters"))));
        foreach (var operation in new[] { "returned", "task", "ok", "method", "inferred", "mvc.names", "mvc.task" })
        {
            Assert.Equal((operation, "string?[]"), (operation, Text(index, Result(index, operation))));
        }

        Assert.Equal("{string?}", Text(index, Result(index, "results")));
        Assert.Equal("string?[]", Text(index, ((SseResponseBody)index.Operations["events"].Responses.Single().Body).Use));
        // two results of one body type count together
        Assert.Equal(["string?[]", "string?[]"], index.Operations["two"].Responses.Select(r => Text(index, ((JsonResponseBody)r.Body).Use)));
        Assert.Equal(("string[]", "string[]"), (Text(index, Result(index, "argument")), Text(index, Result(index, "metadata"))));
        Assert.Equal(("string?[]", "AnonymousNames?[]"), (Members(index, Result(index, "anonymous"))["names"], Text(index, Result(index, "anonymous.list"))));
        Assert.Equal(("string?[]", "string[]", "string?[]"), (Text(index, Body(index, "mvc.names")), Text(index, Body(index, "mvc.task")), Text(index, Body(index, "mvc.property"))));
    }

    [Fact]
    public async Task A_null_where_the_code_has_none_is_a_failed_response_that_names_its_place()
    {
        await using var app = await StartAsync(respect: true, app =>
        {
            app.MapGet("/rows", (string which) => TypedResults.Ok(new Report(
                which == "rows" ? [new Row(1), null!] : [], which == "labels" ? new() { ["a"] = "x", ["b"] = null! } : [], [new Row(2), null]))).WithTisiliaOperation("report");
            app.MapPost("/names", ([FromBody] List<string> names) => TypedResults.Ok(names)).WithTisiliaOperation("names");
        });
        var results = await InterpreterRequests.SendAsync(_dir, Export(app).Text!, app.Urls.Single(),
        [
            ("report", new { which = "none" }), ("report", new { which = "rows" }), ("report", new { which = "labels" }),
            ("names", new { body = new[] { "a", "b" } }), ("names", new { body = new[] { "a", null } }),
        ], execute: true);

        // no item at all, and a null where the code allows one
        using var none = JsonDocument.Parse(results[0]);
        Assert.Equal("""{"rows":[],"labels":{"$entries":[]},"holes":[{"id":2},null]}""", none.RootElement.GetProperty("data").GetRawText());
        Assert.Equal(("codec-failure", "null-not-allowed", "/rows/1"), Failure(results[1]));
        Assert.Equal(("codec-failure", "null-not-allowed", "/labels/b"), Failure(results[2]));

        // the client does not send one either
        using var echoed = JsonDocument.Parse(results[3]);
        Assert.Equal("""["a","b"]""", echoed.RootElement.GetProperty("data").GetRawText());
        using var refused = JsonDocument.Parse(results[4]);
        Assert.Equal(("transport-failure", "request-encoding"), (refused.RootElement.GetProperty("kind").GetString(), refused.RootElement.GetProperty("reason").GetString()));

        static (string?, string?, string?) Failure(string result)
        {
            using var document = JsonDocument.Parse(result);
            var error = document.RootElement.TryGetProperty("error", out var nested) ? nested : document.RootElement;
            return (document.RootElement.GetProperty("kind").GetString(), error.GetProperty("code").GetString(), error.GetProperty("path").GetString());
        }
    }

    [Fact]
    public async Task The_server_reads_and_writes_every_case_of_the_suite_under_the_option()
    {
        await using var app = await StartAsync(respect: true, app =>
        {
            app.MapPost("/everything", (Everything value) => TypedResults.Ok(value)).WithTisiliaOperation("everything");
            app.MapPost("/shapes", (List<Shape<string?>> shapes) => TypedResults.Ok(new Drawing(shapes, []))).WithTisiliaOperation("shapes");
        });
        var export = Export(app);
        var index = export.Index!;
        var runner = new DotnetRunnerCore(index, export.Adapters!, []);
        var suite = SuiteBuilder.Build(index, ContractClosure.Compute(index, ["everything", "shapes"]), new SuiteOptions { Seed = 5, CasesPerCodec = 6 });
        JsonValue Run(RunnerAction action, string codec, string profile, JsonValue value)
            => runner.Handle(RunnerProtocol.Request("collection-nulls", "run", action, codec, profile, [], [value]));
        static void Same(string id, JsonValue expected, JsonValue actual)
            => Assert.True(AstOracles.Structural(expected, actual), id + ": " + DomainAst.ToJsonText(expected) + " became " + DomainAst.ToJsonText(actual));
        var requests = suite.Cases.OfType<RequestRoundTripCase>().ToList();
        var responses = suite.Cases.OfType<ResponseRoundTripCase>().ToList();
        Assert.Contains(requests, c => c.CodecId.Contains("-nullable", StringComparison.Ordinal));
        Assert.Contains(responses, c => c.CodecId.Contains("-nullable", StringComparison.Ordinal));
        Assert.All(requests, c => Same(c.Id, c.Expected!, Run(RunnerAction.DotnetRead, c.CodecId, c.ProfileId, c.Domain)));
        Assert.All(responses, c => Same(c.Id, c.Expected!, Run(RunnerAction.DotnetWrite, c.CodecId, c.ProfileId, c.Domain)));

        // [JsonDerivedType(typeof(Circle<string>))] has no annotation to say what the base's string? closes, so its items may be null
        var shape = Named(index, "ShapeOfStringOrNullResponse");
        var circle = ((UnionShape)index.Types[shape.TypeId].Shape).Variants.Single(v => v.Tag == "circle").Use;
        Assert.Equal("string?[]", Members(index, circle)["labels"]);
        Assert.Equal("string[]", Members(index, ((UnionShape)index.Types[Named(index, "ShapeOfStringResponse").TypeId].Shape).Variants.Single(v => v.Tag == "circle").Use)["labels"]);
    }

    [Fact]
    public async Task Source_generated_metadata_gives_the_same_contract()
    {
        static void Map(WebApplication app) => app.MapPost("/report", (Report value) => TypedResults.Ok(value)).WithTisiliaOperation("report");
        await using var reflected = await StartAsync(respect: true, Map);
        await using var generated = await StartAsync(respect: true, Map, o => o.TypeInfoResolver = ReportContext.Default);
        var index = Export(generated).Index!;
        Assert.Equal(["Row[]", "{string}", "Row?[]"], Members(index, Result(index, "report")).Values);
        Assert.Equal(Members(Export(reflected).Index!, Result(Export(reflected).Index!, "report")), Members(index, Result(index, "report")));
    }

    [Fact]
    public void The_annotations_of_members_agree_with_NullabilityInfoContext_where_it_can_tell()
    {
        // it cannot for a member that names a type parameter, and reads no base types: PageOfT is checked by the contracts above
        var context = new NullabilityInfoContext();
        var compared = 0;
        foreach (var type in new[] { typeof(Everything), typeof(Report), typeof(Drawing), typeof(ProblemDetails), typeof(HttpValidationProblemDetails), typeof(Old), typeof(Places) })
        {
            foreach (var member in type.GetProperties().Cast<MemberInfo>().Concat(type.GetFields(BindingFlags.Public | BindingFlags.Instance)))
            {
                var (known, declared) = member is PropertyInfo property ? (context.Create(property), property.PropertyType) : (context.Create((FieldInfo)member), ((FieldInfo)member).FieldType);
                var read = AnnotatedType.Plain(type).Member(member, null);
                Assert.Equal(declared, read.Type);
                Compare(known, read, type.Name + "." + member.Name);
            }
        }

        Assert.True(compared > 60, $"{compared} positions compared");

        void Compare(NullabilityInfo known, AnnotatedType read, string at)
        {
            compared++;
            Assert.Equal((at, known.Type, !known.Type.IsValueType && known.ReadState != NullabilityState.NotNull), (at, read.Type, read.MayBeNull));
            var inside = known.ElementType is { } element ? [element] : known.GenericTypeArguments;
            // NullabilityInfoContext shows Nullable<T> with the arguments of T, and no T
            var parts = read.WithoutNullable().Arguments;
            Assert.Equal((at, inside.Length), (at, parts.Count));
            for (var i = 0; i < inside.Length; i++)
            {
                Compare(inside[i], parts[i], at + "/" + i);
            }
        }
    }

    private static async Task<WebApplication> StartAsync(bool respect, Action<WebApplication> map, Action<JsonSerializerOptions>? json = null, Action<TisiliaOptions>? configure = null, bool controllers = false)
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(o => { o.SerializerOptions.RespectNullableAnnotations = true; json?.Invoke(o.SerializerOptions); });
        if (controllers)
        {
            builder.Services.AddControllers().ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new OnlyNames()));
        }

        builder.Services.AddTisilia(o => { o.ApiId = "collection-nulls"; o.Collections.RespectNullableAnnotations = respect; configure?.Invoke(o); });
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

    private static TypeUse Body(ContractIndex index, string operation) => ((JsonRequestBody)index.Operations[operation].RequestBody).Use;

    private static TypeUse Result(ContractIndex index, string operation) => ((JsonResponseBody)index.Operations[operation].Responses.First(r => r.Status == 200).Body).Use;

    private static TypeUse Named(ContractIndex index, string tsName)
        => index.Types.Values.Single(t => t.TsName == tsName) is var model ? new TypeUse { TypeId = model.Id, CodecId = model.Id + ".codec", SemanticNullable = false } : throw new InvalidOperationException();

    private static TypeUse Member(ContractIndex index, TypeUse owner, string name) => ((ObjectShape)index.Types[owner.TypeId].Shape).Properties.Single(p => p.Name == name).Use;

    private static Dictionary<string, string> Members(ContractIndex index, TypeUse owner)
        => ((ObjectShape)index.Types[owner.TypeId].Shape).Properties.ToDictionary(p => p.Name, p => Text(index, p.Use));

    /// <summary>A type use as C# would write it, <c>String?[]</c> for a list with null items and <c>{String}</c> for a dictionary without null values.</summary>
    private static string Text(ContractIndex index, TypeUse use)
    {
        var model = index.Types[use.TypeId];
        string Inside(TypeUse item) => Text(index, item) + (item.SemanticNullable ? "?" : "");
        return model.Shape switch
        {
            ArrayShape array => Inside(array.Element) + "[]",
            MapShape map => "{" + Inside(map.Value) + "}",
            _ => model.TsName.EndsWith("Request", StringComparison.Ordinal) ? model.TsName[..^7] : model.TsName.EndsWith("Response", StringComparison.Ordinal) ? model.TsName[..^8] : model.TsName,
        };
    }

    public sealed class Everything
    {
        public required List<string?> Nulls { get; set; }
        public required List<string> Plain { get; set; }
        public required string?[] Array { get; set; }
        public required IReadOnlyList<List<string?>> Nested { get; set; }
        public required List<List<string>?> Lists { get; set; }
        public required List<List<string?>> InnerNulls { get; set; }
        public required Dictionary<string, string> Labels { get; set; }
        public required IReadOnlyDictionary<string, string?> Notes { get; set; }
        public required SortedDictionary<string, string?[]> Groups { get; set; }
        public required List<int> Counts { get; set; }
        public required int?[] Gaps { get; set; }
        public required List<Row> Rows { get; set; }
        public required List<Row?> Holes { get; set; }
        public required Page<string> Page { get; set; }
        public required Page<string?> NullPage { get; set; }
        public required Tags Tags { get; set; }
        public required PlainTags PlainTags { get; set; }
        public required Matrix<string> Matrix { get; set; }
        public required KeyValuePair<string, List<string?>> Pair { get; set; }
        public required ImmutableArray<string> Fixed { get; set; }
        public required HashSet<string?> Set { get; set; }
    }

    public sealed record Row(int Id);

    public sealed record Report(List<Row> Rows, Dictionary<string, string> Labels, IReadOnlyList<Row?> Holes);

    public sealed class Page<T>
    {
        public required List<T> Items { get; set; }
        public required List<T?> Optional { get; set; }
        public required T[][] Nested { get; set; }
    }

    public sealed class Tags : List<string?>;

    public sealed class PlainTags : List<string>;

    /// <summary>A list of lists of <c>T?</c>, two generic types away from the collection.</summary>
    public class Matrix<T> : Rows<List<T?>>;

    public class Rows<TRow> : List<TRow>;

    public sealed class Unread
    {
        public Old Old { get; } = new();
        public Bag Bag { get; } = new();
        public ICustom Custom { get; } = new CustomList();
        public ILookup<string, string?> Lookup { get; } = Array.Empty<string?>().ToLookup(_ => "");
        public Derived Derived { get; } = new();
        public PlainDerived PlainDerived { get; } = new();
    }

    public interface ICustom : IReadOnlyList<string>;

    public sealed class CustomList : List<string>, ICustom;

    public sealed class Bag : IEnumerable<string>
    {
        public IEnumerator<string> GetEnumerator() => Enumerable.Empty<string>().GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public class Listed<T>
    {
        public List<T> Items { get; } = [];
    }

    public sealed class Derived : Listed<string?>;

    public sealed class PlainDerived : Listed<string>;

    [JsonDerivedType(typeof(Circle<string>), "circle")]
    [JsonDerivedType(typeof(Line<string>), "line")]
    public abstract class Shape<T>
    {
        public required List<T> Labels { get; set; }
    }

    public sealed class Circle<T> : Shape<T>
    {
        public required int Radius { get; set; }
    }

    public sealed class Line<T> : Shape<T>
    {
        public required T[] Ends { get; set; }
    }

    [JsonDerivedType(typeof(Question), "what?")]
    public abstract class Entry;

    public sealed class Question : Entry;

    /// <summary>Takes names that may be null and holds the others.</summary>
    public sealed class Cleaned(List<string?> names)
    {
        public List<string> Names { get; } = names.OfType<string>().ToList();
    }

    public sealed record Drawing(List<Shape<string?>> Shapes, List<Shape<string>> Others);

    public sealed class NamesParameters
    {
        [FromBody]
        public required List<string?> Names { get; set; }
    }

    /// <summary>Members whose annotations sit in every place the compiler uses: the member, the type around it, nested value types and tuples.</summary>
    public sealed class Places
    {
        public List<(string, string?)> Tuples { get; set; } = [];
        public KeyValuePair<string?, int?>? Pair { get; set; }
        public Dictionary<string, Dictionary<int, string?[]?>>? Deep { get; set; }
        public Func<string?, Task<string>>? Function { get; set; }
        public string?[]?[] Jagged { get; set; } = [];
        public ImmutableArray<string?>? Immutable { get; set; }
        public IReadOnlyList<string?>? Field;
        public StrongBox<string>[] Boxes = [];
    }

    public static class Handlers
    {
        public static Task<List<string?>> Names() => Task.FromResult(new List<string?> { null });

        public static async IAsyncEnumerable<List<string?>> Events([EnumeratorCancellation] CancellationToken cancel = default)
        {
            await Task.Yield();
            cancel.ThrowIfCancellationRequested();
            yield return [null];
        }
    }

    [ApiController]
    [Route("mvc")]
    public sealed class NamesController : ControllerBase
    {
        [HttpPost("names"), TisiliaOperation("mvc.names")]
        public ActionResult<List<string?>> Names([FromBody] List<string?> names) => names;

        [HttpPost("task"), TisiliaOperation("mvc.task")]
        public async Task<ActionResult<IEnumerable<string?>>> Task([FromBody] IReadOnlyList<string> names)
        {
            await System.Threading.Tasks.Task.Yield();
            return names.ToList();
        }
    }

    [ApiController]
    [Route("mvc")]
    public sealed class BoundController : ControllerBase
    {
        [FromBody]
        public List<string?> Bound { get; set; } = [];

        [HttpPost("property"), TisiliaOperation("mvc.property")]
        public ActionResult<int> Count() => Bound.Count;
    }

    private sealed class OnlyNames : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            feature.Controllers.Add(typeof(NamesController).GetTypeInfo());
            feature.Controllers.Add(typeof(BoundController).GetTypeInfo());
        }
    }

    [JsonSerializable(typeof(Report))]
    [JsonSerializable(typeof(string))]
    internal sealed partial class ReportContext : JsonSerializerContext;

#nullable disable
    public sealed class Old
    {
        public List<string> Names { get; } = [];
    }
#nullable restore
}
