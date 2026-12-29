# Responses, resolvers and binding

[Tisilia](../README.md) · [All guides](README.md)

Find how handlers, resolvers and controller models are interpreted. See also [form fields](forms.md).

[Responses read from the handler](#responses-read-from-the-handler) · [Failures every operation shares](#failures-every-operation-shares) · [Custom resolvers and type info modifiers](#custom-resolvers-and-type-info-modifiers) · [Custom binding declarations](#custom-binding-declarations) · [Models of a controller action](#models-of-a-controller-action)

## Responses read from the handler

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

## Failures every operation shares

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

## Custom resolvers and type info modifiers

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

## Custom binding declarations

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

[`dotnet tisilia doctor`](diagnostics.md#check-an-existing-api) with `--allow-execute-binders` calls every declared binding with a request that records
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

## Models of a controller action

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
