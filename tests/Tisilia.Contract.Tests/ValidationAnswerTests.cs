using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Export;
using Tisilia.ValidationFixture;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// ASP.NET Core answers an argument that breaks a validation rule itself, with a 400 that the contract has only where the operation
/// declares it. Doctor lists the operations whose client would read that answer as unexpected-response. Every operation here is called
/// with a value that its types allow and its rules refuse, or without one that its types do not ask for: the list is what the client did
/// not read.
/// </summary>
public sealed class ValidationAnswerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-validation-answer-" + Guid.NewGuid().ToString("n"));

    public ValidationAnswerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best effort */ }
    }

    // an operation, the arguments of its call, and whether the client gets an answer that it cannot read
    private static readonly (string Id, object Args, bool Missing)[] Minimal =
    [
        ("body", new { body = new { count = 9 } }, true),
        ("items", new { body = new[] { new { count = 9 } } }, true),
        ("nested", new { body = new { lines = new[] { new { count = 9 } } } }, true),
        ("derived", new { body = new Dictionary<string, object> { ["$type"] = "boat", ["length"] = 9 } }, true),
        ("object", new { body = new { count = 9 } }, true),
        ("query", new { count = 9 }, true),
        ("asParameters", new { Count = 9 }, true),
        ("form", new { body = new { Count = 9 } }, true),
        ("nullable", new { body = new { name = (string?)null } }, true),
        ("empty", new { body = new { name = "" } }, true),
        ("nullableLine", new { body = new { line = (object?)null } }, true),
        ("nullableCount", new { body = new { count = (int?)null } }, true),
        // the filter of a minimal API does not look into a dictionary
        ("values", new { body = Entries(new { count = 9 }) }, false),
        // [Required] on a value the client always sends, and an attribute that says how to show a value
        ("unbreakable", new { body = new { count = 9, line = new { count = 1 }, day = "" } }, false),
        ("leftOut", new { body = new { } }, true),
        ("leftOutArgument", new { body = new { } }, true),
        ("defaulted", new { body = new { } }, false),
        ("argument", new { Name = "", body = new { } }, false),
        ("plain", new { body = new { count = 9 } }, false),
        ("disabled", new { body = new { count = 9 } }, false),
        ("skipped", new { body = new { count = 9 } }, false),
        ("skippedMember", new { body = new { name = "a", line = new { count = 9 } } }, false),
        ("skippedParameter", new { body = new { name = "a", line = new { count = 9 } } }, false),
        ("derivedRecord", new { body = new { name = "a", count = 9 } }, true),
        ("skippedType", new { body = new { count = 9 } }, false),
        ("skippedTypeMember", new { body = new { line = new { count = 9 }, name = "" } }, false),
        // [SkipValidation] on a type does not reach the items of a collection
        ("skippedTypeItems", new { body = new[] { new { count = 9 } } }, true),
        ("unread", new { body = new { name = "a" } }, false),
        ("service", new { }, false),
    ];

    private static readonly (string Id, object Args, bool Missing)[] Mvc =
    [
        ("body", new { body = new { count = 9 } }, true),
        ("values", new { body = Entries(new { count = 9 }) }, true),
        ("derived", new { body = new Dictionary<string, object> { ["$type"] = "boat", ["length"] = 9 } }, true),
        ("object", new { body = new { count = 9 } }, true),
        ("query", new { count = 9 }, true),
        ("model", new { Count = 9 }, true),
        ("property", new { Page = 9 }, true),
        ("declared", new { body = new { count = 9 } }, false),
        ("base", new { body = new { count = 9 } }, false),
        // MVC itself requires a value of a type that has no null: the client always sends one that System.Text.Json requires as well
        ("plain", new { body = new { line = new { count = 9 }, name = "" } }, false),
        ("leftOut", new { body = new { line = new { count = 9 } } }, true),
        ("leftOutItems", new { body = new[] { new { name = "a" } } }, true),
        ("defaulted", new { body = new { } }, false),
        ("defaultedParameter", new { body = new { count = 9 } }, false),
        ("never", new { body = new { line = new { count = 9 } } }, false),
        ("neverOfRecord", new { body = new { name = "a", line = new { count = 9 } } }, false),
        ("derivedRecord", new { body = new { name = "a", count = 9 } }, false),
        ("neverType", new { body = new { count = 9 } }, false),
        // MVC reads [ValidateNever] for the members of a model: the parameter of an action, and a type that validates itself, are validated
        ("neverParameter", new { body = new { count = 9 } }, true),
        ("neverMembers", new { body = new { count = 9 } }, true),
        ("service", new { }, false),
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Doctor_lists_the_minimal_apis_whose_validation_answer_the_client_cannot_read(bool problemDetails)
    {
        await using var app = await StartAsync(controllers: false, problemDetails);
        // without the service the answer is application/json, and ProducesValidationProblem declares application/problem+json
        var declared = new[] { "declared", "group" }.Select(id => (Id: id, Args: (object)new { body = new { count = 9 } }, Missing: !problemDetails));
        var gap = Assert.Single(await CheckAsync(app, [.. Minimal, .. declared]));
        Assert.Equal("minimal APIs", gap.Api);
        Assert.StartsWith("declare it with ProducesValidationProblem() on each endpoint or its group", gap.Fix, StringComparison.Ordinal);
        Assert.Equal(!problemDetails, gap.Fix.Contains("AddProblemDetails()", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Doctor_lists_the_controller_actions_whose_validation_answer_the_client_cannot_read()
    {
        await using var app = await StartAsync(controllers: true);
        var gap = Assert.Single(await CheckAsync(app, Mvc));
        Assert.Equal("controllers", gap.Api);
        Assert.StartsWith("declare it with [ProducesResponseType<ValidationProblemDetails>(400)] on each action or its controller", gap.Fix, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_answer_declared_once_for_every_controller_is_read()
    {
        await using var app = await StartAsync(controllers: true, mvc: o => o.Filters.Add(new ProducesResponseTypeAttribute(typeof(ValidationProblemDetails), 400)));
        Assert.Empty(await CheckAsync(app, [.. Mvc.Select(c => c with { Missing = false })]));
    }

    [Fact]
    public async Task Controllers_that_answer_themselves_are_not_listed()
    {
        await using (var app = await StartAsync(controllers: true, behavior: o => o.SuppressModelStateInvalidFilter = true))
        {
            Assert.Empty(await CheckAsync(app, [.. Mvc.Select(c => c with { Missing = false })]));
        }

        // what the factory of an application writes is not known, so nothing is said about it
        await using (var app = await StartAsync(controllers: true, behavior: o => o.InvalidModelStateResponseFactory = _ => new UnprocessableEntityResult()))
        {
            Assert.Empty(app.Services.GetRequiredService<TisiliaContractExporter>().Diagnose().ValidationGaps);
        }
    }

    [Fact]
    public async Task An_element_that_a_document_leaves_out_is_required_as_a_member_is()
    {
        await using var app = await StartAsync(controllers: true, xml: true);
        await CheckAsync(app, [.. Mvc, ("xmlLeftOut", new { body = new { Lines = new[] { "a" } } }, true), ("xmlDefaulted", new { body = new { } }, false)]);
    }

    [Fact]
    public async Task What_controllers_do_not_require_is_not_listed()
    {
        await using var app = await StartAsync(controllers: true, mvc: o => o.SuppressImplicitRequiredAttributeForNonNullableReferenceTypes = true);
        // the action itself reads what the request left out
        Assert.DoesNotContain(app.Services.GetRequiredService<TisiliaContractExporter>().Diagnose().ValidationGaps.SelectMany(g => g.OperationIds), id => id.StartsWith("leftOut", StringComparison.Ordinal));
    }

    // calls every operation, and compares what the client could not read with what is expected and with what doctor lists
    private async Task<IReadOnlyList<DoctorValidationGap>> CheckAsync(WebApplication app, (string Id, object Args, bool Missing)[] cases)
    {
        var exporter = app.Services.GetRequiredService<TisiliaContractExporter>();
        var export = exporter.ExportFresh();
        Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
        var results = await InterpreterRequests.SendAsync(_dir, export.Text!, app.Urls.Single(), [.. cases.Select(c => (c.Id, c.Args))], execute: true);
        var unread = new List<string>();
        foreach (var ((id, _, _), result) in cases.Zip(results))
        {
            using var json = JsonDocument.Parse(result);
            var kind = json.RootElement.GetProperty("kind").GetString();
            if (kind == "unexpected-response")
            {
                Assert.Equal(400, json.RootElement.GetProperty("metadata").GetProperty("status").GetInt32());
                unread.Add(id);
            }
            else
            {
                Assert.True(kind == "response", id + ": " + result);
            }
        }

        Assert.Equal(cases.Where(c => c.Missing).Select(c => c.Id).Order(StringComparer.Ordinal), unread.Order(StringComparer.Ordinal));
        var report = exporter.Diagnose();
        Assert.Equal((0, "supported"), (report.ExitCode, report.Overall));
        Assert.Equal(unread.Order(StringComparer.Ordinal), report.ValidationGaps.SelectMany(g => g.OperationIds));
        return report.ValidationGaps;
    }

    // a JSON dictionary with one entry, as InterpreterRequests takes it
    private static Dictionary<string, object> Entries(object value) => new() { ["$entries"] = new object[] { new object[] { "a", value } } };

    private static async Task<WebApplication> StartAsync(bool controllers, bool problemDetails = false, Action<MvcOptions>? mvc = null, Action<ApiBehaviorOptions>? behavior = null, bool xml = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddFixtureValidation();
        builder.Services.AddSingleton<CheckedService>();
        if (problemDetails) { builder.Services.AddProblemDetails(); }
        if (controllers)
        {
            var added = builder.Services.AddControllers(o => mvc?.Invoke(o)).ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new OnlyThese(xml))).ConfigureApiBehaviorOptions(o => behavior?.Invoke(o));
            if (xml) { added.AddXmlSerializerFormatters(); }
        }

        builder.Services.AddTisilia(o => o.ApiId = "validation-answer");
        var app = builder.Build();
        if (controllers) { app.MapControllers(); }
        else { ValidatedEndpoints.Map(app); }
        await app.StartAsync();
        return app;
    }

    private sealed class OnlyThese(bool xml) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            foreach (var controller in xml ? [typeof(ValidatedController), typeof(PagedController), typeof(XmlController)] : new[] { typeof(ValidatedController), typeof(PagedController) })
            {
                feature.Controllers.Add(System.Reflection.IntrospectionExtensions.GetTypeInfo(controller));
            }
        }
    }
}
