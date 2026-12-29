# Call APIs and handle responses

[Tisilia](../README.md) · [All guides](README.md)

The snippets here use the weather API from [the generation guide](generation.md). Start with a single request, then adapt authentication, headers or client composition.

[5. Call the API](#5-call-the-api) · [The contract guard](#the-contract-guard) · [Reading response headers](#reading-response-headers) · [One host, several clients](#one-host-several-clients) · [Operations as values](#operations-as-values)

## 5. Call the API

From the repository root where you installed the CLI, use Bash or PowerShell to
install the matching runtime in the `src/web` frontend project.

```bash
npm --prefix src/web install "@kkdev92/tisilia-runtime@$(dotnet tisilia version)"
```

Replace the sample URL with the address of your running weather API. The
[collection nullability rules](type-mapping.md#null-in-collections) explain the null check.

```ts
import { formatDateOnly } from "@kkdev92/tisilia-runtime";
import { createWeatherApiClient } from "./api/index.js";

const client = createWeatherApiClient({ baseUrl: "https://localhost:7001" });
const result = await client.weatherForecast();
if (result.kind === "response") {
  for (const forecast of result.data) {
    if (forecast === null) continue;
    console.log(formatDateOnly(forecast.date), forecast.temperatureC, forecast.summary);
  }
} else {
  console.error(result.kind);
}
```

The client is named after the `apiId` and has one method per operation. An operation that answers with a file or with events has
a second one, `reportsGetDownload` or `eventsReadSubscribe`, that hands them over as they arrive
([files](limitations.md#file-downloads), [server-sent events](formats.md#server-sent-events)). A call never throws for
an HTTP or decoding problem: the result is either a declared response case (`kind: "response"`, with `caseId`, `status` and — unless the case has no
body — `data`) or one of these failures: `unexpected-response` (a status or media type the contract does
not declare), `codec-failure` (a declared case whose body does not decode), `transport-failure` (network, CORS, a redirect —
the client never follows one —, arguments that cannot be encoded: `reason: "request-encoding"`, or an error that your own event
handler or download sink threw: `reason: "handler"`), `cancelled`, `timeout`, `limit-failure` and `contract-mismatch`.
When an operation declares several cases, narrow on `caseId` or `status` before reading `data`. The id of a case is the
operation's with a word for the status: `orders.get.ok`, `orders.get.not-found`. When one status has several cases, the JSON
value has that id, and the ids of the others end in what they carry: `orders.create.bad-request.problem` for a ProblemDetails
beside your own type, `orders.get.not-found.empty` for a response without a body. A file or another binary body has an id with
a hash instead (`binary.…`), and so does XML beside a second format for the same status (`xml.…`). Narrow those on `status`;
when one status has several files, the media type in `data.contentType` tells them apart.

### Client options

| Option | Purpose |
| --- | --- |
| `baseUrl` | Required API origin, optionally with a path such as `https://host/app`. |
| `credentials` | Fetch credentials mode. The default is `same-origin`. |
| `credentialProvider` | Supplies credential headers such as `Authorization` for each call. |
| `headers` | Adds non-credential headers the operation allows. |
| `signal`, `limits` | Control cancellation, timeouts and size limits. |
| `semanticHashHeader`, `semanticHashHeaderPolicy` | Configure the [contract guard](#the-contract-guard). |
| `transport: { fetch }` | Supply a custom fetch implementation, for example a test double. |

For a single call, pass overrides after the operation arguments.
A custom adapter must return a Web `ReadableStream` of bytes or a null body.
A non-null body without `getReader()` produces a `transport-failure` with reason
`read`. The runtime does not fall back to `arrayBuffer()`.

`limits` merge entry by entry: the defaults below, then the generation config's `limits` (written into the generated client
when they differ from the defaults), then the client's, then the call's. Each is a safe integer within its range. Generation
refuses any other value in the config, and a call given one in the client's or its own `limits` rejects with a `RangeError`
rather than switch the check off.

| limit | default | range |
| --- | --- | --- |
| `maxBodyBytes` | 16,777,216 | 1 and up |
| `maxDepth` | 64 | 1–1,024 |
| `maxTokens` | 1,000,000 | 1 and up |
| `maxNumberCharacters` | 4,096 | 1–4,096 |
| `timeoutMs` | 30,000 | 1–2,147,483,647 |
| `maxDiagnosticBytes` | 262,144 | 0 and up |

**Browsers.** The current versions of Chrome, Edge, Firefox and Safari; older ones are not a target (no polyfills). The
runtime, generated clients and portable codec modules are ES2022. Web Crypto's `subtle` exists in secure contexts only: a
page served over plain HTTP on a LAN address gets the runtime's own SHA-256 instead.

A browser page on another origin than the API needs CORS on the API — Tisilia changes no CORS setting. With the contract
guard, also expose its header (`policy.WithExposedHeaders("x-tisilia-contract")`): a cross-origin response hides every header
CORS does not list, and the guard, finding none, lets every response through unless its policy requires the header (the Nuxt
module warns about that in development).

### The contract guard

A client reads a response with the contract it was generated from. The guard notices when the server runs another one. Turn
the header on in the server with `o.EmitSemanticHashHeader = true`, and name it in the client:

```ts
const client = createWeatherApiClient({ baseUrl: "https://localhost:7001", semanticHashHeader: "x-tisilia-contract" });
```

Every response of an operation then names the hash of the server's contract, and the client compares it with the hash of its
own before it reads the body. Another hash makes the result `contract-mismatch`. `semanticHashHeaderPolicy` decides about a
response without the header:

| policy | a response without the header |
| --- | --- |
| `if-present` (the default) | is read as usual |
| `required-on-success` | is `unexpected-response` with reason `missing-contract-header` when its status is 2xx; an error without the header, one of a proxy for example, is read as usual |
| `required` | is `unexpected-response` with that reason, whatever its status |

Use a dedicated response header. An invalid header name, a credential header or an unknown policy causes a request encoding
failure before the client sends the request, and so does a required policy without a header name. `execute`, `download` and
`subscribe`, called with [an operation](#operations-as-values) instead of through a client, belong to no contract: pass them
`expectedSemanticHash: semanticHash` from the generated module as well.

**In a published application.** The server computes its hashes once, as soon as it has started, and a response that is ready
sooner waits for them. This opens none of the files of the codec modules, so the header does not need the `modules/` folder and
works in an application published as a single file. When the contract cannot be exported, the responses go out without the
header and the application logs the reason once.

**From the exported contract.** The server computes a hash by exporting the contract. The larger the API is, the longer the
first responses wait for that and the more memory it takes, and in a container with little memory it can fail. Name the contract
that `tisilia export` wrote, and the server reads the hash from it:

```csharp
o.EmitSemanticHashHeader = true;
o.ExportedContracts.Add("tisilia.contract.json");
```

The path is relative to the content root, like that of `appsettings.json`, and `dotnet publish` copies the `.json` files of a Web
project there. A contract outside the project needs an item in the project file, which puts it next to the application:

```xml
<ItemGroup>
  <Content Include="..\..\contracts\shop.json" Link="shop.json" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />
</ItemGroup>
```

```csharp
o.ExportedContracts.Add(Path.Combine(AppContext.BaseDirectory, "shop.json"));
```

With [several clients](#one-host-several-clients), name the contract of the default export and that of each group, or of those
whose header the server sends. An application published trimmed or with Native AOT has the header only this way, because trimming
removes types the export needs.

The header is as good as the file: with a contract that is older than the application, the guard lets the clients of the old
contract pass. Three checks notice such a file:

- In CI, `tisilia export --check` compares the whole contract. Run it before you publish.
- In Development, the application computes the hash as well, in the background. When the file has another one, the log says so,
  and the responses carry the computed hash from then on.
- Elsewhere, the application compares only the names of the operations. The log lists those that the file or the application alone
  has, and the responses of an operation that the file lacks have no header. A changed type goes unnoticed here.

When a file is missing or is the contract of another API, the log says so and the application computes the hash.

The contract route and the Explorer do read the files of the codec modules. Publish the module scripts with an application that
maps one of them, and do not publish it as a single file, which leaves no assembly to read:

```xml
<ItemGroup>
  <None Update="modules\**\*" CopyToPublishDirectory="PreserveNewest" />
</ItemGroup>
```

### Reading response headers

The `headers` of a declared client result contain only the response case's `exposedHeaders`. Declare the headers the
application writes on an endpoint or its route group:

```csharp
var items = app.MapGroup("/items").WithTisiliaResponseHeaders("X-Correlation-ID");
items.MapGet("/{id}", (int id, HttpContext context) =>
    {
        context.Response.Headers.ETag = "\"v1\"";
        return TypedResults.Ok(new { Id = id });
    })
    .ProducesProblem(429)
    .WithTisiliaOperation("items.get")
    .WithTisiliaResponseHeaders(200, "ETag")
    .WithTisiliaResponseHeaders(429, "Retry-After");
```

For controller actions, use `[TisiliaResponseHeaders(200, "ETag")]`; an attribute on the controller class applies to
its actions. `app.MapControllers().WithTisiliaResponseHeaders("X-Correlation-ID")` applies to all mapped controllers.
Declarations are additive. Without a status they apply to every response, including errors and bodyless responses; with
a status they apply to all media types of that status. A status must already have a response case: declaring its headers
does not add one. On a group or controller, every affected operation must declare that status. File responses keep their
built-in `content-disposition` (and `content-range` for 206) alongside the additional names. Export normalizes names to
lowercase, removes duplicates and sorts them, so declaration order does not affect the contract.

These are permission to read a header, not a guarantee that it is present. For example, after narrowing a generated result
to `kind === "response"`, read `result.headers.find(([name]) => name === "etag")?.[1]`. `tisilia diff` lists a header a
case starts to expose under `reviewRequired`, because its value can enter an SSR payload, and one it stops exposing under
`breaking` (exit code 4), because callers may read it.

Tisilia does not write these headers or configure CORS. The application's middleware still writes `X-Correlation-ID` and
`Retry-After` in the example. For a page on another origin, the API's CORS policy must also expose the names with
`WithExposedHeaders("ETag", "X-Correlation-ID", "Retry-After")`; both the contract and the browser must allow access.
`WithTisiliaRequestHeaders` is a separate declaration for headers the caller sends.

Use explicit names, never `*` (SV32). Credential headers (`authorization`, `proxy-authorization`, `cookie`, `cookie2`,
`set-cookie`, `set-cookie2`) cannot be exposed: export and `tisilia validate` refuse them (SV36), and the runtime leaves them
out of declared results and hydration envelopes even for a hand-written descriptor. Other declared headers of a
`browser-safe` case can enter the Nuxt payload. Declare only metadata suitable for the client; a custom header name does not
tell Tisilia whether its value is secret.

### One host, several clients

Suppose customers and staff use different clients. Give each group an API id so a change to a staff operation leaves the
customer contract alone.

```csharp
builder.Services.AddTisilia(o =>
{
    o.ApiId = "shop";
    o.ContractGroups.Add("customers", "shop-customers");
    o.ContractGroups.Add("staff", "shop-staff");
    o.ContractGroup = builder.Configuration["ExportGroup"];
    o.GroupSemanticHashHeader = "x-shop-contract";
    o.EmitSemanticHashHeader = true;
});

// After builder.Build():
app.MapGet("/items", () => TypedResults.Ok(1)).WithGroupName("customers").WithTisiliaOperation("items.get");
app.MapGet("/stock", () => TypedResults.Ok(2)).WithGroupName("staff").WithTisiliaOperation("stock.get");
```

Set `ExportGroup` to `customers` in the application environment for both export and conformance. Generate the
customer client from that contract. Repeat with `staff`. Leave the setting unset on the running server so the
default export and `x-tisilia-contract` cover both groups. The server sends `x-shop-contract` for the group
that owns the operation. In process, `TisiliaContractExporter.ExportGroup("customers")` returns the same export.

Every marked operation must belong to one registered group, every group must have an operation, and operation
ids must be unique across the host. Grouping controls the export only. Apply authorization to the routes as usual.
Run a combined export as well to check all documentation overrides. A group includes overrides for the operations,
parameters, response cases and types it describes.

Name the group's header to each client, which compares it with the hash of the contract it was generated from
([the contract guard](#the-contract-guard)):

```ts
const guard = {
  semanticHashHeader: "x-shop-contract",
  semanticHashHeaderPolicy: "required-on-success",
} as const;
```

For cross-origin calls, expose the header in the server's CORS policy.

### Operations as values

Each operation is also exported as a value, `usersGetOperation`, for code that works with any operation: a retry, a cache, the
composable of the [Nuxt module](nuxt.md#composables). The value carries the types of the operation. `execute`, `download` and
`subscribe` of the runtime check the arguments against them, and `execute` returns what the method of the client returns:

```ts
import { execute } from "@kkdev92/tisilia-runtime";
import type { ClientOptions, OperationResult, TypedOperation } from "@kkdev92/tisilia-runtime";
import { usersGetOperation } from "./api/index.js";

async function timed<TArgs, TResult extends OperationResult>(
  operation: TypedOperation<TArgs, TResult>, args: NoInfer<TArgs>, options: ClientOptions,
): Promise<TResult> {
  const started = performance.now();
  const result = await execute(operation, args, options);
  console.log(operation.id, result.kind, Math.round(performance.now() - started));
  return result;
}

const user = await timed(usersGetOperation, { id }, { baseUrl: "https://localhost:7001" }); // UsersGetResult
```

`NoInfer` leaves the types to the operation, so arguments that do not fit it are an error where they are written. An
`OperationDescriptor`, the type without them, is what an operation of a contract read at run time has: it takes any arguments,
and its result is an `OperationResult`.

**What a bundle holds.** A bundler that leaves out unused code keeps the operations an application imports as values, with the
codecs they use, and none of the others; `create…Client` refers to every operation of the API. In both cases the runtime's code
for forms, XML, event streams and file names is in the bundle only when one of these operations has such a body.
