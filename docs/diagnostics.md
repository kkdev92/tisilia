# Troubleshoot export and generation

[Tisilia](../README.md) · [All guides](README.md)

Find the failing step and compare the diagnostic message with the table below. For the earlier numbered steps, see [generation](generation.md), [calling the API](client-usage.md) and [types](type-mapping.md).

[8. Troubleshooting](#8-troubleshooting) · [Check an existing API](#check-an-existing-api) · [Trying a build from source](#trying-a-build-from-source)

## 8. Troubleshooting

| message | what to do |
|---|---|
| `config apiId 'a' does not match the contract's apiId 'b'` | the config points at another API's contract; fix `contract` or `apiId` |
| `module '…': artifact '…' is not installed at …` | copy the module there; for `tisilia-additional`: `dotnet tisilia codec install-additional --project <app dir>`. An assembly of the application: build the configuration its path names, and give `export` and `conformance` the same `--configuration` |
| `module '…': the application runs … where the contract declares …` (`conformance`) | the application was built in another configuration than for `export`, or changed since: give both commands the same `--configuration`, and export again after a change |
| `artifact '…' digest … does not match the contract; it differs only in line endings` | Check [line endings](generation.md#4-configure-and-generate). Preserve local edits. In a clean worktree, mark the affected module scripts `-text` in `.gitattributes` and restore just those files from the trusted revision. For `tisilia-additional`, use `codec install-additional`. |
| `DateTime parameter … declared Local` | use the default mixed wire, Utc, Unspecified, or DateTimeOffset ([type mapping](type-mapping.md)) |
| `… declares no response types`, `… declares only 404 …` (SV34) | nothing says what the operation answers when it succeeds. The message names the return path the source generator could not read; declare every response, the success too, with `.Produces<T>()` / `[ProducesResponseType]`, or return a typed result |
| `the application was not exported: <n> error(s), see …` | each error in that file names the operation, the cause and what to change |
| `export host exited with <code>` | the application failed to start; its log is above the message. With code 0 its `Main` caught the exception, or it does not call `AddTisilia`. Startup work that cannot run on this machine can be left out of the run ([export settings](generation.md#3-export-the-contract)) |
| `doctor: analysis-incomplete; … application did not produce a doctor report; startup or metadata failed` | the application did not start, and doctor withholds its exception text: run `export` with the same settings to see the application's log. Export and doctor run startup only and serve no request, so the configuration startup reads — connection strings, an identity provider's authority — can be placeholders passed as environment variables (`ConnectionStrings__Default=…`) as long as startup does not connect; startup work that does can be left out of these runs ([export settings](generation.md#3-export-the-contract)) |
| `the application did not finish the export within 120 s` | the application does not call `AddTisilia`, or its startup takes longer: `--timeout <seconds>` |
| `1 difference(s) … run generate` (`check`, exit 4) | regenerate and commit the output |
| `… check with that evidence before you generate` (`check`, exit 4, after a TIS1604 warning) | the output was generated with conformance evidence: pass `check` the same `--evidence` and `--trusted-issuer` |
| `… threw … as the server read this body, which the contract lets a client send` (`conformance`) | a constructor or a setter refuses a value the contract allows, so the server fails a request that has it. Declare a member that takes no null as not nullable; a [paired codec](paired-codecs.md) brings any other rule to the client, which then refuses the value before it sends |
| `compiled files next to the generated ones` (`conformance`, TIS1507) | a bundler loads them in place of the generated TypeScript: delete them, or compile the whole output there ([details](conformance.md#a-client-the-bundler-compiles)) |
| `… were compiled from the previous output, and generation changed or removed the .ts next to them` (`generate`, TIS1507) | compile the output again, run `conformance` again when evidence qualifies it, and delete the `.js` of a file generation removed |
| a browser call returns `transport-failure`, `reason: "network"`, "Failed to fetch (the cause is not exposed to scripts …)", although the API is up | browsers do not tell scripts why a fetch failed; their developer console does. Usually CORS ([client setup](client-usage.md)) or a redirect, which the client never follows: cookie authentication still sends unauthenticated calls of minimal API handlers returning `IResult` (`Results.Ok(…)`), `string` or `void` to its login page (302) — call `.DisableCookieRedirect()` on them or their group to get 401/403. Node's fetch names it: `reason: "redirect"` |
| a call returns `unexpected-response` with status 400 | ASP.NET Core refused an argument before the handler ran, and the operation does not declare that answer: `doctor` lists such operations, and [Failures every operation shares](binding.md#failures-every-operation-shares) says how to declare it |
| a call returns `transport-failure`, `reason: "request-encoding"`, with `undefined-not-allowed` | a request object has a present member whose value is `undefined`; omit the member, or send null only when its type and the application allow it. Enable `exactOptionalPropertyTypes` with `strict` to catch this during type checking ([compiler settings](generation.md#4-configure-and-generate) and [type mapping](type-mapping.md#6-what-the-types-say)) |

## Check an existing API

`doctor` starts the application. Use a trusted project with isolated settings, and review
[startup side effects](generation.md#3-export-the-contract) first. The optional
`--allow-execute-binders` also executes declared binding code. Neither flag creates a sandbox.

From the application's repository root, adjust the project path and choose a new output file.

```bash
dotnet tisilia doctor --project src/Api --allow-execute-project --format json --output doctor.json
```

Open `doctor.json` to see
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
validates and whose responses do not have [the 400 it answers then](binding.md#failures-every-operation-shares): these are listed once
for controllers and once for minimal APIs (`validationGaps`), with the way to declare it. The
report is written to `--output` (next to the project without it); with `--format json` and `--output`, stdout carries a
summary of it rather than the same JSON again — the counts, how many operations have each readiness, how many causes
and operations each reason has, how many types and operations each unbound converter and each conformance gap has, and how
many operations each validation gap has (`tisilia.doctor-summary`). Exit 0 means
metadata is supported, 3 means blockers, and 6 means startup/metadata analysis is incomplete. The check sends no HTTP requests to API handlers. Strict export writes no partial contract.

## Trying a build from source

From the Tisilia repository, [build the frontend before the backend](../PROJECT_GUIDE.md#prerequisites)
so that the Explorer bundle is available. Use a dedicated local feed for a source build.

```text
dotnet pack src/backend/Tisilia.AspNetCore -c Release -o ../feed     # likewise Abstractions, Generator, Tool, Explorer
npm pack -w "@kkdev92/tisilia-runtime"                                 # then: npm install ../tisilia/kkdev92-tisilia-runtime-<version>.tgz
```

Add `<add key="tisilia" value="../feed" />` under `packageSources` in the consumer's
`nuget.config`. Adjust the path to the local feed. Install the CLI from that feed,
for example with `dotnet tool install --local Kkdev92.Tisilia.Tool --add-source ../feed --prerelease`.

The repository's `scripts/install-check.ps1` uses an isolated feed and fresh consumer projects.
NuGet can reuse packages from its global cache. Use a unique version for each local build
(for example, `-p:VersionSuffix=alpha.local2`) or a fresh, isolated package cache.
