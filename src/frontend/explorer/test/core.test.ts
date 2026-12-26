import { readFileSync } from "node:fs";
import { fileURLToPath, pathToFileURL } from "node:url";
import { describe, expect, it } from "vitest";
import { createCodecContext, decimalFromString, guid, int64, parseDateOnly, parseDuration, parseJson, prepareRequest, TisiliaMap, uint64, writeJson, type ContractDocument, type JsonValue, type ContractFormField, type ContractModel, type ContractOperation, type ContractTypeUse, type ContractWire, type ContractWireRef, type PreparedRequest } from "@kkdev92/tisilia-runtime";
import { credentialHeaders, credentialProblem, parseAuthHints, tokenField } from "../src/auth.js";
import { buildArgs, describeValue, documentationOf, filterOperations, formUploadNote, loadExplorer, mapEntryKey, summarize, type DisplayNode, type ExplorerModel } from "../src/explorer.js";
import { branchIndex, branchValue, cyclic, errorsByPath, exampleOf, flagsOf, formJsonErrors, FormSchema, grammarKind, isLongText, nowText, prettyJson, sanitize, scalarText, scalarValue, withFlag, type InputNode, type ScalarNode } from "../src/forms.js";
import { highlightJson } from "../src/highlight.js";
import { prefs } from "../src/prefs.js";
import { clientFactoryName, clientSnippet, curlSnippet, fetchSnippet, operationMethodName, tsLiteral } from "../src/snippets.js";

const fixtures = fileURLToPath(new URL("../../../../tests/fixtures/", import.meta.url));

async function load(change: (document: ContractDocument) => ContractDocument = (document) => document): Promise<ExplorerModel> {
  const document = change(JSON.parse(readFileSync(fixtures + "minimal-api.contract.json", "utf8")) as ContractDocument);
  return loadExplorer({
    baseHref: "http://app.test/__tisilia/",
    fetchImpl: (async () => new Response(JSON.stringify(document), { status: 200 })) as typeof fetch,
    importImpl: async (url) => (await import(pathToFileURL(fixtures + (url.includes("demo.money") ? "modules/demo.money/money.js" : "modules/demo.portable/demo.portable.portable.js")).href)) as Record<string, unknown>,
  });
}

const fixed = { now: new Date(2026, 9, 2, 13, 45, 30), uuid: () => "550e8400-e29b-41d4-a716-446655440000" };

describe("request forms", () => {
  it("builds complex form rows with exact scalar types, files and typed snippets", async () => {
    const model = await load();
    const use = (primitiveId: string): ContractTypeUse => {
      const type = model.document.types.find(t => t.shape.kind === "primitive" && t.shape.primitiveId === primitiveId)!;
      return { typeId: type.id, codecId: model.document.codecs.find(c => c.typeId === type.id)!.id, semanticNullable: false };
    };
    const op: ContractOperation = { ...model.operations[0]!, id: "forms.complex", parameters: [], requestBody: { kind: "form", mediaType: "multipart/form-data", presence: "required", fields: [
      { name: "Lines", kind: "object", repeated: true, indexed: true, presence: "required", fields: [
        { name: "Id", kind: "value", use: use("tisilia.int64@0.1"), repeated: false, presence: "required" },
        { name: "File", kind: "file", repeated: false, presence: "optional" },
      ] },
    ] } };
    const file = { fileName: "日本.bin", bytes: new Uint8Array([0, 255]) };
    const built = buildArgs(model, op, { parameters: {}, body: "", formValues: { Lines: "2", "Lines[0].Id": "9007199254740993", "Lines[1].Id": "-9007199254740993" }, formFiles: { "Lines[0].File": [file] } });
    expect(built.errors).toEqual([]);
    expect(built.args).toEqual({ body: { Lines: [{ Id: 9007199254740993n, File: file }, { Id: -9007199254740993n }] } });
    const snippet = clientSnippet({ document: { ...model.document, operations: [op] }, apiId: "example", operationId: op.id, baseUrl: "http://example.test", credentials: [], reveal: true, args: built.args });
    expect(snippet).toContain("int64(9007199254740993n)");
    expect(snippet).toContain("int64(-9007199254740993n)");
    // decodeBase64 takes the diagnostic path as its second argument; without it the copied snippet does not compile
    expect(snippet).toContain('decodeBase64("AP8=", "")');
    const invalid = buildArgs(model, op, { parameters: {}, body: "", formValues: { Lines: "1", "Lines[0].Id": "not an integer" } });
    expect(invalid.errors[0]?.path).toBe("/body/Lines/0/Id");
    // a required collection without rows names its own error code, so the page can word it in either language
    const empty = buildArgs(model, op, { parameters: {}, body: "", formValues: {} });
    expect(empty.errors).toEqual([{ path: "/body/Lines", message: "form collection requires 1–1024 items", code: "form-items" }]);
  });
  it("builds form dictionaries from key and value rows and writes them as Maps in the client snippet", async () => {
    const model = await load();
    const use = (primitiveId: string): ContractTypeUse => {
      const type = model.document.types.find(t => t.shape.kind === "primitive" && t.shape.primitiveId === primitiveId)!;
      return { typeId: type.id, codecId: model.document.codecs.find(c => c.typeId === type.id)!.id, semanticNullable: false };
    };
    const op: ContractOperation = { ...model.operations[0]!, id: "forms.maps", parameters: [], requestBody: { kind: "form", mediaType: "application/x-www-form-urlencoded", presence: "required", fields: [
      { name: "Counts", kind: "map", keyUse: use("tisilia.int64@0.1"), use: use("tisilia.int64@0.1"), repeated: false, presence: "required" },
    ] } };
    const rows = (entries: [string, string][]) => ({ Counts: String(entries.length), ...Object.fromEntries(entries.flatMap(([k, v], i) => [[mapEntryKey("Counts", i, "key"), k], [mapEntryKey("Counts", i, "value"), v]])) });
    const built = buildArgs(model, op, { parameters: {}, body: "", formValues: rows([["-9007199254740993", "1"], ["7", "9007199254740993"]]) });
    expect(built.errors).toEqual([]);
    expect(built.args).toEqual({ body: { Counts: new Map([[-9007199254740993n, 1n], [7n, 9007199254740993n]]) } });
    const snippet = clientSnippet({ document: { ...model.document, operations: [op] }, apiId: "example", operationId: op.id, baseUrl: "http://example.test", credentials: [], reveal: true, args: built.args });
    expect(snippet).toContain("Counts: new Map([");
    expect(snippet).toContain("[int64(-9007199254740993n), int64(1n)]");
    // a key given twice, and a key the codec refuses, are reported at the entry
    const duplicate = buildArgs(model, op, { parameters: {}, body: "", formValues: rows([["7", "1"], ["7", "2"]]) });
    expect(duplicate.errors).toEqual([{ path: "/body/Counts/7", message: "duplicate key", code: "duplicate-key" }]);
    expect(buildArgs(model, op, { parameters: {}, body: "", formValues: rows([["x", "1"]]) }).errors[0]?.path).toBe("/body/Counts/x");
    expect(buildArgs(model, op, { parameters: {}, body: "", formValues: {} }).errors).toEqual([{ path: "/body/Counts", message: "form dictionary requires 1–1024 entries", code: "form-items" }]);
  });
  it("casts a module type's form value to its brand in the client snippet and imports the type", async () => {
    const model = await load();
    const base = model.document.types.find(t => t.shape.kind === "primitive" && t.shape.primitiveId === "tisilia.string@0.1")!;
    const brand: ContractModel = { id: "x.Int128", tsName: "Int128", clrIdentity: "System.Int128", shape: { kind: "brand", brandId: "x.Int128", base: { typeId: base.id, codecId: "tisilia.codec.string@0.1", semanticNullable: false } } };
    const document = { ...model.document, types: [...model.document.types, brand] };
    const op: ContractOperation = { ...model.operations[0]!, id: "forms.brand", parameters: [], requestBody: { kind: "form", mediaType: "application/x-www-form-urlencoded", presence: "required", fields: [
      { name: "Signed", kind: "value", use: { typeId: "x.Int128", codecId: "x.Int128.codec", semanticNullable: false }, grammarId: "x.grammar.int128", repeated: true, presence: "required" },
    ] } };
    const snippet = clientSnippet({ document: { ...document, operations: [op] }, apiId: "example", operationId: op.id, baseUrl: "http://example.test", credentials: [], reveal: true, args: { body: { Signed: ["1", "-2"] } } });
    expect(snippet).toContain('import { createExampleClient, type Int128 } from "./api/index.js";');
    expect(snippet).toContain('"1" as Int128');
    expect(snippet).toContain('"-2" as Int128');
  });
  it("edits mixed DateTime Kinds and generates precise typed snippets", async () => {
    const text = readFileSync(fixtures + "minimal-api.contract.json", "utf8").replaceAll("datetime-offset", "datetime");
    const model = await loadExplorer({ baseHref: "http://app.test/__tisilia/", fetchImpl: (async () => new Response(text)) as typeof fetch,
      importImpl: async (url) => (await import(pathToFileURL(fixtures + (url.includes("demo.money") ? "modules/demo.money/money.js" : "modules/demo.portable/demo.portable.portable.js")).href)) as Record<string, unknown> });
    const type = model.document.types.find(t => t.shape.kind === "primitive" && t.shape.primitiveId === "tisilia.datetime@0.1")!;
    const codec = model.document.codecs.find(c => c.typeId === type.id)!;
    const node = new FormSchema(model.document).body({ typeId: type.id, codecId: codec.id, semanticNullable: false });
    expect(node).toMatchObject({ kind: "scalar", widget: "datetime" });
    for (const suffix of ["Z", "", "+09:00"]) {
      const value = model.registry.registry.get(codec.id).parseRequestInput!("2026-09-30T06:04:05.1234567" + suffix, createCodecContext());
      const helpers = new Set<string>(); const snippet = tsLiteral(value, helpers);
      expect(snippet).toContain(".1234567" + suffix);
      expect(helpers.size).toBe(1);
    }
  });

  it("builds every operation's form from its request wire, and every example passes the request-input codecs", async () => {
    const model = await load();
    const schema = new FormSchema(model.document);
    let bodies = 0;
    for (const op of model.operations) {
      if (op.requestBody.kind !== "json") {
        continue;
      }
      bodies++;
      const example = sanitize(exampleOf(schema.body(op.requestBody.use), fixed));
      const built = buildArgs(model, op, { parameters: {}, body: "", bodyJson: example });
      expect(built.errors.filter((e) => e.path.startsWith("/body")), op.id + " " + writeJson(example)).toEqual([]);
    }
    expect(bodies).toBe(7);
  });

  it("picks controls from wire grammars and domain types", async () => {
    const model = await load();
    const schema = new FormSchema(model.document);
    const op = (id: string): InputNode => {
      const o = model.operations.find((x) => x.id === id)!;
      return schema.body((o.requestBody as Extract<typeof o.requestBody, { kind: "json" }>).use);
    };
    const user = op("users.put");
    expect(user.kind).toBe("object");
    const props = Object.fromEntries((user as Extract<InputNode, { kind: "object" }>).properties.map((p) => [p.name, p]));
    // int64 read from a number or a string: one number field
    expect(props["revision"]!.node).toMatchObject({ kind: "scalar", widget: "integer", token: "number" });
    expect(props["nickname"]!.node).toMatchObject({ kind: "nullable", inner: { kind: "scalar", widget: "text" } });
    expect(props["revision"]!.required).toBe(false);
    const shape = op("portable.shape");
    expect(shape).toMatchObject({ kind: "tagged", discriminator: "kind" });
    expect((shape as Extract<InputNode, { kind: "tagged" }>).variants.map((v) => v.label)).toEqual(["circle · Circle", "rect · Rect"]);
    const invoice = op("portable.invoice") as Extract<InputNode, { kind: "object" }>;
    const widget = (name: string): string => {
      const node = invoice.properties.find((p) => p.name === name)!.node;
      return node.kind === "scalar" ? node.widget : node.kind;
    };
    expect(["id", "issued", "due", "at", "stamp", "local", "localWire", "period", "ratio", "payload", "initial"].map(widget)).toEqual(["guid", "datetime-offset", "date", "time", "datetime-utc", "datetime", "datetime-offset", "duration", "float", "bytes", "char"]);
    // a recursive type: finite example, and optional self-references are left out
    const tree = op("portable.tree");
    expect(cyclic(tree)).toBe(true);
    expect(writeJson(sanitize(exampleOf(tree, fixed))).length).toBeLessThan(2000);
    expect(grammarKind("tisilia-additional.grammar.half-string-named")).toBe("half");
    expect(grammarKind("tisilia.grammar.date-only-key@0.1")).toBe("date-only");
    // an enum's choices carry the member's integer, the domain value a server default names (shown as "Public (1)")
    const visibility = schema.parameter({ typeId: "sample-api.Tisilia.Samples.MinimalApi.Visibility.number", codecId: "", semanticNullable: false });
    expect(visibility.choices?.map((c) => [c.label, c.member, c.number])).toEqual([
      ["Public (1)", "Public", "1"],
      ["Private (2)", "Private", "2"],
    ]);
    // an enum held by name: its choices are the names the server writes, two members of one value one choice
    const named = new FormSchema({
      ...model.document,
      types: [
        ...model.document.types,
        {
          id: "app.alias.names",
          tsName: "Alias",
          clrIdentity: "App.Alias",
          shape: {
            kind: "enum",
            underlyingPrimitiveId: "tisilia.int32@0.1",
            flags: false,
            allowUndefinedInteger: false,
            nameDomain: true,
            members: [
              { name: "First", value: "1", serializedName: "first" },
              { name: "Second", value: "2", serializedName: "second" },
              { name: "Other", value: "2", serializedName: "second" },
            ],
          },
        },
      ],
    });
    expect(named.parameter({ typeId: "app.alias.names", codecId: "", semanticNullable: false }).choices?.map((c) => [c.label, c.member, writeJson(c.value)])).toEqual([
      ["first (1)", "First", '"first"'],
      ["second (2)", "Second", '"second"'],
    ]);
  });

  it("keeps number lexemes, turns non-numbers into strings for the codec to name, and maps codec errors to fields", async () => {
    expect(prettyJson(parseJson('{"a":9007199254740993,"b":1.10,"c":[]}'))).toBe('{\n  "a": 9007199254740993,\n  "b": 1.10,\n  "c": []\n}');
    expect(writeJson(sanitize({ kind: "object", entries: [{ name: "n", value: { kind: "number", text: "12a" } }] }))).toBe('{"n":"12a"}');
    const model = await load();
    const op = model.operations.find((o) => o.id === "portable.money")!;
    const built = buildArgs(model, op, { parameters: {}, body: "", bodyJson: parseJson('{"amount":"x","currency":"JPY"}') });
    expect([...errorsByPath(built.errors).keys()]).toEqual(["/amount"]);
    expect(nowText("datetime-offset", new Date(2026, 9, 2, 13, 45, 30))).toMatch(/^2026-10-02T13:45:30[+-]\d\d:\d\d$/);
  });

  it("reads nested portable types with their request program (a decimal the request wire also reads from a number)", async () => {
    const model = await load();
    const op = model.operations.find((o) => o.id === "portable.invoice")!;
    const schema = new FormSchema(model.document);
    const example = sanitize(exampleOf(schema.body((op.requestBody as Extract<typeof op.requestBody, { kind: "json" }>).use), fixed)) as Extract<JsonValue, { kind: "object" }>;
    const withTotal = (amount: JsonValue): JsonValue => ({ kind: "object", entries: example.entries.map((e) => (e.name === "total" ? { name: "total", value: { kind: "object", entries: [{ name: "amount", value: amount }, { name: "currency", value: { kind: "string", value: "JPY" } }] } } : e)) });
    expect(buildArgs(model, op, { parameters: {}, body: "", bodyJson: withTotal({ kind: "number", text: "12.5" }) }).errors).toEqual([]);
    expect(buildArgs(model, op, { parameters: {}, body: "", bodyJson: withTotal({ kind: "string", value: "12.5" }) }).errors).toEqual([]);
  });

  it("takes dictionary input through the contract interpreter (the contract declares it for map codecs)", async () => {
    const model = await load();
    const codec = model.registry.registry.get("sample-api.System.Collections.Generic.Dictionary_System.String_System.Int64_.response.codec");
    const map = codec.parseRequestInput!(parseJson('{"a":"9007199254740993","b":2}'), createCodecContext()) as TisiliaMap<string, bigint>;
    expect([...map.entries()]).toEqual([["a", 9007199254740993n], ["b", 2n]]);
  });
});

describe("unions that do not name their case", () => {
  const use = (typeId: string, codecId = typeId + ".codec"): ContractTypeUse => ({ typeId, codecId, semanticNullable: false });
  const orNull = (of: ContractTypeUse): ContractTypeUse => ({ ...of, codecId: of.codecId + ".nullable", semanticNullable: true });
  const read = (wireId: string): ContractWireRef => ({ wireId, direction: "server-read" });
  const cases = (...of: ContractTypeUse[]): ContractModel["shape"] => ({ kind: "union", variants: of.map((use) => ({ tag: use.typeId, use })) });
  const branches = (...of: [token: string, wireId: string][]): ContractWire["shape"] => ({ kind: "token-union", branches: of.map(([token, wireId]) => ({ token, wire: read(wireId) })) });
  const members = (of: Record<string, [ContractTypeUse, wireId: string]>): [ContractModel["shape"], ContractWire["shape"]] => [
    { kind: "object", properties: Object.entries(of).map(([name, [use]]) => ({ name, use, presence: "required" })), extension: { kind: "none" } },
    { kind: "object", properties: Object.entries(of).map(([name, [, wireId]]) => ({ name, wire: read(wireId), presence: "required" })), additional: { kind: "ignore" }, duplicatePolicyId: "tisilia.duplicates.last-wins@0.1", nameMatchingId: "tisilia.names.ordinal@0.1" },
  ] as [ContractModel["shape"], ContractWire["shape"]];
  const dog = members({ name: [use("std.string"), "std.string.read"], tag: [use("std.int64"), "std.int64.read"] });
  // as export writes the unions of C#: a variant for each case, and a branch for each kind of JSON, or the wire of the only case
  const declared: Record<string, [ContractModel["shape"], ContractWire["shape"]]> = {
    Reading: [cases(use("std.int32"), use("std.string")), branches(["number", "std.int32.read"], ["string", "std.string.read"])],
    Key: [cases(use("std.int64"), use("std.guid")), branches(["number", "std.int64.read"], ["string", "std.guid.read"])],
    Count: [cases(use("std.int64", "std.int64.codec.r"), use("Dog")), branches(["string", "std.int64.read.string"], ["number", "std.int64.read"], ["object", "Dog.read"])],
    // under AllowNamedFloatingPointLiterals a string holds the numbers that JSON has no digits for
    Ratio: [cases(use("std.float64", "std.float64.codec.n"), use("Dog")), branches(["string", "std.float64.read.named"], ["number", "std.float64.read"], ["object", "Dog.read"])],
    Only: [cases(use("Dog")), dog[1]],
    Branch: [cases(use("Node"), use("std.string")), branches(["object", "Node.read"], ["string", "std.string.read"])],
    ShapeOrIds: [cases(use("demo.portable.Shape"), use("Ids")), branches(["object", "Shape.read"], ["array", "Ids.read"])],
    // a converter of the application writes the number of this one in a string
    Paired: [cases(use("std.int32"), use("std.guid")), { kind: "string", grammarId: "tisilia.grammar.string@0.1" } as ContractWire["shape"]],
    Dog: dog,
    Node: members({ name: [use("std.string"), "std.string.read"], next: [use("Branch"), "Branch.read"] }),
    Ids: [{ kind: "array", element: use("std.int64") }, { kind: "array", element: read("std.int64.read") }] as [ContractModel["shape"], ContractWire["shape"]],
    Sample: members({
      reading: [use("Reading"), "Reading.read"], key: [use("Key"), "Key.read"], count: [use("Count"), "Count.read"], only: [use("Only"), "Only.read"], branch: [use("Branch"), "Branch.read"],
      shapeOrIds: [use("ShapeOrIds"), "ShapeOrIds.read"], maybe: [orNull(use("Reading")), "Reading.read.or-null"], shape: [orNull(use("demo.portable.Shape")), "Shape.read.or-null"], ratio: [use("Ratio"), "Ratio.read"],
    }),
  };

  const withUnions = (document: ContractDocument): ContractDocument => {
    const shapeWire = document.codecs.find((c) => c.id === "demo.portable.Shape.codec")!.capabilities.request!.wire;
    const wires: Record<string, ContractWire["shape"]> = {
      ...Object.fromEntries(Object.entries(declared).map(([name, [, wire]]) => [name + ".read", wire])),
      "Shape.read": document.wires.find((w) => w.id === shapeWire.wireId && w.direction === shapeWire.direction)!.shape,
      "std.float64.read.named": { kind: "string", grammarId: "tisilia.grammar.float64-named@0.1" } as ContractWire["shape"],
      "std.float64.read.n": branches(["number", "std.float64.read"], ["string", "std.float64.read.named"]),
      "Reading.read.or-null": branches(["null", "std.null.read"], ["number", "std.int32.read"], ["string", "std.string.read"]),
      "Shape.read.or-null": branches(["null", "std.null.read"], ["object", "Shape.read"]),
    };
    const codec = (id: string, typeId: string, wireId: string) => ({ id, typeId, origin: "builtin", bindingId: "", validateDomain: { kind: "builtin", id: "" }, capabilities: { request: { wire: read(wireId), implementation: { kind: "builtin", id: "" }, nullBehavior: "reject", equivalenceId: "", domainRuleId: "" }, requestInput: { implementation: { kind: "builtin", id: "" }, inputKind: "json-value", editorId: "" } }, dependencies: [], profileIds: [] });
    const operation = document.operations.find((o) => o.id === "portable.money")!;
    return {
      ...document,
      types: [...document.types, ...Object.entries(declared).map(([name, [shape]]) => ({ id: name, tsName: name, clrIdentity: name, shape }))],
      wires: [...document.wires, ...Object.entries(wires).map(([id, shape]) => ({ id, direction: "server-read" as const, shape }))],
      codecs: [...document.codecs, codec("std.float64.codec.n", "std.float64", "std.float64.read.n"), ...Object.keys(declared).map((name) => codec(name + ".codec", name, name + ".read")), codec("Reading.codec.nullable", "Reading", "Reading.read.or-null"), codec("demo.portable.Shape.codec.nullable", "demo.portable.Shape", "Shape.read.or-null")],
      operations: [{ ...operation, id: "samples.put", requestBody: { ...operation.requestBody, use: use("Sample") } }],
    } as unknown as ContractDocument;
  };

  const formOf = async (): Promise<{ model: ExplorerModel; form: InputNode; member: (name: string) => InputNode }> => {
    const model = await load(withUnions);
    const form = new FormSchema(model.document).body(use("Sample"));
    return { model, form, member: (name) => (form as Extract<InputNode, { kind: "object" }>).properties.find((p) => p.name === name)!.node };
  };

  it("have a field for each case, whatever the kind of its JSON", async () => {
    const { model, member } = await formOf();
    const shown = (node: InputNode): unknown => node.kind === "choice" ? node.branches.map((b) => [b.label, b.tokens, shown(b.node)]) : node.kind === "scalar" ? node.widget : node.kind === "nullable" ? ["null", shown(node.inner)] : `${node.kind} ${"typeLabel" in node ? node.typeLabel : ""}`;
    expect(shown(member("reading"))).toEqual([["int32", ["number"], "integer"], ["string", ["string"], "text"]]);
    expect(shown(member("maybe"))).toEqual(["null", shown(member("reading"))]);
    expect(shown(member("key"))).toEqual([["int64", ["number"], "integer"], ["guid", ["string"], "guid"]]);
    // a number that the server reads from a string as well is one field, which writes a number
    expect(shown(member("count"))).toEqual([["int64", ["string", "number"], "integer"], ["Dog", ["object"], "object Dog"]]);
    expect(((member("count") as Extract<InputNode, { kind: "choice" }>).branches[0]!.node as ScalarNode).token).toBe("number");
    expect(shown(member("ratio"))).toEqual([["float64", ["string", "number"], "float"], ["Dog", ["object"], "object Dog"]]);
    expect(shown(member("only"))).toBe("object Dog");
    expect(shown(member("branch"))).toEqual([["Node", ["object"], "object Node"], ["string", ["string"], "text"]]);
    // a polymorphic type names its cases itself
    expect(shown(member("shapeOrIds"))).toEqual([["Shape", ["object"], "tagged Shape"], ["int64[]", ["array"], "array int64[]"]]);
    expect(shown(member("shape"))).toEqual(["null", "tagged Shape"]);
    // the JSON of a paired codec is its own, and need not be that of a case
    expect(shown(new FormSchema(model.document).body(use("Paired")))).toBe("text");
  });

  it("start from an example that ends and that the client sends", async () => {
    const { model, form, member } = await formOf();
    const op = model.operations[0]!;
    const sent = (value: JsonValue) => buildArgs(model, op, { parameters: {}, body: "", bodyJson: value });
    const example = sanitize(exampleOf(form, fixed));
    expect(sent(example).errors, writeJson(example)).toEqual([]);
    expect(writeJson(sanitize(exampleOf(member("branch"), fixed)))).toBe('{"name":"string","next":{"name":"string","next":"string"}}');
    // every case of every member, chosen in place of the first
    const object = example as Extract<JsonValue, { kind: "object" }>;
    for (const { name, value } of object.entries) {
      const node = member(name);
      const choice = node.kind === "nullable" ? node.inner : node;
      for (const branch of choice.kind === "choice" ? choice.branches : []) {
        const chosen = sanitize(exampleOf(branch.node, fixed));
        expect(sent({ ...object, entries: object.entries.map((e) => (e.name === name ? { name, value: chosen } : e)) }).errors, `${name}: ${writeJson(chosen)} for ${writeJson(value)}`).toEqual([]);
      }
    }
  });

  it("keep a text that is no number in the field of the number, and do not send it as the case of a string", async () => {
    const { member } = await formOf();
    const reading = member("reading") as Extract<InputNode, { kind: "choice" }>;
    expect([{ kind: "number", text: "1" }, { kind: "string", value: "1" }, undefined].map((v) => branchIndex(reading, v as never))).toEqual([0, 1, 0]);
    for (const text of ["", "-", "12a", "true", '"1"']) {
      const typed = branchValue(reading, 0, { kind: "number", text });
      expect(branchIndex(reading, typed)).toBe(0);
      expect(scalarText(typed)).toBe(text);
      expect(formJsonErrors(typed, "/body/reading")).toMatchObject([{ path: "/body/reading", code: "invalid-json" }]);
    }
    expect(branchValue(reading, 0, { kind: "number", text: "-1.5" })).toEqual({ kind: "number", text: "-1.5" }); // the codec says what is wrong with it
    expect(branchValue(reading, 1, { kind: "string", value: "12a" })).toEqual({ kind: "string", value: "12a" });
    // unfinished JSON is of the branch that is typed as JSON
    expect(branchIndex({ kind: "choice", branches: [{ label: "string", tokens: ["string"], node: { kind: "null" } }, { label: "object", tokens: ["object"], node: { kind: "json" } }] }, { kind: "invalid-json", text: "{", error: "" })).toBe(1);
    const text = { label: "string", tokens: ["string"], node: reading.branches[1]!.node };
    expect(branchIndex({ kind: "choice", branches: [text, reading.branches[0]!] }, { kind: "invalid-json", text: "-", error: "" })).toBe(1);
    // without a case of a string the codec of the number names what it cannot read
    const count = member("count") as Extract<InputNode, { kind: "choice" }>;
    expect(branchValue(count, 0, { kind: "number", text: "12a" })).toEqual({ kind: "number", text: "12a" });
  });

  it("send a number that JSON has no digits for, typed in its field or as JSON", async () => {
    const { model, form, member } = await formOf();
    const example = sanitize(exampleOf(form, fixed)) as Extract<JsonValue, { kind: "object" }>;
    const ratio = member("ratio") as Extract<InputNode, { kind: "choice" }>;
    const sent = (value: JsonValue) => buildArgs(model, model.operations[0]!, { parameters: {}, body: "", bodyJson: { ...example, entries: example.entries.map((e) => (e.name === "ratio" ? { name: e.name, value } : e)) } });
    for (const text of ["NaN", "Infinity", "-Infinity"]) {
      const typed = sanitize(branchValue(ratio, 0, scalarValue(ratio.branches[0]!.node as ScalarNode, text))!);
      for (const value of [typed, parseJson(`"${text}"`)]) {
        const { args, errors } = sent(value);
        expect(errors).toEqual([]);
        expect((args["body"] as { ratio: unknown }).ratio).toBe(Number(text));
      }
    }
    expect(sent({ kind: "string", value: "nan" }).errors).toMatchObject([{ path: "/body/ratio" }]);
  });

  it("write and show a value by the case it is of", async () => {
    const { document } = (await formOf()).model;
    const id = guid("550e8400-e29b-41d4-a716-446655440000");
    // the last two have the members of a JSON value and of a circle, and an int64 that a snippet writes through its helper
    const sample = {
      reading: "a", key: int64(5n), count: { name: "Rex", tag: int64(1n) }, only: { name: "string", tag: int64(2n) }, branch: { name: "a", next: "b" }, shapeOrIds: [int64(3n)], maybe: null, shape: null, ratio: Number.NaN,
    };
    const code = (body: unknown): string => clientSnippet({ document, apiId: "shop", operationId: "samples.put", baseUrl: "http://example.test", credentials: [], reveal: true, args: { body } }).replace(/\s+/g, " ");
    expect(code(sample)).toContain('body: { reading: "a", key: int64(5n), count: { name: "Rex", tag: int64(1n), }, only: { name: "string", tag: int64(2n), }, branch: { name: "a", next: "b", }, shapeOrIds: [ int64(3n), ], maybe: null, shape: null, ratio: Number.NaN, }');
    expect(code({ ...sample, key: id, count: int64(7n) })).toContain('key: guid("550e8400-e29b-41d4-a716-446655440000"), count: int64(7n),');
    const shown = (value: unknown, of: ContractTypeUse): unknown => { const node = describeValue(value, "", { document, use: of }); return node.children?.map((c) => [c.label, c.kind, c.text]) ?? [node.kind, node.text]; };
    expect(shown({ kind: "string", value: "x", name: "Rex", tag: int64(1n) }, use("Only"))).toHaveLength(4);
    expect(shown([int64(3n)], use("ShapeOrIds"))).toEqual([["0", "int64", "3"]]);
  });
});

describe("flags fields", () => {
  const field = (token: "string" | "number", members: readonly (readonly [string, string])[]): ScalarNode => ({
    kind: "scalar", token, widget: "flags", grammarId: "", hint: "", typeLabel: "Access",
    choices: members.map(([name, number]) => ({ label: `${name} (${number})`, value: token === "string" ? { kind: "string", value: name } : { kind: "number", text: number }, member: name, number })),
  });
  const access = [["None", "0"], ["Read", "1"], ["Write", "2"], ["ReadWrite", "3"]] as const;
  const after = (node: ScalarNode, text: string, ...clicks: readonly (readonly [string, boolean])[]): string => clicks.reduce((value, [member, on]) => withFlag(node, value, member, on), text);

  it("takes the bits of a member out of a number, also while a member made of others is on", () => {
    const node = field("number", access);
    expect(after(node, "0", ["1", true], ["2", true])).toBe("3");
    expect([...flagsOf(node, "3")]).toEqual(["1", "2", "3"]);
    expect(after(node, "3", ["1", false])).toBe("2");
    expect(after(node, "3", ["3", false])).toBe("0");
    expect([...flagsOf(node, "2")]).toEqual(["2"]);
    // a bit that no member names stays
    expect(after(node, "9", ["1", false])).toBe("8");
    // the member 0 is on where no bit is, and switching it on clears the others
    expect([...flagsOf(node, "0")]).toEqual(["0"]);
    expect(after(node, "3", ["0", true])).toBe("0");
    expect(after(node, "0", ["0", false])).toBe("0");
    // nothing chosen yet, and a text that is no integer
    expect([...flagsOf(node, "")]).toEqual([]);
    expect([...flagsOf(node, "x")]).toEqual([]);
    expect(after(node, "", ["2", true])).toBe("2");
  });

  it("keeps the bits of a negative and of a 64-bit value", () => {
    const node = field("number", [["All", "-1"], ["Top", "-9223372036854775808"], ["One", "1"]]);
    expect([...flagsOf(node, "-1")]).toEqual(["-1", "-9223372036854775808", "1"]);
    expect(after(node, "-1", ["1", false])).toBe("-2");
    expect(after(node, "1", ["-9223372036854775808", true])).toBe("-9223372036854775807");
    expect(after(field("number", [["Top", "9223372036854775808"], ["One", "1"]]), "1", ["9223372036854775808", true])).toBe("9223372036854775809");
  });

  it("lists the names where the server reads names", () => {
    const node = field("string", access);
    expect(after(node, "", ["Read", true], ["ReadWrite", true])).toBe("Read, ReadWrite");
    expect(after(node, "Read, ReadWrite", ["ReadWrite", false])).toBe("Read");
    expect([...flagsOf(node, " Read ,Write")]).toEqual(["Read", "Write"]);
  });

  it("edits a text of several lines, and one longer than a field shows, in a text area", () => {
    expect(["", "a".repeat(80), "a".repeat(81), "a\nb"].map(isLongText)).toEqual([false, false, true, true]);
  });
});

describe("upload notes", () => {
  const value: ContractFormField = { name: "Title", kind: "value", repeated: false, presence: "required" };
  const file: ContractFormField = { name: "Attachment", kind: "file", repeated: false, presence: "required" };
  const form = (mediaType: string, fields: readonly ContractFormField[]): ContractOperation["requestBody"] => ({ kind: "form", mediaType, presence: "required", fields });

  it("say that a multipart form sends each file with its filename, which only a raw upload leaves out", () => {
    const note = formUploadNote(form("multipart/form-data", [value, file]));
    expect(note).toContain("with its filename");
    expect(note).not.toContain("The filename is not sent");
    prefs.locale = "ja";
    try {
      const ja = formUploadNote(form("multipart/form-data", [value, file]));
      expect(ja).toContain("ファイル名");
      expect(ja).not.toContain("ファイル名は送信しません");
    } finally {
      prefs.locale = "en";
    }
  });

  it("find a file in an object's fields and in a repeated item's", () => {
    const sent = formUploadNote(form("multipart/form-data", [value, file]));
    expect(sent).toBeDefined();
    expect(formUploadNote(form("multipart/form-data", [{ name: "Details", kind: "object", repeated: false, presence: "required", fields: [value, file] }]))).toBe(sent);
    expect(formUploadNote(form("multipart/form-data", [{ name: "Items", kind: "object", repeated: true, indexed: true, presence: "required", fields: [file] }]))).toBe(sent);
  });

  it("are left out under a form that sends no file, and under a raw upload, which has its own", () => {
    expect(formUploadNote(form("multipart/form-data", [value]))).toBeUndefined();
    expect(formUploadNote(form("application/x-www-form-urlencoded", [value]))).toBeUndefined();
    expect(formUploadNote({ kind: "binary", mediaType: "application/octet-stream", presence: "required" })).toBeUndefined();
  });
});

describe("catalog", () => {
  it("summarizes documentation and auth, and searches every word", async () => {
    const model = await load();
    const summaries = summarize(model);
    expect(summaries.find((s) => s.id === "users.get")?.authRequired).toBe(false);
    expect(filterOperations(summaries, "users put", undefined).map((s) => s.id)).toEqual(["users.put"]);
    expect(filterOperations(summaries, "post portable", undefined).map((s) => s.id)).toEqual(["portable.money", "portable.shape", "portable.invoice", "portable.tree"]);
    expect(documentationOf(model.document, "nope")).toBeUndefined();
  });
});

describe("credentials", () => {
  it("builds Authorization and API key headers, refusing what a browser cannot send", () => {
    expect(credentialHeaders([{ kind: "bearer", token: "Bearer abc.def" }])).toEqual([["authorization", "Bearer abc.def"]]);
    // RFC 7617: UTF-8 user-id ":" password, base64
    expect(credentialHeaders([{ kind: "basic", username: "ü", password: "p" }])).toEqual([["authorization", "Basic w7w6cA=="]]);
    expect(credentialHeaders([{ kind: "api-key", header: "X-API-Key", value: " k1 " }, { kind: "bearer", token: "t" }])).toEqual([["x-api-key", "k1"], ["authorization", "Bearer t"]]);
    expect(credentialProblem({ kind: "header", name: "Cookie", value: "a=b" })).toMatch(/managed by the browser/);
    expect(credentialProblem({ kind: "header", name: "Proxy-Authorization", value: "x" })).toMatch(/do not let pages set/);
    expect(credentialProblem({ kind: "api-key", header: "X Key", value: "x" })).toMatch(/not a valid header name/);
    expect(credentialProblem({ kind: "bearer", token: "tök" })).toMatch(/visible ASCII/);
    expect(credentialProblem({ kind: "basic", username: "a:b", password: "x" })).toMatch(/':'/);
    expect(credentialHeaders([{ kind: "header", name: "Cookie", value: "a=b" }])).toEqual([]);
  });

  it("reads host hints and finds a token to authorize with in a response", () => {
    expect(parseAuthHints('[{"scheme":"Bearer","kind":"bearer","handler":"JwtBearerHandler"},{"scheme":"x","kind":"weird"}]')).toEqual([{ scheme: "Bearer", kind: "bearer", handler: "JwtBearerHandler" }]);
    expect(parseAuthHints("not json")).toEqual([]);
    // Synthetic JWT-shaped text: an empty payload and an invalid one-character signature, never an issued credential.
    expect(tokenField({ tokenType: "Bearer", accessToken: "eyJhbGciOiJIUzI1NiJ9.e30.x", expiresIn: 3600 })).toEqual({ field: "accessToken", token: "eyJhbGciOiJIUzI1NiJ9.e30.x" });
    expect(tokenField({ token: "short" })).toBeUndefined();
    expect(tokenField(["x"])).toBeUndefined();
  });
});

describe("values and the types of the contract", () => {
  // the parts of a contract that say what the values of one operation are
  const use = (typeId: string, semanticNullable = false): ContractTypeUse => ({ typeId, codecId: typeId + ".codec", semanticNullable });
  const model = (tsName: string, shape: ContractModel["shape"]): ContractModel => ({ id: tsName, tsName, clrIdentity: tsName, shape });
  const scalar = (name: string): ContractModel => model(name, { kind: "primitive", primitiveId: `tisilia.${name}@0.1` });
  const object = (properties: Readonly<Record<string, ContractTypeUse>>, captured?: ContractTypeUse): ContractModel["shape"] => ({
    kind: "object", properties: Object.entries(properties).map(([name, use]) => ({ name, use, presence: "required" })),
    extension: captured === undefined ? { kind: "none" } : { kind: "capture", value: captured, collision: "reject" },
  });
  const document = {
    types: [
      ...["int64", "uint64", "guid", "string", "decimal", "duration", "json-value", "bytes"].map(scalar),
      model("Counts", { kind: "map", key: use("guid"), value: use("int64"), comparerId: "tisilia.comparer.ordinal@0.1" }),
      model("History", { kind: "array", element: use("uint64", true) }),
      model("Site", { kind: "brand", brandId: "Site", base: use("string") }),
      model("OrderId", { kind: "brand", brandId: "OrderId", base: use("guid") }),
      model("Setting", object({ kind: use("string"), value: use("string") })),
      model("Lap", object({ kind: use("string"), ticks: use("int64") })),
      model("Dot", object({ kind: use("string"), id: use("guid") })),
      model("Figure", { kind: "union", variants: [{ tag: "duration", use: use("Lap") }, { tag: "dot", use: use("Dot") }] }),
      model("Figures", { kind: "array", element: use("Figure") }),
      model("Order", object({ id: use("OrderId"), total: use("int64", true), counts: use("Counts"), history: use("History"), site: use("Site"), setting: use("Setting"), figures: use("Figures"), took: use("duration"), note: use("json-value") }, use("int64"))),
    ],
    wires: [{ id: "Figure.wire", direction: "server-read", shape: { kind: "tagged-union", discriminator: "kind", variants: [{ tag: { kind: "string", value: "duration" } }, { tag: { kind: "string", value: "dot" } }] } }],
    codecs: [{ id: "Figure.codec", typeId: "Figure", capabilities: { request: { wire: { wireId: "Figure.wire", direction: "server-read" } } } }],
    operations: [{ id: "orders.put", parameters: [{ name: "id", use: use("guid") }, { name: "after", use: use("int64") }], requestBody: { kind: "json", use: use("Order") } }],
  } as unknown as ContractDocument;
  const id = guid("550e8400-e29b-41d4-a716-446655440000");
  // the setting and the first figure have the members of a JSON value and of a duration of the runtime
  const order = {
    id, total: int64(5n), counts: TisiliaMap.of([[id, int64(7n)]]), history: [uint64(1n), null], site: "https://example.test",
    setting: { kind: "string", value: "abc" }, figures: [{ kind: "duration", ticks: int64(9n) }, { kind: "dot", id }], took: parseDuration("00:00:01", ""),
    note: parseJson('{"a":1.0}'), extensions: new Map([["more", int64(3n)]]),
  };

  it("writes every value of a call as the client declares it", () => {
    const code = clientSnippet({ document, apiId: "shop", operationId: "orders.put", baseUrl: "http://example.test", credentials: [], reveal: true, args: { id, after: [int64(1n), int64(2n)], body: order } });
    expect(code).toBe(`import { createShopClient, type OrderId, type Site } from "./api/index.js";
import { TisiliaMap, guid, int64, parseDuration, parseJson, uint64 } from "@kkdev92/tisilia-runtime";

const client = createShopClient({
  baseUrl: "http://example.test",
});

const result = await client.ordersPut({
  id: guid("550e8400-e29b-41d4-a716-446655440000"),
  after: [
    int64(1n),
    int64(2n),
  ],
  body: {
    id: guid("550e8400-e29b-41d4-a716-446655440000") as OrderId,
    total: int64(5n),
    counts: TisiliaMap.of([
      [guid("550e8400-e29b-41d4-a716-446655440000"), int64(7n)],
    ]),
    history: [
      uint64(1n),
      null,
    ],
    site: "https://example.test" as Site,
    setting: {
      kind: "string",
      value: "abc",
    },
    figures: [
      {
        kind: "duration",
        ticks: int64(9n),
      },
      {
        kind: "dot",
        id: guid("550e8400-e29b-41d4-a716-446655440000"),
      },
    ],
    took: parseDuration("00:00:01"),
    note: parseJson("{\\"a\\":1.0}"),
    extensions: new Map([
      ["more", int64(3n)],
    ]),
  },
});
if (result.kind === "response") {
  console.log(result.status, result.caseId, "data" in result ? result.data : undefined);
} else {
  console.error(result.kind);
}`);
    const without = (args: Record<string, unknown>): string => clientSnippet({ document, apiId: "shop", operationId: "orders.put", baseUrl: "http://example.test", credentials: [], reveal: true, args });
    expect(without({ id, after: [], body: { ...order, total: null, counts: TisiliaMap.of(), extensions: undefined } })).toContain("total: null,\n    counts: TisiliaMap.of(),");
  });

  it.each([
    ["that may be null", { ...use("Figure", true), codecId: "Figure.codec.nullable" }],
    ["that is a case of another union", use("FigureOrCount")],
  ])("knows a polymorphic value %s as the one it is", (_, held) => {
    const branches = [{ token: "null", wire: { wireId: "null" } }, { token: "object", wire: { wireId: "Figure.wire" } }];
    const figures = {
      ...document, types: [...document.types, model("FigureOrCount", { kind: "union", variants: [{ tag: "Figure", use: use("Figure") }, { tag: "int64", use: use("int64") }] })],
      wires: [...document.wires, { id: "Figure.or-null", shape: { kind: "token-union", branches } }],
      codecs: [...document.codecs, { id: "Figure.codec.nullable", typeId: "Figure", capabilities: { request: { wire: { wireId: "Figure.or-null" } } } }],
      operations: [{ id: "figures.put", parameters: [], requestBody: { kind: "json", use: held } }],
    } as unknown as ContractDocument;
    const body = { kind: "duration", ticks: int64(9n) };
    expect(clientSnippet({ document: figures, apiId: "shop", operationId: "figures.put", baseUrl: "http://example.test", credentials: [], reveal: true, args: { body } })).toContain('kind: "duration",\n    ticks: int64(9n),');
    expect(describeValue(body, "", { document: figures, use: held }).children?.map((c) => c.label)).toEqual(["kind", "ticks"]);
  });

  it("edits a value of a module type as one of the type under its brand", () => {
    expect(new FormSchema(document).parameter(use("OrderId"))).toMatchObject({ kind: "scalar", widget: "guid", typeLabel: "OrderId" });
  });

  it("shows a record of the application with its members, whatever its kind says", () => {
    const shown = (node: DisplayNode): unknown => node.children === undefined ? `${node.kind} ${node.text}` : node.children.map((c) => [c.label, shown(c)]);
    expect(shown(describeValue(order, "", { document, use: use("Order") }))).toEqual([
      ["id", `string ${id}`], ["total", "int64 5"], ["counts", [[id, "int64 7"]]], ["history", [["0", "int64 1"], ["1", "null null"]]], ["site", "string https://example.test"],
      ["setting", [["kind", "string string"], ["value", "string abc"]]],
      ["figures", [["0", [["kind", "string duration"], ["ticks", "int64 9"]]], ["1", [["kind", "string dot"], ["id", `string ${id}`]]]]],
      ["took", "duration 00:00:01"], ["note", 'json-value {"a":1.0}'], ["extensions", [["more", "int64 3"]]],
    ]);
    // the same records in a list, in a dictionary and as captured extension data
    const list = { document: { ...document, types: [...document.types, model("Settings", { kind: "map", key: use("string"), value: use("Setting"), comparerId: "" }), model("Bag", object({}, use("Setting")))] } };
    expect(shown(describeValue(TisiliaMap.of([["a", order.setting]]), "", { ...list, use: use("Settings") }))).toEqual([["a", [["kind", "string string"], ["value", "string abc"]]]]);
    expect(shown(describeValue({ extensions: new Map([["a", order.setting]]) }, "", { ...list, use: use("Bag") }))).toEqual([["extensions", [["a", [["kind", "string string"], ["value", "string abc"]]]]]]);
  });

  it("shows a record without a known type by what all its members are", () => {
    for (const record of [{ kind: "duration", minutes: 5 }, { kind: "number", value: 5 }, { kind: "array", text: "x" }, { kind: "null", reason: "gone" }, { kind: "time-only" }, { kind: "date-only", text: "2026" }, { kind: "string", value: "abc", label: "L" }, { ...decimalFromString("1"), label: "L" }]) {
      expect(describeValue(record).children?.map((c) => c.label)).toEqual(Object.keys(record));
    }
    expect(describeValue(parseDuration("00:00:01", ""))).toMatchObject({ kind: "duration", text: "00:00:01" });
    expect(describeValue(decimalFromString("1.50"))).toMatchObject({ kind: "decimal", text: "1.50" });
    expect(describeValue(parseJson("[1.0]"))).toMatchObject({ kind: "json-value", text: "[1.0]" });
  });
});

describe("snippets", () => {
  it("has curl send a header without a value, which curl takes for one to leave out when it ends in a colon", () => {
    const prepared = { method: "GET", url: new URL("http://api.test/items"), headers: [["x-tenant", ""], ["accept", ""], ["x-note", "a;"]] } as unknown as PreparedRequest;
    const options = { apiId: "x", operationId: "x", baseUrl: "http://api.test", credentials: [] } as const;
    const line = (reveal: boolean): string => curlSnippet(prepared, { ...options, reveal }).replaceAll(" \\\n ", "");
    expect(line(true)).toBe("curl -X GET 'http://api.test/items' -H 'x-tenant;' -H 'accept;' -H 'x-note: a;'");
    // a value that is hidden does not say that it is empty
    expect(line(false)).toBe("curl -X GET 'http://api.test/items' -H 'x-tenant: •••' -H 'accept;' -H 'x-note: •••'");
  });

  it("asks curl for the headers of a HEAD request", () => {
    const line = (method: string): string => curlSnippet({ method, url: new URL("http://api.test/items/1"), headers: [] } as unknown as PreparedRequest, { apiId: "x", operationId: "x", baseUrl: "http://api.test", credentials: [], reveal: true });
    expect(line("HEAD")).toBe("curl --head 'http://api.test/items/1'");
    expect(line("DELETE")).toBe("curl -X DELETE 'http://api.test/items/1'");
  });

  it("writes a computed key for a property named __proto__", () => {
    const code = tsLiteral({ ["__proto__"]: "kept" }, new Set());
    expect(code).toContain('["__proto__"]: "kept"');
  });

  it("keeps ordinary records whose kind resembles a runtime value", () => {
    const helpers = new Set<string>();
    for (const kind of ["null", "number", "date-only", "duration", "object", "array", "string", "boolean", "constructor", "__proto__"]) {
      const code = tsLiteral({ kind, value: "kept", label: "extra" }, helpers);
      expect(code).toContain('value: "kept"');
      expect(code).toContain('label: "extra"');
    }
    expect(helpers.size).toBe(0);
    expect(tsLiteral(parseJson('{"a":[true,null,"x",1.00]}'), helpers)).toContain("parseJson(");
  });

  it("does not call inherited names as date helpers", () => {
    for (const kind of Object.getOwnPropertyNames(Object.prototype)) {
      expect(tsLiteral({ kind, label: "item" }, new Set())).toContain('label: "item"');
    }
  });

  it("names methods and factories as the generator does", () => {
    expect(operationMethodName("users.get")).toBe("usersGet");
    expect(operationMethodName("coverage.nodes-seed")).toBe("coverageNodesSeed");
    expect(operationMethodName("Http.Todos_create")).toBe("httpTodosCreate");
    expect(operationMethodName("class")).toBe("opClass");
    expect(operationMethodName("1st")).toBe("op1st");
    expect(clientFactoryName("sample-api")).toBe("createSampleApiClient");
  });

  it("writes domain values as TypeScript with the runtime helpers they need", () => {
    const helpers = new Set<string>();
    const code = tsLiteral({ id: "x", revision: 9007199254740993n, balance: decimalFromString("42.10"), since: parseDateOnly("2026-10-02", ""), tags: new Map([["a b", 1]]), "a-b": null }, helpers);
    expect(code).toContain("revision: 9007199254740993n");
    expect(code).toContain('balance: decimalFromString("42.10")');
    expect(code).toContain('since: parseDateOnly("2026-10-02")');
    expect(code).toContain('["a b", 1]');
    expect(code).toContain('"a-b": null');
    expect([...helpers].sort()).toEqual(["decimalFromString", "parseDateOnly"]);
  });

  it("writes credentials as placeholders and hides values unless revealed", async () => {
    const model = await load();
    const prepared = prepareRequest(model.registry.operations.get("portable.money")!, { body: { amount: decimalFromString("1.5"), currency: "JPY", note: null } }, { baseUrl: "http://api.test/app" });
    const options = { apiId: "sample-api", operationId: "portable.money", baseUrl: "http://api.test/app", credentials: [{ kind: "bearer", token: "SECRET-TOKEN" }] as const, reveal: false };
    for (const text of [curlSnippet(prepared, options), fetchSnippet(prepared, options), clientSnippet({ ...options, args: { body: { amount: decimalFromString("1.5") } } })]) {
      expect(text).not.toContain("SECRET-TOKEN");
      expect(text).not.toContain("1.5");
    }
    expect(curlSnippet(prepared, options)).toContain('-H "authorization: Bearer $TOKEN"');
    // the exact text the request encoder wrote (PMoney writes its decimal as a string)
    expect(fetchSnippet(prepared, { ...options, reveal: true })).toContain('body: "{\\"amount\\":\\"1.5\\",\\"currency\\":\\"JPY\\",\\"note\\":null}"');
    expect(clientSnippet({ ...options, reveal: true, args: { body: { amount: decimalFromString("1.5") } } })).toContain('await client.portableMoney({\n  body: {\n    amount: decimalFromString("1.5"),');
    expect(clientSnippet({ ...options, reveal: true })).toContain('baseUrl: "http://api.test/app"');
  });
});

describe("highlighting", () => {
  it("colours JSON text without interpreting it, and leaves non-JSON plain", () => {
    const tokens = highlightJson('{"a": [1, true, null, "<b>x</b>"]}');
    expect(tokens.filter((t) => t.kind !== "space" && t.kind !== "punct").map((t) => `${t.kind}:${t.text}`)).toEqual(["key:\"a\"", "number:1", "literal:true", "literal:null", 'string:"<b>x</b>"']);
    expect(tokens.map((t) => t.text).join("")).toBe('{"a": [1, true, null, "<b>x</b>"]}');
    expect(highlightJson("not json").at(-1)).toEqual({ kind: "plain", text: "not json" });
  });
});
