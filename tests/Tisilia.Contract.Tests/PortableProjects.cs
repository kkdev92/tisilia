using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Bindings;
using Tisilia.AspNetCore.Export;
using Tisilia.Documents;
using Tisilia.Generator.Canonical;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Portable;
using Tisilia.Generator.Validation;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// Portable projects that a test describes in a few words, and what becomes of them: the generated C# compiled by itself, and an
/// application that registers the codecs and serves their types. In a description, a member name that ends with <c>?</c> is an optional
/// member and a type that ends with <c>?</c> is a nullable one.
/// </summary>
internal sealed class PortableProjects : IDisposable
{
    private static readonly Lazy<IReadOnlyList<MetadataReference>> References = new(() =>
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))]);

    public string Folder { get; } = Directory.CreateTempSubdirectory("tisilia-portable-projects-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(Folder, recursive: true); }
        catch (IOException) { }
    }

    // ------------------------------------------------------------------ models

    public static Model ObjectModel(string id, params (string Name, string Type)[] members) => Declare(id, new ObjectShape
    {
        Properties = [.. members.Select(m => new DomainProperty { Name = m.Name.TrimEnd('?'), Use = Use(m.Type), Presence = Optional(m.Name) })],
        Extension = new NoExtension(),
    });

    public static Model ArrayModel(string id, string element) => Declare(id, new ArrayShape { Element = Use(element) });

    public static Model ScalarModel(string id, string scalar) => Declare(id, new PrimitiveShape { PrimitiveId = Builtins.Scalar(scalar) });

    /// <summary>A union whose variant models are given by their tags.</summary>
    public static Model UnionModel(string id, params (string Tag, string Type)[] variants) => Declare(id, new UnionShape
    {
        Variants = [.. variants.Select(v => new UnionVariant { Tag = v.Tag, Use = Use(v.Type) })],
    });

    private static Model Declare(string id, DomainShape shape) => new() { Id = id, TsName = id.Split('.')[^1], ClrIdentity = Clr(id), Shape = shape };

    /// <summary>The C# name of the record of a model: <c>shop.orders.Order</c> is <c>Shop.Orders.Order</c>.</summary>
    public static string Clr(string modelId) => PortableModel.Namespace(modelId);

    private static TypeUse Use(string type)
    {
        var id = type.TrimEnd('?');
        return new TypeUse { TypeId = id, CodecId = id + (type.EndsWith('?') ? ".codec.nullable" : ".codec"), SemanticNullable = type.EndsWith('?') };
    }

    private static Presence Optional(string name) => name.EndsWith('?') ? Presence.Optional : Presence.Required;

    // ------------------------------------------------------------------ programs

    public static Program Native(string scalar) => new ScalarOp { ScalarId = Builtins.Scalar(scalar), Representation = ScalarRepresentation.Native };

    /// <summary>A number written as a string.</summary>
    public static Program Text(string scalar) => new ScalarOp { ScalarId = Builtins.Scalar(scalar), Representation = ScalarRepresentation.String };

    public static Program Ref(string definitionId) => new RefOp { DefinitionId = definitionId };

    public static Program OrNull(Program value) => new NullableOp { Value = value };

    public static Program Items(Program element) => new ArrayOp { Element = element };

    public static Program Members(params (string Name, Program Node)[] members) => new ObjectOp
    {
        Members = [.. members.Select(m => new ObjectMember { Name = m.Name.TrimEnd('?'), Presence = Optional(m.Name), Node = m.Node })],
        UnknownMembers = UnknownMembers.Reject,
    };

    public static Program Tokens(params (JsonToken Token, Program Node)[] branches) => new TokenUnionOp { Branches = [.. branches.Select(b => new TokenBranchOp { Token = b.Token, Node = b.Node })] };

    public static Program Tagged(string discriminator, params (string Tag, Program Node)[] branches) => new TaggedUnionOp
    {
        Discriminator = discriminator,
        Branches = [.. branches.Select(b => new TaggedBranchOp { Tag = b.Tag, Node = b.Node })],
    };

    // ------------------------------------------------------------------ definitions and projects

    /// <summary>A definition that is read and written with one program.</summary>
    public static PortableDefinition Define(string id, string clrType, string domain, Program program, string projection = Builtins.ProjectionIdentity)
        => Define(id, clrType, domain, program, program, projection);

    public static PortableDefinition Define(string id, string clrType, string domain, Program? request, Program? response, string projection = Builtins.ProjectionIdentity)
    {
        return new PortableDefinition
        {
            Format = TisiliaJson.Formats.PortableDefinition,
            Version = TisiliaJson.DraftVersion,
            Id = id,
            DefinitionVersion = "1.0.0",
            ClrType = clrType,
            Request = Direction(request, "request"),
            Response = Direction(response, "response"),
        };

        PortableDirection? Direction(Program? program, string name) => program is null ? null
            : new PortableDirection { DomainTypeId = domain, Program = program, ProjectionId = projection, EquivalenceId = domain + "." + name };
    }

    /// <summary>A projection between a CLR type and a domain, implemented by a static class with <c>ToClr</c> and <c>ToDomain</c>.</summary>
    public static Projection Project(string id, string domain, string projectId, string className) => new()
    {
        Id = id,
        Version = "1.0.0",
        SourceTypeId = domain,
        TargetTypeId = domain,
        DotnetImplementation = new ModuleImpl { ModuleId = projectId, ExportName = className },
        TypescriptImplementation = new BuiltinImpl { Id = Builtins.ProjectionIdentity },
        Preserved = ["value"],
        NotPreserved = [],
    };

    /// <summary>Writes a project and the equivalences its definitions name; the imports are paths that this method returned.</summary>
    public string Write(string projectId, IReadOnlyList<Model> models, IReadOnlyList<PortableDefinition> definitions, IReadOnlyList<string>? imports = null, IReadOnlyList<Projection>? projections = null, string? file = null)
    {
        file ??= projectId;
        var definitionFiles = new List<string>();
        foreach (var definition in definitions)
        {
            var name = $"definitions/{file}/{definitionFiles.Count}.definition.json";
            Save(name, definition);
            definitionFiles.Add(name);
        }

        return Save(file + ".json", new PortableProject
        {
            Format = TisiliaJson.Formats.PortableProject,
            Version = TisiliaJson.DraftVersion,
            ProjectId = projectId,
            BuiltinSet = TisiliaJson.BuiltinSet,
            Definitions = definitionFiles,
            Imports = [.. (imports ?? []).Select(path => new PortableImport { Path = Path.GetRelativePath(Folder, path).Replace('\\', '/'), Digest = TisiliaHash.Sha256OfBytes(File.ReadAllBytes(path)) })],
            Models = models,
            Projections = projections ?? [],
            Equivalences = [.. definitions.SelectMany(d => new[] { (d.Request, EquivalenceScope.Request), (d.Response, EquivalenceScope.Response) })
                .Where(d => d.Item1 is not null).DistinctBy(d => d.Item1!.EquivalenceId).Select(d => Equivalence(d.Item1!, d.Item2, models))],
            Bindings = [],
            Modules = [],
            Output = new PortableOutput { Csharp = "generated/" + file, Typescript = "modules/" + file },
        });
    }

    private static Equivalence Equivalence(PortableDirection direction, EquivalenceScope scope, IReadOnlyList<Model> models) => new()
    {
        Id = direction.EquivalenceId,
        Version = "1.0.0",
        DomainTypeId = direction.DomainTypeId,
        Scope = scope,
        Grade = Grade.G2,
        DomainRuleId = Builtins.DomainRule(models.FirstOrDefault(m => m.Id == direction.DomainTypeId)?.Shape switch { ObjectShape => "object", ArrayShape => "array", UnionShape => "union", _ => "scalar" }),
        DotnetOracle = new BuiltinImpl { Id = Builtins.OracleStructural },
        TypescriptOracle = new BuiltinImpl { Id = Builtins.OracleStructural },
        NormalizationId = Builtins.NormalizeIdentity,
        Preserved = ["value"],
        NotPreserved = [],
    };

    private string Save<T>(string relative, T document)
    {
        var path = Path.Combine(Folder, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(document, TisiliaJson.IndentedOptions));
        return path;
    }

    // ------------------------------------------------------------------ generation, compilation, export

    /// <summary>Generates a project into its output folders, as <c>tisilia codec generate</c> does.</summary>
    public PortablePlan Generate(string project)
    {
        var bag = new DiagnosticBag();
        var plan = PortableCodegen.Plan(project, Folder, bag);
        Assert.True(plan is not null && bag.Items.Count == 0 && PortableCodegen.Write(plan, force: false, bag), string.Join("\n", bag.Items));
        return plan!;
    }

    /// <summary>Why a project is not generated.</summary>
    public string Refusal(string project)
    {
        var bag = new DiagnosticBag();
        Assert.Null(PortableCodegen.Plan(project, Folder, bag));
        return string.Join("\n", bag.Items.Select(d => d.Rule + " " + d.Path + " " + d.Message + (d.Fix is { } fix ? "; " + fix : "")));
    }

    /// <summary>
    /// Compiles the generated C# with a source of the test and nothing else: no using directive of a build's implicit ones, and a warning
    /// is a failure.
    /// </summary>
    public static CSharpCompilation Compile(string name, IEnumerable<PortablePlan> plans, string source = "")
    {
        var trees = plans.SelectMany(p => p.CsharpFiles.Select(f => (Path: p.Project.Project.ProjectId + "/" + f.Path, f.Content))).Append((Path: "Application.cs", Content: "#nullable enable\n" + source))
            .Select(f => CSharpSyntaxTree.ParseText(f.Content, new CSharpParseOptions(LanguageVersion.Latest), f.Path));
        var compilation = CSharpCompilation.Create(name, trees, References.Value, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var problems = compilation.GetDiagnostics().Where(d => d.Severity >= Microsoft.CodeAnalysis.DiagnosticSeverity.Warning).Select(d => d.ToString()).ToList();
        Assert.True(problems.Count == 0, $"{problems.Count} problems:\n" + string.Join("\n", problems.Take(12)));
        return compilation;
    }

    /// <summary>
    /// The contract of an application that registers the generated codecs of <paramref name="projects"/> and answers each of
    /// <paramref name="types"/> with the body it was sent. <paramref name="declarations"/> are the application's own types, and
    /// <paramref name="converters"/> the generated converters that its options name, for types that the generated records do not annotate.
    /// </summary>
    public async Task<(ExportResult Export, TisiliaOptions Options)> ExportAsync(IReadOnlyList<string> projects, IReadOnlyList<string> types, IReadOnlyList<string>? converters = null, string declarations = "", [CallerMemberName] string name = "")
    {
        var plans = projects.Select(Generate).ToList();
        var source = $$"""
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Http;
            using Microsoft.AspNetCore.Mvc;
            using Microsoft.Extensions.DependencyInjection;
            using Tisilia.AspNetCore;

            {{declarations}}

            public static class Application
            {
                public static void Configure(IServiceCollection services) => services.ConfigureHttpJsonOptions(options =>
                {
                    {{string.Join("\n", (converters ?? []).Select(converter => $"options.SerializerOptions.Converters.Add(new {converter}());"))}}
                });

                public static void Map(WebApplication app)
                {
                    {{string.Join("\n", types.Select((type, i) => $"app.MapPost(\"/types/{i}\", {Handler(type)}).WithTisiliaOperation(\"type{i}\");"))}}
                }
            }
            """;
        // beside the tests' own assembly, under the name of the test: a loaded file cannot be deleted on Windows, and the next run writes it again. The name is
        // shortened, since not every path may be longer than 260 characters there
        name = name[..Math.Min(name.Length, 24)] + "-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name)))[..8];
        var file = Path.Combine(AppContext.BaseDirectory, "portable-applications", name + ".dll");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var emitted = Compile(name, plans, source).Emit(file);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        var assembly = new AssemblyLoadContext(name).LoadFromAssemblyPath(file);

        var application = assembly.GetType("Application", throwOnError: true)!;
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        application.GetMethod("Configure")!.CreateDelegate<Action<IServiceCollection>>()(builder.Services);
        builder.Services.AddTisilia(options =>
        {
            options.ApiId = "portable-application";
            foreach (var registration in plans.SelectMany(plan => Registrations(assembly, plan)))
            {
                options.Codecs.AddPaired(registration);
            }
        });
        await using var app = builder.Build();
        application.GetMethod("Map")!.CreateDelegate<Action<WebApplication>>()(app);
        await app.StartAsync();
        return (app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh(), app.Services.GetRequiredService<IOptions<TisiliaOptions>>().Value);
    }

    /// <summary>The handler of a type: <c>in:</c> before its name only reads it and <c>out:</c> only writes it.</summary>
    private static string Handler(string type) => type.Split(':', 2) switch
    {
        ["in", var read] => $"([FromBody] {read} value) => TypedResults.NoContent()",
        ["out", var written] => $"Microsoft.AspNetCore.Http.HttpResults.Ok<{written}> () => throw new System.NotSupportedException()",
        _ => $"([FromBody] {type} value) => TypedResults.Ok(value)",
    };

    private IReadOnlyList<PairedCodecRegistration> Registrations(Assembly assembly, PortablePlan plan)
    {
        var id = plan.Project.Project.ProjectId;
        var type = assembly.GetType(PortableModel.Namespace(id) + "." + PortableModel.Pascal(id) + "Registrations", throwOnError: true)!;
        return (IReadOnlyList<PairedCodecRegistration>)type.GetMethod("All")!.Invoke(null, [Folder])!;
    }
}
