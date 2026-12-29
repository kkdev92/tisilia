# Type mapping and value semantics

[Tisilia](../README.md) · [All guides](README.md)

Check how a .NET declaration appears in a client and how a value travels over the wire. [Review custom codecs](paired-codecs.md) when built-in mappings do not apply.

[6. What the types say](#6-what-the-types-say) · [C# unions](#c-unions)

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

### Null in collections

The items of a collection and the values of a dictionary may be null whatever their annotation says,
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
