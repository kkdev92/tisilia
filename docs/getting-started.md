# Getting started

Build a local order API and call it from a generated TypeScript client.
The result shows a 64-bit integer and a decimal with its trailing zero intact.
This walkthrough uses the .NET 11 SDK and Node.js 24. You will install TypeScript 6 locally.

## Installation

Start in an empty folder outside any existing project. This folder is the sample root.
Use Bash or PowerShell. The following commands install the CLI locally and match
the server and runtime packages to its version, including the prerelease suffix.

```bash
dotnet new web --framework net11.0 --output src/Api
dotnet new tool-manifest
dotnet tool install --local Kkdev92.Tisilia.Tool --prerelease
dotnet tisilia version
dotnet add src/Api package Kkdev92.Tisilia.AspNetCore --version "$(dotnet tisilia version)"
mkdir src/web
cd src/web
npm init -y
npm pkg set type=module
cd ../..
npm --prefix src/web install "@kkdev92/tisilia-runtime@$(dotnet tisilia version)"
npm --prefix src/web install --save-dev "typescript@6" "@types/node@24"
```

Save this as `src/web/tsconfig.json`. The client runs as a Node.js ES module.
For Vite or Nuxt, see [bundler configuration](generation.md#4-configure-and-generate).

```json
{
  "compilerOptions": {
    "target": "ES2022",
    "module": "NodeNext",
    "moduleResolution": "NodeNext",
    "types": ["node"],
    "strict": true,
    "exactOptionalPropertyTypes": true,
    "rootDir": "src",
    "outDir": "dist"
  },
  "include": ["src"]
}
```

## Register an order

Replace `src/Api/Program.cs` with the [order endpoint](../README.md#register-one-operation).
The sample registers `orders.get` and returns a fictional order for any GUID.
Keep the default implicit usings enabled.

## Generate the client

Export builds and starts the application. Startup work, including migrations and
hosted services, can run. Use only a trusted project with isolated settings.
From the sample root, generate into a new directory.

```bash
dotnet tisilia export --project src/Api --allow-execute-project
dotnet tisilia init --contract src/Api/tisilia.contract.json --output src/web/src/api --module-mode nodenext
dotnet tisilia generate --config tisilia.json
```

Look for `src/Api/tisilia.contract.json`, a root `tisilia.json` and the generated
`src/web/src/api/index.ts`. Keep hand-written files outside the generated directory.
Run `init` only once. After editing an endpoint, repeat `export` and `generate`.

## Confirm the round trip

Copy [the client call](../README.md#read-the-order) into `src/web/src/order.ts`.
In one terminal at the sample root, start the API and leave it running.

```bash
dotnet run --project src/Api --no-launch-profile -- --urls http://127.0.0.1:5088
```

Wait until the API is listening. If the port is in use, change it in both the
command and the client's `baseUrl`. In a second terminal at the sample root,
compile the client and run it.

```bash
cd src/web
npx tsc -p tsconfig.json
node dist/order.js
```

Expect these two lines.

```text
9007199254740993n
1234.50
```

The first is a bigint. `formatDecimal` renders the second with its original scale.
Stop the API with Ctrl+C. If the call fails, check the API address and the failure
kind in the error message, then see [troubleshooting](diagnostics.md).

## Find a topic in the detailed guides

The original numbered steps and their examples are now grouped by task.

- <a name="1-register-the-operations-server"></a>[1. Register the operations (server)](generation.md#1-register-the-operations-server)
- <a name="2-install-the-cli"></a>[2. Install the CLI](generation.md#2-install-the-cli)
- <a name="3-export-the-contract"></a>[3. Export the contract](generation.md#3-export-the-contract)
- <a name="4-configure-and-generate"></a>[4. Configure and generate](generation.md#4-configure-and-generate)
- <a name="5-call-the-api"></a>[5. Call the API](client-usage.md#5-call-the-api)
- <a name="the-contract-guard"></a>[The contract guard](client-usage.md#the-contract-guard)
- <a name="reading-response-headers"></a>[Reading response headers](client-usage.md#reading-response-headers)
- <a name="one-host-several-clients"></a>[One host, several clients](client-usage.md#one-host-several-clients)
- <a name="operations-as-values"></a>[Operations as values](client-usage.md#operations-as-values)
- <a name="6-what-the-types-say"></a>[6. What the types say](type-mapping.md#6-what-the-types-say)
- <a name="c-unions"></a>[C# unions](type-mapping.md#c-unions)
- <a name="7-what-is-not-supported-and-how-it-is-reported"></a>[7. What is not supported, and how it is reported](limitations.md#7-what-is-not-supported-and-how-it-is-reported)
- <a name="responses-read-from-the-handler"></a>[Responses read from the handler](binding.md#responses-read-from-the-handler)
- <a name="failures-every-operation-shares"></a>[Failures every operation shares](binding.md#failures-every-operation-shares)
- <a name="custom-resolvers-and-type-info-modifiers"></a>[Custom resolvers and type info modifiers](binding.md#custom-resolvers-and-type-info-modifiers)
- <a name="custom-binding-declarations"></a>[Custom binding declarations](binding.md#custom-binding-declarations)
- <a name="models-of-a-controller-action"></a>[Models of a controller action](binding.md#models-of-a-controller-action)
- <a name="form-fields-and-files"></a>[Form fields and files](forms.md#form-fields-and-files)
- <a name="xml-bodies"></a>[XML bodies](formats.md#xml-bodies)
- <a name="server-sent-events"></a>[Server-sent events](formats.md#server-sent-events)
- <a name="endpoint-specific-json-settings"></a>[Endpoint-specific JSON settings](formats.md#endpoint-specific-json-settings)
- <a name="8-troubleshooting"></a>[8. Troubleshooting](diagnostics.md#8-troubleshooting)
- <a name="trying-a-build-from-source"></a>[Trying a build from source](diagnostics.md#trying-a-build-from-source)

[All guides](README.md)
