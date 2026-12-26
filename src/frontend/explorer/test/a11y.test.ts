// What the page gives to a keyboard and to a screen reader. There is no DOM here: the page is rendered to HTML and the HTML is read.
import { readFileSync } from "node:fs";
import { createSSRApp, reactive, type Component } from "vue";
import { renderToString } from "vue/server-renderer";
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from "vitest";
import type { ContractDocument, ContractFormField, ContractOperation } from "@kkdev92/tisilia-runtime";
import type { InputNode, ScalarNode } from "../src/forms.js";
import { prefs } from "../src/prefs.js";
import { tabForKey } from "../src/tabs.js";

const contractText = readFileSync(new URL("../../../../tests/fixtures/minimal-api.contract.json", import.meta.url), "utf8");
const contract = JSON.parse(contractText) as Omit<ContractDocument, "operations" | "types"> & { operations: ContractOperation[]; types: { id: string; shape: { kind: string; flags?: boolean } }[] };

interface Tag {
  readonly name: string;
  readonly attributes: Readonly<Record<string, string>>;
  readonly parents: readonly Tag[];
  text: string;
}

const childless = new Set(["input", "br", "hr", "img", "meta", "link"]);

/** The elements of rendered HTML in their order: Vue escapes `<`, `>` and quotes in what it writes, so a tag ends at the first `>`. */
function elements(html: string): Tag[] {
  const found: Tag[] = [];
  const open: Tag[] = [];
  for (const [, end, name, rest, text] of html.matchAll(/<!--[\s\S]*?-->|<(\/?)([a-z][a-z0-9-]*)([^>]*)>|([^<]+)/g)) {
    if (text !== undefined) {
      for (const tag of open) { tag.text += text; }
    } else if (end === "/") {
      open.pop();
    } else if (name !== undefined) {
      const attributes = Object.fromEntries([...rest!.matchAll(/([^\s=]+)(?:="([^"]*)")?/g)].map((a) => [a[1]!, a[2] ?? ""]));
      const tag: Tag = { name, attributes, parents: [...open], text: "" };
      found.push(tag);
      if (!childless.has(tag.name)) { open.push(tag); }
    }
  }
  return found;
}

const words = (text: string): string => text.replace(/\s+/g, " ").trim();
const controls = new Set(["input", "select", "textarea"]);

/** The name of a control as a screen reader computes it here: aria-label, its label, then the title. A placeholder is no name. */
function nameOf(tag: Tag, all: readonly Tag[]): string {
  const label = all.find((l) => l.name === "label" && tag.attributes["id"] !== undefined && l.attributes["for"] === tag.attributes["id"]) ?? tag.parents.find((p) => p.name === "label" && p.attributes["for"] === undefined);
  return words(tag.attributes["aria-label"] ?? (controls.has(tag.name) ? label?.text : tag.text) ?? "") || words(tag.attributes["title"] ?? "");
}

const describeTag = (tag: Tag): string => `${tag.name}.${tag.attributes["class"] ?? ""} in ${tag.parents.find((p) => p.name === "article")?.attributes["id"] ?? "the page"}`;
const render = (component: Component, props: Record<string, unknown> = {}): Promise<string> => renderToString(createSSRApp(component, props));

const int = (label: string): ScalarNode => ({ kind: "scalar", token: "number", widget: "integer", grammarId: "", hint: "a number", typeLabel: label });
const text: ScalarNode = { kind: "scalar", token: "string", widget: "text", grammarId: "", hint: "text", typeLabel: "string" };

beforeAll(async () => {
  // the state reads the address and the meta tags of the document when it is loaded
  vi.stubGlobal("window", { location: new URL("http://app.test/__tisilia/index.html"), history: { replaceState: () => undefined }, addEventListener: () => undefined, removeEventListener: () => undefined });
  vi.stubGlobal("document", { querySelector: () => null });
  const id = contract.operations.find((o) => o.id === "users.get")!.parameters[0]!.use;
  const value = (name: string, more: Partial<ContractFormField> = {}): ContractFormField => ({ name, kind: "value", use: id, presence: "required", repeated: false, ...more }) as ContractFormField;
  const fields: ContractFormField[] = [
    value("owner"), value("note", { presence: "optional" }), { name: "scan", kind: "file", presence: "required", repeated: false } as ContractFormField,
    { name: "labels", kind: "map", keyUse: id, use: id, presence: "required", repeated: false } as ContractFormField,
    { name: "lines", kind: "object", presence: "required", repeated: true, fields: [value("sku"), value("a/b")] } as unknown as ContractFormField,
    { name: "address", kind: "object", presence: "required", repeated: false, fields: [value("street")] } as unknown as ContractFormField,
  ];
  const users = contract.operations.find((o) => o.id === "users.tags")!;
  const visibility = contract.types.find((t) => t.shape.kind === "enum")!;
  visibility.shape.flags = true;
  const codec = contract.codecs.find((c) => c.typeId === visibility.id)!;
  const portable = contract.operations.find((o) => o.id === "portable.money")!; // a POST without parameters
  contract.operations.push(
    { ...portable, id: "forms.send", parameters: [{ ...users.parameters.find((p) => p.name === "limit")!, id: "seen", name: "seen", use: { typeId: visibility.id, codecId: codec.id, semanticNullable: false } }], requestBody: { kind: "form", mediaType: "multipart/form-data", presence: "required", fields } } as unknown as ContractOperation,
    { ...portable, id: "files.send", requestBody: { kind: "binary", mediaType: "application/octet-stream", presence: "required" } } as unknown as ContractOperation,
  );
  vi.stubGlobal("fetch", async () => new Response(JSON.stringify(contract), { status: 200, headers: { "content-type": "application/json" } }));
  await everything(); // the first one compiles every component
}, 60_000);
afterAll(() => {
  vi.unstubAllGlobals();
});
afterEach(() => {
  prefs.locale = "en";
});

/** The page with every operation open, the forms of its bodies filled as far as they go, and one of each thing that is added by a button. */
async function everything() {
  const state = await import("../src/state.js");
  const { default: App } = await import("../src/App.vue");
  if (state.store.model === undefined) { await state.load(); }
  expect(state.store.loadError).toBeUndefined();
  for (const op of state.store.model!.operations) {
    state.store.open[op.id] = true;
    state.switchEditor(state.draftOf(op), "form");
  }
  const draft = (id: string) => state.draftOf(state.store.model!.operations.find((o) => o.id === id)!);
  draft("users.tags").parameters["filter"] = "a\nb";
  Object.assign(draft("forms.send").formValues, { note: "x", labels: "1", lines: "2" });
  return { ...state, App, draft };
}

describe("the names of what can be used", () => {
  it("are there for every control, in both languages, and each reference has its element", async () => {
    const { App } = await everything();
    for (const locale of ["en", "ja"] as const) {
      prefs.locale = locale;
      const all = elements(await render(App));
      const used = all.filter((tag) => controls.has(tag.name) || tag.name === "button");
      expect(used.length).toBeGreaterThan(150);
      expect(used.filter((tag) => nameOf(tag, all) === "").map(describeTag)).toEqual([]);
      const ids = all.flatMap((tag) => tag.attributes["id"] ?? []);
      expect(ids.filter((id, i) => ids.indexOf(id) !== i)).toEqual([]);
      const labelled = all.filter((tag) => tag.name === "label").flatMap((tag) => tag.attributes["for"] ?? []);
      const described = all.flatMap((tag) => tag.attributes["aria-describedby"]?.split(" ") ?? []);
      expect([...labelled, ...described].filter((id) => !ids.includes(id))).toEqual([]);
    }
  });

  it("say which member, item or entry of a body it is", async () => {
    const { default: ValueEditor } = await import("../src/components/ValueEditor.vue");
    const node: InputNode = {
      kind: "object", typeLabel: "Order", closed: false, properties: [
        { name: "id", required: true, node: int("int64") },
        { name: "paid", required: false, node: { kind: "boolean" } },
        { name: "note", required: false, node: { kind: "nullable", inner: text } },
        { name: "later", required: false, node: text },
        { name: "lines", required: true, node: { kind: "array", typeLabel: "Line[]", element: { kind: "object", typeLabel: "Line", closed: false, properties: [{ name: "sku", required: true, node: text }] } } },
        { name: "shape", required: true, node: { kind: "tagged", typeLabel: "Shape", discriminator: "kind", variants: [{ label: "circle", tag: { kind: "string", value: "circle" }, node: { kind: "object", typeLabel: "Circle", closed: false, properties: [{ name: "r", required: true, node: int("int32") }] } }] } },
        { name: "size", required: true, node: { kind: "choice", branches: [{ label: "int32", tokens: ["number"], node: int("int32") }, { label: "string", tokens: ["string"], node: text }] } },
        { name: "extra", required: true, node: { kind: "json" } },
      ], additional: { key: text, value: int("int32") },
    };
    const body = { kind: "object", entries: [
      { name: "id", value: { kind: "number", text: "1" } }, { name: "paid", value: { kind: "boolean", value: true } }, { name: "note", value: { kind: "string", value: "x" } },
      { name: "lines", value: { kind: "array", items: [{ kind: "object", entries: [{ name: "sku", value: { kind: "string", value: "a" } }] }] } },
      { name: "shape", value: { kind: "object", entries: [{ name: "r", value: { kind: "number", text: "2" } }] } }, { name: "size", value: { kind: "string", value: "L" } }, { name: "extra", value: { kind: "null" } },
      { name: "rank", value: { kind: "number", text: "3" } },
    ] };
    const all = elements(await render(ValueEditor, { node, value: body, path: "", errors: new Map(), label: "Body" }));
    const named = all.filter((tag) => controls.has(tag.name) || tag.name === "button" || tag.attributes["role"] === "group" || tag.attributes["role"] === "tablist");
    expect(named.map((tag) => `${tag.attributes["role"] ?? tag.name}: ${nameOf(tag, all)}`)).toEqual([
      "group: Body",
      "input: id",
      "input: paid", "button: Do not send this property: paid",
      "input: note", "input: null: note", "button: Do not send this property: note",
      "button: add: later",
      "group: lines", "group: lines 0", "input: sku", "button: Move up: lines 0", "button: Remove item: lines 0", "button: add item: lines",
      "select: shape kind", "group: shape", "input: r",
      "tablist: size", "tab: int32", "tab: string", "input: size",
      "textarea: extra",
      "input: Key: Body", "input: rank", "button: Remove entry: rank", "button: add extra member: Body",
    ]);
    // the case of a union is the one that its value is of
    expect(all.filter((tag) => tag.attributes["aria-selected"] === "true").map((tag) => nameOf(tag, all))).toEqual(["string"]);
  });
});

describe("what is wrong with a value", () => {
  it("is tied to the field that has it", async () => {
    const { App, store, draft, send } = await everything();
    draft("users.tags").parameters["id"] = "nope";
    await send(store.model!.operations.find((o) => o.id === "forms.send")!);
    await send(store.model!.operations.find((o) => o.id === "files.send")!);
    const all = elements(await render(App));
    const wrong = (operation: string) => all.filter((tag) => controls.has(tag.name) && tag.attributes["aria-invalid"] === "true" && tag.parents.some((p) => p.attributes["id"] === "operation-" + operation));
    const said = (tag: Tag): string => `${nameOf(tag, all)} | ${tag.attributes["aria-describedby"]!.split(" ").map((id) => words(all.find((e) => e.attributes["id"] === id)!.text)).join(" ")}`;
    expect(wrong("users.tags").map(said)).toEqual([expect.stringMatching(/^id\* \| .*GUID/i)]);
    const form = wrong("forms.send").map(said);
    for (const name of ["owner", "note", "scan", "Key: labels", "lines[0].sku", "lines[0].a/b", "lines[1].sku", "lines[1].a/b", "address.street"]) {
      expect(form.filter((line) => line.startsWith(name + " | ") || line.startsWith(name + "* | "))).toHaveLength(1);
    }
    expect(form.every((line) => line.split(" | ")[1] !== "")).toBe(true);
    expect(wrong("files.send").map(said)).toEqual(["Upload file | request body is required"]);
    // Execute gives the focus to the first of them
    for (const tag of [...wrong("users.tags"), ...wrong("forms.send"), ...wrong("files.send")]) { expect(tag.attributes["class"]!.split(" ")).toContain("invalid"); }
  });
});

describe("tabs", () => {
  it("move by the arrow keys, Home and End, around both ends", () => {
    const keys = (index: number, count: number) => ["ArrowRight", "ArrowLeft", "Home", "End", "ArrowDown", "Enter", "a"].map((key) => tabForKey(key, index, count));
    expect(keys(0, 3)).toEqual([1, 2, 0, 2, undefined, undefined, undefined]);
    expect(keys(2, 3)).toEqual([0, 1, 0, 2, undefined, undefined, undefined]);
    expect(keys(0, 1)).toEqual([0, 0, 0, 0, undefined, undefined, undefined]);
    expect(tabForKey("ArrowRight", -1, 3)).toBeUndefined();
  });

  it("are one stop of the Tab key, at the one that is chosen", async () => {
    const { App, store } = await everything();
    store.authOpen = true;
    const all = elements(await render(App));
    store.authOpen = false;
    const rows = all.filter((tag) => (tag.attributes["class"] ?? "").split(" ").includes("tabs"));
    expect(rows.length).toBeGreaterThan(5);
    for (const row of rows) {
      expect(row.attributes).toMatchObject({ role: "tablist", "aria-label": expect.stringMatching(/./) });
      const tabs = all.filter((tag) => tag.parents.includes(row));
      expect(tabs.map((tab) => [tab.attributes["role"], tab.attributes["aria-selected"] === "true" ? "0" : "-1"])).toEqual(tabs.map((tab) => ["tab", tab.attributes["tabindex"]]));
      expect(tabs.filter((tab) => tab.attributes["tabindex"] === "0")).toHaveLength(1);
    }
  });
});

describe("the page around a dialog and an answer", () => {
  it("is inert while Authorize is open", async () => {
    const { App, store } = await everything();
    const inert = async (): Promise<string[]> => elements(await render(App)).filter((tag) => "inert" in tag.attributes).map((tag) => tag.name);
    expect(await inert()).toEqual([]);
    store.authOpen = true;
    expect(await inert()).toEqual(["header", "main"]);
    store.authOpen = false;
  });

  it("says that a call waits and what came back, in a region that is always there", async () => {
    const { App, store, draft, send, clearRun, signOut } = await everything();
    store.announcement = "";
    // those of the page itself, which stay while the operations come and go
    const region = async (): Promise<string[]> => elements(await render(App)).filter((tag) => tag.attributes["role"] === "status" && !tag.parents.some((p) => p.name === "main")).map((tag) => words(tag.text));
    expect(await region()).toEqual(["", ""]);
    const op = store.model!.operations.find((o) => o.id === "users.get")!;
    draft("users.get").parameters = { id: "550e8400-e29b-41d4-a716-446655440000" };
    const contractFetch = globalThis.fetch;
    const answers: (() => Promise<Response>)[] = [
      async () => new Response('{"title":"no such user","status":404}', { status: 404, headers: { "content-type": "application/json" } }),
      async () => new Response("teapot", { status: 418, headers: { "content-type": "text/plain" } }),
      async () => { throw new TypeError("Failed to fetch"); },
    ];
    const said: string[] = [];
    for (const answer of answers) {
      vi.stubGlobal("fetch", answer);
      const sent = send(op);
      said.push(store.announcement);
      await sent;
      said.push(store.announcement);
    }
    vi.stubGlobal("fetch", contractFetch);
    expect(said).toEqual([
      "users.get: Waiting for the response…", "users.get: 404 Not Found",
      "users.get: Waiting for the response…", "users.get: 418 — Undocumented status",
      "users.get: Waiting for the response…", "users.get: No response — Failed to fetch",
    ]);
    expect(await region()).toEqual(["users.get: No response — Failed to fetch", ""]);
    clearRun(op);
    expect(store.announcement).toBe("");
    draft("users.get").parameters = { id: "nope" };
    expect(await send(op)).toBe("invalid");
    expect(store.announcement).toBe("users.get: 1 field needs attention");
    signOut();
    expect(await region()).toEqual(["", "Signed out: credentials and responses are cleared"]);
  });
});

describe("a parameter that is sent as null", () => {
  it("is one whose switch is on, and not one that says null", async () => {
    const { App, store, draft, argsOf } = await everything();
    const op = store.model!.operations.find((o) => o.id === "users.tags")!;
    const tags = draft("users.tags");
    const row = async () => {
      const all = elements(await render(App));
      const switches = all.filter((tag) => tag.attributes["type"] === "checkbox" && nameOf(tag, all) === "send null: x-tenant");
      expect(switches).toHaveLength(1);
      return { on: "checked" in switches[0]!.attributes, field: all.find((tag) => tag.attributes["id"] === "param-users.tags-x-tenant")?.attributes["value"], labels: all.filter((tag) => tag.attributes["for"] === "param-users.tags-x-tenant").length };
    };
    tags.parameters = { id: "550e8400-e29b-41d4-a716-446655440000", "x-tenant": "null" };
    expect(argsOf(op, tags)).toEqual({ args: { ...tags.parameters }, errors: [] });
    expect(await row()).toEqual({ on: false, field: "null", labels: 1 });
    tags.nulls = reactive({ "x-tenant": true });
    expect(argsOf(op, tags).args["x-tenant"]).toBeNull();
    expect(await row()).toEqual({ on: true, field: undefined, labels: 0 });
    // the text is still there for when the switch goes off, and a field without a text can be null too
    tags.nulls = { limit: true };
    expect(argsOf(op, tags).args).toEqual({ ...tags.parameters, limit: null });
    // nothing else than a nullable parameter is ever null
    tags.nulls = { id: true };
    expect(argsOf(op, tags).args["id"]).toBe("550e8400-e29b-41d4-a716-446655440000");
  });
});
