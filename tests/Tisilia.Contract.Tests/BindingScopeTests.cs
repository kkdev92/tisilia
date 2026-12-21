using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.TypeScript;
using Tisilia.Generator.Validation;
using Xunit;

namespace Tisilia.Contract.Tests;

public class BindingScopeTests
{
    private static BindingContextEntry Entry(string name, string value) => new() { Name = name, Value = value, Confidential = false };

    private static Binding Converter()
    {
        var loaded = ContractLoader.Load(SampleContracts.UsersApi().BuildText(), new DiagnosticBag())!;
        return loaded.Document.Bindings.Single(b => b.Id == "demo.money.converter");
    }

    [Fact]
    public void Equivalent_bindings_compare_whole_context_entries()
    {
        var builder = SampleContracts.UsersApi();
        var binding = Converter() with { Context = [Entry("x=y", "z"), Entry("id", "1")] };
        builder.AddBinding(binding);
        Assert.Null(builder.FindEquivalentBinding(binding with { Context = [Entry("x", "y=z"), Entry("id", "1")] }));
        Assert.Same(binding, builder.FindEquivalentBinding(binding with { Context = [Entry("id", "1"), Entry("x=y", "z")] }));
    }

    [Fact]
    public void The_scope_claim_keeps_entry_boundaries_and_ignores_order()
    {
        var builder = SampleContracts.UsersApi();
        var binding = Converter() with { Context = [Entry("a", "1"), Entry("b", "2")] };
        builder.AddBinding(binding);
        builder.AddBinding(binding with { Id = "demo.other", Context = [Entry("a", "1&b=2")] });
        var bag = new DiagnosticBag();
        Assert.NotNull(SemanticValidator.Validate(ContractLoader.Load(builder.BuildText(), bag)!, bag));
        Assert.Empty(bag.Items);

        builder.AddBinding(binding with { Id = "demo.other", Context = [Entry("b", "2"), Entry("a", "1")] });
        var duplicate = new DiagnosticBag();
        SemanticValidator.Validate(ContractLoader.Load(builder.BuildText(), duplicate)!, duplicate);
        Assert.Contains(duplicate.Items, d => d.Rule == "SV24");
    }

    [Fact]
    public void A_codec_must_not_receive_two_settings_for_one_name()
    {
        var builder = SampleContracts.UsersApi();
        builder.AddBinding(Converter() with { Context = [Entry("scale", "1"), Entry("scale", "2")] });
        var bag = new DiagnosticBag();
        SemanticValidator.Validate(ContractLoader.Load(builder.BuildText(), bag)!, bag);
        Assert.Contains(bag.Items, d => d.Rule == "SV24" && d.Path.EndsWith("/context/1/name", StringComparison.Ordinal));
    }

    [Fact]
    public void Generated_parameters_read_only_supplied_arguments()
    {
        var builder = SampleContracts.UsersApi();
        var get = ContractLoader.Load(builder.BuildText(), new DiagnosticBag())!.Document.Operations.Single(o => o.Id == "users.get");
        builder.AddOperation(get with
        {
            Route = "/users/{constructor:guid}",
            RoutePlan = null,
            Parameters = [get.Parameters.Single() with { Name = "constructor" }],
        });
        var bag = new DiagnosticBag();
        var index = SemanticValidator.Validate(ContractLoader.Load(builder.BuildText(), bag)!, bag)!;
        var options = new TsGenerationOptions
        {
            ModuleMode = Documents.ModuleMode.NodeNext,
            GeneratorVersion = "test",
            ModuleImportResolver = (_, artifact) => "./" + artifact.Path,
        };
        Assert.Empty(bag.Items);
        var operations = TsGenerator.Generate(index, options, bag, out _)!.Single(f => f.Path == "operations/index.ts").Content;
        Assert.Empty(bag.Items);
        Assert.Contains("Object.hasOwn(args as object, \"constructor\")", operations, StringComparison.Ordinal);
    }

    [Fact]
    public void All_binding_names_are_own_properties_of_the_generated_context()
    {
        var builder = SampleContracts.UsersApi();
        builder.AddBinding(Converter() with { Context = [Entry("__proto__", "JPY")] });
        var bag = new DiagnosticBag();
        var index = SemanticValidator.Validate(ContractLoader.Load(builder.BuildText(), bag)!, bag)!;
        var options = new TsGenerationOptions
        {
            ModuleMode = Documents.ModuleMode.NodeNext,
            GeneratorVersion = "test",
            ModuleImportResolver = (_, artifact) => "./" + artifact.Path,
        };
        var codecs = TsGenerator.Generate(index, options, bag, out _)!.Single(f => f.Path == "codecs/index.ts").Content;
        Assert.Empty(bag.Items);
        Assert.Contains("[\"__proto__\"]: \"JPY\"", codecs, StringComparison.Ordinal);
    }
}
