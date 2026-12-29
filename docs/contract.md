# Contract checks and compatibility

[Tisilia](../README.md) · [All guides](README.md)

[Guarantees](#what-is-guaranteed) · [Limits](#known-limitations) · [Compatibility](#how-it-works) · [Requirements](#platform-requirements) · [Security](#security-and-privacy)

For a rejected operation, use the [diagnostics table](diagnostics.md).

| Package | Purpose |
| --- | --- |
| `Kkdev92.Tisilia.AspNetCore` | `AddTisilia`, `WithTisiliaOperation` / `[TisiliaOperation]`, the contract endpoint and the export host |
| `Kkdev92.Tisilia.Tool` | The `tisilia` CLI: `doctor`, `export`, `init`, `generate`, `check`, `diff`, `conformance`, `codec`, `explorer build`, `watch` |
| `Kkdev92.Tisilia.Explorer` | `MapTisiliaExplorer()`: the Explorer page on an authorized route |
| `Kkdev92.Tisilia.Generator`, `Kkdev92.Tisilia.Abstractions` | The contract model, validator and generators the others build on |
| `@kkdev92/tisilia-runtime` | What a generated client runs on: the lossless JSON parser, the codecs, the HTTP pipeline |
| `@kkdev92/tisilia-nuxt` | The Nuxt 4 module |
| `@kkdev92/tisilia-explorer` | The Explorer's source, for `tisilia explorer build` |

## What Is Guaranteed

- **A contract that breaks a rule never reaches a client.** The exporter checks its own output against the schemas and the
  55 semantic rules and writes nothing when one fails, and `validate`, `generate`, `check` and `conformance` check again
  whatever contract they are given. A schema that uses a keyword the evaluator does not implement cannot even load
  (`ValidationTests`, `SchemaEvaluatorTests`)
- **Values keep their value.** The JSON parser keeps every number as written, and int64, decimal, binary floats, GUIDs,
  dates, times and durations are parsed and written the way System.Text.Json does
  (`src/frontend/runtime/test/primitives.test.ts`, `json.test.ts`). CI calls a fresh application through a generated client
  and requires the int64 and the offset to arrive exactly (`scripts/install-check.ps1`)
- **The same contract, the same client.** A contract is canonical JSON whose `semanticHash` is computed over its RFC 8785
  form, generation is deterministic, and `tisilia check` fails when the committed output differs from what the contract
  generates (`FixtureTests`, `HashingTests`, `JcsTests`)
- **Module code is checked, never fetched.** Every codec module's artifacts are pinned by digest in the contract;
  generation, conformance, the Explorer and `explorer build` refuse a file with other bytes (`PipelineTests`)
- **Credentials stay out of storage.** Generated clients ask a credential provider on every call, the Nuxt module keeps
  credentials out of the payload, and the Explorer holds them in memory only; a test scans the Explorer's sources for any
  storage beyond its two display settings (`src/frontend/explorer/test/explorer.test.ts`)
- **What the packages carry from others is named.** `NOTICE` identifies third-party code and vendored assets included in
  the distributed packages and Explorer bundle. Tests check bundled package licenses against the build's own list and
  directly vendored material, such as inline icons, against `src/frontend/explorer/third-party-sources.json`
  (`src/frontend/explorer/test/notice.test.ts`)

---

## Known Limitations

- **Forms.** Minimal API forms support nested models, constructor parameters, indexed collections of models, root lists,
  dictionaries with string, integer or Guid keys, `DateTime` fields, enums, values of the additional codec types and finite
  file parts. MVC forms support models — nested models, records, collections of models and of values, files — and string,
  enum, number, date and time, Guid, boolean and file fields; MVC reads values with the request culture, so numbers and
  dates are written in a form every culture reads as the same value or refuses — a culture whose signs carry a direction
  mark (Arabic, Persian, Hebrew and others) refuses negative numbers and fractions with 400. A minimal API's
  `IFormFileCollection` — a parameter or a model member — receives every file of the request, so it must be the
  operation's only file field; an MVC one receives the files of its name. Recursive models, dictionaries of models or with
  other keys, MVC dictionaries and file lists at the endpoint root other than `IFormFileCollection` are diagnosed.
- **Values the server parses itself.** A route, query, header or form value of a type that the server reads with its
  own `TryParse`, `IParsable<T>` or (MVC) `TypeConverter`, and that no codec describes, is sent as text: the contract
  does not say which texts the server accepts, the client does not check them, and export warns (SV30). A paired
  registration of the type whose `ParameterGrammarId` names the grammar of that text makes it a value the client checks.
- **Custom binding.** A parameter bound by its type's `BindAsync` (`IBindableFromHttpContext<T>`) or by an MVC
  `[ModelBinder]` reads the request in its own code, so it is exported as `TisiliaOptions.CustomBinding` declares: each
  value it reads becomes a parameter that code parses. An undeclared one is diagnosed. `tisilia doctor
  --allow-execute-binders` calls the declared code with a request that records the query values, headers, cookies, body
  and form it reads, and reports reads outside the declaration; route values are not recorded. Export does not see what a
  middleware or an endpoint filter reads outside the endpoint's parameters: `WithTisiliaRequestReads` declares those
  values, and `WithTisiliaRequestHeaders` the headers a caller passes through without a type. A model binder or a value
  provider that the application adds to MVC for every action is a warning (SV30).
- **Enums.** An enum is a number in TypeScript, because `JsonStringEnumConverter` also reads integers and writes a value
  no member defines as an integer. Only an enum the server reads and writes by name alone (`allowIntegerValues: false`)
  can be held by its names (`TisiliaOptions.Enums`, or a [paired codec](paired-codecs.md#an-enum-held-by-name) for a
  converter of your own); one whose converter reads integers and a `[Flags]` enum keep their
  integers, with a warning (SV49).
- **Unions.** The derived types of a class are described by its `[JsonDerivedType]` declarations. The JSON of a C# `union`
  does not name its case, so the cases have to be JSON of different kinds, such as a number, a string and an object
  ([C# unions](type-mapping.md#c-unions)). Any other union is refused with the names of the cases that
  look alike (SV03), and so are the unions and options of F#, which System.Text.Json writes in forms of its own.
- **Null items.** System.Text.Json reads and writes a null item of a `List<string>` whatever the annotation says, so the
  items of collections and the values of dictionaries may be null in the client. `TisiliaOptions.Collections` takes them as
  the C# code annotates them: that is the application's word, and a null that arrives all the same is a `codec-failure`.
- **Members a request leaves out.** A presence wrapper (`TisiliaOptions.PresenceWrappers`) makes an object member
  optional in both directions; inside a collection, a dictionary or a body it is a converter like any other. A response
  member whose absent state System.Text.Json would write, and a request member the server holds as present when it is
  left out, are refused (SV19).
- **Bodies.** A request carries JSON, XML, a form, or a minimal API `Stream` / `PipeReader` body with one declared media
  type; a response carries JSON, XML, text, finite binary content or server-sent events. XML bodies are the ones MVC's
  XmlSerializer formatters read and write, described with XmlSerializer's own mapping. A type with a form the client
  does not write or read — such as `xsi:type` (derived types, `object` members), a choice of elements, `xs:any`, mixed
  content or `IXmlSerializable` ([the full list](formats.md#xml-bodies)) — and a body that another
  formatter (DataContractSerializer, a custom one, the JSON ones of `AddNewtonsoftJson()`) reads or writes travel as bytes
  the contract does not describe, with a warning that names the reason. Export does not see what a result filter, an
  endpoint filter or a middleware makes of a response. A minimal API reads and writes models as JSON only, so declaring another format for
  one there is diagnosed. Uploads are bounded in memory, except that Node sends a `ReadableStream` body as it is read;
  browsers never get one, because they send a stream as text or as nothing, or refuse it.
- **Server-sent events** are exported for minimal API endpoints and controller actions, with text or JSON data; `byte[]`
  and `object` event data reach the client as text, with a warning. One deadline covers a subscription and one byte
  budget each connection. The client reconnects a dropped stream only when the server declares that it resumes after
  `Last-Event-ID` and the caller asks for it, and only where no event can arrive twice.
- **URL normalization** still excludes values that cannot reach ASP.NET Core unchanged. Optional/default, complex optional,
  catch-all and outbound-transformer routes are supported with explicit incoming values. Proxy behavior requires separate verification.
- **Results without response metadata.** A minimal API handler that returns `IResult` (`Results.Ok(value)`) and an MVC
  action that returns `IActionResult` or `ActionResult<T>` are described from their return paths, which a source generator
  reads at build time: each path as the TypedResults type it creates, or as `[ProducesResponseType]` with the static type
  of the value. A path it cannot read — a result held in a variable or returned by the application's own method, a value
  passed as `object`, a status code that is not a constant, a file, a redirect — is reported with its place in the source,
  and that operation needs `.Produces<T>()` / `[ProducesResponseType]`. For `ActionResult<T>` the report is a warning, and
  the contract has T with the paths that were read. As with a declared type, a derived instance is written with its own
  members, which the client ignores. MVC writes a value passed to `Ok(value)` with the value's own type, whatever the action
  declares, so a polymorphic response written that way loses its discriminator: export refuses it wherever it reads the
  source. Only projects that reference Kkdev92.Tisilia.AspNetCore themselves are read. `TypedResults.Json` and MVC
  `JsonResult` work with `WithTisiliaJsonOptions<T>`; undeclared dynamic JSON options remain diagnosed.
- **`ReferenceHandler.Preserve`.** The contract marks where System.Text.Json writes `$id` (objects, mutable collections as
  `{"$id","$values"}`, dictionaries) and where it writes none (arrays, immutable collections, structs, JSON nodes), so data
  that looks like metadata stays data, and a value the server writes twice — a shared object or a cycle, written as
  `$ref` — decodes as one value. A request writes a value it reaches again once with `$id` and then as `$ref` where the
  server reads references, and writes it again where the server reads none: an array, an immutable collection, a struct
  or a type built through a constructor with parameters, which cannot refer to itself, so a value inside itself there is
  refused. A reference to a value first written at a position of another type (a derived type both through its base and
  directly) is refused, because the value has another shape there. System.Text.Json refuses request property names and
  dictionary keys that start with `$` under Preserve, so such a request property is diagnosed and such a key gets 400.
  Custom reference handlers are refused (SV20). Unused JSON settings do not block binary/bodyless operations.
- **Environment-dependent values.** `DateTime` works without declarations in JSON and HTTP parameters, preserving
  100 ns precision and the wire Kind. Local JSON input is converted to the server zone; HTTP offsets bind as UTC.
  That conversion can turn dictionary keys the client writes differently into one key, and System.Text.Json then keeps
  the last value without an error: with `TisiliaOptions.DateTimes.ServerTimeZone` declared, the client refuses exactly
  those keys; without it, several keys that include one with an offset are sent only when no time zone can make two of
  them one. The declared zone's offsets, `TimeZoneInfo` and `CultureInfo` tie a contract to the zone and culture data of
  the machine that exported it.
- **Evidence is about codecs in the recorded runtime matrix.** It does not certify HTTP routing, downloads, CORS, proxies,
  authentication or another host. Binary-only operations with no codec cases are codec-not-applicable and HTTP-unobserved.
  The runner does not observe XML bodies: their codecs get domain validation only, and the suite lists their round trips
  as not applicable (`xml-not-observed`).
- **Platforms.** See [platform requirements](#platform-requirements) for the supported runtimes.

Use [the adoption report](diagnostics.md#check-an-existing-api) to identify missing
declarations. It runs application startup with its side effects and sends no requests
to handlers. Use the same Tisilia version to export the contract and generate the client.

Run `scripts/verify-adoption.ps1` to check routes, mixed DateTime, forms/files/CSRF, raw uploads, SSE, endpoint JSON options, downloads and cancellation against Kestrel and Chromium,
Firefox and WebKit. These checks do not establish compatibility with every proxy, hosting configuration or browser version.

---

## How It Works

| Step | Result |
| --- | --- |
| `export` | Starts the app, reads registered endpoints and their JSON settings, and writes a validated contract with a semantic hash. |
| `generate` | Reads the contract offline and writes TypeScript models, codecs, operations, the client and an ownership manifest. |
| `conformance` | Compares server and client codecs and records the results. Pass that evidence to `generate --evidence` to qualify the covered operations. |

The contract is a reviewable file: commit it next to the generated client, and the difference between two versions of an
API is a `tisilia diff` away, per direction (what a client may send, what it may receive). It lists what breaks a client
of the old contract under `breaking` (exit code 4), what such a client keeps working with under `compatible`, and what
is for a reader to judge, a change no rule classifies among them, under `reviewRequired`. The last line says which it
found: `BREAKING`, `REVIEW REQUIRED` or `OK`. A change to a type is found in every operation that reads or writes it: the
text says the change once and then the places, and `--format json` has an entry for each place, with the `cause` they
share.

What counts is whether the side that reads a value takes every value the other side may write. An `int` that becomes a
`long` is compatible in a request, which the new server reads, and breaking in a response, which the old client reads. A
new name for a type, an operation or a route parameter is compatible, because nothing that is sent carries it; your code
meets the new name when you generate the client again.

---

## Platform Requirements

| Component | Requirement |
| --- | --- |
| .NET | `net11.0`; ASP.NET Core 11, minimal APIs and controllers |
| TypeScript | 6 or later; generated code compiles under `strict`, `exactOptionalPropertyTypes`, `noUncheckedIndexedAccess`, `verbatimModuleSyntax` and `isolatedDeclarations` |
| JavaScript | ES2022 modules; Node 24; the current versions of Chrome, Edge, Firefox and Safari |
| Nuxt | 4.5 or later, for `@kkdev92/tisilia-nuxt` |
| Native AOT | applications that publish with Native AOT are supported; `export` runs them under the JIT, and the published application sends the header of the [contract guard](client-usage.md#the-contract-guard) from the exported contract |
| Runtime dependencies | none in the .NET packages or in `@kkdev92/tisilia-runtime` |
| SDK (to build Tisilia) | the version in `global.json`; Node 24 |

---

## Security and Privacy

- **Execution requires explicit permission.** `export` and `doctor` start your application with `--allow-execute-project`.
  `doctor` also needs `--allow-execute-binders` to invoke declared binders. `conformance` starts the adapters with
  `--allow-execute-adapters`, and `explorer build` runs a package build with `--allow-execute-build`.
  `generate`, `check`, `validate`, `diff`, `init`, `watch` and `codec generate` run no application code.
- **No Remote Code**: codec modules are code installed next to the application, bound by id and export name and checked
  against the contract's digests; nothing is fetched from a contract or a remote origin
- **A Source Generator That Only Reads**: Kkdev92.Tisilia.AspNetCore brings a source generator into the build of the
  project that references it. It reads the handlers of the registered operations, executes none of the application's
  code, and adds one internal class with what it read: the responses, and source positions relative to the project
- **Explorer Off Outside Development**: the contract and Explorer routes need both `AllowProduction` and an
  `AuthorizationPolicy` outside Development, and the page is served with a content security policy that allows only its
  own scripts and styles
- **Credentials Are the Application's**: clients take them from a provider on every call; the Explorer keeps them in this
  page's memory and names them as placeholders in the code it shows
- **Bounded Reads**: body bytes, nesting depth, tokens, number length and time are limited in the decoder and the transport
  alike, and a response beyond a limit is a `limit-failure`, never a partial value
- **No Telemetry**: nothing in Tisilia reports usage or contacts a server of its own

For vulnerability reporting, see [SECURITY.md](../SECURITY.md).
