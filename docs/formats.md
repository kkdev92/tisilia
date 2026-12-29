# XML, streaming and endpoint JSON

[Tisilia](../README.md) · [All guides](README.md)

Review the transport-specific rules before choosing an endpoint declaration.

[XML bodies](#xml-bodies) · [Server-sent events](#server-sent-events) · [Endpoint-specific JSON settings](#endpoint-specific-json-settings)

## XML bodies

MVC reads and writes XML with XmlSerializer once the application adds its formatters. An action that accepts or produces
only XML has XML bodies in the contract, described with XmlSerializer's own mapping of the type:

```csharp
builder.Services.AddControllers().AddXmlSerializerFormatters();

[ApiController]
public sealed class OrdersController : ControllerBase
{
    [HttpPost("/orders")]
    [Consumes("application/xml")]
    [Produces("application/xml")]
    [TisiliaOperation("orders.create")]
    public ActionResult<Order> Create(Order order) => order;
}

[XmlRoot("order", Namespace = "urn:shop")]
public sealed class Order
{
    [XmlAttribute("id")] public int Id { get; set; }
    public string? Customer { get; set; }
    [XmlElement(IsNullable = true)] public string? Note { get; set; }
    public Priority Priority { get; set; }
    public DateTimeOffset PlacedAt { get; set; }
    [XmlArrayItem("line")] public List<Line> Lines { get; set; } = [];
}

public enum Priority { Low, [XmlEnum("urgent")] High }

public sealed class Line
{
    [XmlAttribute("sku")] public string? Sku { get; set; }
    [XmlAttribute("qty")] public int Quantity { get; set; }
}
```

```ts
import { parseDateTimeOffset } from "@kkdev92/tisilia-runtime";
import { PriorityXml } from "./api/index.js";

const result = await client.ordersCreate({
  body: { id: 7, Customer: "Ada", Note: null, Priority: PriorityXml.High,
    PlacedAt: parseDateTimeOffset("2026-10-09T10:30:00+09:00"), Lines: [{ sku: "a-1", qty: 2 }] },
});
// sends <order xmlns="urn:shop" id="7"><Customer>Ada</Customer><Note xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
// xsi:nil="true"/><Priority>urgent</Priority><PlacedAt>2026-10-09T10:30:00+09:00</PlacedAt><Lines><line sku="a-1" qty="2"/></Lines></order>
```

A model's members carry their XML names — attributes and elements as XmlSerializer names them (`id`, `sku`), character
content (`[XmlText]`) the C# member's name — and an XML model is a TypeScript type of its own, apart from the class's
JSON model: `OrderXmlRequest` for what the server reads, `OrderXmlResponse` for what it writes, `PriorityXml`.
XmlSerializer maps a class once per namespace, so a class used in two namespaces has a model for each
(`LineXmlResponse2`). The root element, namespaces, the order of attributes and elements, `[XmlArray]`/`[XmlArrayItem]`
wrappers and `[XmlElement]` collections that repeat without one are XmlSerializer's; an action that returns an interface
collection (`IEnumerable<Line>`) is written as `ArrayOfLine`, and a `string` declared as XML as `<string>…</string>`.

XmlSerializer requires no member when it reads: an absent one keeps the value the class's constructor gave it. Every
member of a request model is therefore optional, and null is a value only where XmlSerializer reads one — a nillable
element (`[XmlElement(IsNullable = true)]`, a `Nullable<T>` element), which the client writes as `xsi:nil`; elsewhere
the member is left out. In a response model, a member XmlSerializer always writes is required; one with a `Specified`
property or a `ShouldSerialize` method is optional; a nillable one may be null; a reference the server leaves out when
it is null reads as null when it is absent; and a member with `[DefaultValue]`, which the server leaves out when it has
that value, decodes to the default. An enum is a number in TypeScript, with a constant object that names its members
(`PriorityXml.High`), and travels as the member's XML name (`[XmlEnum]`), a `[Flags]` value as the names separated by
spaces; a value that is not a member is refused before sending, because XmlSerializer can neither write nor read it.
Dates, times, durations (`xs:duration`), Guids, `byte[]` (base64, or `DataType = "hexBinary"`) and the floating-point
specials (`INF`, `NaN`) use XmlSerializer's forms.

The client writes UTF-8 without an XML declaration, as one document no deeper than the formatter's `MaxDepth` (32), and
refuses a deeper one before sending. It writes a carriage return, control characters, and a tab or line feed in an
attribute as character references, which the server reads as those characters, and refuses a string with an unpaired
surrogate. It reads a response as UTF-8 XML 1.0 with namespaces and refuses a document type declaration, processing
instructions and entities other than the predefined ones, none of which XmlSerializer writes. XmlSerializer writes a
carriage return in text as a line break, which XML reads as a line feed: `\r` and `\r\n` in a string the server writes
arrive as `\n` (in an attribute they arrive as written). The XML equivalences are G1, and `tisilia conformance`
does not observe XML bodies — it lists them as `xml-not-observed`. An XML response is server-only for Nuxt hydration.

A type with a form the client does not write or read keeps the body as bytes with a warning (SV29) that names the form:
derived types (`[XmlInclude]`) and abstract types; `object` members, which XmlSerializer writes with `xsi:type`; a choice
of elements (`[XmlElement]` or `[XmlArrayItem]` with several types, `[XmlChoiceIdentifier]`); `[XmlAnyElement]` and
`[XmlAnyAttribute]`; character content next to child elements or of a collection; `IXmlSerializable` and `XmlNode` values;
an attribute that lists values and `xml:` attributes; string data types whose white space XmlSerializer collapses
(`token`, `anyURI` …); a time of day with an offset (`DataType = "time"`), qualified and encoded names; a `[DefaultValue]`
on a member that can be null or has a `Specified`/`ShouldSerialize` condition; and two members with the same XML name. A
body is also kept as bytes when a formatter derived from XmlSerializerInputFormatter/XmlSerializerOutputFormatter, one with
other wrapper providers than `AddXmlSerializerFormatters()` gives it, or a DataContractSerializer formatter reads or writes
it, and when it is a `SerializableError` or `ProblemDetails`, which MVC reads and writes through wrapper types.

## Server-sent events

```csharp
app.MapGet("/events", () => TypedResults.ServerSentEvents(ReadEvents()))
    .WithTisiliaOperation("events.read"); // ReadEvents returns IAsyncEnumerable<T> or IAsyncEnumerable<SseItem<T>>
```

```ts
const abort = new AbortController();
const result = await client.eventsReadSubscribe(async (event, signal) => {
  signal.throwIfAborted();
  await consume(event.data, event.event, event.id);
}, {}, { signal: abort.signal, limits: { timeoutMs: 300_000, maxBodyBytes: 67_108_864 } });
// Call abort.abort() to stop. kind:"subscription" means the stream ended successfully.
```

String events carry plain text; concrete JSON types use the same lossless response codecs as ordinary JSON. The parser handles
split UTF-8, a leading BOM, CR/LF/CRLF, comments, multiline data, event names, persistent IDs and retry fields. Retry milliseconds
remain decimal text to preserve large values. It rejects invalid UTF-8 and discards an unfinished event at EOF.
ASP.NET Core writes `byte[]` event data as its bytes, and `object` data as JSON unless the value is a `byte[]`, so neither has
one encoding the contract could describe: such events are text events with a warning, and the client receives each event's
data as the text it is (CR and CRLF become LF; data that is not UTF-8 fails the subscription). Other types that can hold a
`byte[]`, such as `IEnumerable<byte>`, are diagnosed.
A controller action that returns `TypedResults.ServerSentEvents` is exported the same way. Its JSON data uses the minimal API
`JsonOptions` (`ConfigureHttpJsonOptions`), not the MVC ones, because `ServerSentEventsResult<T>` serializes with them.
An empty JSON data field represents ASP.NET's null event data and is accepted only by a nullable data contract. The JSON
`null` is a value where the type has one, `{ kind: "null" }` for a `JsonElement`.

A handler that throws ends its subscription: the result is `kind: "transport-failure"` with `reason: "handler"` and, as `cause`,
what the handler threw. A stream that broke has the reason `network` or `read`, so an error of the page's own code does not look
like one of the network.

Subscriptions await each handler and retain no event history. `timeoutMs` applies to the whole subscription, including handler
time, and `maxBodyBytes` to each connection; JSON depth/token/number limits apply to each event. Events already handled stay
handled on cancellation/failure. A regular `client.eventsRead()` buffers a finite event array within the same limits. Explorer
uses this finite view. SSE cannot be automatically hydrated.

A dropped stream reconnects only when the server says it can resume and the caller asks. The server declares that it continues
after the event whose id a reconnecting client sends in `Last-Event-ID` (HTML Standard) — every event then carries its own id:

```csharp
app.MapGet("/events", (HttpContext context) => TypedResults.ServerSentEvents(ReadEventsAfter(context.Request.Headers["Last-Event-ID"])))
    .WithTisiliaEventResume() // [TisiliaEventResume] on a controller action
    .WithTisiliaOperation("events.read"); // ReadEventsAfter yields SseItem<T> with EventId set
```

```ts
const result = await client.eventsReadSubscribe(onEvent, {}, { reconnect: { maxAttempts: 5, delayMs: 3000 } });
// result.reconnections counts the reconnections
```

The client reconnects after a transport failure while connecting or reading — never at EOF, after an HTTP error answer, a
limit or a handler error — waiting the server's latest `retry:` (else `delayMs`), and sends `Last-Event-ID` with the id of the
last event it delivered. It reconnects only where no event can arrive twice: before the first event, or after an event that
named its own id; otherwise the failure is returned. `maxAttempts` counts attempts in a row without a delivered event.
Keep event ids to visible ASCII, with spaces and tabs only inside them: `Last-Event-ID` carries such an id as it is in every
environment. After an id outside ASCII, Node sends its UTF-8 bytes (HTML Standard), which Kestrel reads back as the id, and a
browser does not reconnect, because browsers do not send a header value outside ASCII alike. No environment reconnects after
an id with a control character, or with a space or a tab at either end, which a header does not carry. The failure of the
dropped stream is returned then, and its message says why the stream was not resumed.
`Last-Event-ID` is not a CORS-safelisted header: a cross-origin server's CORS policy must allow it. Declaring the resume on an
operation that writes no events is diagnosed (SV29). Whether the handler really continues after the given id is the
application's to keep; the contract records the declaration.

## Endpoint-specific JSON settings

```csharp
var responseOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
    { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
app.MapPost("/custom", (MyDto value) => TypedResults.Json(value, responseOptions))
    .WithTisiliaJsonOptions<MyDto>(responseOptions)
    .WithTisiliaOperation("custom.create");
```

The declaration freezes that options instance, adds response metadata and installs a result filter. The filter checks the
actual `JsonHttpResult<T>`, options instance, non-null value, status and content type before execution. A mismatch is rejected.
The handler must return `JsonHttpResult<T>` itself (optionally wrapped in Task/ValueTask): export refuses a `Results<…>` union
that has one, and a `JsonHttpResult<T>` or `JsonResult` without a declaration (SV34). The overloads of `TypedResults.Json` that
take a `JsonTypeInfo` hand over no options, so the filter rejects their results. Use the declaration's `statusCode`/`contentType`
arguments when they differ from 200/application/json, and pass the same values to `TypedResults.Json`.
Incoming JSON continues using the application's existing request options. Response descriptors carry their own profile,
including when one CLR type has different representations in different endpoints.

For MVC, return `JsonResult` (or Task/ValueTask wrapped), pass the same options instance to its constructor, and declare the operation:

```csharp
app.MapControllers().WithTisiliaJsonOptions<MyDto>("custom.create", responseOptions);
// In an action annotated [TisiliaOperation("custom.create")]:
// return new JsonResult(value, responseOptions);
```

The MVC declaration supplies the response metadata and requires the standard System.Text.Json result executor. Its result filter
checks the exact runtime value type, frozen options instance, effective status and UTF-8 media type before execution. Null and
derived runtime values need another explicitly declared representation. Automatic validation/authentication results keep their
existing behavior. Both declaration APIs apply custom settings only to the declared status; other cases use the application profile.

These rules follow the
[ASP.NET Core documentation on parameter binding](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/minimal-apis/parameter-binding?view=aspnetcore-11.0),
the ASP.NET Core 11 source, and the [Streams standard](https://streams.spec.whatwg.org/).

[Check whether an API can be exported](diagnostics.md#check-an-existing-api) · [Format versions and Native AOT](generation.md#format-versions-and-native-aot)
