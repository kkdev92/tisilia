# Changelog

All notable changes to Tisilia are documented here. NuGet and npm packages share the same release version;
contract and codec format versions are tracked separately. Release dates are UTC.

From 1.0.0 onward, Tisilia follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html).
Before 1.0, compatibility may change between releases; breaking changes will be called out explicitly.

## [Unreleased]

## [0.14.1-alpha] - 2027-01-01

This patch shows the text of a contract in the terminal without acting on it, keeps `tisilia watch` watching
when the directory of the contract is made again, and gives `serverResult` back to a Nuxt application whose
`useAsyncData` is deep.

### Compatibility

The contract format, Codec ABI, portable codec DSL and conformance protocol stay at 0.1.
Regenerate clients with the matching CLI and runtime.

### Changed

- `@kkdev92/tisilia-explorer` depends on `vite` 8.4.6 instead of 8.4.4.

### Fixed

- The CLI printed a property name, a media type and any other text of a contract as it is. A line break in one began a line of its
  own, where a CI service reads its commands, and a terminal carried out the escape sequences. Control characters, line separators
  and the characters that set the reading direction are now written as JSON escapes, such as `\n` and `\u001b`. So are the marks
  by which a CI service finds a command: the second `#` of `##`, anywhere in a line, and the first `:` of a line that begins with
  `::`. The output of `--format json` is as before.
- `tisilia init` ended with an unhandled exception for a contract that has a name twice, such as two `apiId`. It says so and exits
  with 2, as for any other file that is not a contract.
- `tisilia watch` noticed nothing more once the directory of the contract had been removed and made again, as a clean build or a
  switch to another branch does, and did not say so. A contract whose directory was not there at the start, and what was written
  while a run read the files, went unnoticed too. It now looks at its files twice a second and no longer depends on what the file
  system reports.
- `serverResult` of `useTisiliaOperation` was always `undefined` in a Nuxt application whose `useAsyncData` is deep by default
  (`experimental.defaults.useAsyncData.deep`). The composable now keeps its envelope in a shallow ref whatever that default is.
- Export ended with an unhandled exception when the source of a handler has a long expression that the source generator quotes, with
  a character such as an emoji where the quote is cut.

## [0.14.0-alpha] - 2026-12-26

Export takes a C# `union` whose cases are JSON of different kinds. In the client it is the union of its cases, the Explorer has a
form for each case, and `conformance` and `tisilia diff` judge the cases one by one. `conformance` passes for more applications:
with types that hold each other, with members that the server reads and never writes, such as a password, and with a
source-generated `JsonSerializerContext` alone, as with Native AOT. The Explorer sends `NaN` and the infinities in a JSON body
where the application reads them.

### Compatibility

The contract format, Codec ABI, portable codec DSL and conformance protocol stay at 0.1.

A contract with a C# `union` needs the tools and the runtime of this version. The CLI of an earlier version generates no client
from it (SV13), and an earlier `@kkdev92/tisilia-runtime` has no codec for it. Update the CLI, the NuGet packages and the npm
packages together.

The contract of an application without such a union keeps its hash, unless a type in a request has a member with a setter and no
getter of any kind. The contract then claims no round trip for those requests, which nothing could test (G1). Export it again and
generate the clients again; the generated types stay as they are.

Export stops with an error (SV19) in two cases that it overlooked. Both are of a request member that may be null and may be left
out, where the server holds another value than null when the client leaves it out:

- The getter of the member is not public.
- The JSON options have a source-generated `JsonSerializerContext` alone, and it does not list the type of that value, such as the
  `List<int>` of `IReadOnlyList<int>? Ids { get; set; } = new List<int> { 1 }`.

The message says what to do, as it does for any other such member.

### Added

- Export takes a C# `union` whose cases are JSON of different kinds, such as a number, a string and an object. In the client it is
  the union of its cases, `number | string | MeasurementRequest`, and its value is that of the case. Export refused every `union`.
  Of one whose cases the JSON does not tell apart, it now names those cases and says what to do instead (SV03). See
  [C# unions](docs/getting-started.md#c-unions).
- The Explorer has a form for each case of such a union, the suite of `conformance` has values of each, and `tisilia diff` judges a
  case that comes or goes by the side that reads it.

### Fixed

- `conformance` ended with a stack overflow for types whose members hold each other and are never null, such as an `Order` with a
  `Customer` that has an `Order`, or a derived type with a member of its base type. The suite takes a value that ends. Where a
  type has none, it lists the round trips of the type as not applicable (`no-finite-value`).
- `conformance` reported `projection.not-an-object` for a type whose paired codec has the shape of a union, when the value was a
  text or a number.
- For such a type, the form of the Explorer had a field for one case alone, and its client snippet wrote the text `x` as
  `{ "0": "x" }`.
- The client snippet of the Explorer wrote the members of a polymorphic value that may be null without their types, such as `1n` in
  the place of `int64(1n)`, and did not compile.
- `conformance` failed for an application whose JSON options have a source-generated `JsonSerializerContext` alone, such as one
  that is published with Native AOT: with `codec.read-unsupported` and `codec.write-unsupported` for the keys of a dictionary, and
  with `factory.unsupported-clr-type` for a collection that the server only writes. The context need not list the types that the
  runner uses for these.
- `conformance` failed with `projection.member-missing` for a type with a member that the server reads and never writes, because
  its getter is not public, such as a password. The runner reads the value through that getter. Where the member has no getter of
  any kind, export says that the value cannot be compared (SV19).
- The Explorer refused `NaN`, `Infinity` and `-Infinity` in a JSON body, typed in the field of a number or as `"NaN"` in the JSON,
  where the application reads them (`AllowNamedFloatingPointLiterals`).

## [0.13.0-alpha] - 2026-12-26

Contracts describe the responses and the JSON of more applications as the server writes them: the successes beside declared
failures, the paths of an `ActionResult<T>`, the formatters and options that MVC has, the null that a lambda may return, and
enums that are read by name alone. Types that would share a TypeScript name are named after what tells them apart. With Nuxt, a
page behind a proxy keeps the answers that the server already has. The Explorer can be used with the keyboard and a screen
reader. `conformance` runs on more types and builds of applications, and `tisilia diff` judges each change by the side that
reads the value. The contract guard can take the hash of a server from the exported contract, also in an application that is
published trimmed or with Native AOT.

### Compatibility

The contract format, Codec ABI, portable codec DSL and conformance protocol stay at 0.1.

The contract changes, and with it its hash, for an application that has one of the following. Export it again, look at the
differences with `tisilia diff`, and generate the clients again. Where evidence is kept, run `conformance` again as well: evidence
for the former contract does not qualify an operation of the new one.

- An operation declares failures and no success, for example with the `ProducesProblem` of its group or a filter for every
  controller, and returns `IResult`, `IActionResult` or nothing: the contract has its successes too.
- A controller action returns `ActionResult<T>` and answers with something other than T on one of its paths, such as
  `NotFound()` or `CreatedAtAction(…)`: the contract has those responses, and the 200 only where a path writes it.
- A controller action returns `IResult`, `Results<…>` or a TypedResults type: its JSON follows the options of minimal APIs, and
  a failure without a body stays without one under `[ApiController]`.
- Two types would have one TypeScript name, such as `Orders.Item` and `Billing.Item` in responses: both have a new name,
  `OrdersItemResponse` and `BillingItemResponse`. The second had a number, `Item2Response`.
- A type holds a collection of itself: the collection is `TreeResponseArray` and not `ItemArray`.
- A formatter other than System.Text.Json's reads or writes the JSON of the controllers, as after `AddNewtonsoftJson()`: the
  contract has bytes in the place of the types, which described JSON that the server does not write. Export names the formatter
  (SV29). To have the types, leave `application/json` to System.Text.Json.
- MVC has a `SystemTextJsonInputFormatter` or `SystemTextJsonOutputFormatter` with options of its own: the bodies follow them.
  An output formatter for a media type such as `application/vnd.example+json` alone, placed first, writes it for every type that
  it takes, and the contract has it in the place of `application/json`.
- A controller without `[ApiController]` takes an optional route value: it is a route parameter, and not one of the query string.
- A lambda does not name its return type and may return null, as `(int id) => items.GetValueOrDefault(id)` does: its value is
  `Item | null`. In code without annotations (`#nullable disable`) this is so for every lambda that returns a reference, as it
  was for a method.
- An enum has a converter with `allowIntegerValues: false` and is a `number` in the client: the contract has its names alone,
  and the client no longer sends a value without one.
- The JSON options disallow unknown members, and a type allows them with `[JsonUnmappedMemberHandling]`: the contract has the
  word of the type.
- A controller action takes a model from a form, and one of its members is required: the body has to have the model too, as
  `[ApiController]` answers a form without it with 400. So does a model with a member such as `Address Address = new()`, when
  the address has a required member.
- A member of a model that a controller action takes from the query string, headers, the route or a form has
  `[ValidateNever]`: it may be left out.

Three forms of a contract are new in this version: a `JsonNamingPolicy` of the application, a response without a body beside a
JSON one of the same status code, and an enum that has its names alone. The tools of earlier versions refuse a contract with one
of the first two (SV23, SV28), and generate a client that refuses every name of the third. Update the CLI, the NuGet packages and
the npm packages together.

Export refuses an operation that declares only failures when neither the source nor the type of the handler says how it
succeeds (SV34). Declare the success as well. It also asks for a behavior (SV19) of a nullable member that has a value when a
request leaves it out, in a type with `required` members too, where it did not see that value.

`TransportFailure.reason` has one value more, `handler`. A `switch` that names every reason needs it too.

An assembly that holds handlers has to be compiled with the source generator of this version. For one that was compiled with an
earlier version, export says so (SV34).

`conformance` builds and starts the Debug configuration, as `export` does, or the one `--configuration` names. It took the one
that the project or a `Configuration` variable sets: pass that one now. `export` and `doctor` exit with 3 for an application
that cannot be exported, also when its `Main` returns 0.

`tisilia diff` counts changes in another way, as described below. A comparison that ended with exit code 4 can now end with 0,
and one that ended with 0 can now end with 4.

### Added

- `conformance` takes `--configuration`, as `export` does. A registration that names an assembly of the application below
  `bin/Release` needs it on both commands.
- `TisiliaOptions.ExportedContracts` names the contracts that `tisilia export` wrote, and the server sends their hashes for
  [the contract guard](docs/getting-started.md#the-contract-guard) instead of exporting at every start. An application published
  trimmed or with Native AOT, which cannot export, has the header this way.

### Changed

- Export warns about a response that the source of a handler shows and its declarations lack (SV34), when they declare a
  success. It also warns about the type of a `[ProducesDefaultResponseType]`, which no status code stands for.
- Export takes a response without a body beside a JSON one of the same status code, such as an empty 404 and a ProblemDetails.
  The ids of such cases end in `.empty` and `.problem`.
- Export warns where a part that the application adds to MVC decides over a value: a model binder provider or a value provider
  factory (SV30), and an `IClientErrorFactory` (SV34). The warning says what to declare.
- Export warns under `RespectNullableAnnotations` about a request member of type `object` or `JsonNode` without `?` (SV06): the
  server refuses a null there, and the client can send one.
- `tisilia doctor` also lists an operation (`validationGaps`) when a request may leave a member out and MVC then answers that it is
  required, as it does for a `string Name`.
- A value that a declared read (`WithTisiliaRequestReads`) and a parameter of the handler, or two declarations, have in common is
  one parameter, and a header that is a parameter may be among the ones of `WithTisiliaRequestHeaders`. Export refused both.
- Export takes a `JsonNamingPolicy` of the application, and any encoder that `JavaScriptEncoder.Create` makes (SV16).
- A refusal of the export says what to do instead.
- Export takes structs as form models of a minimal API: `struct`, `readonly struct` and `record struct`, also as members and
  items. For a form model that it cannot describe it says why.
- The client refuses a text of a multipart form that begins with U+FEFF, which the server takes for a byte order mark and
  drops. The rest of the text used to arrive without it.
- An event handler or a download sink that throws ends the call with a `transport-failure` whose `reason` is `handler` and whose
  `cause` is what it threw. It looked like a connection that broke.
- The Explorer sends null for a parameter only where its *send null* is on. The text `null` in a field is a text: it could not be
  sent before.
- The Explorer names every field and button for a screen reader, ties the message of a wrong field to it, and reads out that a
  call waits and what came back. The tabs take the arrow keys. While *Authorize* is open, the page behind it is out of reach, and
  closing it gives the focus back. At a width of 320 CSS pixels nothing goes beyond the page.
- The package `Kkdev92.Tisilia.Explorer` holds its XML documentation, as the other packages do.
- Types that would share a TypeScript name are all named with the part of their declaring type or namespace that tells them
  apart, and the order of the operations has no part in it. The number used to go to the type that export met second, so a
  new operation could make `ItemResponse` stand for another type.
- `tisilia diff` asks of every change whether the side that reads a value takes every value the other side may write: the
  server in a request, a client of the old contract in a response. If it does, the change is `compatible`, and the entry says
  why. If it reads some as another value, such as a `long` that is a `double` now, or if the contract cannot tell, the change
  is `reviewRequired`.
- `tisilia diff` compares forms field by field, with the rules of parameters, and names the field.
- `tisilia diff` finds an operation with a new name by its method and route, and compares it with the one it was. A type, an
  operation or a route parameter that only has a new name is `compatible`.
- A server that computes the hash of its contract for the contract guard takes less memory and time at its start.

### Fixed

- A declared failure took the successes out of the contract of an operation that returns `IResult`, `IActionResult` or nothing.
  The client read every success as `unexpected-response`.
- The contract of an `ActionResult<T>` action had a 200 with T, and not the 201 of `CreatedAtAction(…)` or the 404 of
  `NotFound()`.
- The contract described the `Results<…>` of a controller action with the JSON options of MVC, and its empty failures as
  ProblemDetails.
- Export refused an operation that declares a 400 of its own beside the validation problem of ASP.NET Core (SV28).
- The client read the text of a controller action as `unexpected-response` when the operation has a JSON response too. It asked
  for JSON first, and MVC then writes a string as JSON.
- Export described the JSON of controllers with the options of `AddJsonOptions` where another formatter reads or writes it.
- The contract of a union of F# had its .NET properties, and a client could not read the JSON that System.Text.Json writes for
  one. Export refuses it (SV03).
- With `PreferredObjectCreationHandling` set to `Populate`, export asked for a behavior of members that System.Text.Json builds
  anew, such as arrays and the members of a record.
- Export refused a portable project in which a member of one direction holds a model of its own, such as an object that only
  the response has (SV05).
- With Nuxt, the browser sent the calls of a rendered page again where it reaches the API below another path than the server does,
  for example because a proxy takes `/api` off: the path was in the key of the server's answer.
- The client read the JSON `null` of a `JsonElement` body as a `codec-failure`, and that of a type whose converter writes null for
  one of its values.
- The curl command of the Explorer left out a header whose value is empty.
- Export failed for two types named `Response`, or `Request`, such as the records nested in the classes of two features. The
  second had the name `2Response`, which is no identifier.
- The client read the null that a lambda returned as a `codec-failure`.
- The client sent an enum value that no member defines, and took an integer from the server, where the converter reads and writes
  names alone.
- `conformance` reported failures for applications that agree with their contract: with a base type that can be created, which
  System.Text.Json reads from a body without a discriminator, a set or a stack of objects in a response, a type whose
  constructor or setter refuses a null or another value, and a collection in a response that System.Text.Json writes and does
  not read, such as `ReadOnlyCollection<T>`. A failure that a type of the application causes names the exception and the type.
- `conformance` did not find the application of a project that names its framework in `TargetFrameworks`.
- When the `Main` of an application returns an exit code of its own, `export` asked whether an application with errors calls
  `AddTisilia`, and `doctor` exited with 0 although it reported blockers.
- `tisilia diff` said `compatible` for a member added to an enum in a response, also where the enum is written by name. A
  client of the old contract does not know the name and refuses the response: that is `breaking` now.
- `tisilia diff` said `compatible` for an optional member added to a request type with `[JsonExtensionData]`. A client may
  already send one of that name with another kind of value, which the server now refuses: that is `reviewRequired` now.
- `tisilia diff` said `BREAKING` for changes that a client of the old contract does not notice, such as a wider number or a
  removed route constraint in a request, a response case that no longer comes, and a new optional form field.
- `tisilia diff` said `REVIEW REQUIRED` when an operation was added or a type gained a member, and nothing else changed. The
  serializer profile lists every type it converts, and each such change was one to the profile.

## [0.12.0-alpha] - 2026-12-24

Contracts describe what the server reads and writes in cases where they said something else: the JSON of nullable members with a
converter, of collections, of enums and of dictionary keys, the models of controller actions, and the media type of a form. The
client sends an empty string to a minimal API, and every item of a header list as one item. The Explorer shows values, and writes
the code of a call, as the contract declares them. Portable projects with imports, projections, nullable members and definitions
over scalars or arrays generate C# that compiles and does what their contract says. Export and `doctor` say why an operation
cannot be exported, and the commands that read a large contract take time in proportion to its size.

### Compatibility

The contract format, Codec ABI, portable codec DSL and conformance protocol stay at 0.1.

The contract changes, and with it its hash, for an application that has one of the following. Export it again, look at the
differences with `tisilia diff`, and generate the clients again. Where evidence is kept, run `conformance` again as well: evidence
for the former contract does not qualify an operation of the new one.

- Its JSON options have `DefaultIgnoreCondition = WhenWritingNull`: members of a response that cannot be null are no longer
  optional.
- A member of a type such as `Status?` or `DateTime?` has a `[JsonConverter]`. When the converter is the application's own and
  not registered, export refuses the member (SV05), as it did for `Status` and `DateTime`.
- An enum is written by name in one place and as a number in another, or with other names. The client then has a type for each
  form, such as `Status` and `StatusName`.
- `[JsonNumberHandling]` or a wire declared with `TisiliaOptions.DateTimes` is on a member that is a collection or a dictionary.
- A dictionary has an enum for its key, and the names of its members come from `[JsonStringEnumMemberName]` or change under
  `DictionaryKeyPolicy`.
- A type with `[JsonExtensionData]` has a member named `extensions`. The client holds the captured members under `extensions2`.
- An operation takes a `string` from the query string or a header. For a controller action it is also a `string` from the route,
  and a `char` or a type with a parser of its own from any of them or a form.
- A controller action takes a model from the query string, headers, the route or a form, or a parameter that it validates. See
  [the members of a model](docs/getting-started.md#models-of-a-controller-action) for the names and for what is required.
- A parameter declares `= default` for a struct: the contract names the value and not null.
- An endpoint names the media types of its form, or a minimal API's form needs no field: the client may send it as another
  media type.
- An assembly has `[ApiController]`. The contract described its controllers as those without the attribute.

The contract of a controller action with a `string` parameter names a policy for white space alone that is new in this version.
The tools of earlier versions refuse such a contract (SV01): update the CLI, the NuGet packages and the npm packages together.

Export refuses five things it accepted: an endpoint that takes no media type its form can have (SV29), a member of a query model
whose `DateTime` wire is declared `Local` (SV30), two query parameters whose names differ only in case, which read one value
(SV30), an operation id on two endpoints of which one is excluded from the description (SV02), and the converters named above.

The code that an earlier version generated for a portable project keeps working. To get the fixes below, run
`tisilia codec generate` again, and export again: a definition over a builtin scalar has a type and a codec of its own in the
contract then, and the scalar keeps the builtin ones. The class of a projection needs `ToClr` and `ToDomain`, also where the
definition has one direction. Generation refuses projects that it accepted (SV40, SV41, SV42):

- A program allows null, or a member to be absent, where its model does not, or a definition is nullable at its root. See
  [null and absence](docs/portable.md#programs-models-and-definitions).
- A program describes a model inline in another way than the definition of that model.
- The two directions of a definition have different domains.
- A request reads one of several tokens in a member that the response program does not have.
- The id of a model begins with `std.`, or two ids become one name in the generated files.

In a Nuxt application, a call of `useTisiliaOperation` has another default key when its `client.baseUrl` has another origin than
the module's `baseUrl` and `serverBaseUrl`. If the server and the browser reach that API at different addresses, give the call a
`key`; without one, the browser requests the answer again.

### Added

- `doctor` lists the operations that ASP.NET Core answers with a 400 of its own when a validation rule refuses an argument, and
  whose responses do not have that answer (`validationGaps`), with the way to declare it. It is no blocker. The client reads
  such an answer as `unexpected-response`.

### Changed

- An empty string in the query string or a header reaches a minimal API, which takes it as a value. Until now the client refused
  every empty text there.
- The contract requires a member of a controller action's model where the server answers a request without it with 400, and no
  longer because its type is not nullable: a `string Sort = "name"` may be left out. The defaults of a record's parameters are in
  the contract.
- Export warns about a member that `TisiliaOptions.DateTimes` declares and its type does not have (SV01), and about a parameter
  whose value MVC also reads into a model of the action when a request has no value of the model (SV30).
- Export and `doctor` say why an operation cannot be exported, and what to do, where they named no reason or another one: an
  endpoint for both GET and HEAD, an action without an HTTP method, an id on two endpoints, an endpoint excluded from the
  description, a controller that the application does not map, and two parameters that read one value.
- `generate`, `check` and `conformance` are faster with a large contract. The time they took grew with the square of its size.

### Fixed

- A `[JsonConverter]` on a member of a type such as `Status?`, `DateTime?` or `Money?` had no effect on the contract, which
  described the member as if it had none.
- An enum had one form in a contract, the one that export met first, where some members write it by name and others as a number
  or by other names.
- `[JsonNumberHandling]` and a declared `DateTime` wire on a member did not reach the items of a collection or the values and
  keys of a dictionary. The client refused what the server wrote there, for example the strings of a `List<long>`.
- The enum keys of a dictionary had the C# names where the server writes others: those of `[JsonStringEnumMemberName]` for an
  enum whose values are numbers, and those that `DictionaryKeyPolicy` makes. The client could not read a key that differed in
  more than case.
- The client read an enum name of digits (`[JsonStringEnumMemberName("1")]`) as the member with that value, and refused a name
  with a comma.
- The captured members of a type with `[JsonExtensionData]` took the place of a member named `extensions`.
- A client did not compile when an enum has the name of something its codecs import from the runtime, such as `Map` or `Object`.
- `conformance` reported failures for applications that agree with their contract: with an enum whose member has a converter of
  its own or whose converter refuses integers, a `DateTime` or an enum under `WhenWritingDefault`, dictionary keys of type
  `double`, and a polymorphic type whose discriminator is the only string in the contract.
- An item of a header list with a comma reached the server as two items, and one in quotes without them. The client puts such an
  item in quotes, and refuses one that the server would read as another text.
- A controller took a parameter of white space alone as null. The client refuses to send one there, as it does in forms.
- The client sent a controller's form as multipart where `[Consumes]` names only the URL-encoded media type, and the server
  answered 415.
- A minimal API answered 400 to a form of which every field was left out, because the request had no body.
- The members of a controller action's model were not found by the server when the binding names a prefix
  (`[FromQuery(Name = "f")]`), or when a member has the name of the action's parameter.
- The contract had members that MVC never sets, such as those with `[BindNever]`, and lacked the attributes on the parameters
  of a record.
- A client could leave out a value that the server refuses to do without, such as a `[Required] int?` of a controller action.
- A wire declared with `TisiliaOptions.DateTimes` had no effect on the members of a query model or an `[AsParameters]` type.
- Export ended with an exception for a controller action whose route has a value that no parameter takes. It reports the value
  (SV30) with the declaration that it needs.
- Export refused an endpoint with an operation id of its own in a route group that has one, and an action that gets its id from
  `MapControllers().WithTisiliaOperation(…)`.
- `[ApiController]` on an assembly had no effect on the contract.
- The XML comments of a generic method, and those of a member of a generic type such as `CrudController<T>` that takes the type
  parameter, were missing in the contract.
- `doctor` wrote `[local-path]` for a route such as `/users/{id}`.
- The Explorer left the place of a response empty when a record in it has a `kind` such as `duration` or `number`. It took the
  record for a value of the runtime.
- The client code that the Explorer shows for a call did not compile with a `Guid`, a `long` or a dictionary in its arguments.
- In the Explorer, a member of a `[Flags]` enum that is written as a number could not be switched off while a member that includes
  it, such as `ReadWrite`, was on.
- A text field of the Explorer lost the focus at the 81st character, and with it the characters typed after that.
- The curl line that the Explorer shows for a HEAD request waited for a body that no such response has. It uses `--head`.
- The C# of a portable project did not compile when a program refers to a definition over a scalar or an array, or to one of an
  imported project, when an array may be null, when two members have one name in PascalCase or a member has one that records have
  already, such as `clone`, or in an application without implicit usings.
- A portable project could not import two projects that import the same one, or refer to a definition of an import's import.
- Export refused the contract of a portable definition with a `nullable` op around a JSON value, a token union or another
  `nullable` op (SV12).
- `conformance` reported failures for a portable definition with a projection, and for one whose directions carry different members.
- A portable definition over a builtin scalar, such as `std.string`, took the place of the builtin codec in the whole contract.
- A portable program described inline was left aside when its model has a definition that says something else.
- The module of a portable project read a floating-point number with ten or more digits in its exponent by their count:
  `1e-0000000001` was 0, and `1e0000000001` was refused.
- `codec generate` left the files of a definition or a model that the project no longer has. The application did not compile with
  them, and they were in the way of a new definition of the same name.
- `validate`, and each command that reads a contract, ended with an exception for a contract in which an object has a property twice
  or a nullable value has two branches for null. They report the property (SV10) and the branches (SV12).
- In the Explorer, an operation disappeared when it was opened and the page could not load the module of one of its codecs. It
  stays, the field names the module, and the page lists the modules that it could not load.
- Export named no type when a derived type has an empty discriminator. The reason it gives for a collection that System.Text.Json
  cannot read ended in the middle of the name of the type.
- In a Nuxt application, a page that calls one operation on two servers showed the answer of one of them for both, because the
  default key of `useTisiliaOperation` did not say which server is called.
- On Linux and macOS, the additional codecs let the `SecurityException` through that .NET throws for a time zone id that names a
  directory, such as `America`. They refuse the id as they refuse an unknown one.

## [0.11.0-alpha] - 2026-12-23

Generated operations carry the types of their arguments and results, and an operation that answers with a file has a method
that writes it to a sink. The bundle of an application holds only the code that its operations use. `export --check` tells
whether the committed contract is the one the application exports, `conformance` runs a client that is generated TypeScript
only, and an option takes the nullability of collection items from the C# annotations.

### Compatibility

The contract format, Codec ABI, portable codec DSL and conformance protocol stay at 0.1. Contracts and their hashes stay as
they are, unless an application turns on `TisiliaOptions.Collections.RespectNullableAnnotations`.

A client that an earlier version generated does not compile with this runtime if one of its operations has a form, an XML
body, events or a file: generate it again. When it runs all the same, a call to such an operation returns a failure that
says so. A client whose operations have only JSON and text bodies keeps working.

The generated code changes for every client. Where evidence is kept, generate and run `conformance` again: evidence of the
previous code no longer qualifies an operation.

Arguments that do not fit a generated operation are a compile error in `execute`, `download`, `subscribe` and
`useTisiliaOperation`. `useTisiliaOperation<UsersGetArgs, UsersGetResult>(…)` compiles as before.

Without `--format json`, the result of `conformance` is text and no longer JSON. A script that reads it has to pass the
option.

`generate` refuses an API with an operation that answers with a file, `report`, next to one named `report.download`, because the
client would have two methods of one name (SV52). It already did so for events and `.subscribe`.

### Added

- `export --check` compares the contract file with what the application exports and writes nothing: exit code 4, with what
  differs, when they are not the same. It names the codec modules whose .NET assemblies are another build than the ones the
  contract names, which is no difference by itself.
- `conformance` runs a client that is generated TypeScript only, as an application with a bundler has it. It compiles the
  files for the run with the project's TypeScript and leaves the output directory as it is. The evidence names the generated
  files and holds while generation writes them for the contract.
- A generated operation (`usersGetOperation`) carries the types of its arguments, its result and its event data, as a
  `TypedOperation`. `execute`, `download` and `subscribe` of the runtime and `useTisiliaOperation` check the arguments against
  them, and `execute` and `useTisiliaOperation` return the result of the operation, without type arguments.
- A client has a second method for an operation that answers with a file: `reportsGetDownload` writes the file to a sink as it
  arrives, with the options and the contract guard of the client. Until now that took `download` of the runtime and the operation.
- `TisiliaOptions.Collections.RespectNullableAnnotations` takes the items of collections and the values of dictionaries as the
  C# code annotates them. With it a `List<string>` is `readonly string[]` in the client, and a null that the server writes
  there all the same is a `codec-failure` that names the item. By default an item may be null, because System.Text.Json has no
  option that refuses one, and contracts stay as they are.

### Changed

- `conformance` says in words how many operations agree with the server, what was executed and what a run does not observe.
  `--format json` has the former result, with the client and the operations added.
- The bundle of an application is smaller. It has the runtime's code for forms, XML, event streams and file names only when one
  of its operations has such a body, and an application that imports single operations (`usersGetOperation`) no longer holds
  the others. A response body that several responses declare is written once.
- The result of a subscription method (`eventsReadSubscribe`) names the responses the operation declares, with their data.

### Fixed

- `conformance` ended its output with `OK` when cases had failed; only the exit code told. It now reports each codec with
  failed cases as an error that names the operations with that codec (TIS1603), and `ok` is `false` in the JSON result.
- `check` reported an evidence file that it could not read and still ended with exit code 0. It is exit code 2 now, as for
  `generate`.
- The client of an API with an operation named `response.case` or `bodyless.case` did not compile, because the type of its result
  has the name of a type of the runtime.

## [0.10.0-alpha] - 2026-12-23

The contract guard works for published applications that use codec modules, and a generated client turns it on with
`semanticHashHeader` alone. `doctor` and `export` give the same answer on whether a contract can be exported, and the CLI
refuses the arguments that it would not use.

### Compatibility

The contract format, Codec ABI, portable codec DSL and conformance protocol stay at 0.1.

The `semanticHash` of a contract with codec modules changes once, because it no longer covers the files of the modules.
The CLI refuses such a contract from an earlier version (SV43): export it again, generate the clients again and run
conformance again where evidence is kept. A contract without codec modules keeps its hash.

A generated client runs the contract guard as soon as it is given `semanticHashHeader`. Before, a client that was not given
`expectedSemanticHash` too read the responses of another contract. Regenerate clients with the matching CLI and runtime.

The CLI refuses arguments that it ignored before, with exit code 2. A script that passes one has run the command without it
so far, and has to correct or drop it.

### Added

- The Nuxt module takes `semanticHashHeaderPolicy`, so an application can refuse responses that do not name their contract.
- The report of `doctor` and its summary say whether `export` writes the contract (`exportSucceeds`).
- A portable project can name the license of its module (`license`). The contract named `MIT` for every one of them, and
  still does for a project that leaves it out.

### Changed

- The `semanticHash` of a contract covers the version and the exports of a codec module and leaves out the path and the
  digest of its files. Raise `ModuleVersion`, or `definitionVersion` in a portable definition, when a module reads or
  writes a value differently. `diff` points out a module whose files changed under the same version.
- `conformance` compares the module files the application runs with the ones the contract declares (SV44), and evidence of
  other module files no longer qualifies an operation. The hash told them apart before.
- A generated client knows the hash of its contract, and `semanticHashHeader` alone turns its contract guard on. In a Nuxt
  application that sets the header, the clients of `useTisiliaClient` are guarded as well as `useTisiliaOperation`.
- The server computes the hash it sends once, when it has started. Before, the first response waited for the export of the
  contract.
- `init` leaves out the settings that `generate` does not read: `selection`, `modules`, `portableProjects` and `nuxt`. A
  configuration that has them stays valid.

### Fixed

- A published application that uses the additional codecs, a paired codec or a portable module sends the hash of the
  exported contract. The hash covered the folder and the bytes of the module's assembly, which differ in a published
  application, so a client with the contract guard reported `contract-mismatch` for every response.
- With `EmitSemanticHashHeader`, an application published without its `modules/` folder answers its operations. The missing
  files of the codec modules made every response a 500. So did trimming, which removes types the export needs: an
  application published trimmed answers too now, without the header.
- An application that uses the additional codecs or a portable module starts when it is published as a single file. Run
  `codec generate` again to get the fix in the code of a portable module.
- A server whose contract cannot be exported logs the reason once. Its responses left the hash out, and the log did not
  tell why.
- `export`, `doctor` and the contract route name the file of a codec module that cannot be read (SV44). Before, `export` and
  the contract route ended with the exception, and `doctor` said only that the analysis of the operations had failed.
- A behavior that leaves the files of its module to the paired codec of the same module is exported whichever of them an
  operation uses first, and also when no other operation of its contract group uses the codec. `export` failed with SV44.
- `doctor` agrees with `export` on whether the contract can be exported. It looks at one operation at a time, and took the
  documentation of the others for entries without a target (SV03), so an application that can be exported had blockers. It
  also reports what stops the export only when the operations come together, and an application without an operation: both
  passed as supported.
- `doctor` answers `requires-declaration` for every response that endpoint metadata does not describe, such as
  `Produces<IResult>()`, which was `unsupported-feature`. An operation that another error stops is no longer
  `requires-declaration` because of a warning.
- The CLI refuses an argument that it would not use. `--evidence a.json b.json` checked the first record only, an option
  without its value ran with the default, the last of two equal options won, and `--force=yes` counted as not given. An
  empty value, as in `--output ""`, ended with a stack trace.
- `conformance --project` takes the path of a project file too, as `export` does. That, and a folder that does not exist,
  ended with a stack trace.

## [0.9.2-alpha] - 2026-12-22

This patch keeps the names in a portable project as text and the files generated from it inside the output
directories. Before, a portable definition from somebody else could add code to the generated files or have
a file written outside those directories.

### Compatibility

The contract format, Codec ABI, portable codec DSL and conformance protocol stay at 0.1.
A project id or a module id that leads out of the output directory, a `clrType` that is not the name of a type
and an output folder that is a link are errors now.
Regenerate clients with the matching CLI and runtime.

### Security

- `codec generate` keeps the text of a portable project as text in the C# and JavaScript it writes. A member name,
  a discriminator, a tag or a CLR type with a quotation mark or a line separator in it could end the string or the
  comment it was written into, so a portable definition from somebody else could add code to the generated files.
  A `clrType` that is not the name of a type is now an error (SV40).
- `codec generate` and `explorer build` write inside their output directories only. A project id or a module id
  that leads out of them, such as `demo/../../elsewhere`, is now an error (SV38).
- `codec generate` no longer writes through links in its output directories. A folder that is a link is now an
  error (SV38), and a link under the name of a file it writes is replaced, which leaves the file it points to
  unchanged. `codec install-additional --force` replaces such a link in the same way.

## [0.9.1-alpha] - 2026-12-21

This patch fixes how generated clients build routes, validate values and reuse server responses.
It also preserves edited requests in Explorer and keeps complete events when a stream ends unexpectedly.

### Compatibility

The contract format, Codec ABI, portable codec DSL and conformance protocol stay at 0.1.
Clients reject ambiguous paths and malformed inputs that could previously reach the server.
Hydration discards incomplete or inconsistent cache entries and may send a fresh request.
Regenerate clients with the matching CLI and runtime.

### Changed

- Explorer now uses Vite 8.4.4, the Vue plugin 6.1.2 and Vue 3.5.48.

### Fixed

- Route construction preserves leading slashes in a root catch-all, encodes literal
  percent signs once and rejects path changes during URL normalization. Base URLs
  with an empty query or fragment are rejected too.
- Hydration rejects incomplete records and checks the response body kind and media
  type before reusing a cached case. XML stays server-only. Decoding a response
  no longer reports success when its status or body contradicts the selected case.
- XML parsing now agrees on a single byte order mark for text and bytes. It accepts
  leading zeros in character references and rejects unknown entity names and invalid
  white space in declarations.
- Reactive request previews and cache keys update when an optional parameter or
  body member is added after the first read.
- Binding scope checks distinguish settings that contain delimiters. A repeated
  setting name reports an error at the second declaration.
- Generated and interpreted clients keep codec settings named `__proto__` and
  read only supplied parameters. TypeScript callers can omit optional properties
  named after object methods such as `constructor`. Explorer preserves these names in form input
  and code samples and keeps ordinary fields alongside a `kind` discriminator.
- Explorer leaves shortcut keys to the input method while text composition is active.
- JSON encoding rejects malformed nodes and cycles before sending a request. Repeated
  fields and arrays reject missing entries even when an inherited value exists at
  that index. Form members set to `undefined` now report the offending field.
- Conformance validation rejects evidence for different limits and inconsistent passing case counts.
- Explorer keeps file selections and invalid JSON edits when reopening an operation and blocks submission of stale values.
- Downloads preserve received bytes when a transport reuses its read buffer.
- Nuxt refetches cached responses that do not match the declared case and exposes request preparation failures through the server result.
- Regeneration keeps current files when the previous manifest uses an equivalent path.
  Portable projects report conflicting converter names before writing any files, and module
  imports get distinct TypeScript identifiers even when their ids differ only by separators.
- Typed input now checks duplicate JSON and XML fields, retains extension data and accepts
  JSON null tokens for non-nullable JSON values. A union rejects conflicting discriminators
  that would change the selected variant during reading.
- The CLI now diagnoses duplicate output paths, invalid portable ownership entries and control
  numbers at the lower bound of Int64. Invalid document roots produce error diagnostics.
  A hash preview uses the same updated profile fingerprints as a write.
- Complex route parameters follow the server's case-insensitive delimiter search, including
  the final character of the parameter value.
- Explorer clears a failed form switch notice when the JSON is edited and accepts the first
  empty row in a repeated query field. Raw JSON preview and execution
  preserve the edited text while still checking the URL, headers and byte limit. Signing out
  cancels pending calls so their responses cannot reappear.
- Nuxt reuses the server-rendered envelope during hydration when the server forwards an
  allowlisted header that the browser does not have.
- Dictionary keys now compare equal for decimal values with different scales, offset timestamps for the
  same instant and signed floating-point zeros. Numeric keys accept missing digits on one side of a
  decimal point. Keys and editor input reject doubled signs.
- Repeated request parameters reject missing array entries before sending. Streamed uploads release
  the source reader when the request ends and report read errors even when a fetch adapter handles them.
- Resetting the Nuxt scope clears pending operations and cached envelopes with explicit keys.
- Numeric codecs now read zero-padded exponents and preserve zero at extreme exponents. Decimal values
  with redundant fractional zeros are accepted when they fit exactly. Single-precision formatting now
  matches the shortest round trip at powers of two and rounds decimal ties to even.
- Unsigned integers reject signed dictionary keys and negative zero on the wire. Enum codecs reject
  unsafe 64-bit number inputs and report malformed numeric input through `CodecError`.
- Date, time, duration and offset records are checked against their declared `kind` before encoding.
- Streaming requests release completed waits as they go. A failed provider, fetch or read that crosses
  the deadline now reports a timeout. Subscriptions no longer retry a failed read of an HTTP error
  or another response that was not selected as a resumable event stream.
- Schema validation now reports a `TIS1002` diagnostic if a pattern match times out. Previously the exception could
  interrupt contract loading.
- Event subscriptions honor a complete `retry:` line even if the connection drops before the next event.
  Large reconnect delays no longer cause an immediate retry. A malformed UTF-8 line no longer discards
  complete events that arrived earlier in the same chunk.

## [0.9.0-alpha] - 2026-12-12

One server can describe a separate contract for each client. Clients can check that contract as soon as
the response headers arrive, even if the body is a stream that never ends.

### Added

- A host can [export independent contracts](https://github.com/kkdev92/tisilia/blob/v0.9.0-alpha/docs/getting-started.md#one-host-several-clients)
  by ApiExplorer group and send the matching hash alongside its combined contract hash.
- Clients can require a contract header on every response or just on successful responses.

### Fixed

- The runtime checks the contract before reading a response body. A mismatched event stream no longer waits
  for the first event or a timeout. A download limit can no longer hide the mismatch.
- Responses written by the exception handler retain the contract hash of the endpoint that failed.

### Compatibility

- The default still accepts an absent header. Configured guards now reject malformed or credential header
  names before sending a request. Exhaustive switches over unexpected responses must handle the
  new `missing-contract-header` reason when a header is required. A rejected response reports zero bytes read.

## [0.8.0-alpha] - 2026-12-11

`tisilia diff` compares every member of the records an operation reads or writes through, says each change once
with the places it was found in, and no longer ends with `OK` after a breaking difference. A dropped event stream
resumes in Node after an event id outside ASCII, the CLI reads its child processes and writes to a Windows console
without garbling what is outside ASCII, and a patch of the .NET runtime no longer changes the contract.
Compatibility says what `tisilia diff` reports and prints now, that a browser does not resume a stream after such an
id, and that the first export by this version changes a contract's `semanticHash`. The format versions are
unchanged.

### Changed

- `tisilia diff` says a change once. One change to a type is an entry for every operation that reads or writes the type,
  and the text output printed every entry: one header exposed on a group of endpoints was listed once for each of their
  response cases. An entry now has a `cause`, the change itself said the same way wherever it is found, and a `place`,
  where in the operation it was found; `message` says both, as before. The text output lists each change under
  `breaking`, `review required` or `compatible` with the places it was found in, the first five by name and the others
  counted, and the last line counts changes, not places. `--format json` has every entry.

### Fixed

- `tisilia diff` passed over the differences it had no rule for. A JSON or text response answered with another media
  type, a JSON request body that became required, a number a response started to write as a string, a converter that
  writes another JSON form, and a property a request lost where the server refuses a property it does not read were not
  listed; neither was a change to a member the comparison never read, such as an operation's tags, security policy and
  pipeline, a parameter's binder, the result adapter of a response, the settings of a codec, the policies of a JSON
  object or an equivalence. With no other difference the three lists were empty, the last line said `OK` and the exit
  code was 0, for two contracts with different hashes. A type that two properties use with different converters was
  compared once, with the first. The comparison now reads every member of every record an operation reads or writes
  through: a rule classifies the differences it knows, and any other is under `reviewRequired`, with the member and its
  two values. What no operation uses is compared by id, and a difference there is under `reviewRequired` as well.
  Another id for a JSON form that is the same, and another order of members whose order means nothing, are still not
  differences.
- The last line of `tisilia diff` said `OK` after a breaking difference. It is now `BREAKING:` with the number of
  breaking changes and of changes to review, `REVIEW REQUIRED:` when nothing breaks and something is left to review,
  and `OK` otherwise.
- A dropped event stream was not resumed after an event id outside ASCII. The client put the id in `Last-Event-ID` as
  it was: an id within Latin-1 went out as one byte for each character, not as UTF-8, and Kestrel refuses such a
  request; an id beyond Latin-1 is not a header value at all, so each reconnection failed before it was sent and the
  subscription ended as a `network` failure when `maxAttempts` ran out. In Node the id now travels as its UTF-8 bytes
  (HTML Standard), and the server reads the id it wrote. A browser does not reconnect after such an id, because
  browsers do not send a header value outside ASCII alike: some send its bytes as they are and some encode them once
  more. Nor does any environment reconnect after an id with a control character, or with a space or a tab at either
  end: a header does not carry them, and the reconnection named another id, the one without the space or the tab. In
  each of these cases the failure of the dropped stream is returned, and its message says why the stream was not
  resumed.
- On Windows, `tisilia conformance` did not find an application in a folder whose name is outside ASCII and stopped at
  `could not resolve the application's TargetPath`. `tisilia export` and `tisilia conformance` also garbled what they
  pass on from the build and from the application wherever it was outside ASCII, and in a double-byte code page a part
  of it could not be read back, the path separator after such a name with it. The .NET CLI writes UTF-8 whatever the
  console's code page is, and the commands read a child process in that code page. They now read each line as UTF-8
  where the line is UTF-8 and in the console's code page elsewhere. An application started without the .NET CLI writes
  in that code page, and the .NET conformance runner is one: its stderr was read as UTF-8 and garbled the other way.
  `ChildOutput` in Kkdev92.Tisilia.Generator does the reading.
- On a Windows console the CLI wrote in the code page the console had when the command started. A character that code
  page does not have came out as another one or as `?`, like the dash in the first line of `tisilia help` on a Japanese
  console, and a child `dotnet` sets the console's code page to UTF-8 until it ends, so what the CLI wrote meanwhile
  was shown in the wrong code page. The CLI now writes to a console as UTF-16, which a console shows whatever its code
  page is, and leaves that code page as it is. Pipes and files receive UTF-8, as before.
- A patch of the .NET runtime changed the contract. `export` wrote the runtime's version with its patch into every
  serializer profile (`dotnetVersion`); a profile's fingerprint and the contract's `semanticHash` cover it, and nothing
  reads the patch. A server whose runtime was patched, with a base image or by its host for example, answered with
  another hash than its clients were generated from, and under the contract guard every call was a `contract-mismatch`
  until the contract was exported and the clients were generated again. A machine with another patch also exported a
  contract that differs from the committed one. `export` now writes the major and minor (`11.0`). The evidence of a
  conformance run records the versions it observed, the patch included, as before.

### Compatibility

- `tisilia diff` reports more: a comparison that ended with exit code 0 can now end with 4, and one that printed three
  empty lists can now list entries. An entry names the place and the change (`response case 'users.get.ok': type
  demo.User: property 'name' removed`), where a changed body had one entry that said its type or meaning changed, and a
  change the clients of the old contract keep working with (an optional property a request gained, a property a
  response gained) is listed under `compatible`. A property a response gained is `breaking` where a client of the old
  contract refuses a property it does not know; a property a request lost is `breaking` where the server refuses a
  property it does not read, and `reviewRequired` where it ignores one. The kinds of entries are the ones there were
  and `contract-changed`, `operation-changed`, `parameter-changed`, `equivalence-changed`, `projection-changed`,
  `comparer-changed`, `binder-changed` and `result-adapter-changed`. The exit code means what it meant:
  `reviewRequired` entries alone still end with 0, so a script that takes 0 for nothing to look at should read that
  list.
- In a browser, a dropped event stream is not resumed after an event id outside ASCII. A browser that encodes a header
  value itself did resume after an id within Latin-1. An application whose streams resume in a browser keeps its event
  ids to visible ASCII, with spaces and tabs only inside them.
- The text output of `tisilia diff` is no longer the JSON document followed by a line. A script reads `--format json`:
  its lists and the `kind`, `id` and `message` of an entry are what they were, and an entry gains `place` and `cause`.
- The `semanticHash` of a contract and the fingerprint of each of its profiles change with the first export by this
  version, as `dotnetVersion` loses its patch: generate again, run conformance again where evidence qualifies
  operations, and where the contract guard is on, deploy the server and its clients together. `tisilia diff` lists each
  profile of the two exports under `reviewRequired`. A contract that names a patch, as earlier versions exported it, is
  read as it was, and its hash is what it was. The tools of earlier versions refuse a contract that names none (SV01).

## [0.7.1-alpha] - 2026-12-11

The runtime reads an XML response that declares many namespace prefixes in linear time and holds a number written as
text to `maxNumberCharacters`, and the TypeScript module of a portable project reads a decimal without counting up to
its exponent. Each of the three could keep a call busy long after its time limit, and Security says how. Compatibility
says what is a `limit-failure` now, and that a portable project's module has to be generated again to read numbers the
new way. From this release on, `latest` on npm follows the releases, and the Explorer and the Nuxt module depend on
newer releases of Vue, Vite and `@nuxt/kit`. The format versions are unchanged.

### Changed

- The `latest` tag of the npm packages follows the releases. Every version so far is a pre-release, and a pre-release was
  published under `next` only: `latest` stayed at 0.1.0-alpha, the first version, and an install without a version
  (`npm install @kkdev92/tisilia-runtime`) got that one. Before 1.0.0 every version is now published under `latest`; from
  1.0.0 on a pre-release goes to `next`, as it did. The version to install is still the one of the CLI that generated the
  client (`npm install @kkdev92/tisilia-runtime@<version>`). `next` is no longer moved, and is removed once `latest` has
  moved.
- `@kkdev92/tisilia-nuxt` depends on `@nuxt/kit` 4.7.1 instead of 4.7.0, the version Nuxt 4.7.1 itself depends on.
- `@kkdev92/tisilia-explorer` depends on `vue` 3.5.47 instead of 3.5.46, `vite` 8.4.1 instead of 8.4.0 and
  `@vitejs/plugin-vue` 6.1.1 instead of 6.0.11.

### Fixed

- `parseDecimalLexeme` with `roundOverPrecision` built the power of ten between a number and the last digit a decimal
  keeps before it rounded, and kept that power and every smaller one: for a number like `1e-40000` the memory grew with
  the square of the exponent. A number that far below the last digit is now zero without them.

### Security

- The runtime read an XML response that declares many namespace prefixes in time quadratic in its length: every element
  that declared a prefix copied all the prefixes in scope. A declaration was not counted as a token either, so
  `maxTokens` did not bound them and the call's time limit, which is checked as tokens are read, came too late: a
  response well inside `maxBodyBytes` kept the call, and on a server the process that renders the page, busy long after
  `timeoutMs`. A declaration now costs the same however many prefixes are in scope, and every attribute, a namespace
  declaration too, counts toward `maxTokens` and is a step at which the time limit is checked. Sending such a response
  takes control of the API the client calls, or of the connection to it.
- The runtime held a number to `maxNumberCharacters` only where JSON writes it as a number. A number written as text (a
  dictionary key, a number in a string, the text of an XML element or attribute) could be as long as the body, and no
  step at which the call's time limit is checked falls inside the reading of one number. A long decimal took time
  quadratic in its length, and a long floating-point number left powers of ten in memory for the life of the page or
  the process, in an amount that grew with the square of its length. Inside the limit too, a decimal that ends in zeros
  lost them one at a time, each at the cost of the whole number, and zero with a large negative exponent
  (`0e-999999999`, twelve characters) took as many steps as the exponent names. A response well inside `maxBodyBytes`
  kept the call, and on a server the process that renders the page, busy long after `timeoutMs`, or ended the process
  for want of memory. The runtime's codecs now hold a number written as text to `maxNumberCharacters`, a decimal's zeros
  are dropped in one step and zero is read as zero whatever its exponent, and only the powers of ten that numbers of
  ordinary length use are kept. Sending such a response takes control of the API the client calls, or of the connection
  to it.
- The TypeScript module that `tisilia codec generate` writes for a portable project read a decimal by counting up to its
  exponent, a step for every power of ten. A decimal of a dozen characters (`0e-999999999`, `1e999999999`) took as many
  steps as the exponent names, the second with a number that grew at every step, and with a longer exponent the reading
  did not end. No step at which the call's time limit is checked falls inside the reading of one number, so a response of
  a few dozen bytes kept the call, and on a server the process that renders the page, busy long after `timeoutMs`. A
  number in a string could also be as long as the body: a long decimal took time quadratic in its length, an integer was
  converted whatever its length, and a long floating-point number left powers of ten in memory for the life of the page
  or the process. The module now works a decimal out from its digits and its exponent without the steps between them,
  holds a decimal and a floating-point number written as text to 4,096 characters, refuses an integer too long for its
  type without converting it, and keeps only the powers of ten that numbers of ordinary length use. A module has to be
  generated again to read numbers this way (Compatibility below). Sending such a response takes control of the API the
  client calls, or of the connection to it.

### Compatibility

- A namespace declaration counts toward `maxTokens`, as an element, an attribute and a text do. An XML response that
  passes the limit only with its declarations counted is a `limit-failure` now.
- A number written as text that is longer than `maxNumberCharacters` (4,096 characters, or fewer where the application
  says so) is a `limit-failure` whose `limit` is `maxNumberCharacters`, as a number token of that length already was. A
  codec called directly reports it as a `CodecError` with the code `number-length-limit`, which is new in
  `CodecErrorCode`. The white space XML allows around a number is not counted, and a name (an enum member's, `NaN`,
  the infinities) is not a number. A map reads a dictionary key in a request input the same way, so the Explorer
  refuses a number key that long in a request body, as it refuses a number token.
- A portable project's TypeScript module reads numbers the new way once `tisilia codec generate` has written it again;
  export the contract and generate the client afterwards, as after any change to the module, since the contract records
  the module's bytes. A module an earlier version wrote keeps working and keeps reading numbers the way it did. The new
  module reads a number of up to 4,096 characters to the value the earlier one read it to. A decimal or a floating-point
  number longer than that, in a string or as a number token, is a `CodecError` with the code `number-length-limit`, which
  the runtime reports as a `limit-failure` whose `limit` is `maxNumberCharacters`. The module's bound is the largest
  value `maxNumberCharacters` can have: it does not follow a smaller one the application sets, which the runtime goes on
  applying to number tokens. The Explorer reads a request body typed for such a codec through the module, which holds a
  number in it to the same length.

## [0.7.0-alpha] - 2026-12-03

The CLI refuses an option a command does not take, generation no longer follows links inside the output directory,
and the runtime's `int64()` and `uint64()` take integers only: Compatibility says what a script or an application
has to change. `tisilia watch` follows the files its latest run read, and a contract whose format or version is not a
string is reported instead of ending the CLI with an exception. The format versions are unchanged.

### Changed

- The CLI refuses an option a command does not take, with exit code 2 and a message that names the option, the option it
  resembles and the options the command has. Such an option used to be ignored: with `--evidence` mistyped, `generate`
  wrote an unqualified client, and with `--timeout` mistyped, `export` ran with the default timeout, and neither said so.
- `--help` and `--version` are answered wherever they stand on the command line. `tisilia generate --help` used to
  generate, and `tisilia --version` printed the help.

### Fixed

- A contract whose `format` or `version` is not a string (`"version": 1`, `"format": []`) ended `validate`, `closure`,
  `diff`, `generate` and `check` with an unhandled exception and a stack trace. It is now the format-or-version error
  (TIS1001) with exit code 2, and the message names what it found ("but found a number / '0.1'", and "nothing" for a
  member that is absent).
- `tisilia export` pointed at the diagnostics of an earlier run. When the application ended before it wrote its own (a
  project that was not built, under `--no-build`), the message said "see …diagnostics.json", and the file there described
  another run. `export` now removes that file before it starts, and says so when the application ended before it wrote
  diagnostics.
- `tisilia watch` kept watching the files its first run named. Started with a config it could not read, it watched the
  config alone and missed every change to the contract after the config was repaired; with a config changed to name a
  contract in another directory, it kept watching the old one. It now watches what the latest run read, and says so
  when that changes. It also names an input whose directory does not exist yet, which it cannot watch until a later
  run finds it.
- `--no-build` followed by an argument that is not an option took that argument as its value, and the build ran.
- `int64()` and `uint64()` of the runtime returned a value for input that is not an integer, and a wrong one for a number
  too large to be exact: `int64("")` and `int64("  ")` were `0n`, `int64("0x10")` was `16n`, `int64(true)` was `1n`, and
  `int64(9007199254740993)` was `9007199254740992n`. They now take a bigint, a string that is an optional sign and
  digits, or a number that is a safe integer, and anything else is a `CodecError` (`grammar`, `precision` or
  `type-mismatch`).
- `tisilia generate` refused every file with "escapes the output root" (TIS1501) when the config's `output` ended with a
  separator (`"output": "src/api/"`): a path the config schema accepts, and the one `tisilia init --output src/api/`
  wrote. The output directory is the same with or without the separator, and `init` stores it without. A module `root`
  of an Explorer registry that ended with a separator was refused the same way, and is accepted as well.

### Security

- Generation followed links inside the output directory. With a directory under it replaced by a symbolic link or a
  junction (`generated/models` pointing elsewhere), `tisilia generate` wrote that directory's files to wherever the link
  pointed; with a symbolic or hard link left under the name of a staging file (`client.ts.tisilia-tmp`), it wrote into
  the file the link named. Generation now refuses to write when a directory on the way to a file is a link (SV38), does
  not remove a previously generated file behind one, and replaces whatever lies under a staging name instead of writing
  into it. Placing such a link takes write access to the output directory.

### Compatibility

- A script that passes a command an option it does not take now fails with exit code 2 where the option used to be
  ignored: `--allow-execute-binders` on `export` (it is `doctor`'s), `--verbose` on any command. Remove the option.
- Code that passed `int64()` or `uint64()` a string with spaces around the digits, or in hexadecimal, octal or binary
  notation, or a number beyond 2^53 − 1, now gets a `CodecError` where it got a value. Trim the string, or pass a bigint
  (`int64(0x10n)`, `int64(BigInt(text))` for the notations `BigInt` reads). A string that is not a number at all, and a
  number with a fraction, fail with a `CodecError` where they failed with a `SyntaxError` or a `RangeError`.

## [0.6.1-alpha] - 2026-12-01

The Explorer's note under a multipart form now says what a multipart request sends, and the Explorer and the Nuxt
module depend on newer releases of Vue, Vite and `@nuxt/kit`. Nothing else in the packages changes, and the
format versions are unchanged.

### Fixed

- The Explorer showed the note of a raw upload under every multipart form: that the file's bytes go with the declared
  content type and that its filename is not sent. A multipart form sends each file as a part of its own, with its
  filename and the content type `application/octet-stream`. The note under such a form now says so, and a form without a
  file field shows none.

### Changed

- `@kkdev92/tisilia-nuxt` depends on `@nuxt/kit` 4.7.0 instead of 4.6.4, the version Nuxt 4.7.0 itself depends on.
- `@kkdev92/tisilia-explorer` depends on `vue` 3.5.46 instead of 3.5.45, `vite` 8.4.0 instead of 8.3.6 and
  `@vitejs/plugin-vue` 6.0.11 instead of 6.0.10.

### Compatibility

- Use matching **0.6.1-alpha** NuGet and npm packages when exporting contracts and generating clients.
- The Explorer's Vite 8.4.0 also becomes the Vite of an application that installs the Explorer next to Nuxt, unless the
  application pins another. Nuxt 4.6.4 fails to build an application with pages on Vite 8.4.0 (`INVALID_EXTERNAL_ID` in
  the server build), with or without Tisilia; Nuxt 4.7.0 builds it.

## [0.6.0-alpha] - 2026-11-16

Tisilia moves to .NET 11. The packages target `net11.0` and describe what ASP.NET Core 11 and System.Text.Json 11 do;
they no longer run on .NET 10. The format versions are unchanged.

### Added

- **A type's `[JsonIgnore(Condition = …)]`.** System.Text.Json 11 applies an ignore condition written on a type to each
  of its members that declares none. The contract records it for those members: a member the server leaves out when it
  is null is optional, and the diagnostic for a ShouldSerialize predicate that takes its place (SV19) names the type's
  condition.
- `[JsonExtensionData]` of type `JsonObject` is exported for responses. System.Text.Json 11 writes its entries as the
  members they are, so the refusal (SV03) is gone.
- A form with a dictionary may have a field whose name has a `[` that no `]` follows. ASP.NET Core 11 reads such a
  form, so the refusal (SV30) is gone.
- Tests hold the JSON shapes System.Text.Json 11 adds to what the server does: polymorphism inferred from a closed
  hierarchy, `[JsonNamingPolicy]`, `IReadOnlySet<T>`, read-only extension data and an enum member with an empty name are
  exported and read by the client as they are; a C# union, `Decimal64` and `BFloat16` are refused (SV03), as every type
  without a codec is.

### Changed

- The packages target `net11.0` and ASP.NET Core 11, and are built with C# 15. The source generator of
  `Tisilia.AspNetCore` compiles against Microsoft.CodeAnalysis 5.12.0, the compiler of the .NET SDK 11.0.100.
- **A problem details response of a minimal API** has the media type ASP.NET Core 11 writes it with. A `ProblemDetails`
  written by a result — `Results.NotFound(problem)`, `TypedResults.Json(problem, statusCode: 409)` — is
  `application/problem+json`, also where the endpoint declares it with `Produces<ProblemDetails>(…)`; a `ProblemDetails`
  the handler returns as a value is `application/json`. Before, the contract took the media type from the declaration,
  and the client reported the response the server wrote as unexpected.
- **Two response types for one status code** are refused with SV28, which names the types. ASP.NET Core 11 lists every
  type declared for a status code — `Results<Ok<A>, Ok<B>>`, `.Produces<A>().Produces<B>()`, two `[ProducesResponseType]`
  attributes — and the client selects a response case by status code and media type, so it could not tell them apart.
  File responses of one status code are still compared by media type. `ProblemDetails`, `HttpValidationProblemDetails`
  and `ValidationProblemDetails` declared for one status code are one response, the least derived of them: a route
  group's `ProducesProblem(400)` next to an endpoint's `ProducesValidationProblem()` is a `ProblemDetails`, which
  carries `errors` in its extension data.
- **A polymorphic type read through a type classifier** is refused for requests (SV03). With
  `[JsonPolymorphic(TypeClassifier = …)]` or `JsonSerializerOptions.TypeClassifiers`, the application's code decides which
  derived type the server reads, whatever the discriminator says, and a contract cannot describe that. Responses of such
  a type are exported as before: a classifier has no part in writing.
- The responses a handler's return paths imply are listed by status code, the order ASP.NET Core 11 lists them in.
- The explorer labels an operation whose endpoint validates requests "CSRF protection" instead of "antiforgery token".
  ASP.NET Core 11 checks where a request to a minimal API's form endpoint comes from, with or without the antiforgery
  middleware; [getting started](docs/getting-started.md) describes what that means for a client on another origin.
- The table the runtime compares names with, as `StringComparer.OrdinalIgnoreCase` does, was generated again on
  .NET 11.0.0 and is the same.
- `@kkdev92/tisilia-nuxt` depends on `@nuxt/kit` 4.6.4 instead of 4.6.3, the version Nuxt 4.6.4 itself depends on.
- `@kkdev92/tisilia-explorer` depends on `vue` 3.5.45 instead of 3.5.44 and `vite` 8.3.6 instead of 8.3.5.

### Compatibility

- **.NET 10 is no longer supported.** An application has to target `net11.0` to reference the packages, and the
  `tisilia` tool needs the .NET 11 runtime. Building an application that references `Tisilia.AspNetCore` needs the .NET
  SDK 11.0.100 or later, or Visual Studio 18.12 or later.
- The format versions stay 0.1. A contract records the version of .NET and of System.Text.Json it was exported on in
  its profiles, so its hash differs from the same application's contract exported on .NET 10.
- An application whose minimal API answers with `ProblemDetails` may export another media type for that response than
  before; regenerate the client from the new contract.
- An operation that declares two response types for one status code now fails the export (SV28). On .NET 10, ASP.NET
  Core kept one of them and the export went through. The problem details types of ASP.NET Core are exported as one
  response instead: where a `ProducesProblem(400)` of a route group stands next to a `ProducesValidationProblem()` of an
  endpoint, the response is a `ProblemDetails`, and the client reads `errors` from its extension data.
- An operation that reads a polymorphic type with a type classifier from a request now fails the export (SV03).
- Use matching **0.6.0-alpha** NuGet and npm packages when exporting contracts and generating clients.

## [0.5.0-alpha] - 2026-11-05

An application can name the response headers its generated client may read, such as an `ETag`, a correlation id or
`Retry-After`, for every response of an operation or for one status. Validation refuses `*` and credential headers in what
a contract exposes, `tisilia diff` reports changes to it, and the runtime applies the same limits to a response it did not
fetch itself. The format versions are unchanged.

### Added

- **Response headers a client may read.** `WithTisiliaResponseHeaders("X-Correlation-ID")` on an endpoint, a route group
  or the builder `MapControllers` returns, and `[TisiliaResponseHeaders]` on a controller or an action, add header names to
  the operation's response cases (`exposedHeaders`), and a declared response's `headers` hold those the response carries.
  `WithTisiliaResponseHeaders(429, "Retry-After")` adds them to the cases of one status, which the operation must declare
  (SV28). Declarations add up, and the contract records each name once, in lowercase, sorted. Until now only file
  responses exposed headers (`content-disposition`, and `content-range` for 206), so an `ETag` or a correlation id never
  reached the client. Tisilia neither writes the headers nor changes CORS; a browser on another origin also needs the
  API's CORS policy to expose them.

### Changed

- Validation refuses `*` in a response case's `exposedHeaders` (SV32), which the HTTP token grammar admits, and the
  credential headers `authorization`, `proxy-authorization`, `cookie`, `cookie2`, `set-cookie` and `set-cookie2` (SV36).
- `tisilia diff` compares the headers each response case exposes: a header a case stops exposing is a breaking change,
  and one it starts to expose needs review (`reviewRequired`), since its value can reach an SSR payload. The case, order
  and repetition of the names do not count. Before, a change in them went unreported.
- The runtime keeps only a case's declared headers, without the credential headers above and with lowercase names, also
  for a response it did not fetch itself: one passed to `decodeResponse` or `createHydrationEnvelope`. Before, it kept
  the headers of such a response as they were.
- `@kkdev92/tisilia-nuxt` depends on `@nuxt/kit` 4.6.3 instead of 4.6.2, the version Nuxt 4.6.3 itself depends on.
- `@kkdev92/tisilia-explorer` depends on `vite` 8.3.5 instead of 8.3.4.

### Compatibility

- The format versions stay 0.1. An application that declares no response headers exports the same `exposedHeaders` as
  before.
- A contract whose response cases expose `*` or a credential header now fails validation; export never wrote either.
- `tisilia diff` exits with 4 when a response case stops exposing a header, which it did not report before.
- A result of `decodeResponse` and an envelope of `createHydrationEnvelope` carry only the headers their response case
  declares, without credential headers; before, they carried every header of the response passed in.
- Use matching **0.5.0-alpha** NuGet and npm packages when exporting contracts and generating clients.

## [0.4.1-alpha] - 2026-10-22

The Nuxt module depends on `@nuxt/kit` 4.6.2. Apart from the version, nothing else in the packages changes, and the format
versions are unchanged.

### Changed

- `@kkdev92/tisilia-nuxt` depends on `@nuxt/kit` 4.6.2 instead of 4.6.1, the version Nuxt 4.6.2 itself depends on.

### Compatibility

- Use matching **0.4.1-alpha** NuGet and npm packages when exporting contracts and generating clients.

## [0.4.0-alpha] - 2026-10-19

`tisilia doctor` names the paired registrations a conformance run cannot use, `tisilia generate` warns when JavaScript
compiled from its previous output is left next to a file it changed, and `tisilia check` says to pass the evidence when
it compares an output that conformance evidence qualified. `export` also warns about two more ways a module's digest,
and with it the contract's `semanticHash`, can change without a code change. The format versions are unchanged.

### Added

- **Registrations without the delegates conformance runs need.** `tisilia doctor` lists the paired registrations that lack
  `Project` or `Construct`, or `Oracle` when they name oracle exports (`conformanceGaps`), once per converter with the types
  and operations they reach. The .NET runner projects the values the server reads with `Project`, builds the values it
  writes with `Construct`, and compares two values built by `Construct` with `Oracle`; export and the generated client need
  none of them, so before, nothing said one was missing until a conformance run failed those cases. The JSON summary counts
  the types and operations of each, and the text output prints one line for each; neither is a blocker or changes the exit
  code.
- **JavaScript compiled from a previous output.** `generate` warns (TIS1507) when it changes or removes a generated `.ts`
  whose compiled `.js` is next to it. Generation never touches that file, and a bundler loads it before the `.ts`, so the
  application kept running the previous client while TypeScript checked it against the new one, and a method the new
  client added failed only when it was called.

### Fixed

- `export` warned when the assembly of a codec or behavior module embedded the source revision, but not when a project
  that assembly references did. The assembly's PDB records the identity of each assembly it references, so such a project
  still made the module's digest, and with it the contract's `semanticHash`, change with every commit. `export` now names
  those projects, found through the application's `.deps.json`, and the getting-started guide says to set the two
  properties for them as well. An assembly built without a PDB (`<DebugType>none</DebugType>`) records no referenced
  assembly, so `export` names no project for it, and the guides give that as the other way to keep the module's assembly
  independent of its references.
- `export` did not warn when the C# compiler could build such an assembly to different bytes from the same source. It
  numbers the delegate types it creates for lambdas and methods with an optional or `params` parameter that become a
  `Delegate`, minimal API route handlers for example, in an order that depends on its parallel build, so the module's
  digest and the contract's `semanticHash` could change between two builds of the same commit. `export` now warns when
  the numbering can change and names the methods that create those delegates, and the guides say how to avoid it.
- `check` without `--evidence` reported an output generated with conformance evidence as out of date and said to run
  `generate`, which without the evidence marks the qualified operations unqualified. It now warns (TIS1604) with the
  evidence ids and says to check with that evidence before generating.

### Compatibility

- Use matching **0.4.0-alpha** NuGet and npm packages when exporting contracts and generating clients.

## [0.3.1-alpha] - 2026-10-16

Export accepts the registrations that `tisilia codec generate` writes for a portable codec module again, which
0.3.0-alpha refused, and `tisilia conformance` no longer fails cases that the client and the server agree on: a
dictionary keyed by an enum held by its integers, and a `Memory<byte>` or `ReadOnlyMemory<byte>` member. The format
versions are unchanged.

### Fixed

- Export refused the paired registrations that `tisilia codec generate` writes for a portable codec module (SV01:
  `DotnetOracleExport '' is not a JavaScript identifier`), so an application that used one could not export its contract.
  Such a registration uses the builtin oracles and names no oracle export; the check of a registration's names, new in
  0.3.0-alpha, now leaves the oracle names out when `BuiltinOracles` is set.
- `tisilia conformance` reported a dictionary keyed by an enum held by its integers as a mismatch in every response round
  trip: the TypeScript runner put the key into the domain as the member's name, which System.Text.Json writes for an enum
  key, where the domain has the member's value. Generated clients were not affected; they read such a key as the value.
- `tisilia conformance` failed every request round trip of a model with a `Memory<byte>` or `ReadOnlyMemory<byte>` member
  (`projection.clr-type-mismatch`): the .NET runner projected the bytes scalar only from a `byte[]`.

### Compatibility

- Use matching **0.3.1-alpha** NuGet and npm packages when exporting contracts and generating clients.

## [0.3.0-alpha] - 2026-10-15

One callback now binds the closed types a converter factory serializes, an enum can be held by the names the server
writes, a presence wrapper tells a member that a request leaves out from one it sets to null, and values that middleware
or an endpoint filter reads can be declared as parameters of the operation. `tisilia doctor` lists each converter without
a binding once, and a fetch adapter can hand its own failure back to the caller. The format versions are unchanged, but
contracts exported by this version can use variants that 0.2.0-alpha tools reject (see Compatibility).

### Added

- **Paired converter factories.** `TisiliaOptions.Codecs.AddPairedFactory<TFactory>(type => registration)` binds the closed
  types a `JsonConverterFactory` serializes — every identifier type of an application, say — with one callback. Export asks it
  only for the closed types the endpoints use where the factory is the converter in effect, once per type, including types
  that only route, query or header values reach. A callback that gives no registration, one for another type or converter,
  or throws is reported with that reason (SV05; an exception by its type only). The [paired codecs guide](docs/paired-codecs.md)
  describes registrations, factories and keeping the contract stable.
- **Enums held by name.** `TisiliaOptions.Enums` holds an enum by the names the server writes instead of its integers —
  every enum with `o.Enums.Default = EnumDomain.Names`, one with `o.Enums.Add(typeof(Status), EnumDomain.Names)` — where the
  server reads and writes it by name alone (`new JsonStringEnumConverter(namingPolicy, allowIntegerValues: false)`). The
  generated model is a union of those names with a const object of the members, the client sends exactly those names, and
  route, query, header and form values are written as the C# member name that `Enum.TryParse` binds. An enum that cannot be
  held by name keeps its integers, with a warning (SV49): one whose converter reads integers, a `[Flags]` enum, and, when
  declared for that enum, one System.Text.Json writes as an integer. A contract that holds an enum by name marks it
  (`nameDomain`), which 0.2.0-alpha tools do not read.
- **Members a request can leave out, set to null or set.** `TisiliaOptions.PresenceWrappers.Add(typeof(Optional<>))`
  declares a generic struct that holds whether an object member was sent, by its `HasValue` and `Value` or the members
  named. A member of a closed wrapper type is its value in the contract, optional in both directions:
  `Optional<string?> Name` is `name?: string | null` in TypeScript, and leaving it out sends nothing. Export asks each
  member's converter whether JSON null reads as a present wrapper that holds null, and refuses (SV19) a response member
  whose absent state System.Text.Json would write and a request member the server holds as present when it is left out.
  Member scopes record the wrapper (`presenceWrapper`), which 0.2.0-alpha tools do not read; the conformance suite leaves
  wrapped members out in both directions and expects them left out.
- **What the request pipeline reads.** `WithTisiliaRequestReads(reads => reads.Header<Guid>("Idempotency-Key"))` declares,
  on an endpoint or a route group, the values a middleware or an endpoint filter reads outside the endpoint's parameters:
  each is a typed route, query or header parameter of the operation (server acceptance `server-parsed`), as
  `TisiliaOptions.CustomBinding` declarations are. `WithTisiliaRequestHeaders("Accept-Language")` fills the operation's
  `requestHeaderAllowlist`, which export left empty, so that the client's `headers` option and the Nuxt module's forwarded
  headers can pass those headers through; a header a browser cannot set, a credential header, or one that is also a header
  parameter of the operation is refused (SV32).
- **An adapter's own failure, handed back.** A fetch adapter (`transport.fetch`) that throws `new AdapterFailure(cause)`
  makes the operation's result a transport failure with reason `adapter` whose `cause` is that value, as it was thrown: an
  application that sends requests through its own stack can tell its own failures apart. The runtime never reads the value,
  copies it into a message or puts it into a hydration envelope; anything else an adapter throws is still classified with
  fixed text.
- **Converters without a binding, once each.** `tisilia doctor` lists each converter that serializes types without a binding
  once (`unboundConverters`), with those types, the operations they reach and the fix: a factory with every closed type it
  creates, which one `AddPairedFactory` binds, and a generic converter with every type its closed forms serialize, where the
  causes are one per type. The JSON summary counts the types and operations of each, and the text output prints one line for
  each.

### Changed

- The binding of a closed converter that a factory creates is now of kind `factory`, and its settings digest includes the
  closed type: each closed converter is a binding of its own. Contracts with registrations that name a factory change;
  export and generate again.
- A paired registration whose ids, export names, TypeScript name or version are not in the contract's forms is reported when
  export reaches it, naming the registration's field (SV01), instead of at the contract path the name would have taken.
- `TransportFailure.reason` has a new value, `adapter`: a `switch` over the reasons that must be exhaustive needs a case for it.
- `tisilia doctor --format json --output <file>` prints a summary of the report on stdout instead of the same JSON again:
  the counts, how many operations have each readiness, and how many causes and operations each reason has
  (`tisilia.doctor-summary`). A script that read the report from stdout reads it from the file. Without `--output`, and as
  text, the output is unchanged.
- The fix SV30 gives for a route, query, header or form value that the server reads with its type's own parser now names
  the other way to a value the client checks: a paired registration of the type whose `ParameterGrammarId` names the
  grammar of the text that parser reads.
- `@kkdev92/tisilia-nuxt` depends on `@nuxt/kit` 4.6.1 instead of 4.5.2.
- `@kkdev92/tisilia-explorer` depends on `vue` 3.5.44 instead of 3.5.43, `vite` 8.3.4 instead of 8.3.2 and
  `@vitejs/plugin-vue` 6.0.10 instead of 6.0.9. The Explorer page that `Kkdev92.Tisilia.Explorer` serves bundles Vue
  3.5.44.

### Fixed

- Registrations of two closed types that named one factory with one settings text failed export as one scope claimed twice
  (SV24). They are separate scopes.
- SV05 for a type whose converter a factory created named the closed converter, which no registration can name. It now names
  the factory and how to register it.
- `tisilia conformance` compared a paired type with the oracle of the first registration that shared its oracle export, which
  could be another type's. Each type is compared with the oracle of its own registration.
- An enum with two members of one value (an alias such as `Other = Second`) that the server writes as names failed
  validation (SV49), the second member repeating the name the server writes for both. Members of one value share that name,
  and Explorer offers them as one choice; a name that stands for two values is still refused.
- The generated client read the name of an enum member that differs from another's only in case (`Ab` and `AB` without a
  naming policy) as the member declared last. It reads a name as written first, then ignoring case, as System.Text.Json does.
- A `ShouldSerialize` predicate that a type info modifier set on a member with an ignore condition — its
  `[JsonIgnore(Condition = …)]` or the options' `DefaultIgnoreCondition` — was taken for that condition, though
  System.Text.Json asks the predicate instead: such a predicate was never reported as undescribed (SV19), and one on a member
  declared `Never` made the member required although the server could leave it out. The predicate now decides and is
  refused until a should-serialize behavior describes it. A member whose `[JsonIgnore]` predicate a modifier removed was
  optional; it is always written, and a presence wrapper member so written is refused (SV19).
- A response that a fetch adapter returned just as a call's deadline passed was dropped without its body being cancelled, so
  an adapter that does not end the response on the abort signal kept it open. The runtime cancels that body, as it already
  did for a response that arrives later.

### Compatibility

- Enum shapes may carry `nameDomain`, and member scopes `presenceWrapper`; 0.2.0-alpha tools reject both. The format
  versions stay 0.1.
- A member with an ignore condition whose `ShouldSerialize` predicate a type info modifier set, which earlier versions
  exported as the ignore condition describes it, now fails export (SV19) until a should-serialize behavior describes the
  predicate.
- Use matching **0.3.0-alpha** NuGet and npm packages when exporting contracts and generating clients.

## [0.2.0-alpha] - 2026-10-09

Many endpoints that 0.1.0-alpha refused to export, or described wrongly, are now described as the server reads and
writes them: forms and uploads, server-sent events, XML bodies, handlers that return `IResult` or `IActionResult`, custom
binders and `ReferenceHandler.Preserve` among them. The format versions are unchanged, but contracts exported by this
version can use variants that 0.1.0-alpha tools reject, and a few public .NET members take new optional parameters (see
Compatibility).

### Added

- **Forms** across export, generated clients, the interpreter and Explorer: URL-encoded and multipart contracts for
  minimal API scalar and repeated fields, nested models and scalar constructor parameters (form-specific `DataMember`
  names, which may contain `.`, `[` or `]`, and ignored members), indexed collections of scalars and models, nested
  constructor objects and root lists, dictionaries with string, integer or Guid keys, values of the additional codec
  types, and finite `IFormFile`/`IFormFileCollection` uploads; MVC models (nested models, records, collections of models
  and of values, files) written under the model's prefix, and MVC string, number, date and time, Guid, boolean and file
  fields, with numbers and dates written so that every request culture reads the same value or refuses it. Minimal API
  and MVC enums use their exact integer domains. Indexed objects reject empty or sparse elements before sending, nested
  files share the upload budget, and the application's CSRF policy remains enforced. Explorer edits form fields,
  dictionary rows and selects files; its form snippets construct branded integers and GUIDs, and cast values of the
  additional codec types to their brands, so copied code passes strict TypeScript checking.
- **Raw uploads** for minimal API `Stream` / `PipeReader` bodies with explicit `Accepts` metadata. Generated and
  interpreted clients send bounded `Uint8Array` bodies byte for byte. Explorer includes a file selector; Nuxt identities
  distinguish raw body bytes, empty uploads and omitted bodies. From Node, a `ReadableStream<Uint8Array>` body is sent
  chunked as it is read, with `maxBodyBytes` counted while it is sent; browsers, which send a stream as text or as an
  empty body or refuse it, never get one (`supportsRequestStreams()`), and hydrated Nuxt operations refuse it.
- **Streaming downloads.** The runtime's `download` API streams declared binary responses into an asynchronous sink with
  ordered writes, a shared deadline, cancellation and decompressed-byte limits. Declared JSON errors still use their
  normal codecs.
- **Server-sent events.** Typed SSE response contracts for minimal API endpoints and controller actions, generated
  `operationSubscribe` methods and the runtime `subscribe` API. Text and lossless JSON data decode incrementally, with
  ordered asynchronous handlers, cancellation and connection byte/time limits; `byte[]` and `object` event data arrive as
  text, with a warning. `isFailure` treats a completed download or subscription as success.
- **Resumable server-sent events.** `WithTisiliaEventResume()` / `[TisiliaEventResume]` declares that an endpoint's events
  resume after `Last-Event-ID`; with `reconnect: { maxAttempts }`, the runtime's `subscribe` then reconnects a dropped stream
  after the server's `retry:`, sending the id of the last event it delivered, and only where no event can arrive twice.
- **Endpoint JSON options.** `WithTisiliaJsonOptions<T>` declares and enforces a `TypedResults.Json` response's frozen
  options, type, status and media. `MapControllers().WithTisiliaJsonOptions<T>(operationId, options)` declares an MVC
  `JsonResult`, with a result filter enforcing the frozen settings, exact runtime value type, status and UTF-8 media type.
  The settings apply only to the declared status; automatic and separately declared errors keep the application's
  profile. Request and response profiles remain separate; the same CLR type can have distinct endpoint JSON
  representations.
- **Mixed-Kind `DateTime` by default** in JSON, route/query/header parameters, minimal API scalar/model forms, generated
  clients, the interpreter, portable codecs and Explorer. Tagged UTC/local-wire/unspecified values retain 100 ns ticks;
  optional declarations narrow the wire. DateTime dictionary keys use CLR tick equality; uncertain multi-key Local
  collisions are refused.
- Explicit incoming values on routes with outbound transformers; link generation retains its separate transformer behavior.
- **Custom binding declarations.** `TisiliaOptions.CustomBinding` declares what a type's `BindAsync` or an MVC model binder
  reads — route, query and header values, or nothing from the request — and export describes the parameter that way.
  `tisilia doctor --allow-execute-binders` calls the declared code with a request that records what it reads and reports
  reads outside the declaration.
- **Responses read from the handlers.** A minimal API handler that returns `IResult` (`Results.Ok(value)`,
  `Results.NotFound()`) and an MVC action that returns `IActionResult` declare no response types, and export refused them.
  Kkdev92.Tisilia.AspNetCore now carries a source generator that reads the return paths of registered handlers at build
  time, and export describes each path as the typed declaration would: the TypedResults type it creates, or
  `[ProducesResponseType]` with the static type of the value. A path it cannot read is reported with its place in the
  source (SV34), and declared metadata is always used as it is.
- **DateTime dictionary keys and the server's time zone.** System.Text.Json converts a key written with an offset to the
  server's own time, so keys the client writes differently can be one key on the server, which keeps the last value.
  `TisiliaOptions.DateTimes.ServerTimeZone` declares the zone the server runs in: the contract carries its UTC offsets
  from 1900 to 2199 as .NET computes them, and the client refuses exactly the keys the server reads as one. Without the
  declaration, several keys that include one with an offset are sent when no time zone can make two of them one, instead
  of being refused. Outside Development, the application logs a warning when its own zone has other offsets than the
  declared one, and `tisilia doctor` reports both zones.
- **XML bodies.** An MVC action that accepts or produces only XML through MVC's XmlSerializer formatters
  (`AddXmlSerializerFormatters()`) has typed request and response bodies, described with XmlSerializer's own mapping of
  the type: the root element and namespaces, attributes and elements in XmlSerializer's order, wrapped and repeated
  collections, `xsi:nil`, `Specified`/`ShouldSerialize` members and `[DefaultValue]`, character content, enum and flags
  names, and XmlSerializer's forms of dates, times, durations, Guids and binary data. Generated clients, the interpreter
  and Explorer write and read the documents; XML models are TypeScript types of their own (`OrderXmlRequest`,
  `OrderXmlResponse`). A type with a form the client does not write or read — derived types and `object` members
  (`xsi:type`), a choice of elements, `xs:any`, mixed content, `IXmlSerializable` — keeps the body as bytes with a warning
  that names the form (SV29). XML equivalences are G1, and `tisilia conformance` lists them as not observed.

### Changed

- `ReferenceHandler.Preserve` no longer blocks JSON requests or responses, shared and cyclic values included. The contract
  marks where System.Text.Json writes `$id` and `{"$id","$values"}` in responses, and where it reads them in requests. A
  value the server writes twice (`$ref`: a shared object or a cycle) decodes as one value. A request writes a value it
  reaches again once with `$id` and then as `$ref` where the server reads references, and writes it again where it reads
  none (arrays, immutable collections, structs, types built through a constructor with parameters). A reference to a value
  first written at a position of another type is refused. Custom reference handlers still fail closed under SV20; a request
  property whose JSON name starts with `$`, which System.Text.Json refuses under Preserve, is reported.
- `tisilia conformance` runs key round trips only for codecs that a JSON body uses as a dictionary key, under the profile
  of that body and never under `ReferenceHandler.Preserve`. A scalar that is never a key gets no key cases.
- A route, query, header or form value of a type the server reads with its own `TryParse`, `IParsable<T>` or (MVC)
  `TypeConverter`, which no codec describes, is exported as text with a warning (SV30) instead of failing export: the
  client sends any string, and the server answers the texts its parser refuses.
- A response that an MVC output formatter writes in a declared format other than JSON and that the contract does not
  describe as XML (a DataContractSerializer or custom formatter, or a type with a form XML bodies do not cover), and a
  minimal API string declared with a media type other than JSON, are exported as binary responses with a warning (SV29)
  instead of failing export.
- `@kkdev92/tisilia-explorer` depends on `vite` 8.3.2 instead of 8.3.1.

### Fixed

- An MVC action that declares a polymorphic response type — `ActionResult<Shape>`, `[ProducesResponseType<Shape>]` — and
  passes the value to `Ok(value)` was described as a tagged union, but MVC writes such a value with its own type, without
  the discriminator, so the client failed to decode it. Export now refuses that response wherever it reads the source, and
  says to return the value itself, which MVC writes with the declared type.
- With `TisiliaOptions.DateTimes.Default = Local`, the client sent DateTime dictionary keys of one instant written with
  different offsets as different keys, and the server kept only one of them. These keys now follow the rules of the
  mixed DateTime keys.
- A request value that contains itself made the client recurse until the stack overflowed. It is now refused with a codec
  failure, or written with `$ref` where the server reads references.
- Minimal API parameters bound by their type's `BindAsync` (`IBindableFromHttpContext<T>`) were left out of the contract,
  so a generated client sent nothing for them. Export now describes them as declared, and reports an undeclared one (SV30).
- A body parameter that the endpoint does not read as JSON — `[Consumes("application/xml")]`, or a minimal API that
  declares only `text/json` — was exported as a JSON body, which the server answered with 415. A body MVC's
  XmlSerializer formatter reads is now an XML body; one another MVC input formatter reads is sent as the bytes the caller
  gives, with a warning; a body no client can send is reported (SV29).
- An MVC action that returns a `string` with `[Produces("text/xml")]` was described as a text response, but MVC's string
  formatter writes only `text/plain`: the XML formatter writes the string as `<string>…</string>`, which the client
  returned as the value, markup included. It is now an XML response whose value is the string.
- Controller action parameters whose type MVC reads from one value through a `TypeConverter` or `TryParse` — `Int128`,
  `Version`, `IPAddress`, a type with its own `TryParse` — were exported as plain strings, because MVC's ApiExplorer
  describes them as `string`. Export now reads the parameter's own type: the additional codec types bind through their
  codec binders in the route, query, headers and JSON bodies, and other parsed types are sent as text with a warning.
- A minimal API `IFormFileCollection` parameter, which receives every file of the request, was exported next to file
  fields inside constructor-bound models or model collections, whose files it then received too. The rule now counts
  every file field of the form. A controller action's `IFormFileCollection`, which receives only the files of its name,
  no longer counts as taking every file, and a minimal API model member of that type is supported when it is the
  operation's only file field.
- A type that both controller actions and minimal API endpoints serve was described once, with the JSON options of
  whichever endpoint export read first, also when MVC's options name or convert types otherwise
  (`AddJsonOptions`): a generated client then sent the other side names it does not read — an MVC action with snake_case
  names bound an empty model — and expected names it does not write. MVC models now have their own ids when MVC's
  options describe types otherwise than the minimal API's; one converter type with other settings on each side is
  reported (SV16).
- `tisilia conformance` failed with `adapter.unknown-for-profile` when a codec was reached only from route, query or header
  parameters, form fields or text bodies. Such codecs now get domain-validation cases only.
- A contract whose types are all builtin scalars generated a `models/index.ts` that TypeScript rejected as not a module
  (TS2306), so the generated client did not compile.
- DateTime dictionary keys now honor application converter bindings. Conformance resolves builtin map comparers instead of
  silently skipping their map/object cases, and normalizes Local map keys in the recorded server zone.
- Exported CSRF requirements now follow the endpoint's effective antiforgery metadata, including explicit overrides.
- Explorer's generated client snippets for byte arrays now pass the diagnostic path to `decodeBase64`, so they compile
  against the runtime's public signature.
- `generate` reported a generation manifest it could not read — broken, or written by a version of Tisilia with another
  format — against the config file, at JSON Pointers the config does not have. It now names the manifest, the version that
  wrote it and how to recover; `--force` does not apply. The getting-started guide no longer says that `--force` overwrites
  files the generator did not write.

### Compatibility

- Form requests add `kind: "form"`, whose fields may declare indexed collection encoding and MVC's defined-enum
  restriction; raw uploads add `requestBody.kind: "binary"`; SSE responses and adapters add `kind: "sse"`; a `DateTime`
  without a declaration uses the new builtin `datetime` scalar; request identities add `bodyKind: "binary"` with
  canonical base64 body text. Use matching updated exporter, generator, runtime and Nuxt packages; older tools reject
  these variants.
- The runtime's `RequestBodyDescriptor` is now a union of JSON, binary, form and XML descriptors. Binary, form and XML
  descriptors carry `kind`; a JSON descriptor omits it or uses `"json"`. Narrow the union before reading `codec`.
- Finite SSE calls return event arrays; subscriptions do not retain events and cannot be automatically hydrated.
- Operations with an undeclared `BindAsync` parameter or a body that the endpoint does not read as JSON, which earlier
  versions exported with a wrong request, now fail export with a diagnostic.
- A parameter that the server parses with its type's own parser carries the new server acceptance
  `tisilia.accept.server-parsed@0.1`, and such a form field `serverParsed`; older tools reject both.
- When MVC's JSON options describe types otherwise than the minimal API's (naming or key policy, number handling, ignore
  conditions, reference handling, converter types, resolvers), MVC models get ids of their own: re-export and regenerate.
  A type both sides serve then has two TypeScript names, one of them with a number.
- SSE response bodies may carry `resume: "last-event-id"`, as may the runtime's SSE response descriptors; a subscription
  result reports `reconnections`, and `ClientOptions` takes `reconnect`. Older tools reject the field.
- A generated client's raw upload body is typed `Uint8Array | ReadableStream<Uint8Array>`; `PreparedRequest` may carry a
  `bodyStream` instead of `bodyBytes`, and a custom `transport.fetch` may receive a stream body with `duplex: "half"`.
- Object, array and tagged-union wires may carry `referenceMetadata: true`, and the runtime's object, array, map and
  tagged-union codec descriptors take a matching `referenceMetadata` option; older tools reject the field.
- Form value fields of the additional codec types carry the parameter grammar their text follows (`grammarId`); MVC form
  values that the server reads with the request culture are marked `requestCulture`; form dictionaries are fields of
  `kind: "map"` with a `keyUse`.
- XML bodies add `requestBody.kind: "xml"` and `body.kind: "xml"` with a root element, the wire shapes `xml-text`,
  `xml-element` and `xml-items`, codecs bound to `tisilia.binding.xml-serializer@0.1`, the result adapter kind `xml`, and
  the runtime's `xml` request and response descriptors; request identities of XML bodies use `bodyKind: "binary"`.
  Validation adds SV55. Older tools reject these variants.
- `ContractBuilder.ArrayOf`, `MapOf` and `ObjectOf`, the `ClrTypeMapper` constructor and
  `TisiliaContractExporter.Diagnose` take new optional parameters. Calls compile unchanged, but an assembly compiled
  against 0.1.0-alpha that calls them has to be rebuilt.
- Use matching **0.2.0-alpha** NuGet and npm packages when exporting contracts and generating clients.

## [0.1.0-alpha] - 2026-10-05

The first preview.

### Added

- **ASP.NET Core integration** for explicitly registered minimal API and controller operations. Export captures endpoint
  metadata and System.Text.Json settings, with actionable diagnostics for wire formats that cannot be described exactly.
  Applications can serve the contract and opt into a response header identifying it.
- **API documentation in contracts and generated clients**, including XML comments, endpoint and response descriptions,
  validation attributes, defaults and deprecation notices.
- **Contract validation and TypeScript generation** for models, codecs, operations and clients, with canonical hashing,
  generated-file ownership tracking and portable codec generation.
- **CLI tooling** for project initialization, export, validation, compatibility checks, contract diffs, client generation,
  codec installation, conformance runs, Explorer builds and watch mode. `doctor` reports metadata diagnostics and
  incomplete analysis without invoking endpoint handlers.
- **Exact data codecs and lossless JSON** for int64, decimal, binary floats, GUIDs, dates, times and durations, plus
  optional codecs for additional .NET types and declared `DateTime` wire formats.
- **Typed HTTP calls** that return a declared response case or a named failure. Optional/default routes, complex optional
  separators and catch-all parameters use resolved endpoint metadata; enum route, query and header parameters are supported.
- **Bounded binary responses** declared through standard `Produces` metadata, returned as `Uint8Array` with advisory filenames.
- **Codec conformance evidence** from running contract-derived cases through server converters and generated clients.
  Generation can use this evidence to report qualified codec coverage; it does not establish unobserved HTTP behavior.
- **Nuxt integration** with request-scoped clients, allowlisted SSR header forwarding and hydration envelopes bound to the
  contract, request and page. Binary SSR results are excluded from hydration payloads.
- **API Explorer** using the generated client's codecs, with authorization controls, API documentation, Japanese and
  English interfaces, and file saving from buffered responses after explicit confirmation.

### Security

- Explicit execution permission for commands that run application or build code.
- A shared deadline across provider, fetch, response reading and decoding. Transport failures use fixed diagnostics
  instead of exposing underlying adapter or stream error messages, causes or stacks.

### Compatibility

- Targets .NET 10 (`net10.0`), TypeScript 6, Node.js 24 and current major browsers.
- The contract, Codec ABI, portable codec DSL, control documents and conformance protocol use **0.1**; the standard
  conformance suite uses **0.1.0**.
  Use matching **0.1.0-alpha** NuGet and npm packages when exporting contracts and generating clients.
- Custom fetch adapters must expose a Web `ReadableStream` or a native `null` body.
- The .NET packages and `@kkdev92/tisilia-runtime` have no third-party runtime dependencies.

[Unreleased]: https://github.com/kkdev92/tisilia/compare/v0.14.1-alpha...HEAD
[0.14.1-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.14.1-alpha
[0.14.0-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.14.0-alpha
[0.13.0-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.13.0-alpha
[0.12.0-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.12.0-alpha
[0.11.0-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.11.0-alpha
[0.10.0-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.10.0-alpha
[0.9.2-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.9.2-alpha
[0.9.1-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.9.1-alpha
[0.9.0-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.9.0-alpha
[0.8.0-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.8.0-alpha
[0.7.1-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.7.1-alpha
[0.7.0-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.7.0-alpha
[0.6.1-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.6.1-alpha
[0.6.0-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.6.0-alpha
[0.5.0-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.5.0-alpha
[0.4.1-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.4.1-alpha
[0.4.0-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.4.0-alpha
[0.3.1-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.3.1-alpha
[0.3.0-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.3.0-alpha
[0.2.0-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.2.0-alpha
[0.1.0-alpha]: https://github.com/kkdev92/tisilia/releases/tag/v0.1.0-alpha
