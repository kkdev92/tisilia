# Register, export and generate

[Tisilia](../README.md) · [All guides](README.md)

These snippets adapt an existing weather API in `src/Api`. Choose either a Minimal API
or a controller, then [call the generated client](client-usage.md#5-call-the-api).
For a complete example in an empty folder, follow [Getting started](getting-started.md).

[1. Register the operations (server)](#1-register-the-operations-server) · [2. Install the CLI](#2-install-the-cli) · [3. Export the contract](#3-export-the-contract) · [4. Configure and generate](#4-configure-and-generate)

## 1. Register the operations (server)

```text
dotnet add src/Api package Kkdev92.Tisilia.AspNetCore --prerelease
```

**Minimal API.** Use the existing `builder` and forecast collection.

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

**Controller.** Register `AddTisilia` with the same API ID before building the app.
Keep the existing controller mapping, route, and action body. Add the attribute to the action.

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

From the repository root, skip the first line if a tool manifest already exists.
Use the same Tisilia version for the API package, CLI and frontend runtime.

```text
dotnet new tool-manifest            # once per repository
dotnet tool install --local Kkdev92.Tisilia.Tool --prerelease
dotnet tisilia version
```

## 3. Export the contract

**Export runs application startup.** Check migrations, credentials and hosted services
before using this flag. Use an isolated development environment with a trusted project.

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
the caller is JavaScript. See [What the types say](type-mapping.md#6-what-the-types-say) for omission and null, and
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

## Format versions and Native AOT

The contract, Codec ABI, portable DSL, configuration and conformance formats use version 0.1.
Export and generate with the same Tisilia version. After a format change, re-export the contract and regenerate clients and evidence;
replacing version strings does not migrate existing artifacts.

Native AOT and trimmed applications (`dotnet new webapiaot`) are supported: their source-generated `JsonSerializerContext` is
recorded in the contract with what decides its execution path, and `export` runs the application under the JIT
(`dotnet run`), so the published binary is not needed. A type the context does not list is reported by the export, as it
would fail when the endpoint is called — add `[JsonSerializable(typeof(T))]`. The published application sends the header of
[the contract guard](client-usage.md#the-contract-guard) only from the exported contract (`ExportedContracts`).

Next, [call the weather API](client-usage.md#5-call-the-api).
