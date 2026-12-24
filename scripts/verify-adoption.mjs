import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createServer } from "node:http";
import { readdir, readFile, writeFile, mkdir } from "node:fs/promises";
import { resolve, extname } from "node:path";
import { pathToFileURL } from "node:url";
import { build } from "esbuild";
import { computed, reactive } from "vue";
import { chromium, firefox, webkit } from "@playwright/test";
import { runHttpCases } from "../tests/http/adoption-cases.mjs";

const root = resolve(import.meta.dirname, "..");
const out = resolve(root, "artifacts/adoption-compatibility");
const cli = resolve(root, "src/backend/Tisilia.Tool/bin/Debug/net11.0/Tisilia.Tool.dll");
const project = resolve(root, "tests/fixtures/AdoptionApi");
const fixture = resolve(project, "bin/Debug/net11.0/AdoptionApi.dll");
const api = "http://127.0.0.1:4178";
const baseUrl = api + "/base";
const processes = [];
const report = { node: process.version, os: process.platform, architecture: process.arch, runs: [], browsers: {}, diagnostics: [] };
await mkdir(out, { recursive: true });
function processRun(command, args, env = {}) {
  return new Promise((resolveRun, reject) => {
    const child = spawn(command, args, { cwd: root, windowsHide: true, env: { ...process.env, MSBUILDDISABLENODEREUSE: "1", ...env }, stdio: ["ignore", "pipe", "pipe"] });
    let stdout = "", stderr = "";
    child.stdout.on("data", b => { stdout += b; }); child.stderr.on("data", b => { stderr += b; }); child.on("error", reject);
    child.on("close", code => resolveRun({ code, stdout, stderr }));
  });
}
async function command(args, expected = 0, env = {}) {
  const result = await processRun("dotnet", [cli, ...args], env);
  assert.equal(result.code, expected, `CLI ${args[0]}: ${result.stderr}\n${result.stdout}`); return result;
}
async function start(mode, port, env = {}) {
  const child = spawn("dotnet", [fixture], { cwd: project, windowsHide: true, env: { ...process.env, ADOPTION_MODE: mode, ASPNETCORE_ENVIRONMENT: "Development", ASPNETCORE_URLS: `http://127.0.0.1:${port}`, TISILIA_EXPORT_OUTPUT: "", TISILIA_DOCTOR_OUTPUT: "", ...env }, stdio: ["ignore", "pipe", "pipe"] });
  processes.push(child); let logs = ""; child.stdout.on("data", b => { logs += b; }); child.stderr.on("data", b => { logs += b; });
  for (let i = 0; i < 200; i++) {
    if (child.exitCode !== null) throw new Error(`fixture ${mode} exited: ${logs}`);
    try { if ((await fetch(`http://127.0.0.1:${port}/counts`)).ok) return child; } catch { }
    await new Promise(r => setTimeout(r, 50));
  }
  throw new Error(`fixture ${mode} did not start: ${logs}`);
}
let startupProbes = 0, startupWork = 0;
const server = createServer(async (req, res) => {
  if (req.url === "/startup") { startupProbes++; res.end("ok"); return; }
  if (req.url === "/startup-work") { startupWork++; res.end("ok"); return; }
  if (req.url === "/") { res.setHeader("content-type", "text/html"); res.end("<!doctype html><title>Adoption tests</title><button id='save'>Save</button><button id='dispose'>Dispose</button>"); return; }
  try {
    const path = resolve(root, "." + new URL(req.url, "http://fixture.test").pathname);
    if (!path.startsWith(root + (process.platform === "win32" ? "\\" : "/"))) throw new Error("outside root");
    res.setHeader("content-type", extname(path) === ".json" ? "application/json" : "text/javascript"); res.end(await readFile(path));
  } catch { res.writeHead(404); res.end(); }
});
try {
  await new Promise((r, reject) => { server.once("error", reject); server.listen(4179, "127.0.0.1", r); });
  await command(["export", "--project", project, "--allow-execute-project", "--no-build", "--output", resolve(out, "adoption.contract.json")]);
  // init writes only when the config is absent; a deterministic config keeps repeated verification reviewable.
  await writeFile(resolve(out, "tisilia.config.json"), JSON.stringify({ format: "tisilia.config", version: "0.1", apiId: "adoption-api", contract: "adoption.contract.json", output: "generated", target: { typescriptMinimumMajor: 6, ecmaScript: "ES2022", moduleMode: "bundler" }, selection: "explicit", coveragePolicy: "development", modules: [], portableProjects: [], limits: { maxBodyBytes: 16777216, maxDepth: 64, maxTokens: 1000000, maxNumberCharacters: 4096, timeoutMs: 30000, maxDiagnosticBytes: 262144 }, nuxt: { enabled: false, hydration: "browser-safe-only", sharedCache: false } }, null, 2));
  await command(["generate", "--config", resolve(out, "tisilia.config.json")]);
  await command(["check", "--config", resolve(out, "tisilia.config.json")]);
  // The client is TypeScript only, for a bundler. A conformance run compiles it for itself and leaves the output as it is. What it
  // observed is what qualified-only publishes, and a run on that smaller client finds the same operations.
  const everyOperation = resolve(out, "tisilia.config.json"), qualifiedOnly = resolve(out, "qualified-only.config.json");
  await writeFile(qualifiedOnly, JSON.stringify({ ...JSON.parse(await readFile(everyOperation, "utf8")), coveragePolicy: "qualified-only" }));
  const conformance = async (config, evidence) => {
    const files = () => readdir(resolve(out, "generated"), { recursive: true }), before = await files();
    const { stdout } = await command(["conformance", "--config", config, "--project", project, "--allow-execute-adapters", "--no-build", "--cases", "2", "--output", evidence, "--format", "json"]);
    assert.deepEqual(await files(), before);
    const { result } = JSON.parse(stdout); assert.equal(result.client.executed, "typescript");
    for (const name of ["generate", "check"]) await command([name, "--config", qualifiedOnly, "--evidence", evidence, "--trusted-issuer", "local"]);
    return result.operations.filter(o => o.status === "qualified").map(o => o.operationId);
  };
  const observed = await conformance(everyOperation, resolve(out, "every-operation.evidence.json")); assert.equal(observed.length, 43);
  assert.deepEqual(await conformance(qualifiedOnly, resolve(out, "qualified-only.evidence.json")), observed);
  for (const name of ["generate", "check"]) await command([name, "--config", everyOperation]);
  const bundle = async (entry, file) => build({ entryPoints: [resolve(root, entry)], outfile: resolve(out, file), bundle: true, format: "esm", platform: "browser", target: "es2022", logLevel: "silent" });
  await bundle("src/frontend/explorer/src/snippets.ts", "snippets.mjs");
  const { clientSnippet } = await import(pathToFileURL(resolve(out, "snippets.mjs")));
  const uploadSnippet = clientSnippet({ apiId: "adoption-api", operationId: "upload.stream", baseUrl, credentials: [], reveal: true, args: { body: new Uint8Array([0, 255, 195, 40]) } }).replace("./api/index.js", "./generated/index.js");
  await writeFile(resolve(out, "upload-snippet.ts"), uploadSnippet);
  const formSnippet = clientSnippet({ apiId: "adoption-api", operationId: "forms.files", baseUrl, credentials: [], reveal: true, args: { body: { files: [{ fileName: "sample.bin", bytes: new Uint8Array([0, 255]) }] } } }).replace("./api/index.js", "./generated/index.js");
  await writeFile(resolve(out, "form-snippet.ts"), formSnippet);
  const complexFormSnippet = clientSnippet({ document: JSON.parse(await readFile(resolve(out, "adoption.contract.json"), "utf8")), apiId: "adoption-api", operationId: "forms.order", baseUrl, credentials: [], reveal: true, args: { body: { Lines: [{ Id: 9007199254740993n, Details: { Label: "日本", Tags: ["one"], Notes: [{ Text: "note" }] } }] } } }).replace("./api/index.js", "./generated/index.js");
  await writeFile(resolve(out, "complex-form-snippet.ts"), complexFormSnippet);
  const dateSnippet = clientSnippet({ apiId: "adoption-api", operationId: "datetime.query", baseUrl, credentials: [], reveal: true, args: { at: { kind: "datetime-local-wire", ticks: 639263774451234567n, offsetMinutes: 540 } } }).replace("./api/index.js", "./generated/index.js");
  await writeFile(resolve(out, "datetime-snippet.ts"), dateSnippet);
  await writeFile(resolve(out, "query-snippet.ts"), `
    import type { QueryRepeatedArgs } from "./generated/operations/index.js";
    const omitted: QueryRepeatedArgs = { tag: ["sample"] };
    const present: QueryRepeatedArgs = { tag: ["sample"], constructor: 3 };
    type Check<T extends false> = T;
    type RejectText = Check<{ tag: string[]; constructor: string } extends QueryRepeatedArgs ? true : false>;
  `);
  const typeCheck = async (...snippets) => {
    await writeFile(resolve(out, "tsconfig.json"), JSON.stringify({ compilerOptions: { target: "ES2022", module: "ESNext", moduleResolution: "Bundler", strict: true, exactOptionalPropertyTypes: true, noUncheckedIndexedAccess: true, skipLibCheck: true, noEmit: true }, include: ["generated/**/*.ts", ...snippets] }));
    const checked = await processRun(process.execPath, [resolve(root, "node_modules/typescript/bin/tsc"), "-p", resolve(out, "tsconfig.json")]);
    assert.equal(checked.code, 0, checked.stdout + checked.stderr);
  };
  await typeCheck("upload-snippet.ts", "form-snippet.ts", "complex-form-snippet.ts", "datetime-snippet.ts", "query-snippet.ts");
  await bundle("artifacts/adoption-compatibility/generated/index.ts", "generated.mjs");
  // An application that uses one operation holds this one and no other, and of the runtime the code for the kinds of its bodies.
  const written = [...(await readFile(resolve(out, "generated/operations/index.ts"), "utf8")).matchAll(/^export const (\w+Operation): .*\n {2}id: (".*"),$/gm)].map(([, name, id]) => ({ name, id }));
  const declared = new Map(JSON.parse(await readFile(resolve(out, "adoption.contract.json"), "utf8")).operations.map(o => [JSON.stringify(o.id), o]));
  assert.deepEqual(written.map(o => o.id).sort(), [...declared.keys()].sort());
  for (const { name, id } of written) {
    const { outputFiles: [file], metafile } = await build({ stdin: { contents: `import { execute } from "@kkdev92/tisilia-runtime"; import { ${name} } from "./generated/index.js"; console.log(execute, ${name});`, resolveDir: out, loader: "ts" }, bundle: true, format: "esm", platform: "browser", write: false, metafile: true, logLevel: "silent" });
    assert.deepEqual(written.filter(o => file.text.includes(`\n  id: ${o.id},\n`)).map(o => o.id), [id]);
    const inputs = Object.entries(Object.values(metafile.outputs)[0].inputs).filter(([, input]) => input.bytesInOutput > 0).map(([path]) => path);
    const { requestBody, responses } = declared.get(id), answers = kind => responses.some(r => r.body.kind === kind);
    for (const [module, needed] of [["http/forms.js", requestBody.kind === "form"], ["http/sse.js", answers("sse")], ["http/filename.js", answers("binary")], ["xml/parser.js", answers("xml")]]) {
      assert.equal(inputs.some(path => path.endsWith("/dist/" + module)), needed, `${name}: ${module}`);
    }
  }
  await bundle("src/frontend/explorer/src/download.ts", "download.mjs");
  const runtime = await import("../src/frontend/runtime/dist/index.js");
  const generated = await import(pathToFileURL(resolve(out, "generated.mjs")));
  const document = JSON.parse(await readFile(resolve(out, "adoption.contract.json"), "utf8"));
  const interpreted = runtime.createContractRegistry(document);
  const operations = new Map(Object.values(generated).filter(x => x && typeof x === "object" && "routePlan" in x).map(x => [x.id, x]));
  assert.equal(operations.size, 61);
  assert(operations.has("json.field"));
  assert(operations.has("query.repeated"));
  for (const source of [operations, interpreted.operations]) {
    const repeated = source.get("query.repeated");
    const query = args => runtime.prepareRequest(repeated, args, { baseUrl }).url.searchParams;
    assert.deepEqual([...query({ tag: ["one", "two"] })], [["tag", "one"], ["tag", "two"]]);
    assert.equal(query({ tag: ["one"], constructor: 3 }).get("constructor"), "3");
    for (const invalid of ["wrong", Object]) {
      assert.throws(() => query({ tag: ["one"], constructor: invalid }), { code: "type-mismatch", path: "/constructor" });
    }
    // Re-evaluate the same request when an initially absent member is added and removed.
    for (const [id, initial, field, value] of [
      ["query.repeated", {}, "tag", ["one"]],
      ["forms.values", { body: { value: "abc", id: 1n, amount: runtime.decimalFromString("1.00") } }, "tags", [1]],
      ["json.field", { body: {} }, "item", runtime.parseJson("42")],
    ]) {
      const args = reactive(initial);
      const target = args.body ?? args;
      const encode = () => {
        const request = runtime.prepareRequest(source.get(id), args, { baseUrl });
        return request.url.href + "|" + request.bodyText;
      };
      const cached = computed(encode);
      const empty = cached.value;
      target[field] = value;
      assert.notEqual(encode(), empty, id);
      assert.equal(cached.value, encode(), id);
      delete target[field];
      assert.equal(cached.value, empty, id);
    }
  }
  await start("valid", 4178); await start("before", 4180);
  for (const path of ["/v1/optional", "/v1/default", "/v1/stars/a//b/", "/v1/file", "/v1/async", "/v1/auth", "/v1/sse", "/v1/preserve"]) {
    const before = await fetch("http://127.0.0.1:4180/base" + path, { redirect: "manual" });
    const after = await fetch(baseUrl + path, { redirect: "manual" });
    assert.equal(after.status, before.status, path);
    for (const h of ["content-type", "content-disposition", "access-control-allow-origin"]) assert.equal(after.headers.get(h), before.headers.get(h), `${path} ${h}`);
    // Cookie redirects contain this fixture's origin. Only that known port differs; retain the entire destination path/query.
    if (before.headers.has("location")) {
      const a = new URL(after.headers.get("location")); const b = new URL(before.headers.get("location"));
      assert.equal(a.origin, api); assert.equal(b.origin, "http://127.0.0.1:4180");
      assert.equal(a.pathname + a.search + a.hash, b.pathname + b.search + b.hash);
    } else assert.equal(after.headers.get("location"), null);
    assert.deepEqual(new Uint8Array(await after.arrayBuffer()), new Uint8Array(await before.arrayBuffer()), path);
  }
  for (const origin of ["http://127.0.0.1:4180/base", baseUrl]) {
    const denied = await fetch(origin + "/v1/form", { method: "POST", body: new URLSearchParams({ value: "hello" }) }); assert.equal(denied.status, 400);
    const token = await fetch(origin + "/v1/csrf"); const cookie = token.headers.getSetCookie().map(c => c.split(";")[0]).join("; ");
    const form = new FormData(); form.append("value", "hello 日本");
    const accepted = await fetch(origin + "/v1/form", { method: "POST", headers: { cookie, RequestVerificationToken: await token.text() }, body: form });
    assert.equal(accepted.status, 200); assert.equal(await accepted.text(), "hello 日本");
    for (const browserOrigin of ["http://127.0.0.1:4179", "https://denied.invalid"]) {
      const cors = await fetch(origin + "/v1/file", { headers: { origin: browserOrigin } });
      assert.equal(cors.headers.get("access-control-allow-origin"), browserOrigin.includes("4179") ? browserOrigin : null);
    }
  }
  // A generated client knows its contract, so naming the header turns the guard on: every generated call below passes it against the
  // hash the running application computes for itself, and a response that names another contract is refused.
  const guard = { baseUrl, semanticHashHeader: "x-tisilia-contract", semanticHashHeaderPolicy: "required" };
  const otherContract = async (...request) => { const seen = await fetch(...request); const headers = new Headers(seen.headers); headers.set("x-tisilia-contract", "sha256:" + "0".repeat(64)); return new Response(seen.body, { status: seen.status, headers }); };
  const refused = await generated.createAdoptionApiClient({ ...guard, transport: { fetch: otherContract } }).fileGet();
  assert.equal(refused.kind, "contract-mismatch");
  assert.equal(refused.expectedSemanticHash, document.semanticHash);
  for (const [name, ops, client] of [["generated", operations, generated.createAdoptionApiClient(guard)], ["interpreter", interpreted.operations, undefined]]) {
    report.runs.push({ host: "Node", surface: name, cases: await runHttpCases(runtime, ops, client, baseUrl) });
  }
  for (const [mode, expected] of [["valid", 0], ["diagnostics", 3], ["excluded", 6], ["provider-failure", 6], ["startup-failure", 6], ["preserve", 0]]) {
    const output = resolve(out, `doctor-${mode}.json`);
    const result = await command(["doctor", "--project", project, "--no-build", "--allow-execute-project", "--format", "json", "--output", output], expected, { ADOPTION_MODE: mode });
    assert(!result.stdout.includes("TEST_SECRET") && !result.stderr.includes("TEST_SECRET"));
    // the report is in the file; stdout summarizes it
    const doctor = JSON.parse(await readFile(output, "utf8")); assert.equal(doctor.format, "tisilia.doctor-report"); assert.equal(doctor.exitCode, expected);
    const summary = JSON.parse(result.stdout); assert.equal(summary.format, "tisilia.doctor-summary"); assert.equal(summary.report, output);
    assert.deepEqual([summary.overall, summary.selectedCount, summary.analyzedCount, summary.unanalyzedCount, summary.exitCode], [doctor.overall, doctor.selectedCount, doctor.analyzedCount, doctor.unanalyzedCount, doctor.exitCode]);
    assert.equal(Object.values(summary.readiness).reduce((a, b) => a + b, 0), doctor.operations.length);
    assert.deepEqual(summary.causes.map(c => c.reasonCode).sort(), [...new Set(doctor.causes.map(c => c.reasonCode))].sort());
    // each converter without a binding once, in every report, with or without one
    assert.deepEqual(summary.unboundConverters.map(c => [c.converter, c.types, c.operations]), doctor.unboundConverters.map(c => [c.converter, c.types.length, c.operationIds.length]));
    // each converter whose registrations lack delegates conformance runs need once, likewise
    assert.deepEqual(summary.conformanceGaps.map(c => [c.converter, c.missing, c.types, c.operations]), doctor.conformanceGaps.map(c => [c.converter, c.missing, c.types.length, c.operationIds.length]));
    // the operations whose responses lack the answer of ASP.NET Core's validation, for controllers and for minimal APIs
    assert.deepEqual(summary.validationGaps.map(g => [g.api, g.operations]), doctor.validationGaps.map(g => [g.api, g.operationIds.length]));
    if (mode === "diagnostics") assert(doctor.causes.some(c => c.operationIds.includes("bad.date.one") && c.operationIds.includes("bad.date.two")));
    if (mode === "diagnostics") assert.deepEqual(doctor.unboundConverters.map(c => [c.converter, c.factory, c.types, c.operationIds, c.fix.includes("AddPaired (ConverterType = typeof(UnsupportedDateConverter))")]), [["UnsupportedDateConverter", false, ["System.DateTime"], ["bad.date.one", "bad.date.two"], true]]);
    report.diagnostics.push({ mode, code: expected, selected: doctor.selectedCount, analyzed: doctor.analyzedCount });
    if (mode === "diagnostics") {
      const human = await command(["doctor", "--project", project, "--no-build", "--allow-execute-project", "--output", resolve(out, "doctor-human.json")], expected, { ADOPTION_MODE: mode });
      assert(human.stdout.includes(`selected ${doctor.selectedCount}, analyzed ${doctor.analyzedCount}, unanalyzed ${doctor.unanalyzedCount}`));
      assert(human.stdout.includes("HTTP unobserved"));
      for (const cause of doctor.causes) { assert(human.stdout.includes(cause.message)); for (const id of cause.operationIds) assert(human.stdout.includes(id)); }
      for (const unbound of doctor.unboundConverters) assert(human.stdout.includes(`unbound converter ${unbound.converter}: ${unbound.types.length} type(s) in ${unbound.operationIds.length} operation(s)`));
      for (const gap of doctor.conformanceGaps) assert(human.stdout.includes(`conformance delegates missing for ${gap.converter} (${gap.missing.join(", ")}): ${gap.types.length} type(s) in ${gap.operationIds.length} operation(s)`));
    }
  }
  // declared custom bindings run only on --allow-execute-binders; the fixture's Paging.BindAsync also reads size, which its declaration leaves out
  await command(["doctor", "--project", project, "--no-build", "--allow-execute-project", "--format", "json", "--output", resolve(out, "doctor-binders-unprobed.json")], 0, { ADOPTION_MODE: "binders" });
  const unprobed = JSON.parse(await readFile(resolve(out, "doctor-binders-unprobed.json"), "utf8"));
  assert.equal(unprobed.bindingProbesRun, false); assert.deepEqual(unprobed.bindingProbes, []);
  await command(["doctor", "--project", project, "--no-build", "--allow-execute-project", "--allow-execute-binders", "--format", "json", "--output", resolve(out, "doctor-binders.json")], 3, { ADOPTION_MODE: "binders" });
  const probed = JSON.parse(await readFile(resolve(out, "doctor-binders.json"), "utf8"));
  assert.equal(probed.bindingProbesRun, true);
  assert.deepEqual(probed.bindingProbes.map(p => [p.operationId, p.parameter, p.status, p.undeclaredReads]), [["binders.paging", "paging", "mismatch", ["query:size"]]]);
  assert(probed.causes.some(c => c.reasonCode === "binding-declaration-mismatch" && c.operationIds.includes("binders.paging")));
  const probedHuman = await command(["doctor", "--project", project, "--no-build", "--allow-execute-project", "--allow-execute-binders", "--output", resolve(out, "doctor-binders-human.json")], 3, { ADOPTION_MODE: "binders" });
  assert(probedHuman.stdout.includes("binding binders.paging paging (Paging.BindAsync): mismatch; reads outside the declaration: query:size"), probedHuman.stdout);
  report.diagnostics.push({ mode: "binders", code: 3, selected: probed.selectedCount, analyzed: probed.analyzedCount, bindingProbes: probed.bindingProbes.length });
  const probe = { ADOPTION_MODE: "valid", ADOPTION_STARTUP_PROBE: "http://127.0.0.1:4179/startup" };
  await command(["doctor", "--project", project], 7, probe); assert.equal(startupProbes, 0);
  await command(["doctor", "--project", project, "--no-build", "--allow-execute-project", "--output", resolve(out, "doctor-probe.json")], 0, probe); assert.equal(startupProbes, 1);
  // startup work the application leaves out of the runs of the CLI, the way getting started shows: an export, a doctor run and the
  // .NET runner of a conformance run (started here with the variable the command sets, and nothing to answer) do none, a server start does
  const work = { ADOPTION_MODE: "valid", ADOPTION_STARTUP_WORK: "http://127.0.0.1:4179/startup-work" };
  await command(["export", "--project", project, "--no-build", "--allow-execute-project", "--output", resolve(out, "startup-work.contract.json")], 0, work);
  await command(["doctor", "--project", project, "--no-build", "--allow-execute-project", "--output", resolve(out, "doctor-startup-work.json")], 0, work);
  const runner = await processRun("dotnet", [fixture], { ...work, TISILIA_RUNNER: "1", ASPNETCORE_ENVIRONMENT: "Development", ASPNETCORE_URLS: "http://127.0.0.1:0" });
  assert.equal(runner.code, 0, runner.stderr); assert.equal(startupWork, 0);
  (await start("valid", 4181, work)).kill(); assert.equal(startupWork, 1);
  const preserved = resolve(out, "preserved.contract.json"); await writeFile(preserved, "known-good");
  await command(["export", "--project", project, "--no-build", "--allow-execute-project", "--output", preserved], 3, { ADOPTION_MODE: "diagnostics" }); assert.equal(await readFile(preserved, "utf8"), "known-good");
  // --check compares the file with what the application exports now, and leaves it and its folder as they are whatever it finds
  const exported = resolve(out, "adoption.contract.json");
  const exportCheck = async (file, code, mode = "valid", ...more) => {
    const folder = (await readdir(out)).sort(), bytes = await readFile(file).catch(() => null);
    const result = await command(["export", "--project", project, "--no-build", "--allow-execute-project", "--output", file, "--check", ...more], code, { ADOPTION_MODE: mode });
    assert.deepEqual((await readdir(out)).sort(), folder); assert.deepEqual(await readFile(file).catch(() => null), bytes);
    return result.stdout;
  };
  const upToDate = await exportCheck(exported, 0); assert(upToDate.startsWith(`up to date: ${exported}`), upToDate);
  const outOfDate = await exportCheck(exported, 4, "binders"); assert(outOfDate.includes("OUT OF DATE") && outOfDate.includes("binders.paging"), outOfDate);
  const compared = JSON.parse(await exportCheck(exported, 4, "binders", "--format", "json"));
  assert.equal(compared.result.upToDate, false); assert(compared.result.differences.compatible.some(d => d.kind === "operation-added" && d.id === "binders.paging"), JSON.stringify(compared.result));
  assert((await exportCheck(preserved, 4)).includes("SV01")); assert((await exportCheck(resolve(out, "no-such.contract.json"), 4)).includes("there is no contract at this path"));
  await exportCheck(exported, 3, "diagnostics");
  for (const [name, engine] of Object.entries({ chromium, firefox, webkit })) {
    const browser = await engine.launch({ headless: true });
    try {
      report.browsers[name] = browser.version();
      const page = await browser.newPage(); await page.goto("http://127.0.0.1:4179");
      for (const surface of ["generated", "interpreter"]) {
        const cases = await page.evaluate(async ({ baseUrl, surface }) => {
          const runtime = await import("/src/frontend/runtime/dist/index.js");
          const generated = await import("/artifacts/adoption-compatibility/generated.mjs");
          const { runHttpCases } = await import("/tests/http/adoption-cases.mjs");
          const doc = await (await fetch("/artifacts/adoption-compatibility/adoption.contract.json")).json();
          const operations = surface === "interpreter" ? runtime.createContractRegistry(doc).operations : new Map(Object.values(generated).filter(x => x && typeof x === "object" && "routePlan" in x).map(x => [x.id, x]));
          return runHttpCases(runtime, operations, surface === "generated" ? generated.createAdoptionApiClient({ baseUrl }) : undefined, baseUrl, true);
        }, { baseUrl, surface });
        report.runs.push({ host: name, surface, cases });
      }
      await page.evaluate(async baseUrl => {
        const { createAdoptionApiClient } = await import("/artifacts/adoption-compatibility/generated.mjs");
        const { DownloadLease } = await import("/artifacts/adoption-compatibility/download.mjs");
        const file = (await createAdoptionApiClient({ baseUrl }).filePost()).data;
        const lease = new DownloadLease();
        window.__urls = []; const original = URL.createObjectURL.bind(URL); URL.createObjectURL = blob => { const url = original(blob); window.__urls.push(url); return url; };
        document.querySelector("#save").onclick = () => lease.save(file, true);
        document.querySelector("#dispose").onclick = () => lease.dispose();
      }, baseUrl);
      const postCount = (await (await fetch(api + "/counts")).json()).posts;
      for (let i = 0; i < 2; i++) {
        const downloaded = page.waitForEvent("download"); await page.click("#save"); const download = await downloaded;
        assert.equal(download.suggestedFilename(), "report.html"); assert.deepEqual([...await readFile(await download.path())], [0, 255, 1, 195, 40]);
      }
      assert.equal((await (await fetch(api + "/counts")).json()).posts, postCount);
      assert.equal(await page.evaluate(() => window.__urls.length), 1);
      await page.click("#dispose");
      assert.equal(await page.evaluate(async () => { try { await fetch(window.__urls[0]); return false; } catch { return true; } }), true);
      report.runs.push({ host: name, surface: "Explorer DownloadLease", cases: ["explicit download byte equality", "repeated saves reuse URL without POST", "dispose revokes URL"] });
      if (name === "chromium") {
        await page.addInitScript(() => {
          localStorage.setItem("tisilia-explorer.locale", "en");
          window.__created = []; window.__revoked = [];
          const create = URL.createObjectURL.bind(URL), revoke = URL.revokeObjectURL.bind(URL);
          URL.createObjectURL = value => { const url = create(value); window.__created.push(url); return url; };
          URL.revokeObjectURL = url => { window.__revoked.push(url); revoke(url); };
        });
        await page.goto(baseUrl + "/__tisilia/index.html#/op/json.custom");
        const jsonEditor = page.locator('[id="operation-json.custom"]');
        const textArea = jsonEditor.locator("textarea.body-text");
        const formTab = jsonEditor.getByRole("tab", { name: "Form", exact: true });
        const parseNotice = jsonEditor.getByText("The JSON does not parse", { exact: true });
        await textArea.fill("{");
        await formTab.click();
        await parseNotice.waitFor();
        const corrected = '{"largeNumber":9007199254740993}';
        await textArea.fill(corrected);
        assert.equal(await parseNotice.count(), 0, "editing invalid JSON clears the prior tab error");
        await formTab.click();
        await jsonEditor.locator(".body-form").waitFor();
        await jsonEditor.getByRole("tab", { name: "JSON", exact: true }).click();
        assert((await textArea.inputValue()).includes("9007199254740993"));
        const jsonSent = page.waitForRequest(request => request.url().endsWith("/custom-json"));
        await jsonEditor.getByRole("button", { name: "Execute", exact: true }).click();
        assert.equal((await jsonSent).postData(), corrected);
        report.runs.push({ host: name, surface: "Explorer JSON editor", cases: ["invalid tab switch", "correction clears notice", "exact integer survives switching and sending"] });
        await page.goto(baseUrl + "/__tisilia/index.html#/op/query.repeated");
        const repeated = page.locator('[id="operation-query.repeated"]');
        const addTag = repeated.getByRole("button", { name: "Add", exact: true });
        const removeTag = repeated.getByRole("button", { name: "Remove this item", exact: true });
        const tags = repeated.locator(".control-row").filter({ has: page.getByRole("button", { name: "Remove this item", exact: true }) }).locator("input");
        const count = repeated.locator('[id="param-query.repeated-constructor"]');
        assert.equal(await count.inputValue(), "");
        await addTag.click();
        assert.equal(await tags.count(), 1);
        await tags.first().fill("one");
        await addTag.click();
        await tags.last().fill("two");
        const tagRequest = page.waitForRequest(request => request.url().includes("/repeated?"));
        await repeated.getByRole("button", { name: "Execute", exact: true }).click();
        const params = new URL((await tagRequest).url()).searchParams;
        assert.deepEqual(params.getAll("tag"), ["one", "two"]);
        assert.equal(params.has("constructor"), false);
        await removeTag.first().click();
        assert.equal(await tags.first().inputValue(), "two");
        await removeTag.first().click();
        assert.equal(await tags.count(), 0);
        await addTag.click();
        assert.equal(await tags.count(), 1);
        report.runs.push({ host: name, surface: "Explorer repeated query", cases: ["first empty row and removal", "ordered values reach the API", "adding again after removing every row"] });
        await page.goto(baseUrl + "/__tisilia/index.html#/op/file.post");
        const post = page.locator('[id="operation-file.post"]');
        await post.getByRole("button", { name: "Execute", exact: true }).click();
        const save = post.getByRole("button", { name: "Save received file", exact: true });
        await save.waitFor(); assert(await save.isDisabled());
        assert.equal(await post.locator("iframe,object,embed").count(), 0);
        assert(!(await post.locator(".result").textContent()).includes("report.html"));
        await post.locator(".result-body").getByRole("button", { name: "Show values", exact: true }).click();
        assert(await save.isEnabled());
        page.on("dialog", dialog => dialog.accept());
        const postsBeforeSave = (await (await fetch(api + "/counts")).json()).posts;
        const event = page.waitForEvent("download"); await save.click(); const download = await event;
        assert.equal(download.suggestedFilename(), "report.html"); assert.deepEqual([...await readFile(await download.path())], [0, 255, 1, 195, 40]);
        assert.equal((await (await fetch(api + "/counts")).json()).posts, postsBeforeSave);
        await post.locator(".result-body").getByRole("button", { name: "Hide values", exact: true }).click();
        assert(await save.isDisabled()); assert.equal(await page.evaluate(() => window.__revoked.length), 1);
        await post.locator(".result-body").getByRole("button", { name: "Show values", exact: true }).click();
        const again = page.waitForEvent("download"); await save.click(); await again;
        await post.getByRole("button", { name: "Execute", exact: true }).click();
        await page.waitForFunction(() => window.__revoked.length === 2);
        // Collapsing the operation destroys LiveResponse and its lease.
        const third = page.waitForEvent("download"); await save.click(); await third;
        await post.locator(".op-toggle").click(); await page.waitForFunction(() => window.__revoked.length === 3);
        await page.getByRole("button", { name: "Authorize", exact: true }).click();
        await page.getByRole("dialog").locator('input[type="password"]').fill("synthetic-test-token");
        await page.getByRole("dialog").getByRole("button", { name: "Authorize", exact: true }).click();
        await post.locator(".op-toggle").click();
        const last = page.waitForEvent("download"); await save.click(); await last;
        await page.getByRole("button", { name: "Authorized", exact: true }).click();
        await page.getByRole("dialog").getByRole("button", { name: "Sign out", exact: true }).click();
        await page.waitForFunction(() => window.__revoked.length === 4);
        assert.equal(await post.locator(".result").count(), 0);
        report.runs.push({ host: name, surface: "Explorer UI", cases: ["masked save disabled and filename hidden", "explicit reveal and confirmation", "HTML downloaded without inline rendering", "POST not repeated by save", "hide/replacement/unmount revoke", "sign out clears result and revokes URL"] });
        for (const [id, filename] of [["file.get", "report.pdf"], ["file.hidden", "report.svg"]]) {
          await page.goto(baseUrl + "/__tisilia/index.html#/op/" + id);
          // Hash navigation keeps the same SPA and disclosure state; reload to test the initial masked state.
          await page.reload();
          const operation = page.locator(`[id="operation-${id}"]`);
          await operation.getByRole("button", { name: "Execute", exact: true }).click();
          const save = operation.getByRole("button", { name: "Save received file", exact: true }); await save.waitFor();
          assert(await save.isDisabled());
          await operation.locator(".result-body").getByRole("button", { name: "Show values", exact: true }).click();
          assert.equal(await operation.locator("iframe,object,embed").count(), 0);
          const saving = page.waitForEvent("download"); await save.click(); const download = await saving;
          assert.equal(download.suggestedFilename(), filename); assert.deepEqual([...await readFile(await download.path())], [0, 255, 1, 195, 40]);
        }
        report.runs.push({ host: name, surface: "Explorer UI PDF/SVG", cases: ["PDF explicit download without preview", "SVG explicit download without preview"] });
        const notes = (block, text) => block.locator(".field-hint", { hasText: text }).count();
        const reopen = async block => {
          await block.locator(".op-toggle").click();
          await block.locator(".request-line").waitFor({ state: "detached" });
          await block.locator(".op-toggle").click();
          await block.locator(".request-line").waitFor();
        };
        const selectedNames = locator => locator.evaluate(input => Array.from(input.files, file => file.name));
        await page.goto(baseUrl + "/__tisilia/index.html#/op/upload.stream");
        await page.reload();
        const upload = page.locator('[id="operation-upload.stream"]');
        await upload.getByLabel("Upload file", { exact: true }).setInputFiles({ name: "test.bin", mimeType: "application/octet-stream", buffer: Buffer.from([0, 255, 1, 195, 40]) });
        await upload.locator(".request-line.ok").waitFor();
        await reopen(upload);
        const binarySelection = await selectedNames(upload.locator('input[type="file"]'));
        assert.equal(await notes(upload, "The filename is not sent."), 1);
        const sent = page.waitForRequest(request => request.method() === "POST" && request.url().endsWith("/v1/upload"));
        await upload.getByRole("button", { name: "Execute", exact: true }).click();
        const request = await sent;
        assert.deepEqual([...request.postDataBuffer()], [0, 255, 1, 195, 40]);
        assert.equal(request.headers()["content-type"], "application/octet-stream");
        await upload.getByRole("button", { name: "Save received file", exact: true }).waitFor();
        await upload.screenshot({ path: resolve(out, "explorer-upload.png") });
        await upload.getByRole("button", { name: "Reset", exact: true }).click();
        assert.equal(await upload.locator('input[type="file"]').evaluate(input => input.files.length), 0);
        await upload.getByRole("button", { name: "Execute", exact: true }).click();
        await upload.locator(".request-line.invalid").waitFor();
        report.runs.push({ host: name, surface: "Explorer upload", cases: ["file selection sends exact bytes and declared media", "reset clears file and bytes", "required upload cannot be omitted", "raw upload note says the filename is not sent"] });
        await page.goto(baseUrl + "/__tisilia/index.html#/op/forms.values"); await page.reload();
        const form = page.locator('[id="operation-forms.values"]');
        for (const [field, value] of [["value", "日本😀"], ["id", "9007199254740993"], ["amount", "1234567890.123456789"], ["tags", "1\n2"]]) {
          await form.locator(`[id="form-forms.values-${field}"]`).fill(value);
        }
        await form.locator(".request-line.ok").waitFor();
        assert.equal(await notes(form, "Maximum 16 MiB"), 0);
        const formResponse = page.waitForResponse(r => r.request().method() === "POST" && r.url().endsWith("/v1/form-values"));
        await form.getByRole("button", { name: "Execute", exact: true }).click();
        const formReceived = await formResponse; assert.equal(formReceived.status(), 200);
        assert.equal(new URLSearchParams(formReceived.request().postData()).get("id"), "9007199254740993");
        await form.locator(".result").waitFor(); await form.screenshot({ path: resolve(out, "explorer-form.png") });
        await page.goto(baseUrl + "/__tisilia/index.html#/op/forms.files"); await page.reload();
        const files = page.locator('[id="operation-forms.files"]');
        await files.locator('input[data-form-file]').setInputFiles([{ name: "first.bin", mimeType: "application/octet-stream", buffer: Buffer.from([0, 255]) }, { name: "empty.bin", mimeType: "application/octet-stream", buffer: Buffer.alloc(0) }]);
        await files.locator(".request-line.ok").waitFor();
        await reopen(files);
        const formSelection = await selectedNames(files.locator("input[data-form-file]"));
        assert.equal(await notes(files, "with its filename"), 1);
        assert.equal(await notes(files, "The filename is not sent."), 0);
        const fileResponse = page.waitForResponse(r => r.request().method() === "POST" && r.url().endsWith("/v1/form-files"));
        await files.getByRole("button", { name: "Execute", exact: true }).click();
        const filesReceived = await fileResponse; assert.equal(filesReceived.status(), 200);
        assert.deepEqual(await filesReceived.json(), [{ name: "first.bin", bytes: "AP8=" }, { name: "empty.bin", bytes: "" }]);
        await files.getByRole("button", { name: "Reset", exact: true }).click();
        assert.equal(await files.locator('input[data-form-file]').evaluate(input => input.files.length), 0);
        await page.goto(baseUrl + "/__tisilia/index.html#/op/forms.multipart"); await page.reload();
        const plain = page.locator('[id="operation-forms.multipart"]');
        await plain.locator('[id="form-forms.multipart-value"]').waitFor();
        assert.equal(await notes(plain, "Maximum 16 MiB"), 0);
        report.runs.push({ host: name, surface: "Explorer forms", cases: ["exact scalar and repeated input", "multiple file selection including empty file", "reset clears form files", "multipart file note names the filename", "no upload note without a file field"] });
        await page.goto(baseUrl + "/__tisilia/index.html#/op/forms.nested"); await page.reload();
        const nestedForm = page.locator('[id="operation-forms.nested"]');
        for (const [field, value] of [["title_text", "日本😀"], ["Details.Id", "9007199254740993"], ["Details.Tags", "one\ntwo"], ["Mode", "9007199254740993"]]) {
          await nestedForm.locator(`[id="form-forms.nested-${field}"]`).fill(value);
        }
        await nestedForm.locator(".request-line.ok").waitFor();
        const nestedResponse = page.waitForResponse(r => r.request().method() === "POST" && r.url().endsWith("/v1/form-nested"));
        await nestedForm.getByRole("button", { name: "Execute", exact: true }).click();
        const nestedReceived = await nestedResponse; assert.equal(nestedReceived.status(), 200);
        const nestedWire = await new Response(nestedReceived.request().postDataBuffer(), { headers: { "content-type": nestedReceived.request().headers()["content-type"] } }).formData();
        assert.equal(nestedWire.get("Details.Id"), "9007199254740993"); assert.equal(nestedWire.get("Details.Tags[1]"), "two"); assert.equal(nestedWire.get("Mode"), "Large");
        await nestedForm.locator(".result").waitFor(); await nestedForm.screenshot({ path: resolve(out, "explorer-nested-form.png") });
        report.runs.push({ host: name, surface: "Explorer nested forms", cases: ["nested names and indexed collection", "exact enum domain writes CLR name"] });
        await page.goto(baseUrl + "/__tisilia/index.html#/op/forms.order"); await page.reload();
        const order = page.locator('[id="operation-forms.order"]');
        await order.getByRole("button", { name: "Add item: Lines", exact: true }).click();
        await order.getByRole("button", { name: "Add item: Lines[0].Details.Notes", exact: true }).click();
        for (const [field, value] of [["Lines[0].Id", "9007199254740993"], ["Lines[0].Details.Label", "日本😀"], ["Lines[0].Details.Tags", "one\ntwo"], ["Lines[0].Details.Notes[0].Text", "note"]]) {
          await order.locator(`[id="form-forms.order-${field}"]`).fill(value);
        }
        await order.locator(".request-line.ok").waitFor();
        assert.equal(await order.locator('[id="form-forms.order-Lines[0].Details.Notes[0].Text"]').evaluate(input => input.getBoundingClientRect().width >= 160), true, "deep form inputs remain readable");
        const orderResponse = page.waitForResponse(r => r.request().method() === "POST" && r.url().endsWith("/v1/form-order"));
        await order.getByRole("button", { name: "Execute", exact: true }).click();
        const orderReceived = await orderResponse; assert.equal(orderReceived.status(), 200);
        const orderWire = await new Response(orderReceived.request().postDataBuffer(), { headers: { "content-type": orderReceived.request().headers()["content-type"] } }).formData();
        assert.equal(orderWire.get("Lines[0].Id"), "9007199254740993"); assert.equal(orderWire.get("Lines[0].Details.Notes[0].Text"), "note");
        await order.locator(".result").waitFor(); await order.screenshot({ path: resolve(out, "explorer-complex-form.png") });
        await order.getByRole("button", { name: "Remove last item: Lines", exact: true }).click();
        await order.getByRole("button", { name: "Add item: Lines", exact: true }).click();
        assert.equal(await order.locator('[id="form-forms.order-Lines[0].Id"]').inputValue(), "");
        report.runs.push({ host: name, surface: "Explorer complex forms", cases: ["constructor models and nested object collections", "removing rows clears values"] });

        await page.goto(baseUrl + "/__tisilia/index.html#/op/json.values"); await page.reload();
        const typed = page.locator('[id="operation-json.values"]');
        const body = access => `{"id":"550e8400-e29b-41d4-a716-446655440000","count":9007199254740993,"access":${access},"note":"","counts":{"550e8400-e29b-41d4-a716-446655440000":1},"figure":{"kind":"duration","minutes":5},"more":[1.0]}`;
        await typed.locator("textarea.body-text").fill(body(3));
        await typed.getByRole("tab", { name: "Form", exact: true }).click();
        // the field holds the keys while a text grows past its width
        const note = "abcdefghij".repeat(10);
        await typed.locator(".field", { has: page.locator(".field-name", { hasText: /^note/ }) }).locator("input").pressSequentially(note);
        assert.equal(await page.evaluate(() => document.activeElement.value), note);
        // Read is one of the two bits of ReadWrite
        await typed.locator(".flags label", { hasText: "Read (1)" }).locator("input").uncheck();
        assert.deepEqual(await typed.locator(".flags input").evaluateAll(boxes => boxes.map(box => box.checked)), [false, false, true, false]);
        const valuesReceived = page.waitForResponse(res => res.request().method() === "POST" && res.url().endsWith("/v1/json-values"));
        await typed.getByRole("button", { name: "Execute", exact: true }).click();
        const expected = body(2).replace('"note":""', `"note":"${note}"`);
        assert.deepEqual([(await valuesReceived).status(), (await valuesReceived).request().postData()], [200, expected]);
        await typed.locator(".result-body").getByRole("tab", { name: "Decoded", exact: true }).click();
        await typed.locator(".result-body").getByRole("button", { name: "Show values", exact: true }).click();
        const shown = (await typed.locator(".result-body .tree-row").allInnerTexts()).map(row => row.replace(/\s+/g, ""));
        assert(shown.includes("minutes:5number"), shown.join("\n"));
        // the code shown for the call compiles against the generated client
        await typed.locator("summary", { hasText: "curl" }).click();
        await typed.getByRole("tab", { name: "Tisilia client", exact: true }).click();
        await writeFile(resolve(out, "values-snippet.ts"), (await typed.locator(".result details pre.code").textContent()).replace("./api/index.js", "./generated/index.js"));
        await typeCheck("values-snippet.ts");
        report.runs.push({ host: name, surface: "Explorer typed values", cases: ["a growing text keeps the focus", "a flag leaves its bits only", "a record whose kind is one of the runtime's", "client code compiles"] });
        await page.goto(baseUrl + "/__tisilia/index.html#/op/json.field"); await page.reload();
        const fieldBlock = page.locator('[id="operation-json.field"]');
        await fieldBlock.locator("textarea.body-text").fill('{"item":1}');
        await fieldBlock.getByRole("tab", { name: "Form", exact: true }).click();
        const editor = fieldBlock.locator(".body-form textarea");
        const executeField = fieldBlock.getByRole("button", { name: "Execute", exact: true });
        const fieldPosts = [];
        page.on("request", req => {
          if (req.url().endsWith("/v1/json-field") && req.method() === "POST") fieldPosts.push(req.postData());
        });
        await fieldBlock.locator(".request-line.ok").waitFor();
        await editor.fill("{");
        await editor.press("Control+Enter");
        await executeField.click();
        const validPreview = await fieldBlock.locator(".request-line.ok").count();
        await reopen(fieldBlock);
        const restored = await editor.inputValue();
        assert.deepEqual({ binarySelection, formSelection, validPreview, restored, fieldPosts }, {
          binarySelection: ["test.bin"], formSelection: ["first.bin", "empty.bin"], validPreview: 0, restored: "{", fieldPosts: [],
        });
        await editor.fill('{"n":9007199254740993}');
        await fieldBlock.locator(".request-line.ok").waitFor();
        const fieldReceived = page.waitForResponse(res => res.request().method() === "POST" && res.url().endsWith("/v1/json-field"));
        await executeField.click();
        assert.equal((await fieldReceived).status(), 200);
        assert.deepEqual(fieldPosts, ['{"item":{"n":9007199254740993}}']);
        // Keys used by the input method must not trigger shortcuts or discard an unfinished edit.
        const composing = (target, key, ctrlKey = false) => target.evaluate((el, init) =>
          el.dispatchEvent(new KeyboardEvent("keydown", { ...init, bubbles: true, cancelable: true, isComposing: true })), { key, ctrlKey });
        await page.waitForFunction(() => !document.querySelector('[id="operation-json.field"] .run-button')?.disabled);
        await editor.focus();
        const keptEnter = await composing(editor, "Enter", true);
        const search = page.locator(".search-input");
        await search.fill("json.field");
        const keptSearch = await composing(search, "Enter");
        await composing(search, "Escape");
        const filter = await search.inputValue();
        assert.equal(await search.evaluate(el => el === document.activeElement), true);
        await search.press("Escape");
        assert.equal(await search.inputValue(), "");
        await page.locator(".auth-button").click();
        const dialog = page.getByRole("dialog");
        await dialog.waitFor();
        await composing(dialog, "Escape");
        const keptDialog = await dialog.isVisible();
        await page.keyboard.press("Escape");
        await dialog.waitFor({ state: "hidden" });
        await page.locator(".settings-button").click();
        const settings = page.locator("#settings-panel");
        await settings.waitFor();
        await composing(settings, "Escape");
        const keptSettings = await settings.isVisible();
        await page.keyboard.press("Escape");
        await settings.waitFor({ state: "hidden" });
        assert.deepEqual({ keptEnter, keptSearch, filter, keptDialog, keptSettings, requests: fieldPosts.length }, {
          keptEnter: true, keptSearch: true, filter: "json.field", keptDialog: true, keptSettings: true, requests: 1,
        });
        const shortcut = page.waitForResponse(res => res.request().method() === "POST" && res.url().endsWith("/v1/json-field"));
        await editor.press("Control+Enter");
        assert.equal((await shortcut).status(), 200);
        assert.deepEqual(fieldPosts, Array(2).fill('{"item":{"n":9007199254740993}}'));
        report.runs.push({ host: name, surface: "Explorer composition", cases: [
          "no shortcut submission", "search keeps text and focus", "authorization stays open", "settings stay open",
        ] });
        report.runs.push({ host: name, surface: "Explorer draft consistency", cases: [
          "binary selection on reopen", "multiple file selection on reopen", "invalid JSON blocks both send actions",
          "invalid field survives reopen", "corrected JSON sent once without rounding",
        ] });

      }
    } finally { await browser.close(); }
  }
  await writeFile(resolve(out, "http-browser-results.json"), JSON.stringify(report, null, 2) + "\n");
  console.log(JSON.stringify({ ...report, runs: report.runs.map(r => ({ ...r, cases: r.cases.length })) }, null, 2));
} finally {
  for (const child of processes) child.kill();
  server.closeAllConnections(); await new Promise(r => server.close(r));
}
