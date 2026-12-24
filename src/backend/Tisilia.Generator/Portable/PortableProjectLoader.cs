using System.Text.Json;
using Tisilia.Contract;
using Tisilia.Documents;
using Tisilia.Generator.Canonical;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Validation;

namespace Tisilia.Generator.Portable;

/// <summary>One definition with its resolved programs.</summary>
public sealed record LoadedDefinition(PortableDefinition Definition, string File, string ProjectId)
{
    /// <summary>The program the TypeScript request encoder writes: the request program, with what the response program writes wherever the request reads one of several tokens.</summary>
    public Program? CanonicalWriter { get; init; }

    /// <summary>
    /// True for a definition derived by the loader for an object/union model that programs describe inline (a nested object, a
    /// union variant or a nested union): such a model is a codec of the module like any definition, implemented by the enclosing
    /// programs' object/tagged-union op (one program per direction).
    /// </summary>
    public bool Synthesized { get; init; }

    /// <summary>The domain type of the definition: both directions have the same one.</summary>
    internal string DomainTypeId => (Definition.Request ?? Definition.Response)!.DomainTypeId;
}

/// <summary>A project with its transitive imports resolved.</summary>
public sealed class LoadedPortableProject
{
    public required PortableProject Project { get; init; }
    public required string File { get; init; }
    public required string Directory { get; init; }
    public required IReadOnlyList<LoadedDefinition> Definitions { get; init; }
    public required IReadOnlyDictionary<string, LoadedDefinition> DefinitionsById { get; init; }
    public required IReadOnlyDictionary<string, Model> Models { get; init; }
    public required IReadOnlyList<LoadedPortableProject> Imports { get; init; }
    public required string CsharpOutput { get; init; }
    public required string TypescriptOutput { get; init; }

    /// <summary>Union model id → discriminator member name, recorded from the tagged-union programs of the closure.</summary>
    public IReadOnlyDictionary<string, string> Discriminators { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Builtin structural equivalences of the synthesized definitions (declared for the module manifest like the project's own).</summary>
    public IReadOnlyList<Equivalence> SynthesizedEquivalences { get; init; } = [];

    /// <summary>This project and every project its imports lead to, each once.</summary>
    internal IReadOnlyList<LoadedPortableProject> Closure
    {
        get
        {
            if (field is null)
            {
                var closure = new List<LoadedPortableProject> { this };
                for (var i = 0; i < closure.Count; i++)
                {
                    foreach (var import in closure[i].Imports)
                    {
                        if (!closure.Contains(import))
                        {
                            closure.Add(import);
                        }
                    }
                }

                field = closure;
            }

            return field;
        }
    }

    /// <summary>The project that declares a model, whose namespace holds the model's record.</summary>
    internal LoadedPortableProject OwnerOf(string modelId) => Closure.First(p => p.Project.Models.Any(m => m.Id == modelId));
}

/// <summary>
/// Loads a <c>tisilia.portable-project</c> with its definitions and imports and applies SV40–SV42: import digests and
/// project-level cycles, id uniqueness across the import closure, distinct names in the generated files, builtin
/// scalar/representation correspondence, program/model correspondence, token unions only on the read side with all
/// branches reaching the same domain and a unique writer, productive recursion through refs.
/// </summary>
public static class PortableProjectLoader
{
    public static LoadedPortableProject? Load(string projectPath, DiagnosticBag bag) => Load(projectPath, bag, [], new Dictionary<string, LoadedPortableProject>(StringComparer.Ordinal));

    private static LoadedPortableProject? Load(string projectPath, DiagnosticBag bag, List<string> stack, Dictionary<string, LoadedPortableProject> loaded)
    {
        var full = Path.GetFullPath(projectPath);
        if (loaded.TryGetValue(full, out var already))
        {
            return already;
        }

        if (stack.Contains(full, StringComparer.OrdinalIgnoreCase))
        {
            bag.Error(TisiliaCodes.PortableProject, "SV40", "/imports", $"portable project import cycle: {string.Join(" -> ", stack.Append(full))}");
            return null;
        }

        if (!File.Exists(full))
        {
            bag.Error(TisiliaCodes.PortableProject, "SV40", "", $"portable project not found: {full}");
            return null;
        }

        var node = TisiliaSchemas.ParseStrict(File.ReadAllText(full), bag);
        if (node is null || !TisiliaSchemas.Instance.ValidateStructure(DocumentKind.PortableProject, node, bag))
        {
            return null;
        }

        var project = JsonSerializer.Deserialize<PortableProject>(node, TisiliaJson.Options)!;
        if (project.BuiltinSet != TisiliaJson.BuiltinSet)
        {
            bag.Error(TisiliaCodes.PortableProject, "SV40", "/builtinSet", $"portable project '{project.ProjectId}' names builtin set '{project.BuiltinSet}'; only {TisiliaJson.BuiltinSet} exists");
            return null;
        }

        var dir = Path.GetDirectoryName(full)!;
        stack.Add(full);
        var imports = new List<LoadedPortableProject>();
        var index = 0;
        foreach (var import in project.Imports)
        {
            var importPath = Path.GetFullPath(Path.Combine(dir, import.Path.Replace('/', Path.DirectorySeparatorChar)));
            if (!File.Exists(importPath))
            {
                bag.Error(TisiliaCodes.PortableProject, "SV40", $"/imports/{index}", $"import '{import.Path}' not found at {importPath}");
                index++;
                continue;
            }

            // an import is a JSON document: a CRLF checkout of it is the same import (LineEndings)
            var bytes = File.ReadAllBytes(importPath);
            if (!LineEndings.StillWritten(bytes, import.Digest))
            {
                bag.Error(TisiliaCodes.PortableProject, "SV40", $"/imports/{index}/digest", $"import '{import.Path}' has digest {TisiliaHash.Sha256OfBytes(bytes)}, manifest records {import.Digest}" + (LineEndings.ArtifactHint(bytes, import.Digest, importPath) is { } hint ? "; " + hint : ""));
                index++;
                continue;
            }

            var imported = Load(importPath, bag, stack, loaded);
            if (imported is not null)
            {
                imports.Add(imported);
            }

            index++;
        }

        stack.RemoveAt(stack.Count - 1);

        var definitions = new List<LoadedDefinition>();
        index = 0;
        foreach (var relative in project.Definitions)
        {
            var defPath = Path.GetFullPath(Path.Combine(dir, relative.Replace('/', Path.DirectorySeparatorChar)));
            var defBag = new DiagnosticBag { File = defPath };
            if (!File.Exists(defPath))
            {
                bag.Error(TisiliaCodes.PortableProject, "SV40", $"/definitions/{index}", $"definition '{relative}' not found at {defPath}");
                index++;
                continue;
            }

            var defNode = TisiliaSchemas.ParseStrict(File.ReadAllText(defPath), defBag);
            if (defNode is null || !TisiliaSchemas.Instance.ValidateStructure(DocumentKind.PortableDefinition, defNode, defBag))
            {
                bag.AddRange(defBag.Items);
                index++;
                continue;
            }

            PortableDefinition definition;
            try
            {
                definition = JsonSerializer.Deserialize<PortableDefinition>(defNode, TisiliaJson.Options)!;
            }
            catch (JsonException e)
            {
                bag.Error(TisiliaCodes.PortableProject, "SV40", $"/definitions/{index}", $"definition '{relative}': {e.Message}");
                index++;
                continue;
            }

            definitions.Add(new LoadedDefinition(definition, defPath, project.ProjectId));
            index++;
        }

        // id uniqueness across the import closure (SV40)
        var byId = new Dictionary<string, LoadedDefinition>(StringComparer.Ordinal);
        var models = new Dictionary<string, Model>(StringComparer.Ordinal);
        foreach (var imported in imports)
        {
            foreach (var (id, def) in imported.DefinitionsById)
            {
                // imports that lead to one project provide the same definition, not two of one id
                if (!byId.TryAdd(id, def) && !ReferenceEquals(byId[id], def))
                {
                    bag.Error(TisiliaCodes.PortableProject, "SV40", "/imports", $"definition id '{id}' is provided by more than one imported project", [id],
                        fix: def.Synthesized ? $"declare a definition for model '{id}' in the project that declares the model, and refer to it where the programs describe the model inline" : null);
                }
            }

            foreach (var (id, model) in imported.Models)
            {
                if (!models.TryAdd(id, model) && !ReferenceEquals(models[id], model))
                {
                    bag.Error(TisiliaCodes.PortableProject, "SV40", "/imports", $"model id '{id}' is declared by more than one imported project", [id]);
                }
            }
        }

        foreach (var def in definitions)
        {
            if (!byId.TryAdd(def.Definition.Id, def))
            {
                bag.Error(TisiliaCodes.PortableProject, "SV40", "/definitions", $"definition id '{def.Definition.Id}' is declared more than once in the import closure", [def.Definition.Id]);
            }
        }

        foreach (var model in project.Models)
        {
            if (!models.TryAdd(model.Id, model))
            {
                bag.Error(TisiliaCodes.PortableProject, "SV40", "/models", $"model id '{model.Id}' is declared more than once in the import closure", [model.Id]);
            }
        }

        var result = new LoadedPortableProject
        {
            Project = project,
            File = full,
            Directory = dir,
            Definitions = definitions,
            DefinitionsById = byId,
            Models = models,
            Imports = imports,
            CsharpOutput = Path.GetFullPath(Path.Combine(dir, project.Output.Csharp.Replace('/', Path.DirectorySeparatorChar))),
            TypescriptOutput = Path.GetFullPath(Path.Combine(dir, project.Output.Typescript.Replace('/', Path.DirectorySeparatorChar))),
        };
        var discriminators = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var import in imports)
        {
            foreach (var (unionId, discriminator) in import.Discriminators)
            {
                discriminators[unionId] = discriminator;
            }
        }

        CheckModels(result, bag);
        var validated = definitions.Select(d => Validate(d, result, bag, discriminators)).ToList();
        var final = new LoadedPortableProject
        {
            Project = project,
            File = full,
            Directory = dir,
            Definitions = validated,
            DefinitionsById = ById(validated.Concat(imports.SelectMany(i => i.DefinitionsById.Values))),
            Models = models,
            Imports = imports,
            CsharpOutput = result.CsharpOutput,
            TypescriptOutput = result.TypescriptOutput,
            Discriminators = discriminators,
        };
        CheckRecursion(final, bag);
        var complete = Synthesize(final, bag);
        CheckNames(complete, bag);
        if (!bag.HasErrors)
        {
            CheckInline(complete, bag);
        }

        foreach (var (definition, clrType) in complete.Definitions.Select(d => (d, d.Synthesized ? models[d.DomainTypeId].ClrIdentity : d.Definition.ClrType)).Where(d => !PortableModel.IsCsTypeName(d.Item2)))
        {
            var id = definition.Definition.Id;
            bag.Error(TisiliaCodes.PortableProject, "SV40", definition.Synthesized ? $"/models/{id}/clrIdentity" : $"/{id}/clrType",
                $"the CLR type of '{id}', '{clrType}', is not a type name" + (definition.Synthesized ? "" : ": it is written into the generated C# as it is"), [id],
                fix: "name the type as C# source does, for example Demo.Orders.OrderId or System.Collections.Generic.List<int>");
        }

        loaded[full] = complete;
        return complete;
    }

    /// <summary>What the generated records need of the project's own models, whether a program reaches them or not.</summary>
    private static void CheckModels(LoadedPortableProject project, DiagnosticBag bag)
    {
        foreach (var model in project.Project.Models)
        {
            var path = "/models/" + model.Id;
            if (model.Id.StartsWith("std.", StringComparison.Ordinal))
            {
                bag.Error(TisiliaCodes.PortableProject, "SV40", path, $"model id '{model.Id}' is reserved: ids that begin with 'std.' name the builtin scalars", [model.Id]);
            }

            IReadOnlyList<TypeUse> uses = model.Shape switch
            {
                ObjectShape o => o.Properties.Select(p => p.Use).ToList(),
                ArrayShape a => [a.Element],
                UnionShape u => u.Variants.Select(v => v.Use).ToList(),
                _ => [],
            };
            foreach (var unknown in uses.Where(u => !project.Models.ContainsKey(u.TypeId) && !ContractBuilderStdType(u.TypeId)))
            {
                bag.Error(TisiliaCodes.UnresolvedReference, "SV03", path, $"model '{model.Id}' uses type '{unknown.TypeId}', which is not a model of the project or its imports", [model.Id, unknown.TypeId]);
            }

            switch (model.Shape)
            {
                case ObjectShape shape when shape.Properties.GroupBy(p => p.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } twice:
                    bag.Error(TisiliaCodes.PortableProject, "SV40", path, $"model '{model.Id}' declares property '{twice.Key}' more than once", [model.Id]);
                    break;
                case ArrayShape when IsArrayOfItself(model, project):
                    bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", path, $"array model '{model.Id}' is an array of itself: C# has no type for it", [model.Id],
                        fix: "put an object model between the array and its elements");
                    break;
                case UnionShape union:
                    foreach (var variant in union.Variants.Where(v => project.Models.ContainsKey(v.Use.TypeId) && project.Project.Models.All(m => m.Id != v.Use.TypeId)))
                    {
                        bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", path, $"variant '{variant.Tag}' of union model '{model.Id}' is a model of another project: its record is generated there and does not derive from the union's", [model.Id, variant.Use.TypeId],
                            fix: "declare the union and its variants in one project");
                    }

                    break;
            }
        }
    }

    private static bool IsArrayOfItself(Model model, LoadedPortableProject project)
    {
        var passed = new HashSet<string>(StringComparer.Ordinal);
        for (var at = model; at?.Shape is ArrayShape array; at = project.Models.GetValueOrDefault(array.Element.TypeId))
        {
            if (!passed.Add(at.Id))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The names in the generated files that come from ids: two of one name would not compile, or would be declared as one type.</summary>
    private static void CheckNames(LoadedPortableProject project, DiagnosticBag bag)
    {
        foreach (var same in project.Closure.GroupBy(p => PortableModel.Namespace(p.Project.ProjectId), StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            bag.Error(TisiliaCodes.PortableProject, "SV40", "/projectId", $"projects {string.Join(" and ", same.Select(p => $"'{p.Project.ProjectId}'"))} generate C# in one namespace, {same.Key}", same.Select(p => p.Project.ProjectId).ToList(),
                fix: "give the projects ids that differ in more than case and punctuation");
        }

        foreach (var loaded in project.Definitions.Where(d => !d.Synthesized && project.Models.ContainsKey(d.Definition.Id) && d.DomainTypeId != d.Definition.Id))
        {
            bag.Error(TisiliaCodes.PortableProject, "SV40", "/" + loaded.Definition.Id, $"definition id '{loaded.Definition.Id}' is the id of a model that is not the definition's domain", [loaded.Definition.Id],
                fix: "give the definition another id");
        }

        var ns = PortableModel.Namespace(project.Project.ProjectId);
        var csharp = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [PortableModel.RegistrationsName(project.Project.ProjectId)] = "the registrations of the project",
        };
        foreach (var other in project.Closure.Where(p => PortableModel.Namespace(p.Project.ProjectId).StartsWith(ns + ".", StringComparison.Ordinal)))
        {
            csharp.TryAdd(PortableModel.Namespace(other.Project.ProjectId)[(ns.Length + 1)..].Split('.')[0], $"the namespace of project '{other.Project.ProjectId}'");
        }

        foreach (var loaded in project.Definitions)
        {
            Take(csharp, PortableModel.ConverterName(loaded.Definition), $"the converter of definition '{loaded.Definition.Id}'", "/" + loaded.Definition.Id, loaded.Definition.Id, "give the definition another id");
        }

        var typescript = PortableModel.TsDeclaredTypes.ToDictionary(name => name, _ => "a type of the generated declarations", StringComparer.Ordinal);
        foreach (var model in project.Project.Models.Where(m => m.Shape is ObjectShape or UnionShape))
        {
            var name = PortableModel.Pascal(model.TsName);
            if (Take(csharp, name, $"model '{model.Id}'", "/models/" + model.Id, model.Id, "give the model another tsName"))
            {
                Take(typescript, name, $"model '{model.Id}'", "/models/" + model.Id, model.Id, "give the model another tsName");
            }
        }

        bool Take(Dictionary<string, string> taken, string name, string what, string path, string id, string fix)
        {
            if (taken.TryAdd(name, what))
            {
                return true;
            }

            bag.Error(TisiliaCodes.PortableProject, "SV40", path, $"{what} and {taken[name]} have the same name in the generated files, '{name}'", [id], fix: fix);
            return false;
        }
    }

    // ------------------------------------------------------------------ SV41 / SV42

    private static LoadedDefinition Validate(LoadedDefinition loaded, LoadedPortableProject project, DiagnosticBag bag, Dictionary<string, string> discriminators)
    {
        var def = loaded.Definition;
        var path = "/" + def.Id;
        Program? writer = null;
        if (def.Response is { } response)
        {
            CheckProgram(response.Program, response.DomainTypeId, project, bag, path + "/response/program", allowTokenUnion: false, def.Id, discriminators);
            CheckNulls(response.Program, response.DomainTypeId, project, bag, path + "/response/program", def.Id, request: false);
            CheckDirectionRefs(response, project, bag, path + "/response");
        }

        if (def.Request is { } request)
        {
            CheckProgram(request.Program, request.DomainTypeId, project, bag, path + "/request/program", allowTokenUnion: true, def.Id, discriminators);
            CheckNulls(request.Program, request.DomainTypeId, project, bag, path + "/request/program", def.Id, request: true);
            CheckDirectionRefs(request, project, bag, path + "/request");
            if (ContainsTokenUnion(request.Program))
            {
                if (def.Response is null)
                {
                    bag.Error(TisiliaCodes.PortableTokenUnion, "SV41", path + "/request/program", $"definition '{def.Id}' reads a token union but has no response program: the request encoder needs the response side's unique writer", [def.Id]);
                }
                else if (def.Response.DomainTypeId != request.DomainTypeId || def.Response.ProjectionId != request.ProjectionId)
                {
                    bag.Error(TisiliaCodes.PortableTokenUnion, "SV41", path + "/request/program", $"definition '{def.Id}' reads a token union, so its response program must have the same domain type and projection as the request", [def.Id]);
                }
                else if ((writer = Writer(request.Program, def.Response.Program, project)) is null)
                {
                    bag.Error(TisiliaCodes.PortableTokenUnion, "SV41", path + "/request/program", $"definition '{def.Id}' reads a token union where its response program writes nothing: the request encoder needs the response side's unique writer", [def.Id]);
                }
            }
            else
            {
                writer = request.Program;
            }

            if (def.Response is { } other && other.DomainTypeId != request.DomainTypeId && !ContainsTokenUnion(request.Program))
            {
                bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", path + "/response/domainTypeId", $"definition '{def.Id}' reads '{request.DomainTypeId}' and writes '{other.DomainTypeId}': both directions of a definition have one domain type", [def.Id],
                    fix: "give both directions one model; a member that only one direction carries is optional in the model");
            }
        }

        if (def.Request is null && def.Response is null)
        {
            bag.Error(TisiliaCodes.PortableProject, "SV40", path, $"definition '{def.Id}' has neither a request nor a response program", [def.Id]);
        }

        return loaded with { CanonicalWriter = writer };
    }

    /// <summary>
    /// What the request encoder writes: the request program, with the response program's node wherever the request reads one of several tokens. Null when
    /// the response program has no node there.
    /// </summary>
    private static Program? Writer(Program request, Program? response, LoadedPortableProject project)
    {
        if (!ContainsTokenUnion(request))
        {
            return request;
        }

        // null is decided by the request's own nullable op, and a ref of the response stands for the program it names
        for (var passed = new HashSet<string>(StringComparer.Ordinal); response is RefOp or NullableOp;)
        {
            response = response is NullableOp inner ? inner.Value
                : response is RefOp reference && passed.Add(reference.DefinitionId) ? project.DefinitionsById.GetValueOrDefault(reference.DefinitionId)?.Definition.Response?.Program : null;
        }

        switch (request)
        {
            case TokenUnionOp:
                return response;
            case NullableOp nullable:
                return Writer(nullable.Value, response, project) is { } value ? nullable with { Value = value } : null;
            case ArrayOp array:
                return Writer(array.Element, (response as ArrayOp)?.Element, project) is { } element ? array with { Element = element } : null;
            case ObjectOp obj:
            {
                var members = obj.Members.Select(m => (Member: m, Node: Writer(m.Node, (response as ObjectOp)?.Members.FirstOrDefault(r => r.Name == m.Name)?.Node, project))).ToList();
                return members.All(m => m.Node is not null) ? obj with { Members = members.Select(m => m.Member with { Node = m.Node! }).ToList() } : null;
            }

            case TaggedUnionOp tagged:
            {
                var branches = tagged.Branches.Select(b => (Branch: b, Node: Writer(b.Node, (response as TaggedUnionOp)?.Branches.FirstOrDefault(r => r.Tag == b.Tag)?.Node, project))).ToList();
                return branches.All(b => b.Node is not null) ? tagged with { Branches = branches.Select(b => b.Branch with { Node = b.Node! }).ToList() } : null;
            }

            default:
                return request;
        }
    }

    private static void CheckDirectionRefs(PortableDirection direction, LoadedPortableProject project, DiagnosticBag bag, string path)
    {
        if (!project.Models.ContainsKey(direction.DomainTypeId) && !ContractBuilderStdType(direction.DomainTypeId))
        {
            bag.Error(TisiliaCodes.UnresolvedReference, "SV03", path + "/domainTypeId", $"domain type '{direction.DomainTypeId}' is not a model of the project or its imports", [direction.DomainTypeId]);
        }

        if (direction.ProjectionId != Builtins.ProjectionIdentity && !project.Closure.Any(p => p.Project.Projections.Any(x => x.Id == direction.ProjectionId)))
        {
            bag.Error(TisiliaCodes.UnresolvedReference, "SV22", path + "/projectionId", $"projection '{direction.ProjectionId}' is neither the identity builtin nor declared in the project or its imports", [direction.ProjectionId]);
        }

        if (!project.Closure.Any(p => p.Project.Equivalences.Any(e => e.Id == direction.EquivalenceId)))
        {
            bag.Error(TisiliaCodes.UnresolvedReference, "SV21", path + "/equivalenceId", $"equivalence '{direction.EquivalenceId}' is not declared in the project or its imports", [direction.EquivalenceId]);
        }
    }

    private static bool ContractBuilderStdType(string typeId) => typeId.StartsWith("std.", StringComparison.Ordinal) && Builtins.ScalarNames.Contains(typeId["std.".Length..]);

    public static bool ContainsTokenUnion(Program program) => program switch
    {
        TokenUnionOp => true,
        NullableOp n => ContainsTokenUnion(n.Value),
        ArrayOp a => ContainsTokenUnion(a.Element),
        ObjectOp o => o.Members.Any(m => ContainsTokenUnion(m.Node)),
        TaggedUnionOp t => t.Branches.Any(b => ContainsTokenUnion(b.Node)),
        _ => false,
    };

    /// <summary>
    /// The domain type a program produces, checked against the declared model shape at every level. <paramref name="discriminator"/>
    /// is set for the object program of a tagged-union branch: that member is implicit (written by the union) and must not be declared.
    /// It is implicit too where a program describes the model of a variant outside its union, as the variant's own converter reads and writes it.
    /// </summary>
    private static void CheckProgram(Program program, string domainTypeId, LoadedPortableProject project, DiagnosticBag bag, string path, bool allowTokenUnion, string definitionId, Dictionary<string, string> discriminators, string? discriminator = null)
    {
        var scalarOfModel = project.Models.TryGetValue(domainTypeId, out var m) && m.Shape is PrimitiveShape p ? p.PrimitiveId : ContractBuilderStdType(domainTypeId) ? Builtins.Scalar(domainTypeId["std.".Length..]) : null;
        switch (program)
        {
            case ScalarOp scalar:
                if (!Builtins.Is(scalar.ScalarId, BuiltinKind.Scalar))
                {
                    bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", path + "/scalarId", $"'{scalar.ScalarId}' is not a builtin scalar of {TisiliaJson.BuiltinSet}", [definitionId]);
                    return;
                }

                if (scalarOfModel is not null && scalarOfModel != scalar.ScalarId)
                {
                    bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", path, $"scalar op '{scalar.ScalarId}' does not match domain type '{domainTypeId}'", [definitionId]);
                }

                if (scalarOfModel is null)
                {
                    bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", path, $"scalar op at a position whose domain '{domainTypeId}' is not a primitive", [definitionId]);
                }

                var name = scalar.ScalarId["tisilia.".Length..^"@0.1".Length];
                if (scalar.Representation == ScalarRepresentation.Native && !Builtins.IsNumberTokenScalar(name) && name != "boolean" && name != "string" && name != "json-value")
                {
                    // dates, guid, bytes, char are strings on the wire: "native" means their System.Text.Json string form
                }

                if (scalar.Representation == ScalarRepresentation.String && (name is "string" or "boolean" or "json-value" || !Builtins.IsNumberTokenScalar(name)))
                {
                    bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", path + "/representation", $"'string' representation applies to number scalars only; '{name}' is already a string on the wire", [definitionId]);
                }

                return;
            case RefOp reference:
            {
                if (!project.DefinitionsById.TryGetValue(reference.DefinitionId, out var target) && !project.Definitions.Any(d => d.Definition.Id == reference.DefinitionId))
                {
                    bag.Error(TisiliaCodes.UnresolvedReference, "SV40", path + "/definitionId", $"ref to unknown definition '{reference.DefinitionId}'", [definitionId, reference.DefinitionId]);
                    return;
                }

                target ??= project.Definitions.First(d => d.Definition.Id == reference.DefinitionId);
                var targetDomain = (target.Definition.Request ?? target.Definition.Response)?.DomainTypeId;
                if (targetDomain != domainTypeId)
                {
                    bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", path, $"ref '{reference.DefinitionId}' produces domain '{targetDomain}' but this position expects '{domainTypeId}'", [definitionId]);
                }

                return;
            }

            case NullableOp nullable:
                CheckProgram(nullable.Value, domainTypeId, project, bag, path + "/value", allowTokenUnion, definitionId, discriminators);
                return;
            case ArrayOp array:
            {
                if (!project.Models.TryGetValue(domainTypeId, out var model) || model.Shape is not ArrayShape shape)
                {
                    bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", path, $"array op requires an array model at '{domainTypeId}'", [definitionId]);
                    return;
                }

                CheckProgram(array.Element, shape.Element.TypeId, project, bag, path + "/element", allowTokenUnion, definitionId, discriminators);
                return;
            }

            case ObjectOp obj:
            {
                if (!project.Models.TryGetValue(domainTypeId, out var model) || model.Shape is not ObjectShape shape)
                {
                    bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", path, $"object op requires an object model at '{domainTypeId}'", [definitionId]);
                    return;
                }

                discriminator ??= PortableModel.VariantOf(project, domainTypeId) is { } alone ? PortableModel.DiscriminatorOf(project, alone.Union.Id) : null;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var i = 0;
                foreach (var member in obj.Members)
                {
                    var mp = path + "/members/" + i++;
                    if (!seen.Add(member.Name))
                    {
                        bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", mp, $"object member '{member.Name}' is declared twice", [definitionId]);
                        continue;
                    }

                    if (member.Name == discriminator)
                    {
                        bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", mp, $"member '{member.Name}' is the discriminator of the enclosing tagged union; it is written by the union and must not be declared in the branch", [definitionId]);
                        continue;
                    }

                    var prop = shape.Properties.FirstOrDefault(pr => pr.Name == member.Name);
                    if (prop is null)
                    {
                        bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", mp, $"object member '{member.Name}' has no property in model '{domainTypeId}'", [definitionId]);
                        continue;
                    }

                    CheckProgram(member.Node, prop.Use.TypeId, project, bag, mp + "/node", allowTokenUnion, definitionId, discriminators);
                }

                foreach (var prop in shape.Properties)
                {
                    if (!seen.Contains(prop.Name) && prop.Presence == Presence.Required && prop.Name != discriminator)
                    {
                        bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", path, $"required model property '{prop.Name}' has no object member in the program", [definitionId]);
                    }
                }

                return;
            }

            case TokenUnionOp union:
            {
                if (!allowTokenUnion)
                {
                    bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", path, "token unions are not allowed in response programs", [definitionId]);
                    return;
                }

                var tokens = new HashSet<JsonToken>();
                var i = 0;
                foreach (var branch in union.Branches)
                {
                    var bp = path + "/branches/" + i++;
                    if (!tokens.Add(branch.Token))
                    {
                        bag.Error(TisiliaCodes.PortableTokenUnion, "SV41", bp, $"token '{branch.Token}' has more than one read branch; branches must not overlap", [definitionId]);
                    }

                    if (branch.Node is TokenUnionOp)
                    {
                        bag.Error(TisiliaCodes.PortableTokenUnion, "SV41", bp, "nested token unions are not allowed", [definitionId]);
                    }

                    var read = PortableModel.Tokens(project, branch.Node, request: true);
                    if (branch.Node is not (NullableOp or TokenUnionOp) && read.Count > 0 && (read.Count > 1 || read[0] != branch.Token))
                    {
                        bag.Error(TisiliaCodes.PortableTokenUnion, "SV41", bp, $"branch for token '{branch.Token}' reads a {(read.Count > 1 ? "node of several tokens" : $"'{read[0]}' node")}", [definitionId]);
                    }

                    // every branch reaches the same domain (the position's domain type)
                    CheckProgram(branch.Node, domainTypeId, project, bag, bp + "/node", allowTokenUnion: false, definitionId, discriminators);
                }

                return;
            }

            case TaggedUnionOp tagged:
            {
                if (!project.Models.TryGetValue(domainTypeId, out var model) || model.Shape is not UnionShape shape)
                {
                    bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", path, $"tagged-union op requires a union model at '{domainTypeId}'", [definitionId]);
                    return;
                }

                if (discriminators.TryGetValue(domainTypeId, out var recorded) && recorded != tagged.Discriminator)
                {
                    bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", path + "/discriminator", $"union model '{domainTypeId}' is read/written with discriminator '{recorded}' elsewhere; one union has one discriminator member", [definitionId]);
                }
                else
                {
                    discriminators[domainTypeId] = tagged.Discriminator;
                }

                var tags = new HashSet<string>(StringComparer.Ordinal);
                var i = 0;
                foreach (var branch in tagged.Branches)
                {
                    var bp = path + "/branches/" + i++;
                    if (!tags.Add(branch.Tag))
                    {
                        bag.Error(TisiliaCodes.TaggedUnionInvalid, "SV13", bp, $"tag '{branch.Tag}' is used by more than one branch", [definitionId]);
                        continue;
                    }

                    var variant = shape.Variants.FirstOrDefault(v => v.Tag == branch.Tag);
                    if (variant is null)
                    {
                        bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", bp, $"tag '{branch.Tag}' has no variant in union model '{domainTypeId}'", [definitionId]);
                        continue;
                    }

                    if (branch.Node is not ObjectOp)
                    {
                        bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", bp, "tagged-union branches must be object programs", [definitionId]);
                        continue;
                    }

                    // the variant is an object model whose first property is the discriminator (a required string), as the contract
                    // represents polymorphic objects; the branch program reads/writes the other members
                    if (project.Models.GetValueOrDefault(variant.Use.TypeId)?.Shape is not ObjectShape variantShape)
                    {
                        bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", bp, $"variant '{branch.Tag}' of union model '{domainTypeId}' must be an object model", [definitionId]);
                        continue;
                    }

                    var first = variantShape.Properties.Count > 0 ? variantShape.Properties[0] : null;
                    if (first is null || first.Name != tagged.Discriminator || first.Use.TypeId != "std.string" || first.Use.SemanticNullable || first.Presence != Presence.Required)
                    {
                        bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", bp, $"variant model '{variant.Use.TypeId}' must declare the discriminator '{tagged.Discriminator}' as its first property (required std.string)", [definitionId]);
                    }

                    CheckProgram(branch.Node, variant.Use.TypeId, project, bag, bp + "/node", allowTokenUnion, definitionId, discriminators, tagged.Discriminator);
                }

                foreach (var variant in shape.Variants)
                {
                    if (!tags.Contains(variant.Tag))
                    {
                        bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", path, $"variant '{variant.Tag}' of union model '{domainTypeId}' has no branch in the program; every variant must be readable/writable", [definitionId]);
                    }
                }

                return;
            }
        }
    }

    /// <summary>
    /// Null and absence are the same in the program and in the model at every position. A record has one null for both, so a program that reads a null
    /// into a member the model requires would give the application a null its type does not allow, and one that always writes a
    /// member the model can be without would have nothing to write.
    /// </summary>
    private static void CheckNulls(Program program, string domainTypeId, LoadedPortableProject project, DiagnosticBag bag, string path, string definitionId, bool request)
    {
        switch (program)
        {
            case NullableOp nullable:
                bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", path, "a nullable op where no null can be: it belongs around the node of a nullable or optional member, or of a nullable array element", [definitionId],
                    fix: "take the nullable op out; a definition is used as nullable by a nullable op around the ref to it, and a token union by one around the union");
                CheckNulls(nullable.Value, domainTypeId, project, bag, path + "/value", definitionId, request);
                return;
            case ArrayOp array when project.Models.GetValueOrDefault(domainTypeId)?.Shape is ArrayShape shape:
                if (array.Element is NullableOp != shape.Element.SemanticNullable)
                {
                    bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", path + "/element", shape.Element.SemanticNullable
                        ? $"the elements of '{domainTypeId}' are nullable in the model but the program has no nullable op"
                        : $"the elements of '{domainTypeId}' are not nullable in the model but the program has a nullable op", [definitionId]);
                }

                CheckNulls(WithoutNull(array.Element), shape.Element.TypeId, project, bag, path + "/element", definitionId, request);
                return;
            case ObjectOp obj when project.Models.GetValueOrDefault(domainTypeId)?.Shape is ObjectShape shape:
                for (var i = 0; i < obj.Members.Count; i++)
                {
                    var member = obj.Members[i];
                    if (shape.Properties.FirstOrDefault(p => p.Name == member.Name) is not { } prop)
                    {
                        continue;
                    }

                    var mp = path + "/members/" + i;
                    var canBeAbsent = prop.Presence == Presence.Optional;
                    if (prop.Use.SemanticNullable && member.Node is not NullableOp)
                    {
                        bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", mp, $"member '{member.Name}' is nullable in the model but the program has no nullable op", [definitionId]);
                    }
                    else if (member.Node is NullableOp && !prop.Use.SemanticNullable && !canBeAbsent)
                    {
                        bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", mp, $"member '{member.Name}' has a nullable op but is required and not nullable in the model", [definitionId],
                            fix: "make the property nullable or optional in the model, or take the nullable op out");
                    }
                    else if (request && member.Presence == Presence.Optional && !canBeAbsent && !prop.Use.SemanticNullable)
                    {
                        bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", mp, $"member '{member.Name}' can be left out of a request but is required and not nullable in the model", [definitionId],
                            fix: "make the member required in the request program, or the property optional or nullable in the model");
                    }
                    else if (!request && member.Presence == Presence.Required && canBeAbsent && member.Node is not NullableOp)
                    {
                        bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", mp, $"member '{member.Name}' is always written in a response but is optional in the model", [definitionId],
                            fix: "make the member optional in the response program or put a nullable op around its node, or make the property required in the model");
                    }

                    CheckNulls(WithoutNull(member.Node), prop.Use.TypeId, project, bag, mp + "/node", definitionId, request);
                }

                return;
            case TokenUnionOp union:
                for (var i = 0; i < union.Branches.Count; i++)
                {
                    CheckNulls(union.Branches[i].Node, domainTypeId, project, bag, path + "/branches/" + i + "/node", definitionId, request);
                }

                return;
            case TaggedUnionOp tagged when project.Models.GetValueOrDefault(domainTypeId)?.Shape is UnionShape union:
                for (var i = 0; i < tagged.Branches.Count; i++)
                {
                    if (union.Variants.FirstOrDefault(v => v.Tag == tagged.Branches[i].Tag) is { } variant)
                    {
                        CheckNulls(tagged.Branches[i].Node, variant.Use.TypeId, project, bag, path + "/branches/" + i + "/node", definitionId, request);
                    }
                }

                return;
        }
    }

    private static Program WithoutNull(Program program)
    {
        while (program is NullableOp nullable)
        {
            program = nullable.Value;
        }

        return program;
    }

    /// <summary>Definitions by id; a duplicate id was already reported as SV40, the first declaration wins so loading can continue.</summary>
    private static Dictionary<string, LoadedDefinition> ById(IEnumerable<LoadedDefinition> definitions)
    {
        var byId = new Dictionary<string, LoadedDefinition>(StringComparer.Ordinal);
        foreach (var definition in definitions)
        {
            byId.TryAdd(definition.Definition.Id, definition);
        }

        return byId;
    }

    /// <summary>
    /// Every object/union model that programs describe inline becomes a definition of its own (one program per
    /// direction per model), so the contract carries a truthful module-implemented codec for it instead of a structural one.
    /// A model of an imported project that has no definition there becomes one of this project's.
    /// </summary>
    private static LoadedPortableProject Synthesize(LoadedPortableProject project, DiagnosticBag bag)
    {
        var extra = new List<LoadedDefinition>();
        var equivalences = new List<Equivalence>();
        foreach (var model in project.Models.Values.OrderBy(m => m.Id, StringComparer.Ordinal))
        {
            if (model.Shape is not (ObjectShape or UnionShape) || PortableModel.DefinitionOfModel(project, model.Id) is not null)
            {
                continue;
            }

            var (request, requestOwner) = ProgramOf(project, model.Id, request: true, bag);
            var (response, responseOwner) = ProgramOf(project, model.Id, request: false, bag);
            if (request is null && response is null)
            {
                continue; // not reached by any program: no codec is needed or possible
            }

            var owner = requestOwner ?? responseOwner!;
            var structure = model.Shape is UnionShape ? "union" : "object";
            foreach (var (scope, suffix) in new[] { (EquivalenceScope.Request, "request"), (EquivalenceScope.Response, "response") })
            {
                equivalences.Add(new Equivalence
                {
                    Id = model.Id + "." + suffix,
                    Version = owner.Definition.DefinitionVersion,
                    DomainTypeId = model.Id,
                    Scope = scope,
                    Grade = Grade.G2,
                    DomainRuleId = Builtins.DomainRule(structure),
                    DotnetOracle = new BuiltinImpl { Id = Builtins.OracleStructural },
                    TypescriptOracle = new BuiltinImpl { Id = Builtins.OracleStructural },
                    NormalizationId = Builtins.NormalizeIdentity,
                    Preserved = ["structure", "member-values"],
                    NotPreserved = [],
                });
            }

            var definition = new PortableDefinition
            {
                Format = "tisilia.portable-definition",
                Version = TisiliaJson.DraftVersion,
                Id = model.Id,
                DefinitionVersion = owner.Definition.DefinitionVersion,
                ClrType = PortableModel.Namespace(project.OwnerOf(model.Id).Project.ProjectId) + "." + PortableModel.Pascal(model.TsName),
                Request = request is null ? null : new PortableDirection { DomainTypeId = model.Id, Program = request, ProjectionId = Builtins.ProjectionIdentity, EquivalenceId = model.Id + ".request" },
                Response = response is null ? null : new PortableDirection { DomainTypeId = model.Id, Program = response, ProjectionId = Builtins.ProjectionIdentity, EquivalenceId = model.Id + ".response" },
            };
            Program? writer = request;
            if (request is not null && ContainsTokenUnion(request))
            {
                if (response is null)
                {
                    bag.Error(TisiliaCodes.PortableTokenUnion, "SV41", "/models/" + model.Id, $"model '{model.Id}' is read with a token union but never written: the request encoder needs a response program's unique writer", [model.Id]);
                }
                else if ((writer = Writer(request, response, project)) is null)
                {
                    bag.Error(TisiliaCodes.PortableTokenUnion, "SV41", "/models/" + model.Id, $"model '{model.Id}' is read with a token union where its response program writes nothing: the request encoder needs the response side's unique writer", [model.Id]);
                }
            }

            extra.Add(new LoadedDefinition(definition, owner.File, project.Project.ProjectId) { CanonicalWriter = writer, Synthesized = true });
        }

        if (extra.Count == 0)
        {
            return project;
        }

        var definitions = project.Definitions.Concat(extra).ToList();
        return new LoadedPortableProject
        {
            Project = project.Project,
            File = project.File,
            Directory = project.Directory,
            Definitions = definitions,
            DefinitionsById = ById(definitions.Concat(project.Imports.SelectMany(i => i.DefinitionsById.Values))),
            Models = project.Models,
            Imports = project.Imports,
            CsharpOutput = project.CsharpOutput,
            TypescriptOutput = project.TypescriptOutput,
            Discriminators = project.Discriminators,
            SynthesizedEquivalences = equivalences,
        };
    }

    /// <summary>The single object/tagged-union program that produces a model in a direction, with the definition it was found in; differing programs are rejected.</summary>
    private static (Program? Program, LoadedDefinition? Owner) ProgramOf(LoadedPortableProject project, string modelId, bool request, DiagnosticBag bag)
    {
        var found = new List<(Program Program, LoadedDefinition Owner)>();
        foreach (var def in project.Definitions.OrderBy(d => d.Definition.Id, StringComparer.Ordinal))
        {
            var direction = request ? def.Definition.Request : def.Definition.Response;
            if (direction is not null)
            {
                CollectPrograms(direction.Program, direction.DomainTypeId, modelId, def, project, found);
            }
        }

        if (found.Count == 0)
        {
            return (null, null);
        }

        foreach (var (program, owner) in found.Skip(1))
        {
            if (!SameWire(found[0].Program, program, request, project, []))
            {
                bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", "/" + owner.Definition.Id, $"model '{modelId}' is {(request ? "read" : "written")} by different programs in '{found[0].Owner.Definition.Id}' and '{owner.Definition.Id}'; one model has one wire per direction (declare a second model for the other shape)", [modelId]);
                break;
            }
        }

        return (found[0].Program, found[0].Owner);
    }

    /// <summary>Whether two programs read or write the same JSON: a ref stands for the program it names, and a cycle of refs is the same until something in it differs.</summary>
    private static bool SameWire(Program a, Program b, bool request, LoadedPortableProject project, List<(Program A, Program B)> assumed)
    {
        if (a is RefOp x && b is RefOp y && x.DefinitionId == y.DefinitionId || assumed.Any(p => ReferenceEquals(p.A, a) && ReferenceEquals(p.B, b)))
        {
            return true;
        }

        if (a is RefOp || b is RefOp)
        {
            assumed.Add((a, b));
            return Named(a) is { } named && Named(b) is { } other && SameWire(named, other, request, project, assumed);
        }

        return (a, b) switch
        {
            (ScalarOp p, ScalarOp q) => p == q,
            (NullableOp p, NullableOp q) => SameWire(p.Value, q.Value, request, project, assumed),
            (ArrayOp p, ArrayOp q) => SameWire(p.Element, q.Element, request, project, assumed),
            (ObjectOp p, ObjectOp q) => p.UnknownMembers == q.UnknownMembers && p.Members.Count == q.Members.Count
                && p.Members.Zip(q.Members).All(m => m.First.Name == m.Second.Name && m.First.Presence == m.Second.Presence && SameWire(m.First.Node, m.Second.Node, request, project, assumed)),
            (TokenUnionOp p, TokenUnionOp q) => p.Branches.Count == q.Branches.Count
                && p.Branches.Zip(q.Branches).All(m => m.First.Token == m.Second.Token && SameWire(m.First.Node, m.Second.Node, request, project, assumed)),
            (TaggedUnionOp p, TaggedUnionOp q) => p.Discriminator == q.Discriminator && p.Branches.Count == q.Branches.Count
                && p.Branches.Zip(q.Branches).All(m => m.First.Tag == m.Second.Tag && SameWire(m.First.Node, m.Second.Node, request, project, assumed)),
            _ => false,
        };

        Program? Named(Program program) => program is RefOp reference ? PortableModel.ProgramOf(project.DefinitionsById.GetValueOrDefault(reference.DefinitionId), request) : program;
    }

    /// <summary>
    /// Where a program describes a model that has a definition, that definition's converter reads and writes it: the program has to say the same. And every
    /// object or union model in the shape of a definition's domain has a definition, which is the codec the contract names there.
    /// </summary>
    private static void CheckInline(LoadedPortableProject project, DiagnosticBag bag)
    {
        foreach (var loaded in project.Definitions)
        {
            foreach (var request in new[] { true, false })
            {
                if (PortableModel.ProgramOf(loaded, request) is { } program)
                {
                    PortableModel.WalkNested(project, program, loaded.DomainTypeId, (node, modelId) =>
                    {
                        if (node is RefOp reference)
                        {
                            if (PortableModel.ProgramOf(PortableModel.Ref(project, reference.DefinitionId), request) is null)
                            {
                                bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", "/" + loaded.Definition.Id, $"ref '{reference.DefinitionId}' has no {(request ? "request program to read" : "response program to write")} with", [loaded.Definition.Id, reference.DefinitionId]);
                            }

                            return;
                        }

                        var definition = PortableModel.DefinitionOfModel(project, modelId, loaded)!;
                        if (PortableModel.ProgramOf(definition, request) is not { } own)
                        {
                            bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", "/" + loaded.Definition.Id, $"'{loaded.Definition.Id}' {(request ? "reads" : "writes")} model '{modelId}' inline, and definition '{definition.Definition.Id}' of that model has no {(request ? "request" : "response")} program", [loaded.Definition.Id, definition.Definition.Id]);
                        }
                        else if (!SameWire(own, node, request, project, []))
                        {
                            bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", "/" + loaded.Definition.Id, $"'{loaded.Definition.Id}' {(request ? "reads" : "writes")} model '{modelId}' by another program than its definition '{definition.Definition.Id}'; one model has one wire per direction", [loaded.Definition.Id, definition.Definition.Id],
                                fix: $"refer to '{definition.Definition.Id}', or declare a second model for the other shape");
                        }
                    });
                }
            }

            foreach (var (modelId, where) in PortableModel.ModelsInShape(project, loaded.DomainTypeId).Where(m => PortableModel.DefinitionOfModel(project, m.ModelId) is null))
            {
                bag.Error(TisiliaCodes.PortableResponseUnion, "SV42", "/models/" + loaded.DomainTypeId, $"{where} of model '{loaded.DomainTypeId}' holds model '{modelId}', which no program reads or writes", [loaded.DomainTypeId, modelId],
                    fix: "add the member to a program, or take the property out of the model");
            }
        }
    }

    private static void CollectPrograms(Program node, string domainTypeId, string modelId, LoadedDefinition owner, LoadedPortableProject project, List<(Program Program, LoadedDefinition Owner)> found)
    {
        switch (node)
        {
            case ObjectOp obj:
            {
                if (domainTypeId == modelId)
                {
                    found.Add((node, owner));
                }

                if (project.Models.GetValueOrDefault(domainTypeId)?.Shape is ObjectShape shape)
                {
                    foreach (var member in obj.Members)
                    {
                        if (shape.Properties.FirstOrDefault(p => p.Name == member.Name) is { } prop)
                        {
                            CollectPrograms(member.Node, prop.Use.TypeId, modelId, owner, project, found);
                        }
                    }
                }

                return;
            }

            case TaggedUnionOp tagged:
            {
                if (domainTypeId == modelId)
                {
                    found.Add((node, owner));
                }

                if (project.Models.GetValueOrDefault(domainTypeId)?.Shape is UnionShape union)
                {
                    foreach (var branch in tagged.Branches)
                    {
                        if (union.Variants.FirstOrDefault(v => v.Tag == branch.Tag) is { } variant)
                        {
                            CollectPrograms(branch.Node, variant.Use.TypeId, modelId, owner, project, found);
                        }
                    }
                }

                return;
            }

            case NullableOp nullable:
                CollectPrograms(nullable.Value, domainTypeId, modelId, owner, project, found);
                return;
            case ArrayOp array:
                if (project.Models.GetValueOrDefault(domainTypeId)?.Shape is ArrayShape arrayShape)
                {
                    CollectPrograms(array.Element, arrayShape.Element.TypeId, modelId, owner, project, found);
                }

                return;
            case TokenUnionOp union:
                foreach (var branch in union.Branches)
                {
                    CollectPrograms(branch.Node, domainTypeId, modelId, owner, project, found);
                }

                return;
            default:
                return;
        }
    }

    /// <summary>Recursion through refs must be productive, i.e. every cycle passes a nullable, an array element or an optional member.</summary>
    private static void CheckRecursion(LoadedPortableProject project, DiagnosticBag bag)
    {
        foreach (var def in project.Definitions)
        {
            foreach (var (direction, name) in new[] { (def.Definition.Request, "request"), (def.Definition.Response, "response") })
            {
                if (direction is not null && ReachesUnguarded(direction.Program, def.Definition.Id, name, project, new HashSet<string>(StringComparer.Ordinal)))
                {
                    bag.Error(TisiliaCodes.PortableProject, "SV40", "/" + def.Definition.Id + "/" + name + "/program", $"definition '{def.Definition.Id}' recurses through refs without a nullable, array or optional member on the cycle (non-productive recursion)", [def.Definition.Id]);
                }
            }
        }
    }

    private static bool ReachesUnguarded(Program program, string targetId, string direction, LoadedPortableProject project, HashSet<string> visited)
    {
        switch (program)
        {
            case RefOp reference:
            {
                if (reference.DefinitionId == targetId)
                {
                    return true;
                }

                if (!visited.Add(reference.DefinitionId) || !project.DefinitionsById.TryGetValue(reference.DefinitionId, out var target))
                {
                    return false;
                }

                var next = direction == "request" ? target.Definition.Request?.Program : target.Definition.Response?.Program;
                return next is not null && ReachesUnguarded(next, targetId, direction, project, visited);
            }

            case ObjectOp obj:
                return obj.Members.Where(m => m.Presence == Presence.Required).Any(m => ReachesUnguarded(m.Node, targetId, direction, project, visited));
            case TokenUnionOp union:
                return union.Branches.Any(b => ReachesUnguarded(b.Node, targetId, direction, project, visited));
            case TaggedUnionOp tagged:
                return tagged.Branches.Any(b => ReachesUnguarded(b.Node, targetId, direction, project, visited));
            default:
                return false; // scalars terminate; nullable and array positions guard the recursion
        }
    }
}
