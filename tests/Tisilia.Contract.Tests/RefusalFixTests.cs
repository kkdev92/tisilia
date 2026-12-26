using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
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
using Tisilia.Generator.Diagnostics;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>What the export refuses comes with what to do instead, and with nothing that does not help.</summary>
public sealed class RefusalFixTests
{
    private static readonly Dictionary<string, (Action<WebApplication> Map, string Message, string Fix)> Cases = new(StringComparer.Ordinal)
    {
        ["nothing"] = (_ => { }, "no endpoint is registered", ".WithTisiliaOperation("),
        ["method"] = (app => app.MapMethods("/x", ["PURGE"], () => 1).WithTisiliaOperation("x"), "HTTP method 'PURGE' is not supported", "GET, HEAD, POST, PUT, PATCH, DELETE"),
        ["decimal"] = (app => app.MapGet("/x", () => new Decimal64()).WithTisiliaOperation("x"), "'System.Numerics.Decimal64' (Ieee754FloatingPointConverter<Decimal64>) is not a standard Tisilia type", "TisiliaOptions.Codecs.AddPaired"),
        ["uri"] = (app => app.MapGet("/x", () => new Uri("http://localhost")).WithTisiliaOperation("x"), "'System.Uri' (UriConverter) is not a standard Tisilia type", "TisiliaOptions.Codecs.AddAdditionalCodecs(contentRoot)"),
        ["union"] = (app => app.MapGet("/x", () => new Leaf(new UntaggedLeaf())).WithTisiliaOperation("x"), "each is written as a JSON object, and nothing in the JSON names the case", "[JsonDerivedType]"),
        ["union-number"] = (app => app.MapPost("/x", (Reading value) => 1).WithTisiliaOperation("x"), "each is read from a JSON string, and nothing in the JSON names the case", "[JsonNumberHandling(JsonNumberHandling.Strict)]"),
        ["culture"] = (app => app.MapGet("/x", () => CultureInfo.InvariantCulture).WithTisiliaOperation("x"), "'System.Globalization.CultureInfo' has no System.Text.Json converter", "options.AddTisiliaAdditionalConverters()"),
        ["framework"] = (app => app.MapGet("/x", () => new UriBuilder()).WithTisiliaOperation("x"), "is a .NET framework type without a System.Text.Json converter", "a type of your own"),
        ["tuple"] = (app => app.MapGet("/x", () => (1, 2)).WithTisiliaOperation("x"), "a value tuple has no serializable members", "use a record"),
        ["untagged"] = (app => app.MapGet("/x", () => new Untagged()).WithTisiliaOperation("x"), "has no discriminator", "[JsonDerivedType(typeof(...), \"name\")]"),
        ["unknown"] = (app => app.MapGet("/x", () => new Unknown()).WithTisiliaOperation("x"), "uses UnknownDerivedTypeHandling.FallBackToBaseType", "FailSerialization"),
        ["options"] = (app => app.MapGet("/x", () => TypedResults.Ok(1)).WithTisiliaOperation("x").WithTisiliaJsonOptions<int>(new JsonSerializerOptions(JsonSerializerDefaults.Web)), "WithTisiliaJsonOptions<T> requires", "TypedResults.Json(value, options)"),
        ["modifiers"] = (app => app.MapGet("/x", () => new Untagged()).WithTisiliaOperation("x"), "custom IJsonTypeInfoResolver 'DefaultJsonTypeInfoResolver'", "TisiliaOptions.Resolvers.Add"),
        ["bodies"] = (_ => { }, "more than one body parameter", "one type that has the others as members"),
        ["form"] = (_ => { }, "form fields cannot share a request with a JSON or raw body", "[FromForm]"),
        ["list"] = (_ => { }, "path parameter 'ids' cannot be a collection", "from the query string"),
        ["bytes"] = (_ => { }, "parameter 'data' of type 'System.Byte[]' has no standard HTTP string binder", "take a builtin scalar"),
    };

    public static TheoryData<string> Names() => [.. Cases.Keys];

    [Theory]
    [MemberData(nameof(Names))]
    public async Task A_refusal_names_what_to_do_instead(string name)
    {
        var (map, message, fix) = Cases[name];
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.AddControllers().ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new OneAction(name)));
        if (name == "modifiers")
        {
            builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { _ => { } } });
        }

        builder.Services.AddTisilia(o => o.ApiId = "refusals");
        await using var app = builder.Build();
        app.MapControllers();
        map(app);
        await app.StartAsync();

        var errors = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh().Diagnostics.Items.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.Contains(errors, e => e.Message.Contains(message, StringComparison.Ordinal) && e.Fix?.Contains(fix, StringComparison.Ordinal) == true);
        Assert.All(errors, e => Assert.False(string.IsNullOrEmpty(e.Fix), e.ToString()));
    }

    private sealed class OneAction(string name) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            var controller = name switch { "bodies" => typeof(TwoBodiesController), "form" => typeof(FormAndBodyController), "list" => typeof(RouteListController), "bytes" => typeof(BytesController), _ => null };
            if (controller is not null)
            {
                feature.Controllers.Add(controller.GetTypeInfo());
            }
        }
    }

    [JsonDerivedType(typeof(UntaggedLeaf))]
    public class Untagged;

    public sealed class UntaggedLeaf : Untagged;

    [JsonPolymorphic(UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FallBackToBaseType)]
    [JsonDerivedType(typeof(UnknownLeaf), "leaf")]
    public class Unknown;

    public sealed class UnknownLeaf : Unknown;
}

public union Reading(int, string);

public union Leaf(RefusalFixTests.UntaggedLeaf, RefusalFixTests.UnknownLeaf);

[NonController, Route("two-bodies"), ApiExplorerSettings(IgnoreApi = false)]
public sealed class TwoBodiesController : ControllerBase
{
    [HttpPost, TisiliaOperation("x")] public int Post([FromBody] RefusalFixTests.UntaggedLeaf first, [FromBody] RefusalFixTests.UntaggedLeaf second) => 1;
}

[NonController, Route("form-and-body"), ApiExplorerSettings(IgnoreApi = false)]
public sealed class FormAndBodyController : ControllerBase
{
    [HttpPost, TisiliaOperation("x")] public int Post([FromForm] string title, [FromBody] RefusalFixTests.UntaggedLeaf body) => 1;
}

[NonController, Route("route-list"), ApiExplorerSettings(IgnoreApi = false)]
public sealed class RouteListController : ControllerBase
{
    [HttpGet("{ids}"), TisiliaOperation("x")] public int Get([FromRoute] int[] ids) => ids.Length;
}

[NonController, Route("bytes"), ApiExplorerSettings(IgnoreApi = false)]
public sealed class BytesController : ControllerBase
{
    [HttpGet, TisiliaOperation("x")] public int Get([FromQuery] byte[] data) => data.Length;
}
