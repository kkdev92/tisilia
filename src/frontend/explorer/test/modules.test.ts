import { readFileSync } from "node:fs";
import { createSSRApp } from "vue";
import { renderToString } from "vue/server-renderer";
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from "vitest";
import type { ContractDocument, ContractOperation } from "@kkdev92/tisilia-runtime";
import { buildArgs, execute, loadExplorer, type ExplorerModel } from "../src/explorer.js";
import { prefs } from "../src/prefs.js";

const contractText = readFileSync(new URL("../../../../tests/fixtures/minimal-api.contract.json", import.meta.url), "utf8");
const baseHref = "http://app.test/__tisilia/";
const serve = (text: string): typeof fetch => (async () => new Response(text, { status: 200, headers: { "content-type": "application/json" } })) as typeof fetch;

/** The contract of the sample, whose modules answer with an error: a proxy that does not pass them on, a policy that blocks scripts. */
async function withoutModules(change?: (document: ContractDocument) => void): Promise<ExplorerModel> {
  const document = JSON.parse(contractText) as ContractDocument;
  change?.(document);
  return loadExplorer({
    baseHref,
    fetchImpl: serve(JSON.stringify(document)),
    importImpl: () => Promise.reject(new TypeError("Failed to fetch dynamically imported module")),
  });
}

const operation = (model: ExplorerModel, id: string): ContractOperation => model.operations.find((o) => o.id === id)!;
const missing = (path: string, module: string) => ({ path, code: "module-missing", message: `module '${module}' is not loaded in this page` });

afterEach(() => {
  prefs.locale = "en";
});

describe("a module that the page cannot load", () => {
  it("is an error of the fields that need it, and of no others", async () => {
    const model = await withoutModules();
    expect(model.moduleErrors).toEqual([
      expect.stringMatching(/^module 'demo\.money' failed to load from http:\/\/app\.test\/__tisilia\/modules\/demo\.money\/.*: Failed to fetch dynamically imported module$/),
      expect.stringMatching(/^module 'demo\.portable' failed to load from /),
    ]);
    const money = '{"amount":"1.50","currency":"JPY"}';
    expect(buildArgs(model, operation(model, "portable.money"), { parameters: {}, body: money }).errors).toEqual([missing("/body", "demo.portable")]);
    expect(buildArgs(model, operation(model, "mvc.money"), { parameters: {}, body: money }).errors).toEqual([missing("/body", "demo.money")]);
    // a member of a type that the page can read
    const user = '{"revision":1,"nickname":null,"balance":"42.1"}';
    const parameters = { id: "550e8400-e29b-41d4-a716-446655440000" };
    expect(buildArgs(model, operation(model, "users.put"), { parameters, body: user }).errors).toEqual([missing("/body", "demo.money")]);
    expect(buildArgs(model, operation(model, "users.get"), { parameters, body: "" })).toEqual({ args: parameters, errors: [] });
  });

  it("leaves the body to be sent as written, and names the module when the answer needs it", async () => {
    const model = await withoutModules();
    const op = model.registry.operations.get("portable.money")!;
    const sent: unknown[] = [];
    vi.stubGlobal("fetch", async (_url: unknown, init?: RequestInit) => {
      sent.push(init?.body instanceof Uint8Array ? new TextDecoder().decode(init.body) : init?.body);
      return new Response('{"amount":"1.50","currency":"JPY"}', { status: 200, headers: { "content-type": "application/json" } });
    });
    const execution = await execute(op, {}, { baseUrl: "http://app.test", rawBody: '{"amount":"1.50"}' }).finally(() => vi.unstubAllGlobals());
    expect(sent).toEqual(['{"amount":"1.50"}']);
    expect(execution.result).toMatchObject({ kind: "codec-failure" });
    expect(JSON.stringify(execution.result)).toContain("demo.portable");
  });

  it("is an error of a parameter and of an XML body too", async () => {
    const model = await withoutModules((document) => {
      const use = document.operations.find((o) => o.id === "portable.money")!.requestBody as unknown as { use: { typeId: string; codecId: string } };
      const users = document.operations.find((o) => o.id === "users.get")! as unknown as { parameters: { use: unknown; codecId?: string }[]; requestBody: unknown };
      users.parameters[0]!.use = use.use;
      users.requestBody = { kind: "xml", mediaType: "application/xml", root: { name: "Money" }, use: use.use, presence: "required", maxDepth: 32 };
    });
    const built = buildArgs(model, operation(model, "users.get"), { parameters: { id: "1.50 JPY" }, body: "{}" });
    expect(built.errors).toEqual([missing("/id", "demo.portable"), missing("/body", "demo.portable")]);
  });
});

describe("the page without its modules", () => {
  // the page's state reads the address and the meta tags of the document when it is loaded; there is no DOM here, so both are stand-ins
  beforeAll(() => {
    vi.stubGlobal("window", { location: new URL(baseHref + "index.html#/op/portable.money"), history: { replaceState: () => undefined }, addEventListener: () => undefined, removeEventListener: () => undefined });
    vi.stubGlobal("document", { querySelector: () => null });
    vi.stubGlobal("fetch", serve(contractText));
  });
  afterAll(() => {
    vi.unstubAllGlobals();
  });

  it("names them, and still shows an operation that needs one", async () => {
    const { load, store } = await import("../src/state.js");
    const { default: App } = await import("../src/App.vue");
    await load(); // Node imports no module from http:, as a browser imports none that it cannot fetch
    expect(store.loadError).toBeUndefined();
    expect(store.open).toEqual({ "portable.money": true });

    const page = await renderToString(createSSRApp(App));
    expect(page).toContain("2 codec modules are not available in this page");
    expect(page).toContain("module &#39;demo.portable&#39; failed to load from http://app.test/__tisilia/modules/demo.portable/");
    expect(page).toContain('id="operation-portable.money"');
    expect(page).toContain("module &#39;demo.portable&#39; is not loaded in this page");

    prefs.locale = "ja";
    const japanese = await renderToString(createSSRApp(App));
    expect(japanese).toContain("このページで使えないコーデックモジュールが 2 件あります");
    expect(japanese).toContain("この値に必要なモジュールを読み込めていません（module &#39;demo.portable&#39; is not loaded in this page）");
  });
});
