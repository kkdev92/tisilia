import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { unionCasesOf } from "../src/contract/cases.js";
import { createContractRegistry, type ContractDocument, type ContractRequestBody, type ContractResponseBody } from "../src/contract/interpreter.js";
import { createCodecContext, type Codec, type CodecContext } from "../src/codec/abi.js";
import { parseJson } from "../src/json/parser.js";
import { writeJson } from "../src/json/writer.js";
import { formatDecimal, type Decimal } from "../src/primitives/decimal.js";
import { prepareRequest } from "../src/http/client.js";
import { decodeFileResponse } from "../src/http/filename.js";
import { encodeFormRequest } from "../src/http/forms.js";
import { decodeEventsResponse } from "../src/http/sse.js";
import { decodeXmlResponse, encodeXmlRequest } from "../src/http/xmlBody.js";
import { guid } from "../src/primitives/text.js";
import { int64 } from "../src/primitives/integers.js";
import * as money from "../../../../tests/fixtures/modules/demo.money/money.js";

const contractPath = fileURLToPath(new URL("../../../../tests/fixtures/minimal-api.contract.json", import.meta.url));
const document = JSON.parse(readFileSync(contractPath, "utf8")) as ContractDocument;
const modules = new Map<string, Readonly<Record<string, unknown>>>([["demo.money", money as unknown as Readonly<Record<string, unknown>>]]);

describe("contract interpreter (the same registry/codecs as the generated client)", () => {
  it("passes every non-secret setting to the paired codec, including object property names", () => {
    const context = Object.getOwnPropertyNames(Object.prototype).map(name => ({ name, value: "value-" + name, confidential: false }));
    const bindings = document.bindings.map(b => b.id === "demo.Money.converter" ? { ...b, context } : b);
    const moneyValidate = { validateDomain: (_value: unknown, ctx: CodecContext) => ctx.context };
    const overrides = new Map([["demo.money", { ...money, moneyValidate }]]);
    const { registry } = createContractRegistry({ ...document, bindings }, { modules: overrides });
    const actual = registry.get("demo.Money.codec").validateDomain(null, createCodecContext());
    expect(actual).toEqual(new Map(context.map(e => [e.name, e.value])));
  });

  it("omits absent optional parameters even when their name is inherited", () => {
    for (const name of Object.getOwnPropertyNames(Object.prototype)) {
      const operations = document.operations.map(o => o.id !== "users.tags" ? o : {
        ...o, parameters: o.parameters.map(p => p.name !== "limit" ? p : { ...p, name }),
      });
      const op = createContractRegistry({ ...document, operations }, { modules }).operations.get("users.tags")!;
      const args = { id: guid("550e8400-e29b-41d4-a716-446655440000") };
      expect(prepareRequest(op, args, { baseUrl: "http://api.test" }).queryEntries).toEqual([]);
      expect(prepareRequest(op, { ...args, [name]: 2 }, { baseUrl: "http://api.test" }).queryEntries).toEqual([{ name, value: "2" }]);
    }
  });

  const text = { typeId: "std.string", codecId: "std.string", semanticNullable: false };
  it.each<[string, ContractRequestBody, unknown, ContractResponseBody, unknown]>([
    ["a form and a file", { kind: "form", mediaType: "multipart/form-data", presence: "required", fields: [] }, encodeFormRequest, { kind: "binary", mediaType: "application/pdf" }, decodeFileResponse],
    ["XML documents", { kind: "xml", mediaType: "application/xml", root: { name: "a" }, use: text, presence: "required", maxDepth: 32 }, encodeXmlRequest, { kind: "xml", mediaType: "application/xml", root: { name: "a" }, use: text }, decodeXmlResponse],
    ["events", { kind: "none" }, undefined, { kind: "sse", mediaType: "text/event-stream", dataFormat: "text", use: text }, decodeEventsResponse],
  ])("names the functions for %s, as a generated client does", (_, requestBody, encode, body, decode) => {
    const operations = document.operations.map(o => o.id !== "users.put" ? o : { ...o, requestBody, responses: [{ ...o.responses[0]!, body }] });
    const operation = createContractRegistry({ ...document, operations }, { modules }).operations.get("users.put")!;
    expect(operation.requestBody).toEqual(encode === undefined ? undefined : expect.objectContaining({ kind: requestBody.kind, encode }));
    expect(operation.responses[0]!.body).toMatchObject({ kind: body.kind, decode });
  });

  it("decodes the example contract's response wire with precise int64, decimal scale and 100 ns ticks", () => {
    const { registry, operations } = createContractRegistry(document, { modules });
    const codec = registry.get<{ id: string; revision: bigint; nickname: string | null; balance: { amount: Decimal; currency: string }; createdAt: { ticks: bigint; offsetMinutes: number } }>("sample-api.Tisilia.Samples.MinimalApi.UserResponse.response.codec");
    const wire = parseJson('{"id":"550e8400-e29b-41d4-a716-446655440000","revision":9007199254740993,"nickname":null,"balance":{"amount":"123.4500","currency":"JPY"},"bonus":525,"createdAt":"2026-09-30T15:04:05.1234567+09:00"}');
    const value = codec.decodeResponse!(wire, createCodecContext({ profileId: "sample-api.profile.minimal" }));
    expect(value.revision).toBe(9007199254740993n);
    // the same CLR type under a member-level converter: its own codec (demo.MoneyCents) decodes hundredths
    expect(formatDecimal((value as unknown as { bonus: { amount: Decimal; currency: string } }).bonus.amount)).toBe("5.25");
    expect(value.nickname).toBeNull();
    expect(formatDecimal(value.balance.amount)).toBe("123.4500");
    expect(value.balance.currency).toBe("JPY");
    expect(value.createdAt.ticks).toBe(639263774451234567n); // day 739888 × 864e9 + 15:04:05.1234567
    expect(value.createdAt.offsetMinutes).toBe(540);
    expect([...operations.keys()]).toEqual(["users.get", "users.put", "portable.money", "portable.shape", "portable.invoice", "portable.tree", "users.labels", "users.tags", "mvc.money"]);
    expect(operations.get("users.get")?.responses.map((r) => r.caseId + ":" + r.hydration)).toEqual(["users.get.ok:browser-safe", "users.get.not-found:server-only"]);
  });

  it("encodes a request through the paired module and the same binders as the generated client", () => {
    const { registry, operations } = createContractRegistry(document, { modules });
    const put = operations.get("users.put")!;
    const args = { id: guid("550e8400-e29b-41d4-a716-446655440000"), body: { revision: int64(9007199254740993n), nickname: "neo", balance: { amount: money.moneyRequestInput.parseRequestInput("42.1", createCodecContext()).amount, currency: "JPY" } } };
    const prepared = prepareRequest(put, args, { baseUrl: "http://api.test" });
    expect(prepared.encodedPath).toBe("/users/550e8400-e29b-41d4-a716-446655440000");
    expect(prepared.bodyText).toBe('{"revision":9007199254740993,"nickname":"neo","balance":"42.1000"}');
    const request = registry.get("sample-api.Tisilia.Samples.MinimalApi.UserPutRequest.request.codec");
    expect(writeJson(request.encodeRequest!({ revision: int64(1n) }, createCodecContext()))).toBe('{"revision":1}');
  });

  it("rejects wires the generated codecs reject and resolves nullable, enum and map codecs", () => {
    const { registry } = createContractRegistry(document, { modules });
    const ctx = createCodecContext();
    expect(() => registry.get("std.int64.codec.r").decodeResponse!(parseJson("9223372036854775808"), ctx)).toThrow();
    expect(registry.get("std.string.codec.nullable").decodeResponse!(parseJson("null"), ctx)).toBeNull();
    expect(registry.get("sample-api.Tisilia.Samples.MinimalApi.Visibility.number.codec").decodeResponse!(parseJson("2"), ctx)).toBe(2);
    const map = registry.get<Map<string, bigint>>("sample-api.System.Collections.Generic.Dictionary_System.String_System.Int64_.response.codec").decodeResponse!(parseJson('{"seen":9007199254740993}'), ctx);
    expect(map.get("seen")).toBe(9007199254740993n);
    expect(registry.ids().length).toBe(document.codecs.length);
  });

  it("refuses module codecs whose module is not installed instead of guessing", () => {
    const { registry } = createContractRegistry(document);
    expect(() => registry.get("demo.Money.codec")).toThrow(/not installed/);
  });
});

describe("the cases of a union without a discriminator", () => {
  const use = (typeId: string) => ({ typeId, codecId: typeId + ".codec", semanticNullable: false });
  const scalar = (name: string) => ({ id: "std." + name, tsName: name, shape: { kind: "primitive", primitiveId: `tisilia.${name}@0.1` } });
  const names = ["string", "char", "guid", "datetime", "datetime-utc", "datetime-unspecified", "datetime-local-wire", "boolean", "decimal", "bytes", "date-only", "time-only", "datetime-offset", "duration", "json-value", "int32", "int64", "float64"];
  const shapes = new Map<string, unknown>([
    ...names.map((name) => [name, scalar(name).shape] as const),
    ["integers", { kind: "enum" }], ["names", { kind: "enum", nameDomain: true }], ["list", { kind: "array" }], ["map", { kind: "map" }], ["dog", { kind: "object" }], ["cat", { kind: "object" }],
    ["brand", { kind: "brand", base: use("guid") }], ["pet", { kind: "union", variants: [{ use: use("dog") }, { use: use("cat") }] }], ["mixed", { kind: "union", variants: [{ use: use("dog") }, { use: use("string") }] }],
  ]);
  const casesOf = (cases: readonly string[], value: unknown): string[] =>
    unionCasesOf((id) => shapes.get(id) as ReturnType<Parameters<typeof unionCasesOf>[0]>, cases.map((id) => ({ use: use(id) })), value).map((c) => c.use.typeId);

  it.each<[string, readonly string[], unknown, readonly string[]]>([
    ["a number", ["string", "int32"], 1, ["int32"]],
    ["a bigint", ["string", "int64"], 1n, ["int64"]],
    ["an enum of integers", ["string", "integers"], 1, ["integers"]],
    ["an enum of names", ["names", "boolean"], "High", ["names"]],
    ["a brand", ["brand", "boolean"], "a", ["brand"]],
    ["bytes", ["bytes", "list"], new Uint8Array(1), ["bytes"]],
    ["an array", ["bytes", "list"], [1], ["list"]],
    ["a map", ["dog", "map"], new Map(), ["map"]],
    ["a value of the runtime", ["duration", "dog"], { kind: "duration", ticks: 1n }, ["duration"]],
    ["any kind of DateTime", ["datetime", "dog"], { kind: "datetime-local-wire" }, ["datetime"]],
    ["an object with a kind", ["int32", "dog"], { kind: "duration" }, ["dog"]],
    ["a polymorphic type", ["pet", "int32"], { $type: "cat" }, ["pet"]],
    ["the cases of a polymorphic type", ["dog", "cat"], { $type: "cat" }, ["dog", "cat"]],
    ["any JSON value, which names no case", ["json-value", "dog"], 1, []],
    ["a union of several forms, which names no case", ["mixed", "int32"], { x: 1 }, []],
    ["null", ["dog", "int32"], null, []],
  ])("finds that of %s", (_, cases, value, found) => {
    expect(casesOf(cases, value)).toEqual(found);
  });

  it("tells every scalar from an object", () => {
    const values: Record<string, unknown> = {
      string: "a", char: "a", guid: "a", boolean: true, bytes: new Uint8Array(1), int32: 1, int64: 1n, float64: 0.5, datetime: { kind: "datetime-utc" }, "datetime-local-wire": { kind: "datetime-local-wire" },
      ...Object.fromEntries(["datetime-utc", "datetime-unspecified", "datetime-offset", "date-only", "time-only", "decimal", "duration"].map((kind) => [kind, { kind }])),
    };
    for (const [name, value] of Object.entries(values)) {
      expect(casesOf([name, "dog"], value), name).toEqual([name]);
    }
  });

  /** The codec of a union with one case, of a scalar with this wire. */
  const unionOf = (scalar: string, shape: unknown): Codec<unknown> => {
    const codec = (id: string, bindingId: string) => ({ id: id + ".codec", typeId: id, origin: "builtin", bindingId, dependencies: [], profileIds: [], capabilities: { response: { wire: { wireId: "case.write", direction: "server-write" } } } });
    const contract = {
      ...document, types: [...document.types, { id: "case", tsName: "Case", shape: { kind: "primitive", primitiveId: `tisilia.${scalar}@0.1` } }, { id: "u", tsName: "U", shape: { kind: "union", variants: [{ tag: "case", use: use("case") }] } }],
      wires: [...document.wires, { id: "case.write", direction: "server-write", shape }], codecs: [...document.codecs, codec("case", `tisilia.${scalar}.builtin@0.1`), codec("u", "tisilia.union.builtin@0.1")],
    } as unknown as ContractDocument;
    return createContractRegistry(contract, { modules }).registry.get("u.codec");
  };

  it("reads a case that is always written as one value", () => {
    const codec = unionOf("string", { kind: "literal", value: { kind: "string", value: "none" } });
    expect(codec.decodeResponse!(parseJson('"none"'), createCodecContext())).toBe("none");
    expect(() => codec.decodeResponse!(parseJson("1"), createCodecContext())).toThrow("no case of the union is a JSON number");
  });

  it("refuses a union whose case is any JSON value, which nothing tells apart", () => {
    expect(() => unionOf("json-value", { kind: "lossless-json", maxDepth: 64 }).decodeResponse!(parseJson("1"), createCodecContext())).toThrow("union codec 'u.codec' does not tell its case 'case' apart: it has no discriminator, and the case is any JSON value");
  });
});
