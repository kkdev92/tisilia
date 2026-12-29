# Supported endpoint shapes and diagnostics

[Tisilia](../README.md) · [All guides](README.md)

Use this checklist before modifying an endpoint. Jump to [responses and binding](binding.md), [forms and uploads](forms.md) or [XML, streaming and endpoint JSON](formats.md).

## 7. What is not supported, and how it is reported

See the examples for [raw uploads](#raw-uploads), [forms and files](forms.md),
[file downloads](#file-downloads), [server-sent events](formats.md#server-sent-events)
and [MVC XML bodies](formats.md#xml-bodies).

### Body formats and binding

A body that another MVC input or output formatter reads or writes
(DataContractSerializer, a custom formatter, the JSON ones of `AddNewtonsoftJson()`), or an XmlSerializer body whose type has a
form the client does not write or read ([XML bodies](formats.md#xml-bodies)), is exported as binary content of that media type with a
warning that names the reason: the client sends the bytes it is given and receives the bytes the server writes, and the contract
does not describe their shape. A minimal API reads and writes models as JSON only, so a model body declared with another
format there is diagnosed, as is a body no formatter reads.

Recursive forms, and form dictionaries of models or with keys other than strings, integers and Guids are diagnosed. A parameter bound by custom code — an MVC `[ModelBinder]`, or a minimal API parameter bound by its type's
`BindAsync` (`IBindableFromHttpContext<T>`) — requires a [custom binding declaration](binding.md#custom-binding-declarations). MVC form models, strings, enums, numbers, dates and times, Guids, booleans and
files are supported. A route, query, header or form value of a type the server reads with its own `TryParse`, `IParsable<T>` or (MVC)
`TypeConverter`, which no codec describes, is exported as text with a warning (SV30): the client sends any string, and the
server answers the texts its parser refuses. A paired registration of the type whose `ParameterGrammarId` names the grammar
of the text that parser reads (the request codec's canonical text) makes it a typed value the client checks. MVC's ApiExplorer describes such a controller parameter as a string; export
reads its own type. A handler that returns `Results.Ok(value)` or an `IActionResult` without response metadata is
described from its return paths ([handler inference](binding.md#responses-read-from-the-handler)); a path the source does not fix is diagnosed
with its place. `TypedResults.Json(value, options)` is supported with `WithTisiliaJsonOptions<T>`; undeclared dynamic
options remain diagnosed.

### Shared and cyclic values

`ReferenceHandler.Preserve` works for JSON requests and responses, shared and cyclic values included. In responses,
System.Text.Json writes `$id` first on objects and dictionaries and wraps mutable collections (`List<T>`, `HashSet<T>`, a
collection declared as an interface) in `{"$id": …, "$values": […]}`; arrays, immutable collections, structs and
`JsonObject`/`JsonElement` values carry no metadata. The contract marks each position (`referenceMetadata` on its
server-write wire), and the client reads the metadata only there: a dictionary key, a struct member or a JSON value named
`$id` is data. A value the server writes a second time in the same response — a shared object or a cycle — arrives as
`{"$ref": …}` and decodes as the value already decoded, so `order.lines[0].product === order.lines[1].product`, and a node
whose `parent` is an ancestor is that ancestor. A reference to a value the server first wrote at a position of another type
— a derived type written through its polymorphic base and then directly — fails with a codec failure (`unsupported`) at
that path: the base's position carries the discriminator, so the value has another shape there.

Requests follow what the server reads. Where System.Text.Json reads `$id`/`$ref` and makes the value before reading its
members — a class with a parameterless constructor, a mutable collection, a dictionary — the contract marks the
server-read wire, and the client writes a value it reaches again once with `$id` and then as `{"$ref": …}`, also inside the
value itself; a value reached once carries no metadata. Elsewhere — an array, an immutable collection, a struct, or a type
built through a constructor with parameters, which System.Text.Json makes only after its members and which refuses
metadata while it waits for them — a value reached again is written again, and a value that contains itself there is
refused before sending; without Preserve the server reads trees only, so this holds for every position. Under Preserve
System.Text.Json refuses a property name or dictionary key that starts with `$`, so such a request property is diagnosed
and such a key gets 400. Custom reference handlers are refused under SV20. MVC
options without Preserve next to minimal API options with it (or the other way round) give each side its own models. The
original serializer setting remains recorded in the contract; exporting never changes it.

### Query strings, headers and routes

An empty string in the query string or a header is a value of its own for a minimal API, and the client sends it. MVC reads a
text without characters, or of white space alone, as null, except for a member with
`[DisplayFormat(ConvertEmptyStringToNull = false)]`. The client does not send such a text to a controller: the call returns a
`transport-failure` that names the parameter. Leave an optional parameter out instead. A header with several values is one list,
which ASP.NET Core splits at its commas. The client puts an item with a comma in quotes, and refuses one that the server would
read as another text, or drop because it is empty.

Routes come from the mapped endpoint's resolved RoutePattern, including MapGroup/MVC prefixes and defaults. Optional
`{id?}`, defaulted `{page=1}` and `{filename}.{ext?}` routes omit only structurally optional values. Explicit defaults are sent;
route defaults and handler defaults are recorded separately. Omission that shifts a later argument or makes a complex value
ambiguous is rejected before sending. Null, empty and undefined remain distinct. `*` accepts a single segment; `**` preserves
leading, repeated and trailing slash boundaries. Literal percent is encoded once; unsafe dot segments, backslashes and unpaired
surrogates are rejected. Incoming constraints remain the server's. Outbound transformers are supported: client arguments are
the values to bind on the incoming request. They are not passed through `LinkGenerator` or `TransformOutbound`. For example,
`id: "MyArticle"` reaches the handler unchanged even if `LinkGenerator` would produce `myarticle`. Resolved controller/action
token transformations remain part of the exported route literals.

### File downloads

```csharp
app.MapGet("/reports/{id?}", (string? id) => Results.File(bytes, "application/pdf", "report.pdf"))
    .Produces<Microsoft.AspNetCore.Mvc.FileContentResult>(200, "application/pdf")
    .WithTisiliaOperation("reports.get");
```

`Results.File` may keep its `IResult` return type. The standard marker declares a file's status and concrete media; use
`FileStreamResult` for a finite stream. A known concrete FileContentHttpResult/FileStreamHttpResult return plus explicit
status/media also works. Bare File() in .NET 11 does not supply enough ApiExplorer metadata. `byte[]` JSON remains base64 JSON.
The client result holds `data.bytes`, `data.contentType`, and an optional sanitized `data.suggestedFileName`; browser CORS must
expose Content-Disposition for a name to be available. A binary application/json file stays bytes. 206 remains partial.

`maxBodyBytes` counts actual bytes delivered by Fetch after decompression. Timeout covers credential-provider, fetch, read and
decode using one deadline. Custom fetch adapters must provide a Web ReadableStream or a native null body; no arrayBuffer fallback
is used. A response an adapter returns once the deadline has passed is not read, and the runtime cancels its body. Ordinary
generated calls return a complete buffer within the limit.

A fetch adapter that sends requests through the application's own stack — token refresh, retries, its own typed errors — can
hand its failure back to the caller as it is:

```ts
import { AdapterFailure } from "@kkdev92/tisilia-runtime";

const client = createShopClient({
  baseUrl,
  transport: {
    fetch: async (input, init) => {
      try { return await appFetch(input, init); }
      catch (error) { throw new AdapterFailure(error); }
    },
  },
});
const result = await client.ordersGet({ id });
if (result.kind === "transport-failure" && result.reason === "adapter") {
  // result.cause is what appFetch threw
}
```

The runtime never reads that value, copies it into a message or puts it into a hydration envelope (which says
`transport.adapter`). Anything else an adapter throws is classified with fixed text, since it may carry request headers or
bodies.

The call's deadline covers the adapter too, its own retries and waits included: when `timeoutMs` runs out, the call is a
`timeout` and the `signal` the adapter was given in `init` is aborted, whatever the adapter is still doing. An adapter in front
of a stack that keeps its own time, waiting without a limit or retrying on its own schedule, sets `limits.timeoutMs` to that
stack's budget and passes `init.signal` on when the stack can stop. The deadline cannot be switched off; 2,147,483,647 ms is
its largest value.

For incremental downloads, the client has a second method for the operation, which takes a sink before the arguments:

```ts
// writer is an application-owned WritableStreamDefaultWriter<Uint8Array>.
const result = await client.reportsGetDownload(async (chunk, signal) => {
  signal.throwIfAborted();
  await writer.write(chunk);
});
if (result.kind === "download") {
  await writer.close();
  console.log(result.file.bytesWritten, result.file.contentType);
} else {
  await writer.abort(); // discard an incomplete destination
  // Declared JSON error cases still return kind:"response", decoded with their codecs.
}
```

The sink receives only declared binary responses, after status, media type and the configured contract guard pass. Writes
are awaited in order; their time is included in the same deadline. Chunks are not retained by the runtime. The decompressed
byte limit still applies, including to 206 responses. A failure can leave partial data in the destination; commit it only
after `kind: "download"`. A sink that throws ends the download with `kind: "transport-failure"`, `reason: "handler"` and what it
threw as `cause`; a connection that broke has the reason `network` or `read`. The caller owns closing, aborting and cleaning up
its sink, and should observe the supplied signal during long writes. The runtime's `download` does the same for
[an operation](client-usage.md#operations-as-values) without a client.

### Raw uploads

For raw uploads, declare a minimal API's body with exactly one concrete media type (no parameters or wildcards):

```csharp
app.MapPost("/uploads", async (Stream body, CancellationToken cancellationToken) =>
{
    using var received = new MemoryStream();
    await body.CopyToAsync(received, cancellationToken);
    return TypedResults.Ok(received.Length);
})
    .Accepts<Stream>("application/octet-stream")
    .WithTisiliaOperation("uploads.create");
```

```ts
await client.uploadsCreate({ body: new Uint8Array([0, 255, 195, 40]) });
```

`PipeReader` with `Accepts<PipeReader>` works too. This uses ASP.NET Core's raw body binding, with no JSON/base64 encoding
and no filename header. `byte[]` JSON bodies keep their existing base64 semantics. Required bodies accept an empty
`Uint8Array`; only `Accepts<Stream>(isOptional: true, "application/octet-stream")` allows omission. The client validates
`maxBodyBytes` before requesting credentials or sending, and copies the selected byte view before asynchronous work.
The server must configure its own request-size policy.

From Node (server code, SSR), the body can also be a `ReadableStream<Uint8Array>`: it is sent chunked as it is read
(`duplex: "half"`), without being buffered first. `maxBodyBytes` is counted while it is sent — past it the call ends with a
`limit-failure`, after part of the body has left — and a stream that fails or yields something other than bytes fails the call.
Browsers never get a streamed body from the runtime: Firefox 155 sends a stream as the text `[object ReadableStream]`,
WebKit 26.6 sends an empty body — both answered as successful requests — and Chromium refuses it over HTTP/1.1, so outside
Node the call is refused before anything is sent (`supportsRequestStreams()` tells which applies). A streamed body has no
request identity, so a hydrated Nuxt operation refuses it; a custom `transport.fetch` must accept a stream body with
`duplex: "half"`. Multipart/form media types, multiple media alternatives, MVC raw
body binding and GET/HEAD bodies are diagnosed.
