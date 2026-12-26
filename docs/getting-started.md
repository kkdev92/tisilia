# Getting started

From an ASP.NET Core API to a typed TypeScript client: register the operations, export the contract, generate the client,
call the API. Every command below has been run against fresh `dotnet new webapi`, `dotnet new webapi --use-controllers` and
`dotnet new webapiaot` applications.

Requirements: .NET 11, Node 24, TypeScript 6. Every release so far is a pre-release: NuGet needs `--prerelease`, and the npm
runtime is installed at the version of the CLI that generated the client (`dotnet tisilia version` prints it).

## 1. Register the operations (server)

```text
dotnet add package Kkdev92.Tisilia.AspNetCore --prerelease
```

Minimal APIs:

```csharp
builder.Services.AddTisilia(o => o.ApiId = "weather-api");
var app = builder.Build();

app.MapGet("/weatherforecast", () => forecasts)
   .WithTisiliaOperation("weather.forecast");     // only registered endpoints become operations

if (app.Environment.IsDevelopment())
{
    app.MapTisiliaContract();                     // GET /__tisilia/contract (optional)
}
```

Controllers:

```csharp
[HttpGet]
[TisiliaOperation("weather.forecast")]
public IEnumerable<WeatherForecast> Get() => ...;
```

With `<ImplicitUsings>enable</ImplicitUsings>` (the templates' default) the package imports `Tisilia`,
`Tisilia.AspNetCore`, `Tisilia.AspNetCore.Bindings` and `Tisilia.AspNetCore.Codecs`; set
`<TisiliaImplicitUsings>false</TisiliaImplicitUsings>` to write the usings yourself. `AddTisilia` changes no JSON, CORS or
authentication setting: the contract describes the options the application already has.

What the API says about itself for OpenAPI — XML comments, `WithSummary`/`WithDescription`, `[Description]`, response
descriptions, validation attributes — becomes the contract's documentation: the Explorer shows it and the generated client
carries it as JSDoc ([Documenting the API](api-documentation.md)). The package turns on the XML documentation file the `///` comments travel
in, without the compiler's warnings about missing comments; a project that sets `GenerateDocumentationFile` itself keeps its
own setting.

## 2. Install the CLI

```text
dotnet new tool-manifest            # once per repository
dotnet tool install --local Kkdev92.Tisilia.Tool --prerelease
dotnet tisilia help
```

## 3. Export the contract

```text
dotnet tisilia export --project src/Api --allow-execute-project
```

`export` builds and starts the application (its startup code runs: migrations, hosted services), reads the endpoints and the
effective System.Text.Json options, writes `src/Api/tisilia.contract.json` and stops the application. It never listens on a
port, so a running development server does not get in the way, and it starts without the launch profile: pass what the
application needs at startup in the environment (`--environment` sets `ASPNETCORE_ENVIRONMENT`, Development by default).
It builds the Debug configuration, or the one `--configuration` names.
The application gets 120 seconds after the build (`--timeout <seconds>`) and is stopped after them; the contract file is
replaced only when the export succeeds. Problems are reported per operation with a code, a JSON pointer and a fix, and kept
in `src/Api/tisilia.contract.json.diagnostics.json`.

**Checking the committed contract.** With `--check`, `export` compares the contract file with what the application exports
now and writes nothing:

```text
dotnet tisilia export --project src/Api --allow-execute-project --check
```

It exits with 4 when they differ, and says what differs the way `diff` does, the documentation included. A contract that is
missing or that this version of the CLI does not read is out of date as well. The .NET assemblies of codec modules are left
out of the comparison: a build on another machine or in another configuration has other bytes, so the command names the
modules whose assemblies are another build and still exits with 0.

Startup work that needs what the machine running the command does not have — a database to migrate, a queue to listen to —
can be left out of the run. `TisiliaExportHostedService.IsExportMode` is true in an application that `export` or `doctor`
started, `TisiliaRunnerHostedService.IsRunnerMode` in one that `conformance` started. Both read the environment those
commands set, so they answer from the first line of `Program.cs`:

```csharp
using Tisilia.AspNetCore.Conformance;
using Tisilia.AspNetCore.Export;

var startedByTisilia = TisiliaExportHostedService.IsExportMode || TisiliaRunnerHostedService.IsRunnerMode;
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddTisilia(o => o.ApiId = "weather-api");
if (!startedByTisilia) { builder.Services.AddHostedService<QueueListener>(); }    // connects when the host starts

var app = builder.Build();
if (!startedByTisilia) { await MigrateDatabaseAsync(app.Services); }              // needs the database
```

Leave out only what the contract does not depend on. The endpoints, the JSON options and whatever else the export reads have
to be what they are when the application serves: with `EmitSemanticHashHeader` a server answers with the hash of its own
export, and a contract exported from an application that registered less has another.

## 4. Configure and generate

```text
dotnet tisilia init --contract src/Api/tisilia.contract.json --output src/web/src/api
dotnet tisilia generate --config tisilia.json
```

`init` writes `tisilia.json` with the default settings and takes the `apiId` from the contract. Paths in the
config are relative to it and may not leave its directory, so put it where both the contract and the output are below it
(the repository root). `--module-mode nodenext` targets Node ESM; the default `bundler` targets Vite, Nuxt and other bundlers
([A client the bundler compiles](conformance.md#a-client-the-bundler-compiles) shows a conformance run for one).

The output directory is owned by the generator (`tisilia.generation-manifest.json` records what it wrote): a file it did not
write is never overwritten, and a generated file you edited only with `--force`. A manifest `generate` cannot read — broken,
or written by a version of Tisilia with another format — stops it, `--force` included: delete the generated files and the
manifest, or generate into an empty directory. `dotnet tisilia check --config tisilia.json` compares the output with what
would be generated and exits with 4 when it is out of date — the CI step. Generated code compiles with `strict`,
`exactOptionalPropertyTypes`, `noUncheckedIndexedAccess`, `verbatimModuleSyntax`, `noUnusedLocals`, `noUnusedParameters`
and `erasableSyntaxOnly`.

**Type-checking optional members.** Enable `strict` and `exactOptionalPropertyTypes` in the TypeScript configuration that
checks your application and the generated client (`strict` alone does not enable `exactOptionalPropertyTypes`):

```json
{
  "compilerOptions": {
    "strict": true,
    "exactOptionalPropertyTypes": true
  }
}
```

This makes `name?: string | null` reject `{ name: undefined }` during type checking. An optional object member may be absent;
when present, it must hold a value the contract accepts. The runtime checks this even when the compiler option is off or
the caller is JavaScript. See [What the types say](#6-what-the-types-say) for omission and null, and
[Nuxt integration](nuxt.md#optional-members-and-type-checking) for Nuxt's configuration.

**What the hash covers.** The contract's `semanticHash` identifies what the API reads and writes: its operations, types and
codecs, and of each codec module the version and the exports. It leaves out the documentation and the files that implement a
module, so a published application answers with the hash of the contract exported from its project, whatever folder and build
configuration it runs from. Give a module another version when it comes to read or write a value differently (`ModuleVersion`
in its registration, `definitionVersion` in a portable definition): under the same version the hash stays the same, and the
contract guard cannot tell a client generated before the change. `dotnet tisilia diff` points out a module whose files
changed under the same version.

**Keeping the contract stable.** The contract pins the files of a module by path and digest, for `generate`, `conformance`
and the Explorer to check, so build the assemblies that implement your own codecs or behaviors reproducibly. Set
`<IncludeSourceRevisionInInformationalVersion>false</IncludeSourceRevisionInInformationalVersion>` and
`<EnableSourceLink>false</EnableSourceLink>` for local builds of that assembly and of the projects it references, for
example in a `Directory.Build.props` next to the solution: otherwise the .NET SDK writes the git commit into each assembly's
version and into its PDB's Source Link map, which a deterministic build hashes into the assembly, and since the PDB also
records the identity of every assembly it references, a commit in a referenced project changes the digest too. Either way
every commit changes the contract (`export` warns about each case). An assembly built without a PDB
(`<DebugType>none</DebugType>`) records no referenced assembly, so the projects it references no longer change it (its stack
traces then lack file names and line numbers). The C# compiler can also build such an assembly to different bytes from
the same source: it gives a lambda or method with an optional or `params` parameter that becomes a `Delegate`, a minimal API
route handler for example, a delegate type of its own, and numbers these types in an order that depends on its parallel
build. Give such parameters no default value and no `params` (in a route handler a nullable parameter is optional without a
default), or keep those handlers out of that assembly; `export` warns when the numbering can change. An assembly
also records the path it was built in, so export where the contract is maintained, or with `ContinuousIntegrationBuild=true`
(which normalizes the paths). It is compiled anew whenever a library it references changes (a package update included), so
export and generate again after such an update; the hash stays the same, and clients generated before it keep passing the
contract guard. In CI, `generate` and `check` against the committed contract need no export at all, and `export --check`
tells whether that contract is still the one the application exports. A patch of the .NET runtime does not change the
contract: a serializer profile names the runtime by major and minor (`11.0`), so a server keeps its hash when its runtime is
patched, and a machine with another patch exports the same contract.

**Line endings.** Git for Windows checks text files out with CRLF unless `.gitattributes` says otherwise (its installer sets
`core.autocrlf=true`, GitHub's Windows runners included). `generate` and `check` read CRLF as LF in the contract and in the
generated output, so such a checkout is up to date and needs no `--force`. Module scripts are different: the contract records
their bytes, so `codec install-additional` and `codec generate` write a `.gitattributes` (`-text`) beside theirs, and the
scripts of your own modules need the same — `export` warns about a script with CRLF line endings.

## 5. Call the API

```text
npm install @kkdev92/tisilia-runtime@<version>     # the version `dotnet tisilia version` prints
```

```ts
import { formatDateOnly } from "@kkdev92/tisilia-runtime";
import { createWeatherApiClient } from "./api/index.js";

const client = createWeatherApiClient({ baseUrl: "https://localhost:7001" });
const result = await client.weatherForecast();
if (result.kind === "response") {
  for (const forecast of result.data) {
    if (forecast === null) continue;          // see "null in collections" below
    console.log(formatDateOnly(forecast.date), forecast.temperatureC, forecast.summary);
  }
} else {
  console.error(result.kind, result);         // unexpected-response, codec-failure, transport-failure, timeout, …
}
```

The client is named after the `apiId` and has one method per operation. An operation that answers with a file or with events has
a second one, `reportsGetDownload` or `eventsReadSubscribe`, that hands them over as they arrive
([files](#7-what-is-not-supported-and-how-it-is-reported), [server-sent events](#server-sent-events)). A call never throws for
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

Options: `baseUrl` (required; may carry a path, `https://host/app`), `credentials` (`same-origin` by default),
`credentialProvider` (credential headers such as `Authorization`, asked for on every call), `headers` (non-credential headers
the operation allows), `signal`, `limits`, the [contract guard](#the-contract-guard) (`semanticHashHeader`,
`semanticHashHeaderPolicy`), and `transport: { fetch }` for another fetch implementation, a test double for one; a body it does
not give as a web stream is read whole and then checked against `maxBodyBytes`. Every method takes per-call overrides as its
second argument.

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

## 6. What the types say

| C# | TypeScript |
|---|---|
| `int`, `short`, `byte`, `float`, `double` | `number` |
| `long`, `ulong` | `Int64`, `UInt64` (bigint; `int64(…)` of a bigint, a string of digits or a safe integer) |
| `decimal` | `Decimal` (exact; `decimalFromString`, `formatDecimal`) |
| `Guid` | `Guid` (`guid("…")`) |
| `DateOnly`, `TimeOnly`, `DateTimeOffset`, `TimeSpan` | `DateOnly`, `TimeOnly`, `DateTimeOffset`, `Duration` (`parseDateOnly("2026-10-02")`, `formatDateOnly(…)` and the like; `dateTimeOffsetFromDate(new Date())` / `dateTimeOffsetToDate(…)` convert to and from a JS `Date`, which holds milliseconds) |
| `DateTime` | tagged UTC / Local wire / Unspecified, 100 ns ticks; no declaration required |
| `string`, `bool`, enums, records, classes, arrays, lists, dictionaries | `string`, `boolean`, `number` + a const object of members (or the names, below), interfaces, readonly arrays, `TisiliaMap` (`TisiliaMap.of([["key", value]])`; `get`, `has` and `entries()` as a `Map` has them) |
| a class with `[JsonDerivedType]`, a `union` | the union of the derived types, each with its discriminator; the union of the cases ([C# unions](#c-unions)) |

The other .NET types Tisilia supports — `Int128`, `BigInteger`, `Uri`, `IPAddress` and more — are in
[Additional codecs](additional-codecs.md).

**null.** System.Text.Json writes `null` for a reference member whenever the value is null, whatever its annotation, so
response members are `T | null` unless the profile enforces annotations:
`builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.RespectNullableAnnotations = true)` (controllers:
`AddJsonOptions`). A handler's own return value follows its annotation: `Item? (…) => …` and methods returning
`Item?` give `Item | null` (minimal APIs write the JSON `null`), controllers write a null value as 204 (a `no-content` case),
and code without annotations (`#nullable disable`) counts as nullable. A lambda that does not name its return type has the one
the compiler infers: `(int id) => items.GetValueOrDefault(id)` gives `Item | null`. The source generator reads that, because the
compiler writes it nowhere in the assembly. It runs in a project that references `Kkdev92.Tisilia.AspNetCore` itself; elsewhere
such a value counts as not null, so name the return type when it can be null. A result of a minimal API writes no body for a
null value (`TypedResults.Ok<Item?>(null)`, and `Created`, `NotFound` and `Json` in the same way): the contract has no response
without a body for it, and the client reads one as `unexpected-response` with the reason `undeclared-media`. Return the value
itself, or a result that has none, such as `TypedResults.NotFound()`. The JSON `null` that a `JsonElement` holds is a value,
`{ kind: "null" }`, also where the contract allows no null.

**null in collections.** The items of a collection and the values of a dictionary may be null whatever their annotation says,
because System.Text.Json has no option that refuses a null there: `List<string>` is `readonly (string | null)[]`. An
application that writes none where its code has no `?` says so once:

```csharp
builder.Services.AddTisilia(o => o.Collections.RespectNullableAnnotations = true);
```

`List<string>` is then `readonly string[]`, and `List<string?>` stays `readonly (string | null)[]`, in requests and in
responses. Whether the member that holds the collection may be null is still the setting above. The server writes what it
wrote before, so this is the application's word. `conformance` cannot check it, because it runs the converters and not the
handlers. A null that arrives all the same is a `codec-failure` whose `path` names the item (`/items/1`). A type with a `?`
inside is a model of its own, named with `OrNull` (`StringOrNullArray`, `PageOfStringOrNullResponse`). Turning the option on
changes the contract, so generate the clients again.

The annotation is read where the compiler records it: at a member, at a parameter, at the return type of a method, and at the
base type of a collection of your own (`class Tags : List<string?>`). A lambda that does not name its return type has the
annotations the compiler infers for it, also inside `TypedResults.Ok(…)`. Elsewhere:

- Items count as not null in a value that a handler passes to `Results.Ok(…)`, and in a type that only metadata names
  (`Produces<List<string>>()`), because neither has a place for the `?`. Where an item can be null, use `TypedResults.Ok(…)` or
  declare the return type: `Ok<List<string?>> () => …`.
- Items may be null, as without the option, in code without annotations and in a collection type that implements
  `IEnumerable<T>` itself.

XML bodies follow XmlSerializer whatever the option says.

**Leaving a member out.** A PATCH body often needs three states for a member: left out (leave it as it is), `null` (clear
it) and a value. A generic struct that holds whether the member was sent — an `Optional<T>` whose converter reads the
member's JSON into a present value, with a type info modifier that leaves the absent state out of responses — is declared
once:

```csharp
builder.Services.AddTisilia(o => o.PresenceWrappers.Add(typeof(Optional<>))); // its HasValue and Value
// other member names: o.PresenceWrappers.Add(typeof(Maybe<>), presentMember: "IsSpecified", valueMember: "Value")
```

A member of type `Optional<T>` is then the member `T`, optional in both directions: `Optional<string?> Name` is
`name?: string | null`, where leaving `name` out sends nothing, `null` sends null and a string sends the string. Export
asks each member's own converter whether it reads JSON null as a present value that holds null (only then does the member
take `null`), and refuses (SV19) a response member whose absent state System.Text.Json would write — leave it out with a
`ShouldSerialize` predicate that answers false for it, or `[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]`
— and a request member the server holds as present when the client leaves it out. A predicate decides over any ignore
condition, the member's or the options'; the program in `tests/oracle/ShouldSerialize` shows it. The declaration states
the rest: the converter reads the member's JSON as `T` with the same options, and writes a present value as its `T`. The
conformance suite holds the server to it, leaving members out, sending null and sending values in both directions. A
wrapper is a member's type: inside a collection, a dictionary or a body it is a converter like any other. A modifier
added with `WithAddedModifier` makes its resolver one the profile names (`TisiliaOptions.Resolvers`, SV16).

**Optional members in client code.** The same distinction applies to ordinary optional object members in generated request
models: `{}` omits a member, `{ name: null }` sends null, and `{ name: "Ada" }` sends a value. Null is permitted only when the
member's generated type includes `null`; optional does not mean nullable. A present member set to `undefined` is rejected
before an HTTP request is sent, with `kind: "transport-failure"`, `reason: "request-encoding"` and `undefined-not-allowed`
in the message. It is never silently omitted or changed to null.

When a form holds `undefined` for an unspecified value, leave the member out explicitly:

```ts
type Patch = { readonly name?: string | null };

function fromForm(name: string | null | undefined): Patch {
  return { ...(name === undefined ? {} : { name }) };
}
```

Here `undefined` omits `name`, while null remains null. Use `name ?? null` only when the contract permits null and sending
null has the intended application meaning; in a PATCH, clearing a value and leaving it unchanged can be different actions.

**Controllers and minimal APIs.** Controllers serialize with MVC's options (`AddJsonOptions`), minimal APIs with
`ConfigureHttpJsonOptions`. When the two describe types otherwise — another naming policy, other converters — a type both
serve is a model on each side, and the TypeScript name of MVC's has a number (`Order2Response`). One converter type with
other settings on each side (two `JsonStringEnumConverter`s with different naming policies) is reported (SV16): give both
sides the same converter settings.

MVC reads and writes a body with the first of its formatters that takes the type and the media type, and the contract follows
it. A `SystemTextJsonInputFormatter` or `SystemTextJsonOutputFormatter` that the application adds with options of its own
gives the bodies the form of those options. The contract cannot tell what another formatter makes of a type, such as the ones
that `AddNewtonsoftJson()` puts in the place of System.Text.Json's, or your own: the client sends and receives such JSON as
bytes, and export names the formatter (SV29). Leave `application/json` to System.Text.Json to have the values. A formatter for
a media type such as `application/vnd.example+json` alone, placed before MVC's, writes that one for a client that asks for
`application/json` too: override its `CanWriteType` so that it takes only the types it is for. Export warns as well where the
application replaces another part of MVC that decides over a value, and says what to declare: a model binder provider or a value
provider factory (SV30), and an `IClientErrorFactory` (SV34), whose type `[ProducesErrorResponseType(typeof(T))]` names. It does
not see what a result filter makes of a response.

**Names.** A model is named after its C# type and the direction it travels in: `OrderRequest` is what the server reads,
`OrderResponse` what it writes. An enum has one name for both. Types that would share a name are all named with the part of
their declaring type or namespace that tells them apart: `Orders.Item` and `Billing.Item` are `OrdersItemResponse` and
`BillingItemResponse`, and the `Response` records nested in the classes `CreateOrder` and `GetOrder` are
`CreateOrderResponse` and `GetOrderResponse`. Where no part does, one of them has a number: a type `Order` next to a type
`OrderResponse` is `Order2Response`. The order of the operations has no part in these names, so a new operation cannot make
one stand for another type. When it brings the second type of one name, both names change, and the compiler shows where the
client used the old one. The aliases of collections are named after the items (`OrderResponseArray`); several of the same
items, such as a `List<Order>` and an `Order[]`, are numbered in the order of their use.

**Enums.** An enum is a `number` in TypeScript (a `bigint` for a 64-bit base) with a const object of its members, whether
the server writes integers or names: `JsonStringEnumConverter` also reads integers and writes a value no member defines as
an integer, so the client keeps every value the server can send. An enum the server reads and writes by name alone —
`new JsonStringEnumConverter(namingPolicy, allowIntegerValues: false)` refuses an integer and refuses to write a value no
member defines — is a `number` as well, and the client sends nothing for a value that has no name. It can be held by its names
instead:

```csharp
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(
    new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false)));
builder.Services.AddTisilia(o => o.Enums.Default = EnumDomain.Names); // or o.Enums.Add(typeof(Status), EnumDomain.Names)
```

```ts
export type Status = "draft" | "published";
export const Status = { Draft: "draft", Published: "published" } as const;
```

The client sends exactly the names the server writes and refuses any other value; two members of one value share the name
the server writes for it. A route, query, header or form value is written as the C# member name, which is what
`Enum.TryParse` binds. An enum that cannot be held by name keeps its integers, with a warning (SV49): one whose converter
reads integers, a `[Flags]` enum, and, when the declaration names it, one System.Text.Json writes as an integer.
`o.Enums.Add(typeof(T), EnumDomain.Values)` keeps one enum's integers under a `Names` default. The program in
`tests/oracle/EnumNames` shows what the converter does in each case.

One enum can have several forms on the wire. A member's own converter may write names where the type is written as an integer, or
other names, and System.Text.Json writes the keys of a dictionary by name in either case: the name `[JsonStringEnumMemberName]`
gives, else the C# name, which `DictionaryKeyPolicy` changes on write and not on read. The client then has a const object for each
set of names, such as `Status` and `StatusName`.

**DateTime.** No declaration is required. The builtin `datetime` scalar generates
`DateTime = DateTimeUtc | DateTimeUnspecified | DateTimeLocalWire`. `parseDateTime(text)` reads `Z`, a numeric offset,
or no suffix into the corresponding tagged record, retaining all seven fractional digits in `bigint` ticks.
It never uses the browser's time zone or a JavaScript `Date`. JSON with a numeric offset becomes Local in the server's zone;
HTTP route/query/header inputs with an offset become UTC under ASP.NET Core's `AdjustToUniversal` binder.
A response is decoded by its own suffix, so both behaviors remain visible. Minimal API DateTime form fields are also supported:
scalar form parameters use `AdjustToUniversal`, while model members use invariant `IParsable<DateTime>` and convert zoned
input (including `Z`) to the server local zone. Form mapping is independent of JSON Kind declarations.

`o.DateTimes.Default` and `o.DateTimes.Add(typeof(T), "Member", …)` optionally narrow the wire to `Utc`, `Unspecified` or
`Local`; `Mixed` restores the union for a member under a narrowed default. For a member that is a collection or a dictionary, the
declaration holds for its items, values and keys. A declaration also holds where the member of an MVC query model or of an
`[AsParameters]` type is a parameter, and export warns about one that names a member the type does not have. A fixed `Local`
HTTP declaration remains invalid.
These settings never change application values or serializer settings. Custom converters still need their own binding.
Server-written local range extremes can be read, but values whose UTC instant is outside years 1–9999 cannot be sent back
through the STJ reader.

**DateTime dictionary keys.** A server's dictionary compares DateTime keys by their ticks, ignoring Kind, and System.Text.Json
converts a key written with an offset to the server's own time. Keys the client writes differently can therefore be one key
on the server, which then keeps the last value without an error. The client refuses keys with the same ticks, and two keys of
one instant written with different offsets. For the other keys with an offset, declare the time zone the server runs in:

```csharp
builder.Services.AddTisilia(o =>
{
    o.ApiId = "orders";
    o.DateTimes.ServerTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
});
```

The contract then carries the zone's UTC offsets for the instants from 1900 to 2199, read from .NET itself, and the client
refuses exactly the keys that the server reads as one: the repeated hour when daylight saving time ends turns
`2026-10-25T02:30:00+02:00` and `2026-10-25T02:30:00+01:00` into one key in Berlin. Without the declaration, and for keys
outside those years, the client sends several keys that include one with an offset only when no time zone can make two of
them one key — such keys more than 28 hours apart, and more than 14 hours from the keys without an offset, since .NET
offsets are at most 14 hours. A single key is always sent. The offsets come from the zone data of the machine that exports
the contract, and Windows and Linux describe the history of some zones differently: export with the zone data production
uses, and export again when it changes. Outside Development the application logs a warning when its own zone has other
offsets than the declared one, and `tisilia doctor` reports both zones.

### C# unions

A `union` is the union of its cases in TypeScript, and its value is that of the case, with nothing around it:

```csharp
[JsonNumberHandling(JsonNumberHandling.Strict)]
public union Reading(int, string, Measurement);

public sealed record Measurement(double Value, string Unit);
```

```ts
export type ReadingRequest = number | string | MeasurementRequest;

await client.readingsCreate({ body: 42 });
await client.readingsCreate({ body: { value: 21.5, unit: "°C" } });
```

System.Text.Json writes the case that a union holds and does not say which one it is. The kind of the JSON has to tell it: a
number, a string, `true` or `false`, an array, or an object. Export refuses a union where it does not, and names the cases
(SV03):

- Two cases are objects, as in `union Pet(Dog, Cat)`, or two are strings, as in `union Due(DateOnly, string)`. Make the cases
  derived types of one class, with `[JsonDerivedType]` and a discriminator for each, or give the union a converter of its own
  and a [paired codec](paired-codecs.md).
- One case is a number and another a string, in a union that the server reads. The JSON options of ASP.NET Core read a number
  from a JSON string as well, so the server answers every string with 400. With `[JsonNumberHandling(JsonNumberHandling.Strict)]`
  on the union, as above, its numbers are JSON numbers alone. On a member of that type the attribute has no effect.
- A case is a union itself, or any JSON value, such as a `JsonElement`.
- A case has a converter of its own, or the union has a type classifier, and the server reads the union. A response may have
  such a union.

The values of the cases have to differ in the client too. An `Int128` is a string there, so `union Amount(Int128, string)` is
refused. So is an object with a member `kind` beside a `DateOnly` or another value that has a `kind` in the client. Under
`ReferenceHandler.Preserve`, a union with a case that is written with `$id` is refused (SV20).

A union that holds nothing, such as `default(Reading)`, is written as `null`. A request that leaves out a member of that type
makes one. Where this can happen, declare the member as `Reading?` or give the union a case that may be null (`string?`): the
client reads a null that the contract does not have as a `codec-failure`.

## 7. What is not supported, and how it is reported

Finite raw/file uploads, scalar/complex form binding, buffered/incremental downloads, typed SSE and the XML bodies of MVC's
XmlSerializer formatters are supported (examples below). A body that another MVC input or output formatter reads or writes
(DataContractSerializer, a custom formatter, the JSON ones of `AddNewtonsoftJson()`), or an XmlSerializer body whose type has a
form the client does not write or read ([XML bodies](#xml-bodies)), is exported as binary content of that media type with a
warning that names the reason: the client sends the bytes it is given and receives the bytes the server writes, and the contract
does not describe their shape. A minimal API reads and writes models as JSON only, so a model body declared with another
format there is diagnosed, as is a body no formatter reads.

Recursive forms, and form dictionaries of models or with keys other than strings, integers and Guids are diagnosed. A parameter bound by custom code — an MVC `[ModelBinder]`, or a minimal API parameter bound by its type's
`BindAsync` (`IBindableFromHttpContext<T>`) — is exported as declared (below) and diagnosed without a declaration. MVC form models, strings, enums, numbers, dates and times, Guids, booleans and
files are supported. A route, query, header or form value of a type the server reads with its own `TryParse`, `IParsable<T>` or (MVC)
`TypeConverter`, which no codec describes, is exported as text with a warning (SV30): the client sends any string, and the
server answers the texts its parser refuses. A paired registration of the type whose `ParameterGrammarId` names the grammar
of the text that parser reads (the request codec's canonical text) makes it a typed value the client checks. MVC's ApiExplorer describes such a controller parameter as a string; export
reads its own type. A handler that returns `Results.Ok(value)` or an `IActionResult` without response metadata is
described from its return paths ([below](#responses-read-from-the-handler)); a path the source does not fix is diagnosed
with its place. `TypedResults.Json(value, options)` is supported with `WithTisiliaJsonOptions<T>`; undeclared dynamic
options remain diagnosed.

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
[an operation](#operations-as-values) without a client.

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

### Responses read from the handler

A minimal API handler that returns `IResult` and an MVC action that returns `IActionResult` or `ActionResult` declare no
response types: the result they return decides at run time what is written. `ActionResult<T>` names one response, T with 200,
and not the `NotFound()` of another path. Kkdev92.Tisilia.AspNetCore carries a source generator that reads, at build time,
the handlers of the operations a project registers, and export describes each return path the way the typed declaration
would:

```csharp
app.MapGet("/todos/{id}", async (int id, TodoDb db) =>
        await db.Todos.FindAsync(id) is { } todo ? Results.Ok(todo) : Results.NotFound())
    .WithTisiliaOperation("todos.get");     // 200 with a Todo, and 404 without a body
```

- **Minimal APIs.** A path is the TypedResults type its call creates — `Results.Ok(todo)` creates `Ok<Todo>`, as
  `TypedResults.Ok(todo)` does, and `Results.Ok(null)` creates `Ok` — described by that type's own metadata. The results
  that publish none are described by what they write: `Unauthorized()`, `StatusCode(…)` with a constant, `Problem(…)` and
  `ValidationProblem(…)` (application/problem+json; 500 and 400 unless a constant status code says otherwise),
  `Text(…)`/`Content(…)` (text/plain unless a constant content type says otherwise), `Json(value)` without options (the
  endpoint's JSON options) and `Empty`.
- **Controllers.** A path is what `[ProducesResponseType(typeof(T), status)]` declares, with the static type of the value
  the helper receives: `Ok(todo)`, `NotFound()`, `CreatedAtAction(…, todo)`, `StatusCode(…)`, `Problem(…)`,
  `ValidationProblem(…)`, `Content(…)` and the others of `ControllerBase`. Under `[ApiController]` a bodyless 4xx is a
  ProblemDetails, as for a declared one. In an `ActionResult<T>` action, the value itself (`return todo;`) and `Ok(todo)` are
  T with 200. An action that returns `IResult`, `Results<…>` or a TypedResults type is described as a minimal API, with the
  JSON options of minimal APIs and without the ProblemDetails of `[ApiController]`: such a result writes itself.
- **Return paths.** Every return statement counts, through `?:`, switch expressions and `async` bodies; a `throw` writes
  no response of its own, and a lambda or local function written inside the handler returns from itself.
- **Declared responses.** Declare every response, or only the failures. Declared failures, such as the `ProducesProblem` of
  a group, are added to what the source shows. A declared success makes the declarations the whole answer: export describes
  what they say, and a warning (SV34) names each response that only the source shows. A status code declared without a type
  has the body that the source shows.

As with a declared type, the body is described by its static type: System.Text.Json writes an instance of a derived class
with its own members, which the client ignores. MVC writes a value passed to `Ok(value)`, `CreatedAtAction(…, value)` or
`StatusCode(status, value)` with the value's own type, whatever the action declares — also `ActionResult<Shape>` and
`[ProducesResponseType<Shape>]` — so a polymorphic type loses its discriminator there: export refuses such a response
wherever it reads the source. Return the value itself from an `ActionResult<T>` action (`return shape;`), which MVC writes
with the declared type. The handler is found by
the operation id written as a constant — `WithTisiliaOperation("id")` on the Map call, or `[TisiliaOperation("id")]` on
the action, method or lambda — and export checks that the endpoint runs the handler the source declares it for.

A path the generator cannot read leaves the operation undescribed, and SV34 names it with its place
(`Endpoints/Todos.cs(14,9)`): a result held in a variable or returned by a method of the application, a value passed as
`object`, an anonymous type or a tuple, a status code or content type that is not a constant, `Json(value, options)`, a
file, a redirect, an authentication result, `Ok(null)` in MVC (written as 204), a `ControllerBase` helper the controller
overrides, and a builder the Map call does not create in the same expression. Declare the responses of that operation, the
success too, with `.Produces<T>()` / `[ProducesResponseType]`, or return a typed result. In an `ActionResult<T>` action the
path is a warning: the contract has T and the responses of the other paths.

The generator runs in the compiler of each project that references the package itself, reads only the handlers of
registered operations, executes nothing, and adds one internal class, `Tisilia.Generated.TisiliaResponseInference`, with
what it read; the source positions in it are relative to the project. Handlers in a project that references only
Kkdev92.Tisilia.Abstractions are not read, and the diagnostic says so.

An application that writes a body into empty failures itself, as `UseStatusCodePages` does, declares what it writes: the
source shows `NotFound()` without a body, and `.ProducesProblem(404)` adds the ProblemDetails.

### Failures every operation shares

An API whose operations share their failures — a ProblemDetails for 400, 404 and 409 everywhere — declares them once, with
ASP.NET Core's own metadata: `ProducesProblem` on a route group for minimal APIs, and a global
`ProducesResponseTypeAttribute` filter for controllers.

```csharp
var api = app.MapGroup("/api").ProducesProblem(400).ProducesProblem(404).ProducesProblem(409);

builder.Services.AddControllers(o =>
    o.Filters.Add(new ProducesResponseTypeAttribute(typeof(ProblemDetails), 404, "application/problem+json")));
```

Every operation under the declaration has those cases beside its own: the generated client reads such a response as a
`kind: "response"` result whose `data` is the ProblemDetails, instead of `unexpected-response`, and a `ProblemHttpResult` a
handler returns is described by them. A handler that returns nothing keeps its 200 without a body.

**Validation.** Where ASP.NET Core validates the arguments, it answers one that breaks a rule such as `[Range(1, 100)]` with a
400 of its own, before the handler runs. The types of the client do not hold the rules, so a call can get this answer. Declare
it like the failures above:

- a controller with `[ApiController]`: `[ProducesResponseType<ValidationProblemDetails>(400)]` on the action or the controller,
  or the filter with `typeof(ValidationProblemDetails)`;
- a minimal API with `AddValidation()`: `ProducesValidationProblem()` on the endpoint or its group, and
  `builder.Services.AddProblemDetails()`. Without this service ASP.NET Core writes the answer as `application/json`, and
  `ProducesValidationProblem()` declares `application/problem+json`.

MVC also requires each member of a reference type without `?`, such as `string Name`, unless
`SuppressImplicitRequiredAttributeForNonNullableReferenceTypes` is set. The serializer does not ask for it, so the client has
`name?: string`, and a body without it gets this answer when the type gives the member no value of its own. With
`public required string Name` the client has `name: string`.

A 400 of your own type can stand beside it, because the client tells `application/json` from `application/problem+json`. In a
controller, write both attributes on the action then: ASP.NET Core ignores a declaration of the controller or the filter for
a status code that the action declares.

`tisilia doctor` lists the operations that lack it (`validationGaps`).

### Custom resolvers and type info modifiers

A resolver other than the reflection resolver — a hand-written `IJsonTypeInfoResolver`, or the reflection resolver with type
info modifiers (`WithAddedModifier`) — changes the contracts System.Text.Json builds, so export refuses it until the profile
names it (SV16). A `ResolverRegistration` recognizes the instance, names the module and the .NET export that implement it,
and says what it changes in a non-secret `SettingsText`, which the contract hashes. `WithAddedModifier` returns an instance
of an internal type, so keep the one the application creates and recognize it by reference:

```csharp
IJsonTypeInfoResolver? conventions = null;
builder.Services.ConfigureHttpJsonOptions(o =>
{
    conventions = (o.SerializerOptions.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver()).WithAddedModifier(JsonConventions.Configure);
    o.SerializerOptions.TypeInfoResolver = conventions;
});
builder.Services.AddTisilia(o => o.Resolvers.Add(new ResolverRegistration
{
    Matches = resolver => ReferenceEquals(resolver, conventions),
    Id = "shop.resolver.conventions",
    ModuleId = "shop.json",
    DotnetExport = nameof(JsonConventions),
    // the assembly that holds the modifier, at its path below the content root (the contract pins it by digest)
    Artifacts = [new(ArtifactTarget.Dotnet, "bin/Release/net11.0/Shop.Json.dll", Bytes: () => File.ReadAllBytes(typeof(JsonConventions).Assembly.Location))],
    SettingsText = "JsonConventions.Configure: members of Optional<T> are written only when present",
}));
```

A modifier that sets a member's `ShouldSerialize` decides whether System.Text.Json writes the member: the member's
`[JsonIgnore(Condition = …)]` and the options' `DefaultIgnoreCondition` no longer apply to it. Export refuses such a predicate
(SV19) until a `BehaviorRegistration` of kind `ShouldSerialize` describes it, except on a presence wrapper member, where it
leaves the absent state out. A modifier that sets `ShouldSerialize` to null on a member with a `[JsonIgnore]` condition removes
the condition, and the member is always written. The program in `tests/oracle/ShouldSerialize` shows each case.

The source-generated contexts ASP.NET Core inserts itself (problem details, OpenAPI, the Identity endpoints) need no
registration, nor does an application's own source-generated `JsonSerializerContext`, which the contract records as it is.
Neither does a `JsonNamingPolicy` of your own: the contract has the names it gives, and its type. An encoder made with
`JavaScriptEncoder.Create(…)` decides only what is escaped, which a client reads as the same text; export refuses a class
derived from `JavaScriptEncoder` (SV16).

### Custom binding declarations

Tisilia cannot see what a type's `BindAsync` or an MVC model binder reads, so it exports such a parameter as you declare it:

```csharp
builder.Services.AddTisilia(o =>
{
    o.CustomBinding
        .BindAsync<PageRequest>(reads => reads.Query<int>("page").Query<int>("size", optional: true))
        .BindAsync<Tenant>(reads => reads.Header<string>("X-Tenant"))
        .BindAsync<CurrentUser>(reads => reads.NotFromRequest())          // claims, features: not part of the contract
        .ModelBinder<CsvBinder>(reads => reads.Query<string>(RequestReads.ModelName));
});
```

Each declared value is a route, query or header parameter of a builtin scalar type (or an array or list of one). The client
writes the scalar's canonical text; the application's code parses it, so its binder carries the server acceptance
`server-parsed`. `RequestReads.ModelName` (namespace `Tisilia.AspNetCore.Bindings`) stands for the name a model binder binds
under (the parameter name, or `[ModelBinder(Name)]`). Where the route has a parameter of that name, a binder is given its
value and not the one of the query string, and so is the declared one. A declared route value must be a single parameter of the
route. The binders that `MvcOptions.ModelBinderProviders` supplies for a type are declared in the same way.

`tisilia doctor` (below) with `--allow-execute-binders` calls every declared binding with a request that records
the query values, headers, cookies, body and form it reads (and, for a model binder, the names it asks its value provider for),
and reports a read outside the declaration as a blocker; the declared route values are supplied, not recorded. This runs the
binding code, which may use the application's services: run it with isolated settings.

What the request pipeline reads outside an endpoint's parameters — a middleware or an endpoint filter that reads an
idempotency key or `If-Match` — is declared the same way on the endpoint, or on its group:

```csharp
var orders = app.MapGroup("/orders")
    .WithTisiliaRequestReads(reads => reads.Header<Guid>("Idempotency-Key").Header<string>("If-Match", optional: true))
    .WithTisiliaRequestHeaders("Accept-Language");
```

Each read is a typed parameter of every operation under it (`client.ordersCreate({ "Idempotency-Key": guid("…") })`), with
the server acceptance `server-parsed`. A route value that no handler takes, such as the tenant of `/{tenant}/orders`, is
declared the same way (`reads.Route<string>("tenant")`); export refuses a route with one that nothing declares. A value that a
parameter of the handler binds as well is one parameter in the client, and a required one where either of the two needs it:
declare the read with the type of that parameter, or as a `string`. `WithTisiliaRequestHeaders` allows headers a caller passes through without a type:
the client's `headers` option (`client.ordersList(args, { headers: [["accept-language", "ja"]] })`) and the headers the Nuxt
module forwards during SSR. A header a browser cannot set or a credential header (the credential provider supplies those) is
refused (SV32), and one that is a parameter of an operation comes from its arguments there. Both also apply to the builder `MapControllers` returns.

### Models of a controller action

A model that a controller action reads from the query string, headers or the route is one parameter of the client for each of its
members:

```csharp
public sealed record Search(string? Text, string Sort = "name", int Size = 20);

[HttpGet("/orders")]
[TisiliaOperation("orders.find")]
public ActionResult<Order[]> Find([FromQuery] Search search) => …;
```

```ts
await client.ordersFind({ Text: "tea", Size: 50 });
```

**Which members are required.** MVC starts a model with its initializers, or with the defaults of a record's parameters, sets the
members that the request has, and validates the result. The client asks for a member where the server answers a request without it
with 400: with `[BindRequired]`, and under `[ApiController]` where the value that the model starts with fails its validation
attributes. A non-nullable reference type has a `[Required]` of its own.

| member, under `[ApiController]` | in the client |
|---|---|
| `string Sort = "name"`, `[Range(1, 100)] int Size = 20` | may be left out: the model starts with a valid value |
| `int? Page`, `List<int> Ids = []` | may be left out: null and an empty list are valid |
| `[ValidateNever] string Code = null!` | may be left out: MVC does not validate it |
| `string Sort = null!`, `[Required] int? Shop`, `[MinLength(1)] List<int> Ids = []` | required: the value it starts with is not valid |
| `int Size` | required: the server takes 0, but nothing says that the application means it. Declare `int?`, or a record's parameter with a default |

A parameter of the action itself follows the same rule, but MVC validates null for it, or an empty collection, and takes its
default only after that. The contract names the defaults of parameters, those of a record too. The value of an initializer is
code, which the contract does not name.

**The names of the members.** MVC reads a model under the prefix that its binding names: `f.Size` for
`[FromQuery(Name = "f")]`. Without one it takes the name of the action's parameter as the prefix when a key of the request starts
with it, and no prefix otherwise. The client sends `Size`. It sends `search.Size` where a value of the operation is itself named
`search`, and where another parameter has the name `Size` too, because MVC would give one text to both. In that last case MVC
still does so for a request without a value of the model; export warns about it (SV30), and a prefix in the binding ends it.
A model that is a property of the controller always has a prefix, the property's name unless its binding names another. Members
that MVC does not set are not parameters: those with `[BindNever]`, those outside `[Bind("…")]`, and a value, a string or an
array without a public setter.

### Form fields and files

```csharp
app.MapPost("/forms", ([FromForm] string title, [FromForm] long id) => new { title, id })
    .Accepts<IFormCollection>("application/x-www-form-urlencoded")
    .WithTisiliaOperation("forms.create");
app.MapPost("/files", (IFormFile file) => SaveFileAsync(file))
    .WithTisiliaOperation("files.create");
```

```ts
import { int64 } from "@kkdev92/tisilia-runtime";

await client.formsCreate({ body: { title: "日本語", id: int64("9007199254740993") } });
await client.filesCreate({ body: { file: { fileName: "report.bin", bytes: new Uint8Array([0, 255]) } } });
```

The client sends a form as a media type that the endpoint accepts. Where the endpoint takes both or names none in `[Consumes]` or
`Accepts<T>`, that is multipart for a form with a file and for a controller, and URL-encoded for the other forms of a minimal API.
Export refuses an endpoint that takes no form, or only URL-encoded ones where the form has a file, because the server would answer
every request with 415 (SV29). A minimal API answers a request without a body with 400, and a URL-encoded form without a field
has none, so its form is multipart when every field may be left out. If such an endpoint accepts URL-encoded forms alone, send
at least one field. Send one as well for a parameter whose type is a class and not nullable, when all of its members may be left
out: the handler would get null without one, and the generated type cannot say that any of them is enough.

ASP.NET Core protects a minimal API's form endpoint by where a request comes from. A request from the application's own
origin, and one without `Sec-Fetch-Site` and `Origin` headers (a client outside a browser), reach the handler; a request from
another origin is answered 400 unless the endpoint's CORS policy names that origin and allows credentials, so a browser client
served from another origin needs such a policy. An application that also adds the antiforgery middleware
(`app.UseAntiforgery()`) validates its token instead: supply the configured token header through `credentialProvider` and the
matching cookie through Fetch credentials (browser) or the server credential provider. Tisilia never disables either.
Use `IFormFileCollection` for multiple files. In a minimal API it receives every file part of the request, whatever its
name — as a parameter and as a model member alike — so it must be the operation's only file field (including files inside
nested models); in a controller action it receives the files of its own name, ignoring case. Files require a non-empty filename without quotes, control characters or path separators. Optional fields use
omission, not null; repeated scalar fields use arrays. MVC's blank-to-null string binding rejects blank strings before sending.
A text of a multipart form cannot begin with U+FEFF: the server takes that character for a byte order mark and drops it, so the
client refuses the text before sending.
The complete encoded request, including multipart headers/boundaries, is bounded by `maxBodyBytes`; file bytes are copied before
credentials are awaited. Forms use deterministic encoding so previews and Nuxt identities describe the actual request.

A `[FromForm]` array parameter of a minimal API, such as `string[]` or `int[]`, receives every value sent under its name, and
an empty array when none is sent.

Nested Minimal API form models use their actual form names as keys in the generated body:

```ts
await client.formsCreate({ body: {
  "title_text": "日本語", "Details.Id": int64("9007199254740993"),
  "Details.Tags": ["one", "two"], Mode: 9007199254740993n,
} });
```

Here `[DataMember(Name = "title_text")]` renames the form member. A form name may contain `.`, `[` or `]`; it is sent as
exactly that key. `[IgnoreDataMember]` excludes ordinary properties;
JSON naming policies and JSON ignore attributes do not change form names. A model is a class or a struct with one public
constructor; a struct may also have none. A nullable struct is diagnosed: the server reads it from one value, so it would be null
whatever members the form has.
Writable properties and constructor parameters can nest finite models and collections of models.
Constructor parameters are required by the framework even when a C# default exists. Nested required leaves are required by the
client even when their containing property is nullable. Recursion, two members that produce the same key
(a member named `A.B` next to member `A`'s `B`) and custom parsers are diagnosed.
`generate` runs none of your code: it reads the contract. `export` runs in the application, and for a model of a controller it
does what MVC does before the first field arrives: it creates the model with its public constructor without parameters, if it has
one, and reads its properties, to see which members may be left out. It calls no setter.

A `Dictionary<TKey, TValue>`, `IDictionary<TKey, TValue>` or `IReadOnlyDictionary<TKey, TValue>` with a string, integer or
Guid key and a scalar, enum or additional-codec value is a `ReadonlyMap` in the generated body, written as `Labels[key]`
(a root dictionary parameter as `[key]`):

```ts
await client.formsCreate({ body: { Labels: new Map([["color", "blue"], ["size.cm", "42"]]) } });
// Labels[color]=blue&Labels[size.cm]=42
```

ASP.NET Core reads a key up to its first `]` and gathers keys ignoring case, merging the values of keys that differ only
in case, so the client refuses a key with `]` and keys that differ only in case before sending. A dictionary must have at
least one entry; omit an optional one instead.

Model collection properties use indexed keys such as `Details.Tags[0]`. This also supports string arrays inside models.
An indexed collection must contain at least one item: an empty array would vanish from the form and change its meaning;
omit an optional property to use the server's omission behavior. Enum fields use their exact domain in TypeScript (the
integers, or the names of an enum held by name), write CLR member names (independent of JSON aliases), and preserve 64-bit values. MVC refuses undefined enum values before sending;
defined flags combinations work.

MVC reads form values with the request culture (`FormValueProviderFactory`), so a client cannot know which decimal
separator or calendar the server applies. Tisilia writes MVC numbers and dates in a form that every culture reads as the same
value or refuses: digits with a leading `-`, a fraction as an integer mantissa with a negative exponent (`1.5` → `15E-1`,
`1.50` → `150E-2`), a whole `double` written out in full, ISO date-times, and a `DateOnly` with a time
(`2026-10-08T00:00:00`, which no non-Gregorian calendar reads as one of its own dates). A culture whose signs carry a
direction mark (Arabic, Persian, Hebrew and others; 57 cultures on .NET 11) refuses negative numbers and fractions with 400;
no culture binds another value. Minimal APIs read form values with the invariant culture and get the usual canonical text.
Minimal API form values of the additional codec types (`Int128`, `Uri`, `IPAddress`, …) are written as the same text as
those types' route and query parameters; see [Additional codecs](additional-codecs.md).

An MVC `[FromForm]` model is one object in the generated body, named by the model's prefix — `[FromForm(Name)]` or
`[Bind(Prefix)]` when set, else the parameter name:

```csharp
[HttpPost("/orders")]
[TisiliaOperation("orders.create")]
public ActionResult<string> Create([FromForm] Order order, [FromForm] string note) => order.Name;
```

```ts
await client.ordersCreate({ body: { order: { Name: "日本語", Lines: [{ Id: int64("1") }] }, note: "n" } });
// order.Name=…&order.Lines[0].Id=1&note=n
```

MVC reads a model under its explicit prefix, else under the parameter name when some key starts with it, else at the root;
the client always writes the prefix, so a model that the request has never reads a sibling field's keys. Its members follow MVC's
model metadata:
a record's constructor parameters, the bindable properties under their `[FromForm(Name)]` or `[ModelBinder(Name)]` names,
without `[BindNever]` members or those outside `[Bind("…")]`. Its members are required as those of
[a query model](#models-of-a-controller-action) are, except that a value type which starts as 0 is required only with
`[Required]`. MVC makes the model for every request and validates it, so `order` is required where one of its members is. For a
model inside it that holds only where `order` starts with one: when `Address` has a required `Street`, the member
`Address Address = new()` is required, and `Address? Address` may be left out. Collections of models use indexed names;
collections of values repeat the name. A
member with another request binding source, such as `[FromQuery]`, is diagnosed: MVC reads it under the model's prefix
(`order.Page` in the query), which is not the name its API description gives. So is a member with its own `[ModelBinder]`.

Complex collections group each item's fields under an array. Constructor-bound complex arguments group their own fields:

```csharp
app.MapPost("/orders", ([FromForm] Order value) => value)
    .WithTisiliaOperation("orders.create");
public sealed record Order(List<Line> Lines);
public sealed record Line(long Id, Detail Details);
public sealed record Detail(string Label, string[] Tags);
```

```ts
import { int64 } from "@kkdev92/tisilia-runtime";
await client.ordersCreate({ body: { Lines: [
  { Id: int64("9007199254740993"), Details: { Label: "日本語", Tags: ["one", "two"] } },
] } });
// Lines[0].Id, Lines[0].Details.Label, Lines[0].Details.Tags[0], ...
```

Arrays, `List<T>` and the standard enumerable/list/collection interfaces work for model members; nested collections of
models work too. A root `List<T>` parameter is supplied under its argument name (`body: { values: [...] }`) but writes
`[0]`, `[1]`, or `[0].Id` without that name on the wire. Complex array parameters follow the same root mapping.
Each object must emit at least one field. Empty objects, empty indexed collections and sparse arrays are rejected before
credentials or network access because ASP.NET Core stops at the first missing collection index.
The request uses one byte budget across all nested fields and files. Explorer can add/remove nested rows, choose files and
copy a client snippet with typed scalar constructors. Keep the application's antiforgery and form-size policies configured.

Single `IFormFile` properties work inside model collections. Use `IFormFileCollection` for all files (at the endpoint root or
on a model, as the only file field); use `IReadOnlyList<IFormFile>` for named file collections on a non-collection model.
An `IFormFileCollection` inside a model collection is diagnosed: each item would receive every file. File-list members inside model collections are also diagnosed: the .NET converter reports an empty list as found,
so the surrounding collection cannot terminate. Other file collection shapes remain diagnosed instead of silently submitting files under names the framework does not bind.

### XML bodies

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

### Server-sent events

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

### Endpoint-specific JSON settings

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

Use `tisilia doctor --project ./MyApi --allow-execute-project --format json --output doctor.json` before export. It reports
each selected operation, grouped causes, effective DateTime declarations, and selected/analyzed/unanalyzed counts. The
`readiness` of an operation says what it needs:

| readiness | the operation |
| --- | --- |
| `supported` | can be exported |
| `requires-declaration` | has a response that its endpoint metadata does not describe: declare it |
| `unsupported-feature` | uses something the contract cannot describe as it is; its causes name it and the fix |
| `invalid-contract` | has a description that the contract's schema refuses, or an id used twice |
| `analysis-incomplete` | could not be analyzed |

`exportSucceeds` says whether `export` writes the contract. Documentation for an id the contract does not have, or a type two
operations read with different settings, stops it although each operation is `supported`: such a cause lists the operations it
names, or none.

Each converter that serializes types without a binding is listed once (`unboundConverters`), with those types, the operations
they reach and the fix — a factory with every closed type it creates, which one `AddPairedFactory` binds, and a generic
converter (``Converter`1[T]``) with every type its closed forms serialize. The paired registrations without the delegates
conformance runs need are listed once per converter (`conformanceGaps`), with the delegates they lack: `Project`, which
projects the values the server reads, `Construct`, which builds the values it writes, and, when the registration names
oracle exports, `Oracle`, which compares two values built by `Construct`. Export and the generated client do not need
these delegates, so this is no blocker and does not change the exit code. Nor is an operation whose arguments ASP.NET Core
validates and whose responses do not have [the 400 it answers then](#failures-every-operation-shares): these are listed once
for controllers and once for minimal APIs (`validationGaps`), with the way to declare it. The
report is written to `--output` (next to the project without it); with `--format json` and `--output`, stdout carries a
summary of it rather than the same JSON again — the counts, how many operations have each readiness, how many causes
and operations each reason has, how many types and operations each unbound converter and each conformance gap has, and how
many operations each validation gap has (`tisilia.doctor-summary`). Exit 0 means
metadata is supported, 3 means blockers, and 6 means startup/metadata analysis is incomplete. HTTP remains unobserved. The command
executes application startup (and, with `--allow-execute-binders`, the declared binding code), so run it with isolated settings;
the flags are not a sandbox. Strict export writes no partial contract.

The contract, Codec ABI, portable DSL, configuration and conformance formats use version 0.1.
Export and generate with the same Tisilia version. After a format change, re-export the contract and regenerate clients and evidence;
replacing version strings does not migrate existing artifacts.

Native AOT and trimmed applications (`dotnet new webapiaot`) are supported: their source-generated `JsonSerializerContext` is
recorded in the contract with what decides its execution path, and `export` runs the application under the JIT
(`dotnet run`), so the published binary is not needed. A type the context does not list is reported by the export, as it
would fail when the endpoint is called — add `[JsonSerializable(typeof(T))]`. The published application sends the header of
[the contract guard](#the-contract-guard) only from the exported contract (`ExportedContracts`).

## 8. Troubleshooting

| message | what to do |
|---|---|
| `config apiId 'a' does not match the contract's apiId 'b'` | the config points at another API's contract; fix `contract` or `apiId` |
| `module '…': artifact '…' is not installed at …` | copy the module there; for `tisilia-additional`: `dotnet tisilia codec install-additional --project <app dir>`. An assembly of the application: build the configuration its path names, and give `export` and `conformance` the same `--configuration` |
| `module '…': the application runs … where the contract declares …` (`conformance`) | the application was built in another configuration than for `export`, or changed since: give both commands the same `--configuration`, and export again after a change |
| `artifact '…' digest … does not match the contract; it differs only in line endings` | git converted the script on checkout: put a `.gitattributes` with `* -text` in its folder, delete the files there and restore them with `git checkout -- .` (for `tisilia-additional`, `codec install-additional` does both) |
| `DateTime parameter … declared Local` | use the default mixed wire, Utc, Unspecified, or DateTimeOffset (section 6) |
| `… declares no response types`, `… declares only 404 …` (SV34) | nothing says what the operation answers when it succeeds. The message names the return path the source generator could not read; declare every response, the success too, with `.Produces<T>()` / `[ProducesResponseType]`, or return a typed result |
| `the application was not exported: <n> error(s), see …` | each error in that file names the operation, the cause and what to change |
| `export host exited with <code>` | the application failed to start; its log is above the message. With code 0 its `Main` caught the exception, or it does not call `AddTisilia`. Startup work that cannot run on this machine can be left out of the run (section 3) |
| `doctor: analysis-incomplete; … application did not produce a doctor report; startup or metadata failed` | the application did not start, and doctor withholds its exception text: run `export` with the same settings to see the application's log. Export and doctor run startup only and serve no request, so the configuration startup reads — connection strings, an identity provider's authority — can be placeholders passed as environment variables (`ConnectionStrings__Default=…`) as long as startup does not connect; startup work that does can be left out of these runs (section 3) |
| `the application did not finish the export within 120 s` | the application does not call `AddTisilia`, or its startup takes longer: `--timeout <seconds>` |
| `1 difference(s) … run generate` (`check`, exit 4) | regenerate and commit the output |
| `… check with that evidence before you generate` (`check`, exit 4, after a TIS1604 warning) | the output was generated with conformance evidence: pass `check` the same `--evidence` and `--trusted-issuer` |
| `… threw … as the server read this body, which the contract lets a client send` (`conformance`) | a constructor or a setter refuses a value the contract allows, so the server fails a request that has it. Declare a member that takes no null as not nullable; a [paired codec](paired-codecs.md) brings any other rule to the client, which then refuses the value before it sends |
| `compiled files next to the generated ones` (`conformance`, TIS1507) | a bundler loads them in place of the generated TypeScript: delete them, or compile the whole output there ([details](conformance.md#a-client-the-bundler-compiles)) |
| `… were compiled from the previous output, and generation changed or removed the .ts next to them` (`generate`, TIS1507) | compile the output again, run `conformance` again when evidence qualifies it, and delete the `.js` of a file generation removed |
| a browser call returns `transport-failure`, `reason: "network"`, "Failed to fetch (the cause is not exposed to scripts …)", although the API is up | browsers do not tell scripts why a fetch failed; their developer console does. Usually CORS (section 5) or a redirect, which the client never follows: cookie authentication still sends unauthenticated calls of minimal API handlers returning `IResult` (`Results.Ok(…)`), `string` or `void` to its login page (302) — call `.DisableCookieRedirect()` on them or their group to get 401/403. Node's fetch names it: `reason: "redirect"` |
| a call returns `unexpected-response` with status 400 | ASP.NET Core refused an argument before the handler ran, and the operation does not declare that answer: `doctor` lists such operations, and [Failures every operation shares](#failures-every-operation-shares) says how to declare it |
| a call returns `transport-failure`, `reason: "request-encoding"`, with `undefined-not-allowed` | a request object has a present member whose value is `undefined`; omit the member, or send null only when its type and the application allow it. Enable `exactOptionalPropertyTypes` with `strict` to catch this during type checking (sections 4 and 6) |

## Trying a build from source

Pack the packages into a local feed and point NuGet and npm at it:

```text
dotnet pack src/backend/Tisilia.AspNetCore -c Release -o ../feed     # likewise Abstractions, Generator, Tool, Explorer
npm pack -w @kkdev92/tisilia-runtime                                 # then: npm install ../tisilia/kkdev92-tisilia-runtime-<version>.tgz
```

with `<add key="tisilia" value="../feed" />` in the application's `nuget.config` and
`dotnet tool install --local Kkdev92.Tisilia.Tool --add-source ../feed --prerelease`. `scripts/install-check.ps1` runs exactly
this against fresh projects. NuGet takes a version it already holds in its global packages folder (`~/.nuget/packages`)
without asking the feed, so packages packed again under the same version are not picked up: give each local pack its own
version (`-p:VersionSuffix=alpha.local2`) or remove that version from the folder.
