# Tisilia

![Tisilia — .NET and TypeScript, connected down to what the types mean.](./assets/brand/tisilia/banners/readme-banner-light.jpg)

**Generate a TypeScript client from your ASP.NET Core API.**

<a name="features"></a><a name="why-tisilia"></a>

An order revision of `9007199254740993L` arrives as `9007199254740993n`.
A total of `1234.50m` arrives as a Decimal that keeps the trailing zero.
The generated client reads both values without rounding them through a JavaScript `number`.

[![NuGet](https://img.shields.io/nuget/vpre/Kkdev92.Tisilia.AspNetCore)](https://www.nuget.org/packages/Kkdev92.Tisilia.AspNetCore)
[![npm](https://img.shields.io/npm/v/@kkdev92/tisilia-runtime)](https://www.npmjs.com/package/@kkdev92/tisilia-runtime)
[![CI](https://github.com/kkdev92/tisilia/actions/workflows/ci.yml/badge.svg)](https://github.com/kkdev92/tisilia/actions)
[![OpenSSF Best Practices](https://www.bestpractices.dev/projects/15238/badge)](https://www.bestpractices.dev/projects/15238)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)

<a name="platform-requirements"></a>

> **Status:** `0.14.0-alpha`. APIs and contract formats may change before 1.0.
> Use the same Tisilia version for the server package, CLI and runtime.
> The example uses .NET 11, Node.js 24 and TypeScript 6.
>
> This README follows the `main` branch, which is ahead of `0.14.0-alpha`. See the [unreleased changes](CHANGELOG.md#unreleased).

<a name="table-of-contents"></a>

[Build the example](docs/getting-started.md) · [Explore an API](docs/explorer.md) · [Use Nuxt](docs/nuxt.md) · [All guides](docs/README.md)

## Quick Start

<a name="installation"></a>

[Start in an empty folder](docs/getting-started.md#installation) to create a Minimal API
in `src/Api` and a Node.js client in `src/web`. That walkthrough installs the server
package, local CLI and TypeScript runtime. For an existing web app, see
[the bundler and controller examples](docs/generation.md).

### Register one operation

Replace the sample's `src/Api/Program.cs` with this code.
Only endpoints marked for Tisilia appear in the contract.

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddTisilia(o => o.ApiId = "shop");
var app = builder.Build();

app.MapGet("/orders/{id:guid}", (Guid id) => new Order(id, 9007199254740993L, 1234.50m))
   .WithTisiliaOperation("orders.get");

app.Run();

public sealed record Order(Guid Id, long Revision, decimal Total);
```

<a name="how-it-works"></a>

### Export and generate

Export builds the API and **runs its startup code**, including startup migrations.
Use a trusted project with development settings. For the first run, start
in the sample root and choose an empty output directory.

```bash
dotnet tisilia export --project src/Api --allow-execute-project
dotnet tisilia init --contract src/Api/tisilia.contract.json --output src/web/src/api --module-mode nodenext
dotnet tisilia generate --config tisilia.json
```

`export` writes the contract. `init` creates the configuration once.
After the API changes, run `export` and `generate` again.

![Generating a TypeScript client from an exported ASP.NET Core contract](docs/images/generate-client.gif)

### Read the order

Save this as `src/web/src/order.ts`. Use the same address when you
[start the API and run the client](docs/getting-started.md#confirm-the-round-trip).

```ts
import { formatDecimal, guid } from "@kkdev92/tisilia-runtime";
import { createShopClient } from "./api/index.js";

const shop = createShopClient({ baseUrl: "http://127.0.0.1:5088" });
const result = await shop.ordersGet({ id: guid("0f8fad5b-d9cb-469f-a165-70867728950e") });

if (result.kind !== "response") {
  throw new Error(`orders.get failed (${result.kind})`);
}

console.log(result.data.revision);               // 9007199254740993n
console.log(formatDecimal(result.data.total));   // 1234.50
```

![VS Code showing completions for the generated shop client](docs/images/typed-client.png)

## Keep generated code in sync

Commit the contract and generated files together. In a trusted CI environment,
run both checks from the root. The first starts the application and compares the
contract. The second checks the generated files. Exit code 4 indicates drift.

```bash
dotnet tisilia export --project src/Api --allow-execute-project --check
dotnet tisilia check --config tisilia.json
```

## What Is Guaranteed

Tisilia reads the registered endpoints and their effective System.Text.Json
options. When it cannot describe a supported operation precisely, export reports
a diagnostic. [Review the checks and their scope](docs/contract.md).

## Known Limitations

- The application must start during export. [Skip startup work during export](docs/generation.md#3-export-the-contract).
- Custom converters may need a [paired codec](docs/paired-codecs.md).
- Review [binding and response limits](docs/limitations.md) before adopting an existing API.

<a name="security-and-privacy"></a>

Keep the Explorer and contract routes in Development. To expose either route
elsewhere, review the [authorization requirements](docs/contract.md#security-and-privacy).

## Try the Explorer

Inspect a request and its decoded response in the browser.
[Set up Tisilia Explorer](docs/explorer.md) or [generate API documentation](docs/api-documentation.md).

![An order operation and its sample response in Tisilia Explorer](docs/images/explorer-orders.png)

## Documentation

[Platform requirements](docs/contract.md#platform-requirements) · [Type mapping](docs/type-mapping.md) · [Client usage](docs/client-usage.md) · [Troubleshooting](docs/diagnostics.md) · [Conformance](docs/conformance.md)

<a name="contributing"></a><a name="support--maintenance-policy"></a>

## Help and contributions

Read the [project guide](PROJECT_GUIDE.md) before opening an issue or working on a change.
It covers [bug reports](PROJECT_GUIDE.md#reporting-a-problem), [development](PROJECT_GUIDE.md#development-instructions) and [verification](PROJECT_GUIDE.md#verifying-a-change).
Report vulnerabilities [privately](SECURITY.md).

Breaking changes are listed in the [changelog](CHANGELOG.md). Semantic versioning applies from 1.0.0.

[Contributing](https://github.com/kkdev92/.github/blob/main/CONTRIBUTING.md) · [Best-effort support](https://github.com/kkdev92/.github/blob/main/SUPPORT.md)

## License

The source code is [MIT licensed](LICENSE). Keep the [third-party notices](NOTICE) and the [Explorer notices](src/frontend/explorer/NOTICE) with the corresponding distributions.

## Brand assets

The Tisilia name, logos and Tisilia-chan artwork have separate [brand usage guidance](assets/brand/tisilia/BRAND-ASSET-POLICY.md). It covers permitted references and limits on endorsement and reuse. Some artwork was created with generative AI and curated for this project.
