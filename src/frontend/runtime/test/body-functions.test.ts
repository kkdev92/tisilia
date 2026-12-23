import { fileURLToPath } from "node:url";
import { build } from "esbuild";
import { describe, expect, it, vi } from "vitest";
import { scalarCodec } from "../src/codec/scalars.js";
import { xmlElementCodec, xmlTextCodec } from "../src/codec/xml.js";
import { execute, prepareRequest, type OperationDescriptor, type RequestBodyDescriptor, type ResponseBodyDescriptor } from "../src/http/client.js";
import { decodeFileResponse } from "../src/http/filename.js";
import { encodeFormRequest } from "../src/http/forms.js";
import { decodeEventsResponse } from "../src/http/sse.js";
import { decodeXmlResponse, encodeXmlRequest } from "../src/http/xmlBody.js";

const source = fileURLToPath(new URL("../src", import.meta.url));

/** The modules of the runtime that a bundler keeps in an application that uses these exports. */
async function modulesOf(...names: readonly string[]): Promise<readonly string[]> {
  const { metafile } = await build({
    stdin: { contents: `import { ${names.join(", ")} } from "./index.js"; console.log(${names.join(", ")});`, resolveDir: source, loader: "ts" },
    absWorkingDir: source, bundle: true, format: "esm", platform: "browser", write: false, metafile: true, logLevel: "silent",
  });
  return Object.values(metafile.outputs).flatMap(output => Object.entries(output.inputs)).filter(([, input]) => input.bytesInOutput > 0).map(([path]) => path);
}

describe("the code an application holds for its bodies", () => {
  // what only the bodies need that are neither JSON nor text
  const forOneKind = ["codec/xml.ts", "http/filename.ts", "http/forms.ts", "http/sse.ts", "http/xmlBody.ts", "sha256.ts", "xml/dom.ts", "xml/parser.ts", "xml/writer.ts"];
  const kept = async (...names: readonly string[]): Promise<readonly string[]> => (await modulesOf("execute", ...names)).filter(module => forOneKind.includes(module)).sort();

  it("is none for forms, XML, events or files where every body is JSON or text", async () => {
    expect(await modulesOf("execute")).toContain("http/client.ts");
    expect(await kept("scalarCodec", "objectCodec", "standardBinder")).toEqual([]);
  });

  it.each([
    ["encodeFormRequest", ["http/forms.ts", "sha256.ts"]],
    ["encodeXmlRequest", ["codec/xml.ts", "http/xmlBody.ts", "xml/dom.ts", "xml/writer.ts"]],
    ["decodeXmlResponse", ["codec/xml.ts", "http/xmlBody.ts", "xml/dom.ts", "xml/parser.ts"]],
    ["decodeEventsResponse", ["http/sse.ts"]],
    ["decodeFileResponse", ["http/filename.ts"]],
  ])("is that of the function a descriptor names: %s", async (name, modules) => {
    expect(await kept(name)).toEqual(modules);
  });
});

const codec = xmlTextCodec({ id: "text", typeId: "std.string", scalar: "string", grammar: "xml-string" });
const operation = (body: ResponseBodyDescriptor, requestBody?: RequestBodyDescriptor): OperationDescriptor => ({
  id: "one", method: requestBody === undefined ? "GET" : "POST", route: "/", parameters: [], requestExecution: "browser-allowed", requestHeaderAllowlist: [],
  ...(requestBody === undefined ? {} : { requestBody }),
  responses: [{ caseId: "one.ok", status: 200, body, hydration: "server-only", exposedHeaders: [] }],
});

describe("a body at the limits of a call", () => {
  // two elements deep: <a><b>1</b></a>
  const outer = xmlElementCodec({ id: "a", typeId: "a", attributes: [], elements: [{ property: "b", name: "b", codec, presence: "required", wirePresence: "required", nullable: false }], request: true, response: true });
  const json: RequestBodyDescriptor = { mediaType: "application/json", codec: scalarCodec("string"), presence: "required", nullable: false, get: a => a };
  const xml = (maxDepth: number): RequestBodyDescriptor => ({ kind: "xml", mediaType: "application/xml", codec: outer, root: { name: "a" }, presence: "required", maxDepth, get: a => a, encode: encodeXmlRequest });
  const send = async (body: RequestBodyDescriptor, args: unknown, limits: { readonly maxBodyBytes?: number; readonly maxDepth?: number }): Promise<unknown> => {
    const fetch = vi.fn(async () => new Response("ok", { headers: { "content-type": "text/plain" } }));
    const result = await execute(operation({ kind: "text", mediaType: "text/plain" }, body), args, { baseUrl: "http://api.test", limits, transport: { fetch } });
    expect(fetch).toHaveBeenCalledTimes(result.kind === "response" ? 1 : 0);
    return result;
  };

  it.each<[string, RequestBodyDescriptor, unknown]>([["JSON", json, "1234"], ["XML", xml(32), { b: "1234" }]])("is sent as %s up to maxBodyBytes, and not beyond", async (_, body, args) => {
    const { bodyBytes } = prepareRequest(operation({ kind: "none" }, body), args, { baseUrl: "http://api.test" });
    expect(await send(body, args, { maxBodyBytes: bodyBytes!.byteLength })).toMatchObject({ kind: "response" });
    expect(await send(body, args, { maxBodyBytes: bodyBytes!.byteLength - 1 })).toMatchObject({ kind: "limit-failure", limit: "maxBodyBytes" });
  });

  it("is sent as XML when neither the call nor the server refuses its depth", async () => {
    expect(await send(xml(2), { b: "1" }, { maxDepth: 2 })).toMatchObject({ kind: "response" });
    expect(await send(xml(1), { b: "1" }, { maxDepth: 2 })).toMatchObject({ kind: "limit-failure", limit: "maxDepth" });
    expect(await send(xml(2), { b: "1" }, { maxDepth: 1 })).toMatchObject({ kind: "limit-failure", limit: "maxDepth" });
  });

  it("is never null as XML", async () => {
    expect(await send(xml(2), null, {})).toMatchObject({ kind: "transport-failure", reason: "request-encoding", message: expect.stringContaining("never null") });
  });

  it.each<[string, { readonly maxDepth?: number; readonly maxTokens?: number }, object]>([
    ["<a><b>1</b></a>", { maxDepth: 2 }, { kind: "response", data: { b: "1" } }],
    ["<a><b>1</b></a>", { maxDepth: 1 }, { kind: "limit-failure", limit: "maxDepth" }],
    ["<a><b>1</b></a>", { maxTokens: 1 }, { kind: "limit-failure", limit: "maxTokens" }],
    ["<a><b>1</a>", {}, { kind: "codec-failure", caseId: "one.ok", code: "xml-malformed", path: "" }],
    ["", {}, { kind: "codec-failure", caseId: "one.ok", code: "empty-body", path: "" }],
  ])("is read from the XML %j with %j", async (text, limits, result) => {
    const fetch = async (): Promise<Response> => new Response(text, { headers: { "content-type": "application/xml" } });
    const body: ResponseBodyDescriptor = { kind: "xml", mediaType: "application/xml", codec: outer, root: { name: "a" }, nullable: false, decode: decodeXmlResponse };
    expect(await execute(operation(body), {}, { baseUrl: "http://api.test", limits, transport: { fetch } })).toMatchObject(result);
  });
});

describe("a descriptor without the function for its body, from a client of an earlier version", () => {
  const without = <T extends object>(body: T, name: string): T => Object.fromEntries(Object.entries(body).filter(([key]) => key !== name)) as T;
  const advice = expect.stringContaining("generate it again");

  const requests: readonly [string, RequestBodyDescriptor, unknown][] = [
    ["form", { kind: "form", mediaType: "application/x-www-form-urlencoded", presence: "required", get: a => a, fields: [{ name: "a", kind: "value", scalar: "string", presence: "required", repeated: false }], encode: encodeFormRequest }, { a: "1" }],
    ["XML document", { kind: "xml", mediaType: "application/xml", codec, root: { name: "a" }, presence: "required", maxDepth: 32, get: a => a, encode: encodeXmlRequest }, "1"],
  ];
  it.each(requests)("sends no %s and says what to do", async (_, body, args) => {
    const fetch = vi.fn(async () => new Response("ok", { headers: { "content-type": "text/plain" } }));
    const options = { baseUrl: "http://api.test", transport: { fetch } };
    const text: ResponseBodyDescriptor = { kind: "text", mediaType: "text/plain" };
    expect(await execute(operation(text, body), args, options)).toMatchObject({ kind: "response", data: "ok" });
    expect(await execute(operation(text, without(body, "encode")), args, options)).toMatchObject({ kind: "transport-failure", reason: "request-encoding", message: advice });
    expect(fetch).toHaveBeenCalledTimes(1);
    expect(() => prepareRequest(operation(text, without(body, "encode")), args, options)).toThrow(expect.objectContaining({ code: "unsupported", path: "/body" }));
  });

  const responses: readonly [string, ResponseBodyDescriptor, string][] = [
    ["an XML document", { kind: "xml", mediaType: "application/xml", codec, root: { name: "a" }, nullable: false, decode: decodeXmlResponse }, "<a>1</a>"],
    ["events", { kind: "sse", mediaType: "text/event-stream", dataFormat: "text", codec: scalarCodec("string"), nullable: false, decode: decodeEventsResponse }, "data: 1\n\n"],
    ["a file", { kind: "binary", mediaType: "application/pdf", decode: decodeFileResponse }, "1"],
  ];
  it.each(responses)("reports %s as a codec failure and says what to do", async (_, body, text) => {
    const fetch = async (): Promise<Response> => new Response(text, { headers: { "content-type": body.kind === "none" ? "" : body.mediaType } });
    const options = { baseUrl: "http://api.test", transport: { fetch } };
    expect(await execute(operation(body), {}, options)).toMatchObject({ kind: "response" });
    expect(await execute(operation(without(body, "decode")), {}, options)).toMatchObject({ kind: "codec-failure", caseId: "one.ok", code: "unsupported", path: "", message: advice });
  });
});
