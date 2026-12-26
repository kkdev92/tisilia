using System.Text.Json.Serialization;
using System.Xml.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tisilia.AspNetCore;
using Tisilia.AspNetCore.Codecs;
using Tisilia.AspNetCore.Export;
using Tisilia.Contract.Tests.NamedTypes;
using Xunit;

namespace Tisilia.Contract.Tests
{
    /// <summary>
    /// A model is named after its CLR type, and the names are given when the whole contract is known (SV52). Types that would share a name
    /// are all named with what tells them apart, so that an operation more cannot make a name stand for another type.
    /// </summary>
    public sealed class TypeNamesTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-type-names-" + Guid.NewGuid().ToString("N"));

        public TypeNamesTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); }
            catch (IOException) { }
        }

        [Fact]
        public async Task The_requests_and_responses_nested_in_feature_classes_are_named_after_the_features()
        {
            var names = await NamesAsync((CreateOrder.Request request) => new CreateOrder.Response(1), (CancelOrder.Request request) => new CancelOrder.Response("a"), () => new GetOrder.Response([1]));
            Assert.Equal(["CancelOrderRequest", "CancelOrderResponse", "CreateOrderRequest", "CreateOrderResponse", "GetOrderResponse"], Models(names));
            // one such type has its own name, as any other
            Assert.Equal(["Request", "Response"], Models(await NamesAsync((CreateOrder.Request request) => new CreateOrder.Response(1))));
        }

        [Fact]
        public async Task Types_of_one_name_have_the_part_of_the_namespace_that_differs_in_front()
        {
            Assert.Equal(["BillingItemResponse", "OrdersItemResponse"], Models(await NamesAsync(() => new NamedTypes.Orders.Item(1), () => new NamedTypes.Billing.Item("a"))));
            // both are in a namespace Models: the part above it tells them apart
            Assert.Equal(["BillingLineResponse", "OrdersLineResponse"], Models(await NamesAsync(() => new NamedTypes.Orders.Models.Line(1), () => new NamedTypes.Billing.Models.Line("a"))));
            // three types that no single part tells apart
            Assert.Equal(["BillingModelsLineResponse", "OrdersDtosLineResponse", "OrdersModelsLineResponse"],
                Models(await NamesAsync(() => new NamedTypes.Orders.Models.Line(1), () => new NamedTypes.Billing.Models.Line("a"), () => new NamedTypes.Orders.Dtos.Line(true))));
            // a type that has such a name of its own keeps it
            Assert.Equal(["BillingItemResponse", "OrdersItem2Response", "OrdersItemResponse"],
                Models(await NamesAsync(() => new NamedTypes.Orders.Item(1), () => new NamedTypes.Billing.Item("a"), () => new OrdersItem(1.5))));
            // only one of them is read
            Assert.Equal(["BillingItemResponse", "ItemRequest", "OrdersItemResponse"], Models(await NamesAsync((NamedTypes.Orders.Item item) => item, () => new NamedTypes.Billing.Item("a"))));
        }

        [Fact]
        public async Task The_type_arguments_of_a_generic_type_are_told_apart_in_its_name()
        {
            var names = await NamesAsync(() => new Page<NamedTypes.Orders.Item>([]), () => new Page<NamedTypes.Billing.Item>([]), () => new Page<int>([]));
            Assert.Equal(["BillingItemResponse", "OrdersItemResponse", "PageOfBillingItemResponse", "PageOfInt32Response", "PageOfOrdersItemResponse"], Models(names));
            // collections are named after their items
            Assert.Contains("OrdersItemResponseArray", names.Values);
            Assert.Contains("BillingItemResponseArray", names.Values);
        }

        /// <summary>The operations are exported in the order of their ids, which the handlers get in the order they are given in.</summary>
        [Fact]
        public async Task The_order_of_the_operations_has_no_part_in_the_names()
        {
            Delegate[] handlers =
            [
                () => new NamedTypes.Orders.Item(1), () => new NamedTypes.Billing.Item("a"), () => new Order(1), () => new OrderResponse("a"), () => new { A = 1 }, () => new { A = "a" },
                () => (Animal)new Dog("a"), () => new Dog("a"), () => NamedTypes.Orders.Status.Open, () => NamedTypes.Billing.Status.Paid, () => new Statuses(default, default),
            ];
            var names = await NamesAsync(handlers);
            var expected = new[]
            {
                "AnimalResponse", "AnonymousA2Response", "AnonymousAResponse", "BillingItemResponse", "BillingStatus", "Dog2Response", "DogResponse", "Order2Response", "OrderResponse",
                "OrdersItemResponse", "OrdersStatus", "OrdersStatusName", "StatusesResponse",
            };
            Assert.Equal(expected, Models(names));
            Assert.Equal("OrderResponse", Assert.Single(names, n => n.Key.Contains(".OrderResponse.", StringComparison.Ordinal)).Value);
            Assert.Equal("DogResponse", Assert.Single(names, n => n.Key.Contains(".Dog.", StringComparison.Ordinal)).Value);
            Assert.Equal(names, await NamesAsync([.. handlers.Reverse()]));
            Assert.Equal(names, await NamesAsync([.. handlers.Skip(3), .. handlers.Take(3)]));
        }

        [Fact]
        public async Task A_type_that_minimal_APIs_and_MVC_write_differently_has_a_number_on_the_model_of_MVC()
        {
            Task<Dictionary<string, string>> Names(string minimal) => NamesAsync(app => app.MapGet("/order", () => new Order(1)).WithTisiliaOperation(minimal),
                services => services.AddControllers().AddJsonOptions(o => o.JsonSerializerOptions.PropertyNamingPolicy = null).ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new Only(typeof(OrdersController)))),
                _ => { });
            var names = await Names("a");
            Assert.Equal("Order2Response", Assert.Single(names, n => n.Key.Contains(".profile.mvc.", StringComparison.Ordinal)).Value);
            Assert.Equal(names, await Names("c"));
        }

        [Fact]
        public async Task A_name_that_a_codec_gives_stays_and_a_type_of_the_application_makes_way()
        {
            var names = await NamesAsync(
                app =>
                {
                    app.MapGet("/a", () => Tisilia.Contract.Tests.NamedTypes.Orders.Version.First).WithTisiliaOperation("a");
                    app.MapGet("/b", () => new System.Version(1, 2)).WithTisiliaOperation("b");
                },
                services => services.ConfigureHttpJsonOptions(o => o.SerializerOptions.AddTisiliaAdditionalConverters()),
                o => o.Codecs.AddAdditionalCodecs(_dir));
            Assert.Equal(["OrdersVersion", "Version"], Models(names));
            Assert.Equal("Version", names["tisilia-additional.Version"]);
        }

        [Fact]
        public async Task A_collection_in_the_type_of_its_items_is_named_after_them()
        {
            var names = await NamesAsync(() => new Tree(1, []), () => new Folder("a", []));
            Assert.Equal(["FolderResponse", "FolderResponseArray", "TreeResponse", "TreeResponseArray"], names.Values.Order(StringComparer.Ordinal));
        }

        [Fact]
        public async Task The_XML_models_of_types_of_one_name_are_told_apart_as_well()
        {
            Task<Dictionary<string, string>> Names(Type controller) => NamesAsync(_ => { }, services => services.AddControllers().AddXmlSerializerFormatters()
                .ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new Only(controller))), _ => { });
            Assert.Equal(["BillingEntryXmlRequest", "OrdersEntryXmlRequest"], Models(await Names(typeof(XmlEntriesController))));
            // XmlSerializer maps a class once for each namespace it is used in, and nothing but a number tells the models apart
            Assert.Equal(["ReportXmlResponse", "StampXmlResponse", "StampXmlResponse2"], Models(await Names(typeof(XmlReportController))));
        }

        private static IEnumerable<string> Models(Dictionary<string, string> names) => names.Values.Where(n => !n.Contains("Array", StringComparison.Ordinal)).Order(StringComparer.Ordinal);

        private static Task<Dictionary<string, string>> NamesAsync(params Delegate[] handlers) => NamesAsync(app =>
        {
            foreach (var (handler, index) in handlers.Select((h, i) => (h, i)))
            {
                app.MapPost("/" + index, handler).WithTisiliaOperation("op" + index.ToString("00", System.Globalization.CultureInfo.InvariantCulture));
            }
        }, _ => { }, _ => { });

        /// <summary>The TypeScript name of every model by the id of the model.</summary>
        private static async Task<Dictionary<string, string>> NamesAsync(Action<WebApplication> map, Action<IServiceCollection> services, Action<TisiliaOptions> configure)
        {
            var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
            services(builder.Services);
            builder.Services.AddTisilia(o => { o.ApiId = "names"; configure(o); });
            await using var app = builder.Build();
            if (app.Services.GetService<Microsoft.AspNetCore.Mvc.Infrastructure.IActionInvokerFactory>() is not null) { app.MapControllers(); }
            map(app);
            await app.StartAsync();
            var export = app.Services.GetRequiredService<TisiliaContractExporter>().ExportFresh();
            Assert.False(export.Diagnostics.HasErrors, string.Join("\n", export.Diagnostics.Items));
            return export.Index!.Types.Values.Where(t => t.Shape is not PrimitiveShape).ToDictionary(t => t.Id, t => t.TsName, StringComparer.Ordinal);
        }

        private sealed class Only(Type controller) : IApplicationFeatureProvider<ControllerFeature>
        {
            public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
            {
                feature.Controllers.Clear();
                feature.Controllers.Add(System.Reflection.IntrospectionExtensions.GetTypeInfo(controller));
            }
        }
    }
}

namespace Tisilia.Contract.Tests.NamedTypes
{
    public static class CreateOrder
    {
        public sealed record Request(string Sku);

        public sealed record Response(int Id);
    }

    public static class CancelOrder
    {
        public sealed record Request(int Id);

        public sealed record Response(string Reason);
    }

    public static class GetOrder
    {
        public sealed record Response(int[] Ids);
    }

    public sealed record Page<T>(IReadOnlyList<T> Items);

    public sealed record Order(int Id);

    public sealed record OrderResponse(string Name);

    public sealed record OrdersItem(double Price);

    public sealed record Tree(int Id, List<Tree> Children);

    public sealed record Folder(string Name, List<Folder> Folders);

    [JsonPolymorphic, JsonDerivedType(typeof(Dog), "dog")]
    public abstract record Animal(string Name);

    public sealed record Dog(string Name) : Animal(Name);

    /// <summary>An enum as its type is written and by name.</summary>
    public sealed record Statuses(Orders.Status Status, [property: JsonConverter(typeof(JsonStringEnumConverter))] Orders.Status Name);

    [ApiController]
    [NonController]
    public sealed class OrdersController : ControllerBase
    {
        [HttpGet("/mvc-order"), TisiliaOperation("b")]
        public Order Get() => new(1);
    }

    [ApiController]
    [NonController]
    public sealed class XmlEntriesController : ControllerBase
    {
        [HttpPost("/orders-entry"), Consumes("application/xml"), TisiliaOperation("orders-entry")]
        public int Orders(Orders.Entry entry) => entry.Id;

        [HttpPost("/billing-entry"), Consumes("application/xml"), TisiliaOperation("billing-entry")]
        public int Billing(Billing.Entry entry) => entry.Id;
    }

    [ApiController]
    [NonController]
    public sealed class XmlReportController : ControllerBase
    {
        [HttpGet("/report"), Produces("application/xml"), TisiliaOperation("report")]
        public ActionResult<Report> Get() => new Report();
    }

    public sealed class Report
    {
        [XmlElement(Namespace = "urn:created")] public Stamp? Created { get; set; }

        [XmlElement(Namespace = "urn:changed")] public Stamp? Changed { get; set; }
    }

    public sealed class Stamp
    {
        public int By { get; set; }
    }
}

namespace Tisilia.Contract.Tests.NamedTypes.Orders
{
    public sealed record Item(int Id);

    public enum Status { Open, Closed }

    public enum Version { First, Second }

    public sealed class Entry
    {
        public int Id { get; set; }
    }
}

namespace Tisilia.Contract.Tests.NamedTypes.Billing
{
    public sealed record Item(string Name);

    public enum Status { Paid, Due }

    [XmlRoot("bill")]
    public sealed class Entry
    {
        public int Id { get; set; }
    }
}

namespace Tisilia.Contract.Tests.NamedTypes.Orders.Models
{
    public sealed record Line(int Id);
}

namespace Tisilia.Contract.Tests.NamedTypes.Orders.Dtos
{
    public sealed record Line(bool Last);
}

namespace Tisilia.Contract.Tests.NamedTypes.Billing.Models
{
    public sealed record Line(string Text);
}
