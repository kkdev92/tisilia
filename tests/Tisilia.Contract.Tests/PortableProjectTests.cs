using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tisilia.Documents;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Portable;
using Tisilia.Generator.Validation;
using Xunit;
using static Tisilia.Contract.Tests.PortableProjects;

namespace Tisilia.Contract.Tests;

/// <summary>
/// What a portable project may say. Each project is served by an application of its own: the generated C# compiles without a using directive or a warning, the
/// application exports its contract, and every case of the conformance suite passes with the generated converters on the one side and the generated module on the
/// other. What a project may not say is refused with the place and the reason.
/// </summary>
public sealed class PortableProjectTests : IDisposable
{
    private static readonly Model Money = ObjectModel("shop.common.Money", ("amount", "std.decimal"), ("currency", "std.string"));
    private static readonly Program MoneyProgram = Members(("amount", Native("decimal")), ("currency", Native("string")));
    private static readonly PortableDefinition MoneyDefinition = Define("shop.common.money", "Shop.Common.Money", "shop.common.Money", MoneyProgram);

    private readonly PortableProjects _projects = new();

    public void Dispose() => _projects.Dispose();

    /// <summary>An application of the projects takes and answers with each of the types, and its contract conforms.</summary>
    private async Task<ContractIndex> ServesAsync(IReadOnlyList<string> projects, IReadOnlyList<string> types, IReadOnlyList<string>? converters = null, string declarations = "", [CallerMemberName] string name = "")
    {
        var (export, options) = await _projects.ExportAsync(projects, types, converters, declarations, name);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        await SuiteRun.PassesAsync(_projects.Folder, export, options);
        return export.Index!;
    }

    /// <summary>A project of these models and definitions is refused, and the reason begins with <paramref name="reason"/>.</summary>
    private void Refused(string reason, IReadOnlyList<Model> models, params PortableDefinition[] definitions)
    {
        var refusal = _projects.Refusal(_projects.Write("shop.refused", models, definitions));
        Assert.True(refusal.Contains(reason, StringComparison.Ordinal), $"expected: {reason}\nactual: {refusal}");
    }

    // ------------------------------------------------------------------ references

    [Fact]
    public async Task A_ref_names_a_definition_of_any_shape_and_may_be_null_or_an_element()
    {
        // none of these compiled: the converter of a scalar, an array or a token union was taken for one of a record
        var project = _projects.Write("shop.stock",
        [
            ScalarModel("shop.stock.Count", "int32"), ScalarModel("shop.stock.Price", "decimal"), ArrayModel("shop.stock.Tags", "std.string"), ArrayModel("shop.stock.Prices", "shop.stock.Price?"),
            ScalarModel("shop.stock.Cost", "decimal"), ObjectModel("shop.stock.Offer", ("cost", "shop.stock.Cost"), ("price?", "shop.stock.Price")),
            ObjectModel("shop.stock.Item", ("count", "shop.stock.Count"), ("limit", "shop.stock.Count?"), ("price", "shop.stock.Price"), ("was?", "shop.stock.Price?"),
                ("tags", "shop.stock.Tags"), ("notes?", "shop.stock.Tags"), ("labels", "shop.stock.Tags?"), ("history?", "shop.stock.Prices?"), ("offer", "shop.stock.Offer")),
        ],
        [
            Define("shop.stock.count", "int", "shop.stock.Count", Text("int32")),
            Define("shop.stock.cost", "decimal", "shop.stock.Cost", Text("decimal")),
            Define("shop.stock.price", "decimal", "shop.stock.Price", Tokens((JsonToken.Number, Native("decimal")), (JsonToken.String, Text("decimal"))), Native("decimal")),
            Define("shop.stock.tags", "System.Collections.Generic.IReadOnlyList<string>", "shop.stock.Tags", Items(Native("string"))),
            Define("shop.stock.item", "Shop.Stock.Item", "shop.stock.Item", Members(
                ("count", Ref("shop.stock.count")), ("limit", OrNull(Ref("shop.stock.count"))), ("price", Ref("shop.stock.price")), ("was?", OrNull(Ref("shop.stock.price"))),
                ("tags", Ref("shop.stock.tags")), ("notes?", Ref("shop.stock.tags")), ("labels", OrNull(Ref("shop.stock.tags"))), ("history?", OrNull(Items(OrNull(Ref("shop.stock.price"))))),
                ("offer", Members(("cost", Ref("shop.stock.cost")), ("price?", Ref("shop.stock.price")))))),
        ]);
        await ServesAsync([project], ["Shop.Stock.Item"]);
    }

    [Fact]
    public async Task A_definition_over_a_scalar_or_an_array_is_the_codec_of_that_type_where_the_application_says_so()
    {
        var project = _projects.Write("shop.stock", [ScalarModel("shop.stock.Price", "decimal"), ArrayModel("shop.stock.Tags", "std.string")],
        [
            Define("shop.stock.price", "decimal", "shop.stock.Price", Tokens((JsonToken.Number, Native("decimal")), (JsonToken.String, Text("decimal"))), Text("decimal")),
            Define("shop.stock.tags", "System.Collections.Generic.IReadOnlyList<string>", "shop.stock.Tags", Items(Native("string"))),
        ]);
        await ServesAsync([project], ["decimal", "System.Collections.Generic.IReadOnlyList<string>"], ["Shop.Stock.PricePortableConverter", "Shop.Stock.TagsPortableConverter"]);

        // on members of an application's type, next to members of the same types without it
        var index = await ServesAsync([project], ["Shop.Line"], declarations: """
            namespace Shop
            {
                using System.Collections.Generic;
                using System.Text.Json.Serialization;

                public sealed record Line(
                    [property: JsonConverter(typeof(Shop.Stock.PricePortableConverter))] decimal Price, decimal Weight, [property: JsonConverter(typeof(Shop.Stock.PricePortableConverter))] decimal? Was,
                    [property: JsonConverter(typeof(Shop.Stock.TagsPortableConverter))] IReadOnlyList<string> Tags, IReadOnlyList<string> Names);
            }
            """, name: "Members_with_portable_converters");
        var line = index.Types.Values.Where(t => t.ClrIdentity == "Shop.Line").SelectMany(t => Assert.IsType<ObjectShape>(t.Shape).Properties).ToList();
        Assert.NotEmpty(line);
        Assert.All(line, p => Assert.Equal(p.Name is "price" or "was" or "tags", p.Use.TypeId.StartsWith("shop.stock.", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Two_definitions_may_write_one_type_of_the_application_in_two_ways()
    {
        // two models of one CLR type: a ref says which of their wires a member has
        var project = _projects.Write("shop.stock", [ScalarModel("shop.stock.Exact", "decimal"), ScalarModel("shop.stock.Rough", "decimal"), ObjectModel("shop.stock.Item", ("exact", "shop.stock.Exact"), ("rough", "shop.stock.Rough"))],
        [
            Define("shop.stock.exact", "decimal", "shop.stock.Exact", Text("decimal")), Define("shop.stock.rough", "decimal", "shop.stock.Rough", Native("decimal")),
            Define("shop.stock.item", "Shop.Stock.Item", "shop.stock.Item", Members(("exact", Ref("shop.stock.exact")), ("rough", Ref("shop.stock.rough")))),
        ]);
        await ServesAsync([project], ["Shop.Stock.Item"]);
    }

    // ------------------------------------------------------------------ projections and builtin scalars

    [Fact]
    public async Task A_projection_stands_between_the_domain_and_the_type_of_the_application()
    {
        // the conformance runner handed the domain to a converter of the application's type, and every case of the definition failed
        const string types = """
            namespace Shop
            {
                public readonly record struct Cash(decimal Amount, string Currency);

                public static class CashProjection
                {
                    public static Cash ToClr(Shop.Common.Money value) => new(value.Amount, value.Currency);
                    public static Shop.Common.Money ToDomain(Cash cash) => new(cash.Amount, cash.Currency);
                }
            }
            """;
        var project = _projects.Write("shop.common", [Money, ObjectModel("shop.common.Bill", ("total", "shop.common.Money"), ("paid?", "shop.common.Money?"))],
        [
            Define("shop.common.money", "Shop.Cash", "shop.common.Money", MoneyProgram, "shop.common.projection"),
            Define("shop.common.bill", "Shop.Common.Bill", "shop.common.Bill", Members(("total", Ref("shop.common.money")), ("paid?", OrNull(Ref("shop.common.money"))))),
        ], projections: [Project("shop.common.projection", "shop.common.Money", "shop.common", "CashProjection")]);
        // a member of a generated record holds the domain, which the projection does not touch
        await ServesAsync([project], ["Shop.Common.Bill", "Shop.Cash"], ["Shop.Common.MoneyPortableConverter"], types);

        // the application has to name the converter of its own type
        var (without, _) = await _projects.ExportAsync([project], ["Shop.Cash"], null, types, name: "A_projection_without_its_converter");
        Assert.Contains(without.Diagnostics.Items, d => d.Rule == "SV05" && d.Message.StartsWith("type 'Shop.Cash' is bound by paired converter(s) MoneyPortableConverter but", StringComparison.Ordinal));
    }

    private const string OrderId = """
        namespace Shop
        {
            public readonly record struct OrderId(string Value);
            public static class OrderIdProjection { public static OrderId ToClr(string value) => new(value); public static string ToDomain(OrderId id) => id.Value; }

            public readonly record struct Total(decimal Value);
            public static class TotalProjection { public static Total ToClr(decimal value) => new(value); public static decimal ToDomain(Total total) => total.Value; }
        }

        public sealed record Plain(string Name, int Count);
        """;

    [Fact]
    public async Task A_definition_over_a_builtin_scalar_leaves_the_other_values_of_that_scalar_alone()
    {
        // it registered its codec as the one of the builtin scalar: every string of the application would be an order id, and every int a string of digits
        var project = _projects.Write("shop.orders", [ObjectModel("shop.orders.Row", ("name", "std.string"), ("count", "std.int32"), ("limit?", "std.int32?"), ("index", "std.int32"))],
        [
            Define("shop.orders.id", "Shop.OrderId", "std.string", Native("string"), "shop.orders.projection"),
            Define("shop.orders.count", "int", "std.int32", Text("int32")),
            Define("shop.orders.row", "Shop.Orders.Row", "shop.orders.Row", Members(("name", Native("string")), ("count", Ref("shop.orders.count")), ("limit?", OrNull(Ref("shop.orders.count"))), ("index", Native("int32")))),
        ], projections: [Project("shop.orders.projection", "std.string", "shop.orders", "OrderIdProjection")]);
        var index = await ServesAsync([project], ["Shop.OrderId", "Shop.Orders.Row", "Plain"], ["Shop.Orders.IdPortableConverter"], OrderId);

        Assert.Equal(CodecOrigin.Portable, index.Codecs["shop.orders.id.codec"].Origin);
        Assert.Equal(CodecOrigin.Builtin, index.Codecs["std.string.codec"].Origin);
        Assert.Equal(CodecOrigin.Builtin, index.Codecs["std.int32.codec"].Origin);
        // the model of the application's own type, for a request and for a response
        var plain = index.Types.Values.Where(t => t.ClrIdentity == "Plain").Select(t => Assert.IsType<ObjectShape>(t.Shape)).ToList();
        Assert.NotEmpty(plain);
        Assert.All(plain, shape => Assert.Equal(["std.string", "std.int32"], shape.Properties.Select(p => p.Use.TypeId)));
        Assert.All(plain.SelectMany(shape => shape.Properties), p => Assert.Equal(CodecOrigin.Builtin, index.Codecs[p.Use.CodecId].Origin));
    }

    [Fact]
    public async Task A_definition_of_one_direction_serves_that_direction()
    {
        var project = _projects.Write("shop.orders",
        [
            ObjectModel("shop.orders.Line", ("sku", "std.string")), ArrayModel("shop.orders.Lines", "shop.orders.Line"), ObjectModel("shop.orders.Placed", ("lines", "shop.orders.Lines"), ("gift", "shop.orders.Line?")),
            ObjectModel("shop.orders.Event", ("at", "std.datetime-offset")), ArrayModel("shop.orders.Events", "shop.orders.Event"), ObjectModel("shop.orders.Shipped", ("events", "shop.orders.Events"), ("last", "shop.orders.Event?")),
        ],
        [
            Define("shop.orders.id", "Shop.OrderId", "std.string", Native("string"), response: null, "shop.orders.id-projection"),
            Define("shop.orders.total", "Shop.Total", "std.decimal", request: null, Native("decimal"), "shop.orders.total-projection"),
            Define("shop.orders.placed", "Shop.Orders.Placed", "shop.orders.Placed", Members(("lines", Items(Members(("sku", Native("string"))))), ("gift", OrNull(Members(("sku", Native("string")))))), response: null),
            Define("shop.orders.shipped", "Shop.Orders.Shipped", "shop.orders.Shipped", request: null, Members(("events", Items(Members(("at", Native("datetime-offset"))))), ("last", OrNull(Members(("at", Native("datetime-offset"))))))),
        ], projections: [Project("shop.orders.id-projection", "std.string", "shop.orders", "OrderIdProjection"), Project("shop.orders.total-projection", "std.decimal", "shop.orders", "TotalProjection")]);
        await ServesAsync([project], ["in:Shop.OrderId", "out:Shop.Total", "in:Shop.Orders.Placed", "out:Shop.Orders.Shipped"], ["Shop.Orders.IdPortableConverter", "Shop.Orders.TotalPortableConverter"], OrderId);
    }

    // ------------------------------------------------------------------ null and absence

    [Fact]
    public async Task Null_stands_beside_every_value_that_a_program_names()
    {
        // null or any JSON value, null or one of several tokens and null around null gave a contract that breaks its own rules; an array that may be null did not compile
        var project = _projects.Write("shop.rows",
        [
            ArrayModel("shop.rows.Line", "std.decimal?"), ArrayModel("shop.rows.Grid", "shop.rows.Line?"),
            ObjectModel("shop.rows.Row", ("twice", "std.string?"), ("any", "std.json-value?"), ("tokens", "std.decimal?"), ("line", "shop.rows.Line?"), ("grid?", "shop.rows.Grid?")),
        ],
        [
            Define("shop.rows.row", "Shop.Rows.Row", "shop.rows.Row",
                Members(("twice", OrNull(OrNull(Native("string")))), ("any", OrNull(Native("json-value"))), ("tokens", OrNull(Tokens((JsonToken.Number, Native("decimal")), (JsonToken.String, Text("decimal"))))),
                    ("line", OrNull(Items(OrNull(Native("decimal"))))), ("grid?", OrNull(Items(OrNull(Items(OrNull(Native("decimal")))))))),
                Members(("twice", OrNull(Native("string"))), ("any", OrNull(Native("json-value"))), ("tokens", OrNull(Native("decimal"))),
                    ("line", OrNull(Items(OrNull(Native("decimal"))))), ("grid?", OrNull(Items(OrNull(Items(OrNull(Native("decimal"))))))))),
        ]);
        await ServesAsync([project], ["Shop.Rows.Row"]);
    }

    [Fact]
    public async Task Every_builtin_scalar_may_be_null()
    {
        string[] scalars = [.. Builtins.ScalarNames.Order(StringComparer.Ordinal)];
        var project = _projects.Write("shop.rows", [ObjectModel("shop.rows.Row", [.. scalars.Select(s => (s + "?", "std." + s + "?"))])],
            [Define("shop.rows.row", "Shop.Rows.Row", "shop.rows.Row", Members([.. scalars.Select(s => (s + "?", OrNull(Native(s))))]))]);
        await ServesAsync([project], ["Shop.Rows.Row"]);
    }

    [Fact]
    public async Task A_program_and_its_model_may_place_an_absent_member_differently()
    {
        // whether the member is optional ("?") in the model, in the request and in the response, and where it has a null: in the model and the programs, in the programs
        // alone (the null of an optional property that is not nullable is its absence), or nowhere
        (string Model, string Read, string Written, string Null)[] ways =
        [
            ("?", "", "?", "none"), ("?", "", "?", "both"), ("?", "", "?", "programs"), ("?", "?", "", "both"), ("?", "?", "", "programs"), ("?", "", "", "both"), ("?", "", "", "programs"),
            ("", "?", "", "both"), ("", "", "?", "none"), ("", "", "?", "both"), ("", "?", "?", "both"),
        ];
        var members = new[] { "string", "int32" }.SelectMany(scalar => ways.Select((way, i) => (Name: scalar + i, Scalar: scalar, Way: way))).ToList();
        var project = _projects.Write("shop.rows", [ObjectModel("shop.rows.Row", [.. members.Select(m => (m.Name + m.Way.Model, "std." + m.Scalar + (m.Way.Null == "both" ? "?" : "")))])],
            [Define("shop.rows.row", "Shop.Rows.Row", "shop.rows.Row", Program(way => way.Read), Program(way => way.Written))]);
        await ServesAsync([project], ["Shop.Rows.Row"]);

        Program Program(Func<(string Model, string Read, string Written, string Null), string> presence)
            => Members([.. members.Select(m => (m.Name + presence(m.Way), m.Way.Null == "none" ? Native(m.Scalar) : OrNull(Native(m.Scalar))))]);
    }

    [Fact]
    public async Task A_response_without_a_member_is_read_as_the_model_says()
    {
        // the server of these programs writes the members, and its contract lets it leave them out: without one, a nullable property is null, an optional one is absent
        // (also with a null, which its model does not have), and any other is missing
        var project = _projects.Write("shop.rows", [Row(("note", "std.string?"), ("label?", "std.string"), ("name", "std.string"))],
            [Define("shop.rows.row", "Shop.Rows.Row", "shop.rows.Row", Members(("note", OrNull(Native("string"))), ("label", OrNull(Native("string"))), ("name", Native("string"))),
                Members(("note?", OrNull(Native("string"))), ("label?", OrNull(Native("string"))), ("name?", Native("string"))))]);
        var module = Path.Combine(_projects.Folder, "rows.mjs");
        await File.WriteAllTextAsync(module, _projects.Generate(project).TypescriptFiles.Single(f => f.Path.EndsWith(".js", StringComparison.Ordinal)).Content, TestContext.Current.CancellationToken);
        const string script = """
            import assert from 'node:assert/strict';
            import { pathToFileURL } from 'node:url';
            const { rowResponseDecode } = await import(pathToFileURL(process.argv[2]).href);
            const read = members => ({ ...rowResponseDecode.decodeResponse({ kind: 'object', entries: Object.entries(members).map(([name, value]) => ({ name, value })) }, { path: '' }) });
            const text = value => ({ kind: 'string', value });
            const none = { kind: 'null' };
            assert.deepEqual(read({ note: text('a'), label: text('b'), name: text('c') }), { note: 'a', label: 'b', name: 'c' });
            assert.deepEqual(read({ name: text('c') }), { note: null, name: 'c' });
            assert.deepEqual(read({ note: none, label: none, name: text('c') }), { note: null, name: 'c' });
            assert.throws(() => read({ note: none }), { code: 'missing-required', path: '/name' });
            console.log('checked');
            """;
        Assert.Equal("checked", await PortableTests.RunNodeAsync(_projects.Folder, script, TimeSpan.FromSeconds(120), [module]));
    }

    [Fact]
    public async Task Each_direction_carries_the_members_that_its_program_names()
    {
        // the suite sent the member of the other direction, and a token union anywhere in the request put the whole response program in its place
        var line = ObjectModel("shop.orders.Line", ("sku", "std.string"), ("reserved?", "std.boolean"));
        var project = _projects.Write("shop.orders",
        [
            line, ArrayModel("shop.orders.Lines", "shop.orders.Line?"),
            ObjectModel("shop.orders.Order", ("price", "std.decimal"), ("coupon?", "std.string"), ("placed?", "std.datetime-offset?"), ("first", "shop.orders.Line"), ("lines", "shop.orders.Lines")),
        ],
        [
            Define("shop.orders.line", "Shop.Orders.Line", "shop.orders.Line", Members(("sku", Native("string"))), Members(("sku", Native("string")), ("reserved?", Native("boolean")))),
            Define("shop.orders.order", "Shop.Orders.Order", "shop.orders.Order",
                Members(("price", Tokens((JsonToken.Number, Native("decimal")), (JsonToken.String, Text("decimal")))), ("coupon?", Native("string")), ("first", Ref("shop.orders.line")), ("lines", Items(OrNull(Ref("shop.orders.line"))))),
                Members(("price", Text("decimal")), ("placed?", OrNull(Native("datetime-offset"))), ("first", Ref("shop.orders.line")), ("lines", Items(OrNull(Ref("shop.orders.line")))))),
        ]);
        await ServesAsync([project], ["Shop.Orders.Order"]);
    }

    [Fact]
    public async Task A_member_of_one_direction_may_hold_a_model_of_that_direction_alone()
    {
        // the contract was refused (SV05): the codec of such a member was asked for in both directions, also behind the null of an order that may be missing
        var project = _projects.Write("shop.orders",
        [
            ObjectModel("shop.orders.Gift", ("note", "std.string")), ObjectModel("shop.orders.Audit", ("by", "std.string")), ArrayModel("shop.orders.Audits", "shop.orders.Audit"),
            ObjectModel("shop.orders.Order", ("sku", "std.string"), ("gift?", "shop.orders.Gift"), ("audit?", "shop.orders.Audit"), ("history?", "shop.orders.Audits")),
            ObjectModel("shop.orders.Basket", ("last", "shop.orders.Order?")),
        ],
        [
            Define("shop.orders.order", "Shop.Orders.Order", "shop.orders.Order",
                Members(("sku", Native("string")), ("gift?", Members(("note", Native("string"))))),
                Members(("sku", Native("string")), ("audit?", Members(("by", Native("string")))), ("history?", Items(Members(("by", Native("string"))))))),
            Define("shop.orders.basket", "Shop.Orders.Basket", "shop.orders.Basket", Members(("last", OrNull(Ref("shop.orders.order"))))),
        ]);
        await ServesAsync([project], ["Shop.Orders.Order", "Shop.Orders.Basket"]);
    }

    // ------------------------------------------------------------------ unions

    [Fact]
    public async Task A_union_and_its_variants_stand_wherever_a_model_does()
    {
        // a variant on its own could not be described: its discriminator may not be a member of the program, and was missed as one
        var project = _projects.Write("shop.shapes",
        [
            UnionModel("shop.shapes.Shape", ("circle", "shop.shapes.Circle"), ("group", "shop.shapes.Group"), ("dot", "shop.shapes.Dot")), ArrayModel("shop.shapes.Shapes", "shop.shapes.Shape"),
            ObjectModel("shop.shapes.Circle", ("kind", "std.string"), ("r", "std.int32")), ObjectModel("shop.shapes.Group", ("kind", "std.string"), ("items", "shop.shapes.Shapes"), ("frame", "shop.shapes.Shape?")), ObjectModel("shop.shapes.Dot", ("kind", "std.string")),
            ObjectModel("shop.shapes.Drawing", ("root", "shop.shapes.Shape"), ("logo", "shop.shapes.Circle"), ("mark", "shop.shapes.Dot?")),
        ],
        [
            Define("shop.shapes.shape", "Shop.Shapes.Shape", "shop.shapes.Shape", Tagged("kind", ("circle", Members(("r", Native("int32")))),
                ("group", Members(("items", Items(Ref("shop.shapes.shape"))), ("frame", OrNull(Ref("shop.shapes.shape"))))), ("dot", Members()))),
            Define("shop.shapes.drawing", "Shop.Shapes.Drawing", "shop.shapes.Drawing", Members(("root", Ref("shop.shapes.shape")), ("logo", Members(("r", Native("int32")))), ("mark", OrNull(Members())))),
        ]);
        await ServesAsync([project], ["Shop.Shapes.Shape", "Shop.Shapes.Drawing"]);
    }

    // ------------------------------------------------------------------ names

    [Fact]
    public async Task A_member_may_have_any_name()
    {
        // names of one PascalCase and names that a record has of its own did not compile; one with other characters made an id that the contract refuses
        string[] names = ["日本 語", "a\"\\", "$x", "1", "class", "a-b", "aB", "a_b", "AB", "a b", "a.b", "AB_", "row", "row_", "clone", "Clone", "deconstruct", "equalityContract", "equals", "finalize",
            "getHashCode", "getType", "memberwiseClone", "printMembers", "referenceEquals", "toString", "value"];
        var project = _projects.Write("shop.rows", [ArrayModel("shop.rows.List", "std.string"), ObjectModel("shop.rows.Row", [.. names.Select((n, i) => (n, i % 2 == 0 ? "std.string?" : "shop.rows.List"))])],
            [Define("shop.rows.row", "Shop.Rows.Row", "shop.rows.Row", Members([.. names.Select((n, i) => (n, i % 2 == 0 ? OrNull(Native("string")) : Items(Native("string"))))]))]);
        await ServesAsync([project], ["Shop.Rows.Row"]);
    }

    [Fact]
    public async Task A_model_and_a_project_may_have_the_name_of_what_generated_code_uses()
    {
        string[] names = ["Type", "JsonValue", "System", "Exception", "JsonSerializerOptions", "Tisilia", "List", "DateTimeOffset", "Guid", "JsonException", "Shop", "Rows"];
        var rows = _projects.Write("shop.rows", [.. names.Select(n => ObjectModel("shop.rows." + n, ("system", "std.datetime-offset"), ("tisilia", "std.guid?")))],
            [.. names.Select(n => Define($"shop.rows.{n}-codec", "Shop.Rows." + n, "shop.rows." + n, Members(("system", Native("datetime-offset")), ("tisilia", OrNull(Native("guid"))))))]);
        var system = _projects.Write("shop.system", [ObjectModel("shop.system.Json", ("a", "std.int32"), ("b", "shop.system.Tisilia?")), ObjectModel("shop.system.Tisilia", ("c", "std.decimal"))],
            [Define("shop.system.json-codec", "Shop.System.Json", "shop.system.Json", Members(("a", Native("int32")), ("b", OrNull(Members(("c", Native("decimal")))))))]);
        await ServesAsync([rows, system], [.. names.Select(n => "Shop.Rows." + n), "Shop.System.Json"]);
    }

    [Fact]
    public void Generated_code_names_every_type_from_the_global_namespace()
    {
        // it stands in a namespace that the project names, next to the application's own code: a shorter name can be one of theirs, or nobody's where a build has no implicit usings
        var sample = Path.Combine(FixtureTests.RepoRoot(), "tests", "fixtures", "portable");
        Directory.CreateDirectory(Path.Combine(_projects.Folder, "portable"));
        foreach (var file in Directory.GetFiles(sample, "*.definition.json"))
        {
            File.Copy(file, Path.Combine(_projects.Folder, "portable", Path.GetFileName(file)));
        }

        File.Copy(Path.Combine(sample, "tisilia.portable.json"), Path.Combine(_projects.Folder, "sample.json"));
        var compilation = Compile("sample", [_projects.Generate(Path.Combine(_projects.Folder, "sample.json"))]);
        var (fromGlobal, shorter) = (0, new List<string>());
        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            var code = tree.GetCompilationUnitRoot().Members.OfType<FileScopedNamespaceDeclarationSyntax>().SelectMany(n => n.Members).SelectMany(m => m.DescendantNodes()).ToList();
            fromGlobal += code.OfType<AliasQualifiedNameSyntax>().Count(n => n.Alias.Identifier.IsKind(SyntaxKind.GlobalKeyword));
            shorter.AddRange(code.OfType<SimpleNameSyntax>()
                .Where(name => !name.IsVar && name.Parent is not AliasQualifiedNameSyntax && (name.Parent as QualifiedNameSyntax)?.Right != name && (name.Parent as MemberAccessExpressionSyntax)?.Name != name)
                .Where(name => model.GetSymbolInfo(name).Symbol is INamespaceOrTypeSymbol)
                .Select(name => $"{tree.FilePath}: {name.Parent}"));
        }

        Assert.True(fromGlobal > 1000, $"{fromGlobal} names seen");
        Assert.Empty(shorter);
    }

    // ------------------------------------------------------------------ imports

    [Fact]
    public async Task A_project_uses_the_projects_that_its_imports_import()
    {
        // two imports of one project gave each of its definitions twice, and a definition three projects away was not found
        var common = _projects.Write("shop.common", [Money], [MoneyDefinition]);
        var orders = _projects.Write("shop.orders", [ObjectModel("shop.orders.Order", ("total", "shop.common.Money"))],
            [Define("shop.orders.order", "Shop.Orders.Order", "shop.orders.Order", Members(("total", Ref("shop.common.money"))))], [common]);
        var bills = _projects.Write("shop.bills", [ObjectModel("shop.bills.Bill", ("order", "shop.orders.Order"), ("paid", "shop.common.Money?"))],
            [Define("shop.bills.bill", "Shop.Bills.Bill", "shop.bills.Bill", Members(("order", Ref("shop.orders.order")), ("paid", OrNull(Ref("shop.common.money")))))], [common, orders]);
        var ledger = _projects.Write("shop.ledger", [ObjectModel("shop.ledger.Entry", ("bill", "shop.bills.Bill"), ("order?", "shop.orders.Order?"), ("sum", "shop.common.Money"))],
            [Define("shop.ledger.entry", "Shop.Ledger.Entry", "shop.ledger.Entry", Members(("bill", Ref("shop.bills.bill")), ("order?", OrNull(Ref("shop.orders.order"))), ("sum", Ref("shop.common.money"))))], [bills]);
        await ServesAsync([common, orders, bills, ledger], ["Shop.Ledger.Entry", "Shop.Orders.Order", "Shop.Common.Money"]);
    }

    [Fact]
    public async Task An_imported_model_is_the_record_of_its_own_project()
    {
        // it was looked for in the namespace of the importing project, which here has a Row of its own; a definition there is not needed to describe the model inline
        var common = _projects.Write("shop.common", [Money, ObjectModel("shop.common.Row", ("x", "std.int32")), ArrayModel("shop.common.Rows", "shop.common.Row"), ArrayModel("shop.common.Tags", "std.int32"), ScalarModel("shop.common.Id", "string")],
        [
            Define("shop.common.row", "Shop.Common.Row", "shop.common.Row", Members(("x", Native("int32")))),
            Define("shop.common.tags", "System.Collections.Generic.IReadOnlyList<int>", "shop.common.Tags", Items(Text("int32"))),
            Define("shop.common.id", "Shop.OrderId", "shop.common.Id", Native("string"), "shop.common.projection"),
        ], projections: [Project("shop.common.projection", "shop.common.Id", "shop.common", "OrderIdProjection")]);
        var rows = _projects.Write("shop.rows",
            [
                ObjectModel("shop.rows.Row", ("one", "shop.common.Row"), ("many", "shop.common.Rows"), ("tags?", "shop.common.Tags"), ("id", "shop.common.Id"), ("total", "shop.common.Money"), ("was", "shop.common.Money?")),
                ObjectModel("shop.rows.Pair", ("own", "shop.rows.Row"), ("theirs", "shop.common.Row")),
            ],
            [
                Define("shop.rows.row", "Shop.Rows.Row", "shop.rows.Row", Members(("one", Ref("shop.common.row")), ("many", Items(Ref("shop.common.row"))), ("tags?", Ref("shop.common.tags")), ("id", Ref("shop.common.id")),
                    ("total", MoneyProgram), ("was", OrNull(MoneyProgram)))),
                Define("shop.rows.pair", "Shop.Rows.Pair", "shop.rows.Pair", Members(("own", Ref("shop.rows.row")), ("theirs", Ref("shop.common.row")))),
            ], [common]);
        await ServesAsync([common, rows], ["Shop.Rows.Row", "Shop.Rows.Pair", "Shop.Common.Row", "Shop.OrderId"], ["Shop.Common.IdPortableConverter"], OrderId);
    }

    [Fact]
    public async Task The_declarations_of_a_module_hold_the_models_that_it_imports()
    {
        // the .d.ts named an imported model that it did not declare: the type of the member was any, or an error where declaration files are checked
        var common = _projects.Write("shop.common", [Money, ObjectModel("shop.common.Row", ("x", "std.int32"))], [MoneyDefinition, Define("shop.common.row", "Shop.Common.Row", "shop.common.Row", Members(("x", Native("int32"))))]);
        var rows = _projects.Write("shop.rows", [ObjectModel("shop.rows.Row", ("total", "shop.common.Money"), ("inner?", "shop.common.Row?"))],
            [Define("shop.rows.row", "Shop.Rows.Row", "shop.rows.Row", Members(("total", Ref("shop.common.money")), ("inner?", OrNull(Ref("shop.common.row")))))], [common]);
        var (export, _) = await _projects.ExportAsync([common, rows], ["Shop.Rows.Row"]);
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));

        foreach (var file in GeneratedClientCompileTests.Generate(export.Index!, artifact => "../" + artifact.Path))
        {
            var path = Path.Combine(_projects.Folder, "client", file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, file.Content, TestContext.Current.CancellationToken);
        }

        await File.WriteAllTextAsync(Path.Combine(_projects.Folder, "usage.ts"), """
            import { createPortableApplicationClient } from "./client/index.js";
            import type { Money, Row as Inner } from "./modules/shop.common/shop.common.portable.js";
            import type { Row } from "./modules/shop.rows/shop.rows.portable.js";
            const client = createPortableApplicationClient({ baseUrl: "http://localhost" });
            export const sent = (row: Row) => client.type0({ body: row });
            export const total = (row: Row): Money => row.total;
            export const inner = (row: Row): Inner | null | undefined => row.inner;
            // @ts-expect-error a member of an imported model has the type of that model
            export const amount = (row: Row): string => row.total.amount;
            """, TestContext.Current.CancellationToken);
        await GeneratedClientCompileTests.TypeCheckAsync(_projects.Folder, ["client/**/*.ts", "modules/**/*.d.ts", "usage.ts"], skipLibCheck: false);
    }

    // ------------------------------------------------------------------ what a project may not say

    [Fact]
    public void A_null_that_only_the_program_or_only_the_model_has_is_refused_SV42()
    {
        // an int that cannot be null failed as a 500 when the client sent the null that the contract allows, and a string held it
        foreach (var scalar in new[] { "string", "int32" })
        {
            Refused("SV42 /shop.rows.row/request/program/members/0 member 'a' has a nullable op but is required and not nullable in the model; make the property nullable or optional in the model, or take the nullable op out",
                [Row(("a", "std." + scalar))], RowDefinition(("a", OrNull(Native(scalar)))));
            Refused("SV42 /shop.rows.row/request/program/members/0 member 'a' is nullable in the model but the program has no nullable op", [Row(("a", $"std.{scalar}?"))], RowDefinition(("a", Native(scalar))));
            Refused("SV42 /shop.rows.row/request/program/members/0/node/element the elements of 'shop.rows.List' are not nullable in the model but the program has a nullable op",
                [Row(("a", "shop.rows.List")), ArrayModel("shop.rows.List", "std." + scalar)], RowDefinition(("a", Items(OrNull(Native(scalar))))));
            Refused("SV42 /shop.rows.row/request/program/members/0/node/element the elements of 'shop.rows.List' are nullable in the model but the program has no nullable op",
                [Row(("a", "shop.rows.List")), ArrayModel("shop.rows.List", $"std.{scalar}?")], RowDefinition(("a", Items(Native(scalar)))));
        }

        // neither the root of a definition nor one of the tokens of a union is where a null is said
        const string elsewhere = " a nullable op where no null can be: it belongs around the node of a nullable or optional member, or of a nullable array element";
        Refused("SV42 /shop.rows.row/request/program" + elsewhere, [Row(("a", "std.int32"))], Define("shop.rows.row", "Shop.Rows.Row", "shop.rows.Row", OrNull(Members(("a", Native("int32"))))));
        Refused("SV42 /shop.rows.row/request/program/members/0/node/branches/0/node" + elsewhere, [Row(("a", "std.decimal"))],
            Define("shop.rows.row", "Shop.Rows.Row", "shop.rows.Row", Members(("a", Tokens((JsonToken.Number, OrNull(Native("decimal"))), (JsonToken.String, Text("decimal"))))), Members(("a", Native("decimal")))));
    }

    [Fact]
    public void An_absence_that_only_one_side_has_is_refused_SV42()
    {
        foreach (var scalar in new[] { "string", "int32" })
        {
            Refused("SV42 /shop.rows.row/request/program/members/0 member 'a' can be left out of a request but is required and not nullable in the model; make the member required in the request program, or the property optional or nullable in the model",
                [Row(("a", "std." + scalar))], Define("shop.rows.row", "Shop.Rows.Row", "shop.rows.Row", Members(("a?", Native(scalar))), Members(("a", Native(scalar)))));
            Refused("SV42 /shop.rows.row/response/program/members/0 member 'a' is always written in a response but is optional in the model; make the member optional in the response program or put a nullable op around its node, or make the property required in the model",
                [Row(("a?", "std." + scalar))], Define("shop.rows.row", "Shop.Rows.Row", "shop.rows.Row", Members(("a?", Native(scalar))), Members(("a", Native(scalar)))));
        }
    }

    [Fact]
    public void A_model_has_one_wire_in_a_direction_SV42()
    {
        // the contract has one codec for a model: a program written where the model has a definition was left aside, and the definition's was used
        var line = ObjectModel("shop.rows.Line", ("n", "std.int32"));
        var defined = Define("shop.rows.line", "Shop.Rows.Line", "shop.rows.Line", Members(("n", Native("int32"))));
        Refused("SV42 /shop.rows.row 'shop.rows.row' reads model 'shop.rows.Line' by another program than its definition 'shop.rows.line'; one model has one wire per direction; refer to 'shop.rows.line', or declare a second model for the other shape",
            [line, Row(("a", "shop.rows.Line"))], defined, RowDefinition(("a", Members(("n", Text("int32"))))));

        var read = Define("shop.rows.line", "Shop.Rows.Line", "shop.rows.Line", Members(("n", Native("int32"))), response: null);
        Refused("SV42 /shop.rows.row ref 'shop.rows.line' has no response program to write with", [line, Row(("a", "shop.rows.Line"))], read, RowDefinition(("a", Ref("shop.rows.line"))));
        Refused("SV42 /shop.rows.row 'shop.rows.row' writes model 'shop.rows.Line' inline, and definition 'shop.rows.line' of that model has no response program", [line, Row(("a", "shop.rows.Line"))], read, RowDefinition(("a", Members(("n", Native("int32"))))));

        var both = Define("shop.rows.both", "Shop.Both", "shop.rows.Line", Members(("n", Native("int32"))));
        Refused("SV42 /shop.rows.both/response/domainTypeId definition 'shop.rows.both' reads 'shop.rows.Line' and writes 'shop.rows.Row': both directions of a definition have one domain type",
            [line, Row(("n", "std.int32"))], both with { Response = both.Response! with { DomainTypeId = "shop.rows.Row", EquivalenceId = "shop.rows.Row.response" } });
    }

    [Fact]
    public void A_request_reads_several_tokens_only_where_the_response_writes_one_SV41()
    {
        // the client sends what the server writes there: the member that the response program does not have was never sent
        Refused("SV41 /shop.rows.row/request/program definition 'shop.rows.row' reads a token union where its response program writes nothing", [Row(("a", "std.int32"), ("b?", "std.int32"))],
            Define("shop.rows.row", "Shop.Rows.Row", "shop.rows.Row", Members(("a", Native("int32")), ("b?", Tokens((JsonToken.Number, Native("int32")), (JsonToken.String, Text("int32"))))), Members(("a", Native("int32")))));
    }

    [Fact]
    public void Names_that_would_meet_in_the_generated_files_are_refused_SV40()
    {
        // the C# of these did not compile, or a module held one of two functions of a name
        Refused("SV40 /models/std.Money model id 'std.Money' is reserved: ids that begin with 'std.' name the builtin scalars", [ObjectModel("std.Money", ("a", "std.int32")), Row(("a", "std.int32"))], RowDefinition(("a", Native("int32"))));
        Refused("model 'shop.rows.Row' declares property 'a' more than once", [Row(("a", "std.int32"), ("a", "std.string"))], RowDefinition(("a", Native("int32"))));
        Refused("definition id 'shop.rows.Line' is the id of a model that is not the definition's domain", [ObjectModel("shop.rows.Line", ("n", "std.int32")), Row(("a", "std.int32"))],
            Define("shop.rows.Line", "Shop.Rows.Row", "shop.rows.Row", Members(("a", Native("int32")))));
        Refused("have the same name in the generated files, 'RowPortableConverter'", [ObjectModel("shop.rows.RowPortableConverter", ("n", "std.int32")), Row(("a", "std.int32"))], RowDefinition(("a", Native("int32"))));
        Refused("model 'shop.rows.PortableDecimal' and a type of the generated declarations have the same name in the generated files, 'PortableDecimal'",
            [ObjectModel("shop.rows.PortableDecimal", ("n", "std.int32")), Row(("a", "std.int32"))], RowDefinition(("a", Native("int32"))));

        var upper = _projects.Write("shop.Common", [ObjectModel("shop.Common.Tag", ("t", "std.string"))], [Define("shop.Common.tag", "Shop.Common.Tag", "shop.Common.Tag", Members(("t", Native("string"))))], file: "upper");
        var refusal = _projects.Refusal(_projects.Write("shop.common", [Money], [MoneyDefinition], [upper]));
        Assert.Contains("generate C# in one namespace, Shop.Common", refusal, StringComparison.Ordinal);
        refusal = _projects.Refusal(_projects.Write("shop", [ObjectModel("shop.Common", ("n", "std.int32"))], [Define("shop.one", "Shop.Common", "shop.Common", Members(("n", Native("int32"))))], [upper]));
        Assert.Contains("model 'shop.Common' and the namespace of project 'shop.Common' have the same name in the generated files, 'Common'", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public void A_model_that_has_no_record_to_stand_for_it_is_refused()
    {
        Refused("SV03 /models/shop.rows.Row model 'shop.rows.Row' uses type 'shop.rows.Missing', which is not a model of the project or its imports", [Row(("a", "shop.rows.Missing"))], RowDefinition(("a", Native("int32"))));
        Refused("SV42 /models/shop.rows.Nest array model 'shop.rows.Nest' is an array of itself: C# has no type for it", [ArrayModel("shop.rows.Nest", "shop.rows.Nest"), Row(("a", "shop.rows.Nest"))], RowDefinition(("a", Items(Items(Native("int32"))))));
        Refused("SV42 /models/shop.rows.Row property 'b' of model 'shop.rows.Row' holds model 'shop.rows.Line', which no program reads or writes; add the member to a program, or take the property out of the model",
            [ObjectModel("shop.rows.Line", ("n", "std.int32")), Row(("a", "std.int32"), ("b?", "shop.rows.Line"))], RowDefinition(("a", Native("int32"))));

        // the record of a variant derives from the one of the union, so that both are generated together
        var common = _projects.Write("shop.common", [Money, ObjectModel("shop.common.Circle", ("kind", "std.string"), ("r", "std.int32"))], [MoneyDefinition]);
        var refusal = _projects.Refusal(_projects.Write("shop.rows", [UnionModel("shop.rows.Shape", ("circle", "shop.common.Circle"))],
            [Define("shop.rows.shape", "Shop.Rows.Shape", "shop.rows.Shape", Tagged("kind", ("circle", Members(("r", Native("int32"))))))], [common]));
        Assert.Contains("SV42 /models/shop.rows.Shape variant 'circle' of union model 'shop.rows.Shape' is a model of another project", refusal, StringComparison.Ordinal);
        Assert.Contains("; declare the union and its variants in one project", refusal, StringComparison.Ordinal);
    }

    private static Model Row(params (string Name, string Type)[] members) => ObjectModel("shop.rows.Row", members);

    /// <summary>The definition of <see cref="Row"/>, read and written with one program.</summary>
    private static PortableDefinition RowDefinition(params (string Name, Program Node)[] members) => Define("shop.rows.row", "Shop.Rows.Row", "shop.rows.Row", Members(members));
}
