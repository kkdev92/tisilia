# Forms and file uploads

[Tisilia](../README.md) · [All guides](README.md)

Check the binding rules for the API style and the shape of the model before adding a file field.

## Form fields and files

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
[a query model](binding.md#models-of-a-controller-action) are, except that a value type which starts as 0 is required only with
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
