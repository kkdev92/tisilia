using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Export;
using Tisilia.Generator.Closure;
using Tisilia.Generator.Conformance;
using Tisilia.Generator.Validation;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// Work that is done once for each operation or member must not grow with the contract, or a contract with hundreds of operations takes minutes. The tests count
/// the work and not the time, which depends on what else the computer does.
/// </summary>
public sealed class LargeContractTests
{
    private static readonly SuiteOptions Options = new() { Seed = 5, CasesPerCodec = 4 };

    [Fact]
    public async Task A_suite_reads_the_scopes_of_a_profile_once()
    {
        var index = await ExportAsync();
        var scopes = index.Document.Profiles.Select(p => new CountedScopes(p.Scopes)).ToList();
        Assert.Contains(scopes, s => s.Count > 0);

        var counted = new ContractIndex(index.Document with { Profiles = [.. index.Document.Profiles.Zip(scopes, (profile, read) => profile with { Scopes = read })] });
        var closure = ContractClosure.Compute(counted, counted.Operations.Keys);
        scopes.ForEach(s => s.Read = 0);
        var suite = SuiteBuilder.Build(counted, closure, Options);

        Assert.All(scopes, s => Assert.InRange(s.Read, 0, s.Count));
        Assert.Equal(SuiteBuilder.Build(index, ContractClosure.Compute(index, index.Operations.Keys), Options).Digest(), suite.Digest());
    }

    [Theory]
    [InlineData("parameter")]
    [InlineData("request")]
    [InlineData("response")]
    public async Task Coverage_computes_no_closure_for_an_operation_that_names_a_codec(string operationId)
    {
        var index = await ExportAsync();
        var one = new ContractIndex(index.Document with { Operations = [index.Operations[operationId]] });

        Assert.Equal([EvidenceValidator.ReasonNoEvidence], Assert.Single(EvidenceValidator.Coverage(one, [])).ReasonCodes);
        Assert.InRange(Allocated(() => EvidenceValidator.Coverage(one, [])), 1, Allocated(() => ContractClosure.Compute(one, [operationId])));
    }

    [Fact]
    public async Task Coverage_tells_an_operation_without_a_codec()
    {
        var entry = Assert.Single(EvidenceValidator.Coverage(await ExportAsync(), []), c => c.OperationId == "neither");
        Assert.Contains("codec-not-applicable", entry.ReasonCodes);
    }

    /// <summary>The memory that the action takes on this thread, without what it makes only the first time.</summary>
    private static long Allocated(Action action)
    {
        action();
        var before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static async Task<ContractIndex> ExportAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddTisilia(o => o.ApiId = "large");
        await using var app = builder.Build();
        app.MapDelete("/items/{id}", (int id) => TypedResults.NoContent()).WithTisiliaOperation("parameter");
        app.MapPost("/items", (Item item) => TypedResults.NoContent()).WithTisiliaOperation("request");
        app.MapGet("/items", () => TypedResults.Ok(new Item("a", null, new Size(1, 2)))).WithTisiliaOperation("response");
        app.MapPost("/restart", () => TypedResults.NoContent()).WithTisiliaOperation("neither");
        await app.StartAsync(TestContext.Current.CancellationToken);
        var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        return export.Index!;
    }

    public sealed record Item(string Name, string? Note, Size Size);

    public sealed record Size(int Width, int Height);

    /// <summary>The scopes of a profile, and how many of them were read.</summary>
    private sealed class CountedScopes(IReadOnlyList<Scope> scopes) : IReadOnlyList<Scope>
    {
        public int Read { get; set; }

        public int Count => scopes.Count;

        public Scope this[int index]
        {
            get
            {
                Read++;
                return scopes[index];
            }
        }

        public IEnumerator<Scope> GetEnumerator()
        {
            foreach (var scope in scopes)
            {
                Read++;
                yield return scope;
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
