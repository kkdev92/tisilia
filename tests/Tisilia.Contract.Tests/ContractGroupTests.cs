using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Export;
using Xunit;

namespace Tisilia.Contract.Tests;

public sealed class ContractGroupTests
{
    [Fact]
    public async Task A_group_matches_an_independent_export_and_only_its_operations_carry_that_hash()
    {
        await using var host = await StartAsync();
        await using var single = await StartAsync(onlyPublic: true);
        await using var changed = await StartAsync(extra: true);
        var exporter = host.Services.GetRequiredService<TisiliaContractExporter>();
        var all = exporter.Export();
        var items = exporter.ExportGroup("public");
        var staff = exporter.ExportGroup("staff");
        Assert.Equal(2, all.OperationCount);
        Assert.Equal(["items.get"], items.Index!.Operations.Keys);
        Assert.Equal(["users.get"], staff.Index!.Operations.Keys);
        Assert.Equal(single.Services.GetRequiredService<TisiliaContractExporter>().Export().Text, items.Text);
        var updated = changed.Services.GetRequiredService<TisiliaContractExporter>();
        Assert.Equal(items.Text, updated.ExportGroup("public").Text);
        Assert.NotEqual(Hash(staff), Hash(updated.ExportGroup("staff")));
        Assert.Same(items, exporter.ExportGroup("public"));
        exporter.ExportFresh();
        Assert.NotSame(items, exporter.ExportGroup("public"));

        using var client = new HttpClient { BaseAddress = new Uri(host.Urls.Single()) };
        foreach (var (path, expected) in new[] { ("/items", items), ("/users", staff) })
        {
            using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
            Assert.Equal(Hash(expected), response.Headers.GetValues("x-group").Single());
            Assert.Equal(Hash(all), response.Headers.GetValues("x-tisilia-contract").Single());
        }
        using var health = await client.GetAsync("/health", TestContext.Current.CancellationToken);
        Assert.False(health.Headers.Contains("x-group"));
    }

    [Fact]
    public async Task A_selected_export_uses_the_same_group_and_an_unknown_name_never_falls_back_to_all_operations()
    {
        await using var app = await StartAsync(selected: "staff");
        var exporter = app.Services.GetRequiredService<TisiliaContractExporter>();
        Assert.Equal(Hash(exporter.ExportGroup("staff")), Hash(exporter.Export()));
        Assert.Single(exporter.ExportFresh().Index!.Operations);
        var unknown = exporter.ExportGroup("unknown");
        Assert.True(unknown.Diagnostics.HasErrors);
        Assert.Null(unknown.Text);
    }

    [Theory]
    [InlineData("unassigned")]
    [InlineData("duplicate")]
    [InlineData("hidden-duplicate")]
    [InlineData("empty")]
    public async Task Invalid_membership_yields_a_diagnostic_and_no_group_hash(string problem)
    {
        await using var app = await StartAsync(problem: problem);
        var exporter = app.Services.GetRequiredService<TisiliaContractExporter>();
        var export = exporter.ExportGroup("public");
        Assert.True(export.Diagnostics.HasErrors);
        Assert.Null(export.Text);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var response = await client.GetAsync("/items", TestContext.Current.CancellationToken);
        Assert.False(response.Headers.Contains("x-group"));
    }

    [Fact]
    public async Task A_documentation_override_is_only_copied_to_the_group_that_defines_its_target()
    {
        await using var app = await StartAsync(problem: "documentation");
        var exporter = app.Services.GetRequiredService<TisiliaContractExporter>();
        var items = exporter.ExportGroup("public");
        var staff = exporter.ExportGroup("staff");
        Assert.False(items.Diagnostics.HasErrors, string.Join("\n", items.Diagnostics.Items));
        Assert.DoesNotContain("Staff only", items.Text);
        Assert.Contains("Staff only", staff.Text);
        Assert.Contains("Staff only", exporter.Export().Text);
    }

    [Fact]
    public async Task An_exception_response_still_identifies_the_original_operation()
    {
        await using var host = await StartAsync(problem: "throw");
        using var client = new HttpClient { BaseAddress = new Uri(host.Urls.Single()) };
        using var response = await client.GetAsync("/items", TestContext.Current.CancellationToken);
        Assert.Equal(System.Net.HttpStatusCode.InternalServerError, response.StatusCode);
        var exporter = host.Services.GetRequiredService<TisiliaContractExporter>();
        Assert.Equal(Hash(exporter.ExportGroup("public")), response.Headers.GetValues("x-group").Single());
        Assert.Equal(Hash(exporter.Export()), response.Headers.GetValues("x-tisilia-contract").Single());
    }

    [Theory]
    [InlineData("all", "x-group")]
    [InlineData("items-api", "x-group")]
    [InlineData("staff-api", "X-TISILIA-CONTRACT")]
    [InlineData("staff-api", "invalid header")]
    [InlineData("staff-api", "Set-Cookie")]
    public void Ambiguous_identifiers_and_headers_are_rejected(string apiId, string header)
    {
        var services = new ServiceCollection();
        services.AddTisilia(o =>
        {
            o.ApiId = "all";
            o.ContractGroups.Add("public", "items-api");
            o.ContractGroups.Add("staff", apiId);
            o.GroupSemanticHashHeader = header;
        });
        using var provider = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<TisiliaOptions>>().Value);
    }

    private static string Hash(ExportResult result)
    {
        Assert.False(result.Diagnostics.HasErrors, string.Join("\n", result.Diagnostics.Items));
        return result.Root!["semanticHash"]!.GetValue<string>();
    }

    private static async Task<WebApplication> StartAsync(bool onlyPublic = false, bool extra = false, string? selected = null, string? problem = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddTisilia(o =>
        {
            o.ApiId = onlyPublic ? "items-api" : "all";
            if (onlyPublic) { return; }
            o.ContractGroups.Add("public", "items-api");
            o.ContractGroups.Add("staff", "staff-api");
            o.ContractGroup = selected;
            o.EmitSemanticHashHeader = true;
            o.GroupSemanticHashHeader = "x-group";
            if (problem == "documentation") { o.Documentation.Add("users.get", ("Staff only", "")); }
        });
        var app = builder.Build();
        app.UseExceptionHandler(handler => handler.Run(context => context.Response.WriteAsync("failed")));
        app.MapGet("/items", () => problem == "throw" ? throw new InvalidOperationException() : TypedResults.Ok(new Item(1)))
            .WithGroupName("public").WithTisiliaOperation("items.get");
        app.MapGet("/health", () => "up");
        if (problem == "hidden-duplicate")
        {
            app.MapPost("/hidden", () => TypedResults.NoContent()).WithGroupName("staff")
                .ExcludeFromDescription().WithTisiliaOperation("items.get");
        }
        if (!onlyPublic && problem != "empty")
        {
            var users = app.MapGet("/users", () => TypedResults.NoContent()).WithTisiliaOperation(problem == "duplicate" ? "items.get" : "users.get");
            if (problem != "unassigned") { users.WithGroupName("staff"); }
            if (extra) { app.MapGet("/count", () => TypedResults.Ok(1)).WithGroupName("staff").WithTisiliaOperation("users.count"); }
        }
        await app.StartAsync();
        return app;
    }

    public sealed record Item(int Id);
}
