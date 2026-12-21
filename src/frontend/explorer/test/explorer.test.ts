import { readdirSync, readFileSync } from "node:fs";
import { fileURLToPath, pathToFileURL } from "node:url";
import { afterEach, describe, expect, it, vi } from "vitest";
import { computed, reactive } from "vue";
import { parseJson, type ContractOperation } from "@kkdev92/tisilia-runtime";
import { credentialShapes } from "../src/auth.js";
import { apiBaseOf, buildArgs, copyToClipboard, describeValue, execute, executionStatus, filterOperations, loadExplorer, prettyWire, preview, redactHeaders, redactTree, responseOf, summarize, type ExplorerModel } from "../src/explorer.js";
import { FormSchema, toFormJson } from "../src/forms.js";
import { curlSnippet, fetchSnippet } from "../src/snippets.js";

const snippetOptions = { apiId: "sample-api", operationId: "users.put", baseUrl: "http://api.test", credentials: [], reveal: false } as const;

it("omits absent parameters and form values that share names with object properties", async () => {
  const document = JSON.parse(contractText) as { operations: ContractOperation[] };
  const original = document.operations.find(op => op.id === "users.put")!;
  const id = original.parameters.find(p => p.name === "id")!;
  document.operations = [{ ...original, parameters: [...original.parameters, { ...id, id: "extra", name: "constructor", location: "query", presence: "optional" }],
    requestBody: { kind: "form", mediaType: "multipart/form-data", presence: "required", fields: [
      { name: "__proto__", kind: "value", use: id.use, presence: "optional", repeated: false },
      { name: "toString", kind: "file", presence: "optional", repeated: true },
    ] } }];
  const model = await load(JSON.stringify(document));
  const parameters = { id: "550e8400-e29b-41d4-a716-446655440000" };
  const built = buildArgs(model, model.operations[0]!, { parameters, body: "", formValues: {}, formFiles: {} });
  expect(built.errors).toEqual([]);
  expect(built.args).toEqual({ id: parameters.id, body: {} });
});

it("builds exact form values and file parts using the public request-input codecs", async () => {
  const document = JSON.parse(contractText) as { operations: ContractOperation[]; types: { id: string; shape: { kind: string; primitiveId?: string } }[]; codecs: { id: string; typeId: string }[] };
  const original = document.operations.find(op => op.id === "users.put")!;
  const type = document.types.find(t => t.shape.primitiveId === "tisilia.primitive.int64@0.1") ?? document.types.find(t => t.shape.primitiveId?.includes("int64"));
  expect(type).toBeDefined();
  const codec = document.codecs.find(c => c.typeId === type!.id)!;
  document.operations = [{ ...original, requestBody: { kind: "form", mediaType: "multipart/form-data", presence: "required", fields: [
    { name: "id", kind: "value", use: { typeId: type!.id, codecId: codec.id, semanticNullable: false }, presence: "required", repeated: false },
    { name: "files", kind: "file", presence: "optional", repeated: true },
  ] } }];
  const model = await load(JSON.stringify(document)); const op = model.operations[0]!;
  const parameters = { id: "550e8400-e29b-41d4-a716-446655440000" };
  const formValues = reactive<Record<string, string>>({});
  const previewErrors = computed(() => buildArgs(model, op, { parameters, body: "", formValues }).errors);
  expect(previewErrors.value).toContainEqual({ path: "/body/id", message: "required", code: "required" });
  formValues["id"] = "123";
  expect(previewErrors.value).toEqual([]);
  delete formValues["id"];
  expect(previewErrors.value).toContainEqual({ path: "/body/id", message: "required", code: "required" });
  const built = buildArgs(model, op, { parameters, body: "", formValues: { id: "9007199254740993" }, formFiles: { files: [{ fileName: "sample.bin", bytes: new Uint8Array([0, 255]) }] } });
  expect(built.errors).toEqual([]);
  expect((built.args["body"] as { id: bigint }).id).toBe(9007199254740993n);
  const request = preview(model.registry.operations.get(op.id)!, built.args, { baseUrl: "http://api.test" });
  expect(request.headers[0]?.[1]).toContain("multipart/form-data; boundary=");
  expect(buildArgs(model, op, { parameters, body: "" }).errors).toContainEqual({ path: "/body/id", message: "required", code: "required" });
});

it("previews raw uploads without coercing bytes to JSON and keeps snippets masked", async () => {
  const document = JSON.parse(contractText) as { operations: ContractOperation[] };
  const original = document.operations.find(op => op.id === "users.put")!;
  document.operations = [{ ...original, requestBody: { kind: "binary", mediaType: "application/octet-stream", presence: "required" } }];
  const model = await load(JSON.stringify(document));
  const op = model.operations[0]!;
  const parameters = { id: "550e8400-e29b-41d4-a716-446655440000" };
  const bytes = new Uint8Array([0, 255, 195, 40]);
  expect(buildArgs(model, op, { parameters, body: "" }).errors).toContainEqual({ path: "/body", message: "request body is required", code: "body-required" });
  const built = buildArgs(model, op, { parameters, body: "", bodyBytes: bytes });
  expect(built.errors).toEqual([]);
  const prepared = preview(model.registry.operations.get(op.id)!, built.args, { baseUrl: "http://api.test" });
  expect(prepared.bodyBytes).toEqual(bytes);
  expect(prepared.bodyText).toBeUndefined();
  expect(curlSnippet(prepared, snippetOptions)).toContain("--data-binary '@<file>'");
  expect(fetchSnippet(prepared, snippetOptions)).toContain("body: fileBytes");
  expect(fetchSnippet(prepared, snippetOptions)).not.toContain("255");
  expect(fetchSnippet(prepared, { ...snippetOptions, reveal: true })).toContain("new Uint8Array([0, 255, 195, 40])");
});

it("edits an XML body as its value and previews the XML its codec writes", async () => {
  // an MVC XmlSerializer body: the XML codecs share the builtin scalar models, a class is an object model of its XML members
  const document = JSON.parse(contractText) as { operations: ContractOperation[]; wires: unknown[]; codecs: unknown[]; types: unknown[]; equivalences?: unknown[] };
  const original = document.operations.find(op => op.id === "users.put")!;
  const read = (wireId: string) => ({ wireId, direction: "server-read" });
  const text = (scalar: string, grammar: string) => ({
    id: `std.${scalar}.${grammar}`, typeId: `std.${scalar}`, origin: "builtin", bindingId: "tisilia.binding.xml-serializer@0.1",
    validateDomain: { kind: "builtin", id: `tisilia.codec.${scalar}.validate@0.1` },
    capabilities: { request: { wire: read(`std.${scalar}.${grammar}.read`), implementation: { kind: "builtin", id: "tisilia.codec.xml-text.encode@0.1" }, nullBehavior: "reject", equivalenceId: `std.${scalar}.${grammar}.request`, domainRuleId: `tisilia.domain.${scalar}@0.1` },
      requestInput: { implementation: { kind: "builtin", id: `tisilia.codec.${scalar}.parse-input@0.1` }, inputKind: "text", editorId: "tisilia.editor.text@0.1" } },
    dependencies: [], profileIds: [],
  });
  document.wires.push(
    { id: "std.int32.xml-integer.read", direction: "server-read", shape: { kind: "xml-text", grammarId: "tisilia.grammar.xml-integer@0.1" } },
    { id: "std.string.xml-string.read", direction: "server-read", shape: { kind: "xml-text", grammarId: "tisilia.grammar.xml-string@0.1" } },
    { id: "xml.Item.request.read", direction: "server-read", shape: { kind: "xml-element", attributes: [{ property: "id", name: "id", wire: read("std.int32.xml-integer.read"), presence: "optional" }],
      elements: [{ property: "Name", name: "Name", namespace: "urn:items", wire: read("std.string.xml-string.read"), presence: "optional", nillable: true }] } },
  );
  document.codecs.push(text("int32", "xml-integer"), text("string", "xml-string"), {
    id: "xml.Item.request.codec", typeId: "xml.Item.request", origin: "builtin", bindingId: "tisilia.binding.xml-serializer@0.1", validateDomain: { kind: "builtin", id: "tisilia.codec.object.validate@0.1" },
    capabilities: { request: { wire: read("xml.Item.request.read"), implementation: { kind: "builtin", id: "tisilia.codec.xml-element.encode@0.1" }, nullBehavior: "reject", equivalenceId: "xml.Item.request.request", domainRuleId: "tisilia.domain.object@0.1" },
      requestInput: { implementation: { kind: "builtin", id: "tisilia.codec.object.parse-input@0.1" }, inputKind: "json-value", editorId: "tisilia.editor.json@0.1" } },
    dependencies: ["std.int32.xml-integer", "std.string.xml-string"], profileIds: [],
  });
  document.types.push({ id: "xml.Item.request", tsName: "ItemXmlRequest", clrIdentity: "Item", shape: { kind: "object", extension: { kind: "none" }, properties: [
    { name: "id", use: { typeId: "std.int32", codecId: "std.int32.xml-integer", semanticNullable: false }, presence: "optional" },
    { name: "Name", use: { typeId: "std.string", codecId: "std.string.xml-string", semanticNullable: true }, presence: "optional" },
  ] } });
  const use = { typeId: "xml.Item.request", codecId: "xml.Item.request.codec", semanticNullable: false };
  document.operations = [{ ...original, requestBody: { kind: "xml", mediaType: "application/xml", root: { name: "Item", namespace: "urn:items" }, use, presence: "required", maxDepth: 32 } } as ContractOperation];
  const model = await load(JSON.stringify(document));
  const op = model.operations[0]!;
  expect(summarize(model)[0]!.hasRequestInput).toBe(true);
  // the form edits the value: an integer attribute and a nillable element
  const node = new FormSchema(model.document).body(use);
  expect(node.kind === "object" && node.properties.map(p => `${p.name}:${p.node.kind}`)).toEqual(["id:scalar", "Name:nullable"]);
  const parameters = { id: "550e8400-e29b-41d4-a716-446655440000" };
  const built = buildArgs(model, op, { parameters, body: '{ "id": 7, "Name": null }' });
  expect(built.errors).toEqual([]);
  const prepared = preview(model.registry.operations.get(op.id)!, built.args, { baseUrl: "http://api.test" });
  expect(prepared.headers).toContainEqual(["content-type", "application/xml"]);
  expect(prepared.bodyText).toBe('<Item xmlns="urn:items" id="7"><Name xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xsi:nil="true"/></Item>');
  expect(buildArgs(model, op, { parameters, body: "null" }).errors[0]?.path).toBe("/body");
  expect(buildArgs(model, op, { parameters, body: '{ "id": "seven" }' }).errors[0]?.path).toBe("/body/id");
});

const sampleDir = fileURLToPath(new URL("../../../../tests/fixtures/", import.meta.url));
const contractText = readFileSync(sampleDir + "minimal-api.contract.json", "utf8");

async function load(document: string = contractText): Promise<ExplorerModel> {
  return loadExplorer({
    baseHref: "http://app.test/__tisilia/",
    fetchImpl: (async (input: RequestInfo | URL) => {
      expect(String(input)).toBe("http://app.test/__tisilia/contract");
      return new Response(document, { status: 200, headers: { "content-type": "application/json" } });
    }) as typeof fetch,
    importImpl: async (url) => {
      // the host serves each module's declared browser artifact path under its module id; here they are read from the frozen fixtures (tests/fixtures)
      const artifacts: Record<string, string> = {
        "http://app.test/__tisilia/modules/demo.money/modules/demo.money/money.js": "modules/demo.money/money.js",
        "http://app.test/__tisilia/modules/demo.portable/modules/demo.portable/demo.portable.portable.js": "modules/demo.portable/demo.portable.portable.js",
      };
      const file = artifacts[url];
      expect(file, `unexpected module url ${url}`).toBeDefined();
      return (await import(pathToFileURL(sampleDir + file).href)) as Record<string, unknown>;
    },
  });
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe("Explorer core", () => {
  it("loads the contract and modules from the authorized routes and lists operations with capabilities", async () => {
    const model = await load();
    expect(model.moduleErrors).toEqual([]);
    const summaries = summarize(model);
    // contract order (the exporter's endpoint order), the portable operation included
    expect(summaries.map((s) => s.id)).toEqual(["users.get", "users.put", "portable.money", "portable.shape", "portable.invoice", "portable.tree", "users.labels", "users.tags", "mvc.money"]);
    expect(summaries.every((s) => s.missingCapabilities.length === 0)).toBe(true);
    expect(filterOperations(summaries, "put", undefined).map((s) => s.id)).toEqual(["users.put"]);
    expect(filterOperations(summaries, "", "users").length).toBe(4);
  });

  it("builds typed arguments through request-input factories and previews the exact request without credentials", async () => {
    const model = await load();
    const op = model.operations.find((o) => o.id === "users.put")!;
    const built = buildArgs(model, op, { parameters: { id: "550e8400-e29b-41d4-a716-446655440000" }, body: '{"revision":9007199254740993,"nickname":null,"balance":"42.1"}' });
    expect(built.errors).toEqual([]);
    const prepared = preview(model.registry.operations.get("users.put")!, built.args, { baseUrl: "http://api.test", bearerToken: "secret" });
    expect(prepared.url.href).toBe("http://api.test/users/550e8400-e29b-41d4-a716-446655440000");
    expect(prepared.bodyText).toBe('{"revision":9007199254740993,"nickname":null,"balance":"42.1000"}');
    expect(prepared.headers.some(([n]) => n === "authorization")).toBe(false);
    // the code shown for the call follows the redaction mode: the body is hidden unless values are shown
    expect(curlSnippet(prepared, snippetOptions)).toContain("--data-raw '•••'");
    expect(curlSnippet(prepared, { ...snippetOptions, reveal: true })).toContain("9007199254740993");

    const bad = buildArgs(model, op, { parameters: { id: "nope" }, body: "{" });
    expect(bad.errors.map((e) => e.path)).toEqual(["/id", "/body"]);
    const missing = buildArgs(model, op, { parameters: {}, body: "" });
    expect(missing.errors.map((e) => e.message)).toEqual(["required", "request body is required"]);
  });

  it("executes through the runtime pipeline in typed and raw mode and keeps int64/decimal text in the display tree", async () => {
    const model = await load();
    const seen: { url: string; body: string | undefined; auth: string | null }[] = [];
    vi.stubGlobal(
      "fetch",
      (async (input: RequestInfo | URL, init?: RequestInit) => {
        const request = new Request(input, init);
        seen.push({ url: request.url, body: init?.body === undefined ? undefined : new TextDecoder().decode(init.body as Uint8Array), auth: request.headers.get("authorization") });
        return new Response('{"id":"550e8400-e29b-41d4-a716-446655440000","revision":9007199254740993,"nickname":"neo","balance":{"amount":"42.1000","currency":"JPY"},"bonus":525,"createdAt":"2026-09-30T15:04:05.1234567+09:00"}', { status: 200, headers: { "content-type": "application/json", "set-cookie": "s=1", etag: "v1" } });
      }) as typeof fetch,
    );
    const op = model.registry.operations.get("users.put")!;
    const built = buildArgs(model, model.operations.find((o) => o.id === "users.put")!, { parameters: { id: "550e8400-e29b-41d4-a716-446655440000" }, body: '{"revision":1,"balance":"42.1"}' });
    const typed = await execute(op, built.args, { baseUrl: "http://api.test", bearerToken: "secret-token" });
    expect(typed.mode).toBe("typed");
    expect(typed.result?.kind).toBe("response");
    expect(seen[0]?.auth).toBe("Bearer secret-token");
    expect(seen[0]?.body).toBe('{"revision":1,"balance":"42.1000"}');
    const tree = describeValue(typed.result, "result");
    const data = tree.children?.find((c) => c.label === "data");
    expect(data?.children?.find((c) => c.label === "revision")).toMatchObject({ kind: "int64", text: "9007199254740993" });
    expect(data?.children?.find((c) => c.label === "balance")?.children?.find((c) => c.label === "amount")).toMatchObject({ kind: "decimal", text: "42.1000" });
    // the member-level MoneyCents converter decodes hundredths through its own codec (property context)
    expect(data?.children?.find((c) => c.label === "bonus")?.children?.find((c) => c.label === "amount")).toMatchObject({ kind: "decimal", text: "5.25" });
    expect(data?.children?.find((c) => c.label === "createdAt")).toMatchObject({ kind: "datetime-offset", text: "2026-09-30T15:04:05.1234567+09:00" });
    expect(redactTree(tree, "mask").children?.find((c) => c.label === "data")?.children?.find((c) => c.label === "revision")?.text).toBe("•••");

    const raw = await execute(op, built.args, { baseUrl: "http://api.test", rawBody: '{"revision":"not a number"}' });
    expect(raw.mode).toBe("raw");
    expect(seen[1]?.body).toBe('{"revision":"not a number"}');
    expect(raw.result?.kind).toBe("response");
    // the response body as the page lays it out: masked by default, the server's number lexemes once shown (never a JS number)
    const wire = parseJson(new TextDecoder().decode(raw.raw?.kind === "raw" ? raw.raw.body : new Uint8Array()));
    expect(prettyWire(wire, "mask")).toContain('"revision": •••');
    expect(prettyWire(wire, "mask")).not.toContain("neo");
    expect(prettyWire(wire, "reveal")).toContain('"revision": 9007199254740993');
    expect(responseOf(typed)).toEqual({ status: 200, caseId: "users.put.ok" });
  });

  it.each(["binary", "form"] as const)("restores the %s file selection after reopening and forgets it on reset", async kind => {
    vi.stubGlobal("window", { location: new URL("http://api.test/__tisilia/index.html"), addEventListener: vi.fn() });
    vi.stubGlobal("document", { querySelector: () => null });
    const { store, draftOf, resetDraft, argsOf, selectBinaryFile, selectFormFiles } = await import("../src/state.js");
    const document = JSON.parse(contractText) as { operations: ContractOperation[] };
    const original = document.operations.find(op => op.id === "users.put")!;
    document.operations = [{ ...original, requestBody: kind === "binary"
      ? { kind, mediaType: "application/octet-stream", presence: "required" }
      : { kind, mediaType: "multipart/form-data", presence: "required", fields: [{ name: "files", kind: "file", presence: "required", repeated: true }] } }];
    const model = await load(JSON.stringify(document));
    const op = model.operations[0]!;
    store.model = model;
    store.schema = new FormSchema(model.document);
    store.open[op.id] = true;
    resetDraft(op);
    const draft = draftOf(op);
    draft.parameters["id"] = "550e8400-e29b-41d4-a716-446655440000";
    // The next input needs the original FileList, including its order and empty files.
    const files = (items: File[]): FileList => ({
      ...items, length: items.length, item: (i: number) => items[i] ?? null, [Symbol.iterator]: () => items.values(),
    });
    const choose = (list: FileList) => kind === "form" ? selectFormFiles(draft, "files", list) : selectBinaryFile(draft, list);
    const selected = () => kind === "form" ? draftOf(op).formUploads["files"]?.files : draftOf(op).binaryFiles;
    const originalFiles = files([new File(["abc"], "a.txt"), ...(kind === "form" ? [new File([], "empty")] : [])]);
    await choose(originalFiles);
    store.open[op.id] = false;
    store.open[op.id] = true;
    expect(selected()?.item(0)?.name).toBe("a.txt");
    expect(Array.from(selected() ?? [], f => f.name)).toEqual(originalFiles.length === 1 ? ["a.txt"] : ["a.txt", "empty"]);
    expect(argsOf(op, draft).errors).toEqual([]);
    const failure = new File([], "failed");
    vi.spyOn(failure, "arrayBuffer").mockRejectedValue(new Error("read failed"));
    await choose(files([failure]));
    expect(selected()?.item(0)?.name).toBe("failed");
    expect(argsOf(op, draft).errors.length).toBeGreaterThan(0);
    const slow = new File(["old"], "slow.txt");
    let finish!: (bytes: ArrayBuffer) => void;
    vi.spyOn(slow, "arrayBuffer").mockImplementation(() => new Promise(resolve => { finish = resolve; }));
    const late = choose(files([slow]));
    await choose(files([new File(["new"], "new.txt")]));
    finish(new Uint8Array([1]).buffer);
    await late;
    expect(selected()?.item(0)?.name).toBe("new.txt");
    const sent = argsOf(op, draft);
    expect(sent.errors).toEqual([]);
    const bytes = new TextEncoder().encode("new");
    expect(sent.args["body"]).toEqual(kind === "binary" ? bytes : { files: [{ fileName: "new.txt", bytes }] });
    const pending = choose(originalFiles);
    resetDraft(op);
    await pending;
    expect(selected()).toBeUndefined();
    expect(argsOf(op, draft).errors.some(e => e.path.startsWith("/body"))).toBe(true);
    store.open[op.id] = false;
  });

  it("keeps an invalid free JSON edit across reopening and never sends the previous value", async () => {
    vi.stubGlobal("window", { location: new URL("http://api.test/__tisilia/index.html"), addEventListener: vi.fn() });
    vi.stubGlobal("document", { querySelector: () => null });
    const { store, draftOf, resetDraft, switchEditor, argsOf, previewOf, send, clearRun } = await import("../src/state.js");
    const document = JSON.parse(contractText) as { operations: ContractOperation[] };
    const original = document.operations.find(op => op.id === "users.put")!;
    if (original.requestBody.kind !== "json") { throw new Error("expected a JSON fixture"); }
    document.operations = [{ ...original, requestBody: {
      ...original.requestBody,
      use: { typeId: "std.json-value", codecId: "std.json-value.codec", semanticNullable: false },
    } }];
    const model = await load(JSON.stringify(document));
    const op = model.operations[0]!;
    store.model = model;
    store.schema = new FormSchema(model.document);
    resetDraft(op);
    const draft = draftOf(op);
    draft.parameters["id"] = "550e8400-e29b-41d4-a716-446655440000";
    draft.bodyText = '{"revision":1,"balance":"42.1"}';
    switchEditor(draft, "form");
    const fetch = vi.fn(async () => new Response(null, { status: 400 }));
    vi.stubGlobal("fetch", fetch);
    expect(previewOf(op, draft, argsOf(op, draft)).prepared).toBeDefined();
    draft.body = { kind: "invalid-json", text: "{", error: "incomplete" };
    for (const raw of [true, false]) {
      draft.raw = raw;
      expect(await send(op)).toBe("invalid");
      expect(argsOf(op, draft).errors).toContainEqual(expect.objectContaining({ code: "invalid-json", path: "/body" }));
      expect(previewOf(op, draft, argsOf(op, draft)).prepared).toBeUndefined();
    }
    expect(fetch).not.toHaveBeenCalled();
    switchEditor(draft, "json");
    expect(draft.editor).toBe("form");
    expect(draftOf(op).body).toMatchObject({ kind: "invalid-json", text: "{" });
    const unfinished = draft.body;
    draft.body = { kind: "object", entries: [{ name: "a/b", value: { kind: "array", items: [{ kind: "null" }, unfinished] } }] };
    expect(argsOf(op, draft).errors.map(e => e.path)).toEqual(["/body/a~1b/1"]);
    draft.body = { kind: "object", entries: [] };
    expect(argsOf(op, draft).errors).toEqual([]);
    draft.body = toFormJson(parseJson('{"revision":2,"balance":"42.1"}'));
    draft.raw = false;
    expect(previewOf(op, draft, argsOf(op, draft)).prepared?.bodyText).toContain('"revision":2');
    expect(await send(op)).toBe("sent");
    expect(fetch).toHaveBeenCalledOnce();
    clearRun(op);
    draft.body = unfinished;
    resetDraft(op);
    expect(draft.editor).toBe("json");
    expect(argsOf(op, draft).errors.some(e => e.code === "invalid-json")).toBe(false);
  });

  it("signing out retires in-flight responses and leaves a new call in control", async () => {
    const model = await load();
    vi.stubGlobal("window", { location: new URL("http://api.test/__tisilia/index.html"), addEventListener: vi.fn() });
    vi.stubGlobal("document", { querySelector: () => null });
    const { store, runs, draftOf, send, signOut } = await import("../src/state.js");
    store.model = model;
    const op = model.operations.find(o => o.id === "users.get")!;
    draftOf(op).parameters["id"] = "550e8400-e29b-41d4-a716-446655440000";
    const requests: ((response: Response) => void)[] = [];
    vi.stubGlobal("fetch", () => new Promise<Response>(resolve => requests.push(resolve)));
    const old = send(op);
    await vi.waitFor(() => expect(requests).toHaveLength(1));
    signOut();
    const fresh = send(op);
    requests[0]!(new Response(null, { status: 404 }));
    await old;
    expect(runs.has(op.id)).toBe(false);
    expect(store.running[op.id]).toBe(true);
    await vi.waitFor(() => expect(requests).toHaveLength(2));
    requests[1]!(new Response(null, { status: 400 }));
    expect(await fresh).toBe("sent");
    expect(runs.has(op.id)).toBe(true);
    expect(store.running[op.id]).toBe(false);
    signOut();
    expect(runs.size).toBe(0);
  });

  it("previews and sends raw JSON verbatim even when typed body input is missing or invalid", async () => {
    const model = await load();
    const op = model.registry.operations.get("users.put")!;
    const id = "550e8400-e29b-41d4-a716-446655440000";
    const received: string[] = [];
    vi.stubGlobal("fetch", async (url: URL, init: RequestInit) => {
      expect(String(url)).toBe("http://api.test/users/" + id);
      received.push(await new Response(init.body).text());
      return new Response(null, { status: 400 });
    });
    for (const rawBody of ["{", "", ' {"balance":"42.1","revision":1} ']) {
      const options = { baseUrl: "http://api.test", rawBody };
      const prepared = preview(op, { id }, options);
      expect(prepared.bodyText).toBe(rawBody);
      expect(prepared.headers).toContainEqual(["content-type", "application/json"]);
      const execution = await execute(op, { id }, options);
      expect(execution.error).toBeUndefined();
      expect(received.at(-1)).toBe(rawBody);
    }
    expect(received).toHaveLength(3);
  });

  it("reports raw body limits and invalid routes before sending", async () => {
    const op = (await load()).registry.operations.get("users.put")!;
    const fetch = vi.fn();
    vi.stubGlobal("fetch", fetch);
    const options = { baseUrl: "http://api.test", rawBody: "あ", limits: { maxBodyBytes: 2 } };
    const id = "550e8400-e29b-41d4-a716-446655440000";
    expect((await execute(op, { id }, options)).error).toMatch(/limit/);
    expect((await execute(op, {}, { ...options, rawBody: "" })).error).toBeDefined();
    expect(fetch).not.toHaveBeenCalled();
  });

  it("reports a response beyond the configured body limit as a limit failure instead of decoding a partial body", async () => {
    const model = await load();
    vi.stubGlobal(
      "fetch",
      (async () => new Response('{"id":"550e8400-e29b-41d4-a716-446655440000","revision":1,"nickname":null,"balance":{"amount":"1.0000","currency":"JPY"},"bonus":0,"createdAt":"2026-09-30T15:04:05+09:00"}', { status: 200, headers: { "content-type": "application/json" } })) as typeof fetch,
    );
    const op = model.registry.operations.get("users.get")!;
    const built = buildArgs(model, model.operations.find((o) => o.id === "users.get")!, { parameters: { id: "550e8400-e29b-41d4-a716-446655440000" }, body: "" });
    expect(built.errors).toEqual([]);
    const limited = await execute(op, built.args, { baseUrl: "http://api.test", bearerToken: "secret-token", limits: { maxBodyBytes: 16 } });
    expect(limited.error).toBeUndefined();
    expect(limited.result).toMatchObject({ kind: "limit-failure", limit: "maxBodyBytes" });
    // the display tree shows the failure as data, with the limit name as text; the status line names the limit
    expect(describeValue(limited.result, "result").children?.find((c) => c.label === "limit")).toMatchObject({ kind: "string", text: "maxBodyBytes" });
    expect(executionStatus(limited)).toMatchObject({ level: "limit" });
    expect(executionStatus(limited).text).toContain("maxBodyBytes");
    // what a call records about its credentials has no values, so its code names a placeholder even with values shown
    const sentWith = credentialShapes([{ kind: "bearer", token: "secret-token" }, { kind: "api-key", header: "X-Api-Key", value: "k-123" }]);
    expect(JSON.stringify(sentWith)).not.toMatch(/secret-token|k-123/);
    const code = curlSnippet(limited.prepared!, { ...snippetOptions, operationId: "users.get", credentials: sentWith, reveal: true });
    expect(code).toContain('-H "authorization: Bearer $TOKEN"');
    expect(code).toContain('-H "x-api-key: $API_KEY"');
    expect(code).not.toMatch(/secret-token|k-123/);
    const unlimited = await execute(op, built.args, { baseUrl: "http://api.test" });
    expect(unlimited.result?.kind).toBe("response");
    expect(executionStatus(unlimited)).toMatchObject({ level: "ok" });
    expect(executionStatus(unlimited).text).toContain("users.get.ok (200)");
  });

  it("names cancellation and unsendable requests in the status line instead of showing a partial result", async () => {
    const model = await load();
    vi.stubGlobal("fetch", (async () => new Response("{}", { status: 200, headers: { "content-type": "application/json" } })) as typeof fetch);
    const op = model.registry.operations.get("users.get")!;
    const built = buildArgs(model, model.operations.find((o) => o.id === "users.get")!, { parameters: { id: "550e8400-e29b-41d4-a716-446655440000" }, body: "" });
    const cancelled = await execute(op, built.args, { baseUrl: "http://api.test", signal: AbortSignal.abort() });
    expect(cancelled.result?.kind).toBe("cancelled");
    expect(executionStatus(cancelled)).toMatchObject({ level: "cancelled" });
    // a request that cannot be prepared (missing path parameter) is reported as not sent, with no result at all
    const unsendable = await execute(op, {}, { baseUrl: "http://api.test" });
    expect(unsendable.result).toBeUndefined();
    expect(executionStatus(unsendable)).toMatchObject({ level: "error" });
    expect(unsendable.prepared).toBeUndefined();
    expect(responseOf(unsendable)).toEqual({ status: undefined, caseId: undefined });
  });

  it("keeps credentials and responses out of browser storage: only prefs.ts touches it, for the language and the theme", () => {
    const srcDir = fileURLToPath(new URL("../src/", import.meta.url));
    // components live in subfolders: every source file counts
    const sources = (readdirSync(srcDir, { recursive: true }) as string[]).filter((f) => f.endsWith(".ts") || f.endsWith(".vue")).map((f) => f.replace(/\\/g, "/"));
    expect(sources.length).toBeGreaterThan(0);
    expect(sources).toContain("prefs.ts");
    for (const file of sources) {
      const code = readFileSync(srcDir + file, "utf8");
      if (file === "prefs.ts") {
        // local storage alone, written in one place with a value that is one of a fixed list (the reads keep only such values)
        expect(code, file).not.toMatch(/sessionStorage|indexedDB|openDatabase|document\.cookie|caches\.open/);
        expect(code.match(/\.setItem\(/g), file).toHaveLength(1);
        expect(code, file).toMatch(/write\(pageStorage\(\), storageKeys\.locale, locale\)/);
        expect(code, file).toMatch(/write\(pageStorage\(\), storageKeys\.theme, theme\)/);
        expect(code.match(/write\(/g), file).toHaveLength(3); // the definition and the two calls
        continue;
      }
      expect(code, file).not.toMatch(/localStorage|sessionStorage|indexedDB|openDatabase|document\.cookie|caches\.open|\.setItem\(/);
    }
  });

  it("renders text only and nothing the CSP refuses: no inline style attributes, v-html, innerHTML or eval", () => {
    const srcDir = fileURLToPath(new URL("../src/", import.meta.url));
    const sources = (readdirSync(srcDir, { recursive: true }) as string[]).filter((f) => f.endsWith(".ts") || f.endsWith(".vue"));
    expect(sources.length).toBeGreaterThan(10);
    for (const file of sources) {
      const code = readFileSync(srcDir + file, "utf8");
      // style-src 'self': a style attribute in markup is refused (CSSOM from script is not)
      expect(code, file).not.toMatch(/\sstyle="/);
      expect(code, file).not.toMatch(/v-html|innerHTML|outerHTML|insertAdjacentHTML|document\.write|new Function\(|\beval\(/);
    }
  });

  it("never reveals builtin secret headers and masks non-safe headers by default", () => {
    const headers = redactHeaders(
      [
        ["set-cookie", "s=1"],
        ["etag", "v1"],
        ["x-request-id", "abc"],
      ],
      "mask",
    );
    expect(headers).toEqual([
      { name: "set-cookie", value: "•••", masked: true },
      { name: "etag", value: "v1", masked: false },
      { name: "x-request-id", value: "•••", masked: true },
    ]);
    expect(redactHeaders([["set-cookie", "s=1"]], "reveal")[0]?.masked).toBe(true);
  });

  it("caps long lists in the decoded view and says how many it left out", () => {
    const capped = "501 more not shown here — the JSON view has every item";
    const list = describeValue(Array.from({ length: 1001 }, (_, i) => i), "items");
    expect(list.children).toHaveLength(501);
    expect(list.children![499]).toMatchObject({ label: "499", kind: "number", text: "499" });
    expect(list.children![500]).toMatchObject({ kind: "truncated", text: capped });
    // the marker is not a value: masking leaves it readable
    expect(redactTree(list, "mask").children![500]!.text).toBe(capped);
    expect(describeValue(new Map(Array.from({ length: 1001 }, (_, i) => [i, i])), "").children![500]).toMatchObject({ kind: "truncated", text: capped });
    expect(describeValue(Object.fromEntries(Array.from({ length: 1001 }, (_, i) => ["k" + i, i])), "").children![500]).toMatchObject({ kind: "truncated", text: capped });
    // an XML case points to its XML view
    expect(describeValue(Array.from({ length: 1001 }, (_, i) => i), "", 0, new Map(), "#", "XML").children![500]).toMatchObject({ kind: "truncated", text: "501 more not shown here — the XML view has every item" });
    expect(describeValue([1, 2], "").children).toHaveLength(2);
  });

  it("shows a value reached again — shared or cyclic, as a Preserve response decodes it — once, then as a reference", () => {
    const shared = { name: "s" };
    const root: Record<string, unknown> = { a: shared, b: shared, items: [shared] };
    root["self"] = root;
    const tree = describeValue(root, "");
    expect(tree.children!.find((c) => c.label === "a")).toMatchObject({ kind: "object" });
    expect(tree.children!.find((c) => c.label === "b")).toMatchObject({ kind: "reference", text: "the same value as #/a" });
    expect(tree.children!.find((c) => c.label === "items")!.children![0]).toMatchObject({ kind: "reference", text: "the same value as #/a" });
    expect(tree.children!.find((c) => c.label === "self")).toMatchObject({ kind: "reference", text: "the same value as #" });
    // a reference names a place, not a value: masking leaves it readable
    expect(redactTree(tree, "mask").children!.find((c) => c.label === "b")!.text).toBe("the same value as #/a");
    // equal values that are different objects are each shown
    expect(describeValue({ a: { n: 1 }, b: { n: 1 } }, "").children!.map((c) => c.kind)).toEqual(["object", "object"]);
  });

  it("reports a module without a browser artifact only when the browser needs one of its exports", async () => {
    const document = JSON.parse(contractText) as { modules: unknown[] };
    const digest = "sha256:" + "0".repeat(64);
    document.modules.push(
      // server-only roles (a behavior, a resolver): nothing to load in the browser
      { id: "demo.items", version: "1.0.0", artifacts: [{ target: "dotnet", path: "bin/Demo.dll", digest }], exports: [{ name: "ItemNameSetter", role: "behavior", targets: ["dotnet"] }], dependencyIds: [], license: "MIT", noticeFiles: [] },
      // a codec the browser would run, shipped for .NET only
      { id: "demo.half", version: "1.0.0", artifacts: [{ target: "dotnet", path: "bin/Demo.dll", digest }], exports: [{ name: "halfResponseDecode", role: "codec", targets: ["browser", "node"] }], dependencyIds: [], license: "MIT", noticeFiles: [] },
    );
    const model = await load(JSON.stringify(document));
    expect(model.moduleErrors).toEqual(["module 'demo.half' has no browser artifact; its codecs run only in the server/Node client"]);
  });

  it("calls the API where the page is, below a PathBase or a proxy's prefix", () => {
    // the host names the Explorer's route; what precedes it in the page's URL is where the API is
    expect(apiBaseOf("http://app.test/__tisilia/index.html", "/__tisilia")).toBe("http://app.test");
    expect(apiBaseOf("http://app.test/myapp/__tisilia/index.html", "/__tisilia")).toBe("http://app.test/myapp");
    expect(apiBaseOf("https://host:8443/a/b/tools/explorer/index.html?x=1#y", "/tools/explorer/")).toBe("https://host:8443/a/b");
    expect(apiBaseOf("http://app.test/myapp/index.html", "/")).toBe("http://app.test/myapp");
    // an older host (no route) or a page elsewhere: the origin, as before
    expect(apiBaseOf("http://app.test/myapp/__tisilia/index.html", undefined)).toBe("http://app.test");
    expect(apiBaseOf("http://app.test/other/index.html", "/__tisilia")).toBe("http://app.test");
  });

  it("copies, or says why not where the browser has no clipboard (plain http from a LAN address)", async () => {
    const written: string[] = [];
    expect(await copyToClipboard("curl -X GET 'http://app.test/'", { writeText: async (text) => void written.push(text) })).toEqual({ copied: true });
    expect(written).toEqual(["curl -X GET 'http://app.test/'"]);
    // navigator.clipboard is [SecureContext]: undefined over http from anything but localhost
    const insecure = await copyToClipboard("x", undefined);
    expect(insecure.copied).toBe(false);
    expect(insecure.copied ? "" : insecure.reason).toContain("https or on localhost");
    // writeText rejects without permission or focus
    const refused = await copyToClipboard("x", { writeText: () => Promise.reject(new DOMException("Document is not focused.", "NotAllowedError")) });
    expect(refused.copied ? "" : refused.reason).toContain("Document is not focused.");
  });
});
