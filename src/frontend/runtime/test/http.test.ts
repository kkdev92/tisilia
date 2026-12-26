import { createServer, type Server } from "node:http";
import type { AddressInfo } from "node:net";
import { afterAll, beforeAll, describe, expect, it } from "vitest";
import type { Codec } from "../src/codec/abi.js";
import { scalarCodec, webNumbers } from "../src/codec/scalars.js";
import { mapCodec, objectCodec, tokenUnionCodec } from "../src/codec/structural.js";
import { xmlTextCodec } from "../src/codec/xml.js";
import { standardBinder } from "../src/http/binders.js";
import { execute, prepareRequest, type OperationDescriptor, type ResponseCaseDescriptor } from "../src/http/client.js";
import { buildUrl, encodePathSegment, encodeQueryComponent, headerListItem, validateHeaderValue } from "../src/http/url.js";
import { decodeXmlResponse } from "../src/http/xmlBody.js";
import { parseMediaType } from "../src/http/mediaType.js";
import { computeRequestIdentity, createRequestIdentityRecord, requestIdentityBytes } from "../src/identity.js";
import { parseHydrationEnvelope } from "../src/envelope.js";
import { createHydrationEnvelope } from "../src/hydration.js";
import { resolveLimits, type Limits } from "../src/json/limits.js";
import { parseJson } from "../src/json/parser.js";
import { CodecError } from "../src/codec/errors.js";
import { AdapterFailure } from "../src/http/adapterFailure.js";
import { failureEnvelopeOf } from "../src/hydration.js";

let server: Server;
let baseUrl: string;
const id = "550e8400-e29b-41d4-a716-446655440000";

const user = objectCodec<{ id: string; revision: bigint; nickname?: string | null }>({
  id: "demo.UserResponse.codec",
  typeId: "demo.UserResponse",
  properties: [
    { name: "id", codec: scalarCodec("guid"), presence: "required", nullable: false },
    { name: "revision", codec: scalarCodec("int64", { numbers: webNumbers }), presence: "required", nullable: false },
    { name: "nickname", codec: scalarCodec("string"), presence: "optional", nullable: true },
  ],
  nameMatching: "ordinal-ignore-case",
  duplicates: "last-wins",
  readAdditional: "ignore",
  writeAdditional: "ignore",
  request: true,
  response: true,
});

const problem = objectCodec<{ title?: string | null; status?: number | null }>({
  id: "demo.Problem.codec",
  typeId: "demo.Problem",
  properties: [
    { name: "title", codec: scalarCodec("string"), presence: "optional", nullable: true },
    { name: "status", codec: scalarCodec("int32", { numbers: webNumbers }), presence: "optional", nullable: true },
  ],
  nameMatching: "ordinal-ignore-case",
  duplicates: "last-wins",
  readAdditional: "ignore",
  writeAdditional: "ignore",
  request: false,
  response: true,
});

const getUser: OperationDescriptor = {
  id: "users.get",
  method: "GET",
  route: "/users/{id:guid}",
  profileId: "web",
  parameters: [
    { name: "id", location: "path", binder: standardBinder("guid", "path"), presence: "required", nullable: false, get: (a) => (a as { id: string }).id },
    { name: "verbose", location: "query", binder: standardBinder("boolean", "query"), presence: "optional", nullable: false, get: (a) => (a as { verbose?: boolean }).verbose },
    { name: "tags", location: "query", binder: standardBinder("string", "query", { cardinality: "repeated" }), presence: "optional", nullable: false, get: (a) => (a as { tags?: string[] }).tags },
    { name: "mode", location: "query", binder: standardBinder("string", "query"), presence: "optional", nullable: false, get: (a) => (a as { mode?: string }).mode },
  ],
  responses: [
    { caseId: "users.get.ok", status: 200, body: { kind: "json", mediaType: "application/json", codec: user, nullable: false }, hydration: "browser-safe", exposedHeaders: ["etag"] },
    { caseId: "users.get.not-found", status: 404, body: { kind: "json", mediaType: "application/problem+json", codec: problem, nullable: false }, hydration: "server-only", exposedHeaders: [] },
    { caseId: "users.get.gone", status: 410, body: { kind: "text", mediaType: "text/plain" }, hydration: "server-only", exposedHeaders: [] },
    { caseId: "users.get.no-content", status: 204, body: { kind: "none" }, hydration: "browser-safe", exposedHeaders: [] },
  ],
  requestExecution: "browser-allowed",
  requestHeaderAllowlist: ["accept-language"],
};

const putUser: OperationDescriptor = {
  ...getUser,
  id: "users.put",
  method: "PUT",
  requestBody: { mediaType: "application/json", codec: user, presence: "required", nullable: false, get: (a) => (a as { body: unknown }).body },
};

beforeAll(async () => {
  server = createServer((req, res) => {
    const url = new URL(req.url!, "http://localhost");
    const mode = url.searchParams.get("mode") ?? "ok";
    const chunks: Buffer[] = [];
    req.on("data", (c: Buffer) => chunks.push(c));
    req.on("end", () => {
      const body = Buffer.concat(chunks).toString("utf8");
      switch (mode) {
        case "ok":
          res.writeHead(200, { "content-type": "application/json; charset=utf-8", etag: '"v1"', "x-secret": "hide" });
          res.end('{"id":"550E8400-E29B-41D4-A716-446655440000","revision":9007199254740993,"nickname":null,"extra":true}');
          return;
        case "echo":
          res.writeHead(200, { "content-type": "application/json" });
          res.end(JSON.stringify({ id: "550e8400-e29b-41d4-a716-446655440000", revision: 1, nickname: body + "|" + (req.headers["content-type"] ?? "") + "|" + (req.headers["accept-language"] ?? "") + "|" + req.url }));
          return;
        case "notfound":
          res.writeHead(404, { "content-type": "application/problem+json" });
          res.end('{"title":"nope","status":404,"traceId":"x"}');
          return;
        case "accept":
          res.writeHead(410, { "content-type": "text/plain; charset=utf-8" });
          res.end(req.headers.accept ?? "");
          return;
        case "gone":
          res.writeHead(410, { "content-type": "text/plain; charset=utf-8" });
          res.end("it is gone é");
          return;
        case "nocontent":
          res.writeHead(204);
          res.end();
          return;
        case "badjson":
          res.writeHead(200, { "content-type": "application/json" });
          res.end('{"id":"550e8400-e29b-41d4-a716-446655440000","revision":');
          return;
        case "badshape":
          res.writeHead(200, { "content-type": "application/json" });
          res.end('{"id":"550e8400-e29b-41d4-a716-446655440000","revision":"abc"}');
          return;
        case "html":
          res.writeHead(200, { "content-type": "text/html" });
          res.end("<html>");
          return;
        case "teapot":
          res.writeHead(418, { "content-type": "application/json" });
          res.end("{}");
          return;
        case "redirect":
          res.writeHead(302, { location: "/users/550e8400-e29b-41d4-a716-446655440000" });
          res.end();
          return;
        case "big":
          res.writeHead(200, { "content-type": "application/json" });
          res.end('{"id":"550e8400-e29b-41d4-a716-446655440000","revision":1,"nickname":"' + "x".repeat(5000) + '"}');
          return;
        case "empty":
          res.writeHead(200, { "content-type": "application/json" });
          res.end("");
          return;
        case "null":
          res.writeHead(200, { "content-type": "application/json" });
          res.end("null");
          return;
        case "latin":
          res.writeHead(200, { "content-type": "application/json; charset=iso-8859-1" });
          res.end("{}");
          return;
        case "slow":
          setTimeout(() => {
            res.writeHead(200, { "content-type": "application/json" });
            res.end("{}");
          }, 500);
          return;
        default:
          res.writeHead(500);
          res.end();
      }
    });
  });
  await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
  baseUrl = `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
});

afterAll(async () => {
  await new Promise<void>((resolve) => server.close(() => resolve()));
});

describe("url building", () => {
  it("rejects even empty query and fragment delimiters in a base URL", () => {
    const build = (suffix: string) => buildUrl("https://api.example.com/root" + suffix, "/a", new Map(), []);
    for (const suffix of ["?", "#", "?#", "?x", "#x"]) {
      expect(() => build(suffix)).toThrow(/query or fragment/);
    }
    expect(build("%3F%23").encodedPath).toBe("/root%3F%23/a");
  });

  it("distinguishes literal percent escapes from already encoded parameter values", () => {
    const literal = "/100%/%41/%2F/é /trailing ";
    const value = "café %41";
    const url = buildUrl("https://api.example.com/base", "/{id}" + literal,
      new Map([["id", encodePathSegment(value)]]), [{ name: "k", value: "%25" }]);
    expect(decodeURIComponent(url.encodedPath)).toBe("/base/" + value + literal);
    expect(url.url.search).toBe("?k=%25");
  });

  it("rejects route values that would disappear or become different path segments", () => {
    const build = (route: string) => buildUrl("https://api.example.com/app", route, new Map(), []);
    for (const route of ["/a/../b", "/a/./b", "/a\\b", "/a\tb", "/a\ud800"]) {
      expect(() => build(route)).toThrow(CodecError);
    }
    expect(build("/a/%2e%2e/b").encodedPath).toBe("/app/a/%252e%252e/b");
  });

  it("percent-encodes path segments and query components", () => {
    expect(encodePathSegment("a b+c/é".replace("/", ""))).toBe("a%20b%2Bc%C3%A9");
    expect(() => encodePathSegment("a/b")).toThrow(CodecError);
    expect(() => encodePathSegment("")).toThrow(CodecError);
    expect(encodeQueryComponent("a b+c&d=é")).toBe("a%20b%2Bc%26d%3D%C3%A9");
    const built = buildUrl("https://api.example.com/base/", "/users/{id:guid}", new Map([["id", "x"]]), [{ name: "q", value: "1" }, { name: "q", value: "2" }]);
    expect(built.url.toString()).toBe("https://api.example.com/base/users/x?q=1&q=2");
    expect(built.encodedPath).toBe("/base/users/x");
    expect(() => buildUrl("https://user:pw@api.example.com", "/x", new Map(), [])).toThrow(CodecError);
    expect(() => buildUrl("ftp://api.example.com", "/x", new Map(), [])).toThrow(CodecError);
    expect(() => buildUrl("https://api.example.com", "/x?y=1", new Map(), [])).toThrow(CodecError);
    expect(() => validateHeaderValue("a\r\nb")).toThrow(CodecError);
  });

  it("writes an item of a header list as ASP.NET Core splits the list, or refuses it", () => {
    // ParameterTextTests sends every text of up to three of these characters to Kestrel
    for (const [item, text] of [["a", "a"], ["a b", "a b"], ["a,b", '"a,b"'], [" a", '" a"'], ['a"b', 'a"b'], ['"a"', '""a""'], ['a","b', 'a","b']] as const) {
      expect(headerListItem(item, true), item).toBe(text);
    }
    // an item with one quote opens a quoted part that would take the next comma in, so it can only be the last
    expect(() => headerListItem('a"b', false)).toThrow("commas and quotes do not balance");
    for (const item of ["", '",', '"a', "a\n"]) {
      expect(() => headerListItem(item, false), item).toThrow(CodecError);
    }
  });

  it("reads route templates as ASP.NET Core does: escaped braces, constraints holding '?' or '/'", () => {
    const build = (route: string, values: [string, string][] = []) => buildUrl("https://api.example.com", route, new Map(values), []);
    // the inline regex constraint of the ASP.NET Core routing documentation: `{{3}}` belongs to the regex, not a parameter '3'
    expect(build("/ssn/{message:regex(^\\d{{3}}-\\d{{2}}-\\d{{4}}$)}", [["message", "123-45-6789"]]).encodedPath).toBe("/ssn/123-45-6789");
    // escaped braces in literal text are literal braces, sent percent-encoded (the server matches the decoded path)
    const literal = build("/braces/{{literal}}/{id:int}", [["id", "42"]]);
    expect(literal.encodedPath).toBe("/braces/%7Bliteral%7D/42");
    expect(literal.url.pathname).toBe("/braces/%7Bliteral%7D/42");
    expect(build("/v/{v:regex(^\\d+(\\.\\d+)?$)}", [["v", "1.2"]]).encodedPath).toBe("/v/1.2");
    expect(build("/u/{u:regex(^https?://x#y$)}", [["u", "a"]]).encodedPath).toBe("/u/a");
    expect(build("/c/{c:regex(([}}])\\w+)}", [["c", "b"]]).encodedPath).toBe("/c/b");
    expect(build("/p/{id:int:min(1)}/{name:alpha}", [["id", "1"], ["name", "ab"]]).encodedPath).toBe("/p/1/ab");
    expect(() => build("/v/{v:regex(^\\d{3}$)}", [["v", "123"]])).toThrow(/unescaped/);
    expect(() => build("/v/{v", [["v", "1"]])).toThrow(/unterminated/);
    expect(() => build("/v/}x")).toThrow(/unbalanced/);
    expect(() => build("/v/a?b")).toThrow(/without query or fragment/);
    expect(() => build("/v/a#b")).toThrow(/without query or fragment/);
    expect(() => build("/ssn/{message:regex(^\\d{{3}}$)}")).toThrow(/'message' has no value/);
  });

  it("parses media types case-insensitively", () => {
    expect(parseMediaType("Application/JSON; Charset=UTF-8")?.essence).toBe("application/json");
    expect(parseMediaType("Application/JSON; Charset=UTF-8")?.charset).toBe("utf-8");
    expect(parseMediaType("application/vnd.x+json")?.essence).toBe("application/vnd.x+json");
    expect(parseMediaType("garbage")).toBeUndefined();
  });

  it("parses media type parameters as RFC 9110 defines them", () => {
    // a quoted-string may hold ";" and quoted-pairs; empty parameters and OWS around ";" are allowed
    const quoted = parseMediaType('application/json; profile="a;b"; charset=utf-8');
    expect(quoted?.essence).toBe("application/json");
    expect(quoted?.charset).toBe("utf-8");
    expect(quoted?.parameters.get("profile")).toBe("a;b");
    expect(parseMediaType('text/plain; title="say \\"hi\\" \\\\ bye"')?.parameters.get("title")).toBe('say "hi" \\ bye');
    expect(parseMediaType("text/plain;")?.essence).toBe("text/plain");
    expect(parseMediaType("text/plain ;; charset=UTF-8 ; ")?.charset).toBe("utf-8");
    expect(parseMediaType('text/plain; charset="utf-8"')?.charset).toBe("utf-8");
    expect(parseMediaType("text/plain; charset=utf-8; charset=latin1")?.charset).toBe("utf-8");
    // no whitespace around "=", no whitespace inside type/subtype, terminated quotes, token names and values
    expect(parseMediaType("text/plain; charset = utf-8")).toBeUndefined();
    expect(parseMediaType("text/plain; charset= utf-8")).toBeUndefined();
    expect(parseMediaType("text / plain")).toBeUndefined();
    expect(parseMediaType('text/plain; title="open')).toBeUndefined();
    expect(parseMediaType("text/plain; =utf-8")).toBeUndefined();
    expect(parseMediaType("text/plain; charset=")).toBeUndefined();
    expect(parseMediaType("text/plain; charset=utf 8")).toBeUndefined();
    expect(parseMediaType("text/plain charset=utf-8")).toBeUndefined();
  });

  it("trims a long run of OWS in time linear in its length", () => {
    // The server chooses this header, and browsers pass on values far longer than these. A trailing-anchored regex retried
    // the run from each of its blanks.
    const blanks = " \t".repeat(20_000);
    const started = performance.now();
    expect(parseMediaType("application/json" + blanks + "x")).toBeUndefined();
    expect(parseMediaType("application/json" + blanks + "; charset=utf-8")?.charset).toBe("utf-8");
    expect(parseMediaType(blanks + "application/json" + blanks)?.essence).toBe("application/json");
    expect(performance.now() - started).toBeLessThan(100);
  });

  it("trims SP and HTAB and no other blank, on generated values", () => {
    // OWS around a value leaves it as it is; any other blank at either end is outside the grammar, so the value is refused.
    let seed = 0x7151;
    const random = (): number => {
      seed = (seed + 0x6d2b79f5) | 0;
      let t = Math.imul(seed ^ (seed >>> 15), 1 | seed);
      t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
      return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
    };
    const pick = (items: readonly string[]): string => items[Math.floor(random() * items.length)]!;
    const blanks = [" ", "\t", " ", "\t", " ", "\n", "\r", "\v", "\f", "　", "﻿"];
    const pad = (): string => Array.from({ length: Math.floor(random() * 4) }, () => pick(blanks)).join("");
    const cores = ["a/x", "a/x;a=x", 'a/x; a="x;\\"y"', "a/x ;", "a/x;;a=x", "a/x; a=x", "a/", "/x", "a/x;a"];
    for (let n = 0; n < 20_000; n++) {
      const [left, core, right] = [pad(), pick(cores), pad()];
      const owsOnly = /^[ \t]*$/.test(left + right);
      expect(parseMediaType(left + core + right), JSON.stringify(left + core + right)).toEqual(owsOnly ? parseMediaType(core) : undefined);
    }
  });
});

describe("execute", () => {
  it("rejects holes in a repeated query instead of sending a shorter list", async () => {
    let sent = 0;
    const transport = { fetch: async () => { sent++; return new Response(); } };
    for (let length = 1; length <= 5; length++) {
      for (let missing = 0; missing < length; missing++) {
        const tags = Array.from({ length }, (_, i) => String(i));
        delete tags[missing];
        const result = await execute(getUser, { id, tags }, { baseUrl, transport });
        expect(result).toMatchObject({ kind: "transport-failure", reason: "request-encoding", message: expect.stringContaining(`/tags/${missing}`) });
        Object.setPrototypeOf(tags, Array<string>(length).fill("inherited"));
        await expect(execute(getUser, { id, tags }, { baseUrl, transport })).resolves.toMatchObject({
          kind: "transport-failure", reason: "request-encoding", message: expect.stringContaining(`/tags/${missing}`),
        });
      }
    }
    expect(sent).toBe(0);
    await execute(getUser, { id, tags: ["a", "a", "b"] }, { baseUrl, transport });
    expect(sent).toBe(1);
  });

  it("treats a text without characters, or of white space alone, as the binder's policy says", () => {
    const parameter = (name: string, emptyPolicy: "reject" | "allow" | "reject-blank", cardinality: "single" | "repeated", presence: "required" | "optional") => ({
      name, location: "query" as const, binder: standardBinder("string", "query", { cardinality, emptyPolicy }), presence, nullable: false,
      get: (args: unknown) => (args as Record<string, unknown>)[name],
    });
    const operation: OperationDescriptor = {
      ...getUser, route: "/texts", parameters: [parameter("kept", "allow", "single", "optional"), parameter("read", "reject", "single", "optional"),
        parameter("blank", "reject-blank", "single", "optional"), parameter("items", "reject-blank", "repeated", "optional"), parameter("some", "allow", "repeated", "optional")],
    };
    const url = (args: object, of = operation) => prepareRequest(of, args, { baseUrl }).url.href.slice(baseUrl.length);
    expect(url({ kept: "", read: " ", blank: " a ", items: ["a", "b"], some: ["", ""] })).toBe("/texts?kept&read=%20&blank=%20a%20&items=a&items=b&some&some");
    expect(() => url({ read: "" })).toThrow(expect.objectContaining({ code: "grammar", path: "/read" }));
    for (const text of ["", " ", "\t", "\u3000\u0085"]) {
      expect(() => url({ blank: text })).toThrow(expect.objectContaining({ code: "grammar", path: "/blank" }));
      expect(() => url({ items: ["a", text] })).toThrow(expect.objectContaining({ code: "grammar", path: "/items/1" }));
    }
    // no item at all is no value: the server refuses the request where the parameter is required
    expect(url({ items: [], some: [] })).toBe("/texts");
    const required: OperationDescriptor = { ...operation, parameters: [parameter("items", "allow", "repeated", "required")] };
    expect(() => url({ items: [] }, required)).toThrow(expect.objectContaining({ code: "missing-required", path: "/items" }));
    expect(url({ items: [""] }, required)).toBe("/texts?items");
  });

  it("decodes a declared JSON case, exposes only declared headers and normalizes the guid", async () => {
    const result = await execute(getUser, { id, verbose: true }, { baseUrl });
    expect(result.kind).toBe("response");
    if (result.kind === "response" && "data" in result) {
      expect(result.caseId).toBe("users.get.ok");
      expect(result.data).toEqual({ id: "550e8400-e29b-41d4-a716-446655440000", revision: 9007199254740993n, nickname: null });
      expect(result.headers).toEqual([["etag", '"v1"']]);
    }
  });

  it("sends the encoded body, content-type, allowlisted headers and repeated query in order", async () => {
    const result = await execute(putUser, { id, mode: "echo", body: { id, revision: 9007199254740993n }, tags: ["b a", "c"] }, { baseUrl, headers: [["accept-language", "ja"]] });
    expect(result.kind).toBe("response");
    if (result.kind === "response" && "data" in result) {
      expect((result.data as { nickname: string }).nickname).toBe('{"id":"550e8400-e29b-41d4-a716-446655440000","revision":9007199254740993}|application/json|ja|/users/550e8400-e29b-41d4-a716-446655440000?tags=b%20a&tags=c&mode=echo');
    }
    await expect(execute(putUser, { id, mode: "echo", body: {} }, { baseUrl, headers: [["x-custom", "1"]] })).resolves.toMatchObject({ kind: "transport-failure", reason: "request-encoding" });
    await expect(execute(putUser, { id, mode: "echo", body: {} }, { baseUrl, headers: [["authorization", "Bearer x"]] })).resolves.toMatchObject({ kind: "transport-failure", reason: "request-encoding" });
  });

  it("checks credential headers like any other argument instead of throwing", async () => {
    // a name that is no token or a value with a line break never reaches fetch, and the value never reaches the message
    const badName = await execute(getUser, { id, verbose: true }, { baseUrl, credentialProvider: () => [["bad name", "x"]] });
    expect(badName).toMatchObject({ kind: "transport-failure", reason: "request-encoding" });
    const badValue = await execute(getUser, { id, verbose: true }, { baseUrl, credentialProvider: () => [["authorization", "Bearer secret\r\nx: y"]] });
    expect(badValue).toMatchObject({ kind: "transport-failure", reason: "request-encoding" });
    expect(JSON.stringify(badValue)).not.toContain("secret");
    // a forwarded cookie is sent: the Nuxt module passes it during SSR (browsers drop forbidden headers themselves)
    await expect(execute(getUser, { id, verbose: true }, { baseUrl, credentialProvider: () => [["Cookie", "a=b"]] })).resolves.toMatchObject({ kind: "response" });
  });

  it("returns the failure an adapter wraps with the operation, and keeps it out of a hydration envelope", async () => {
    const own = { code: "group-changed", token: "secret" };
    const result = await execute(getUser, { id, verbose: true }, { baseUrl, transport: { fetch: (async () => { throw new AdapterFailure(own); }) as unknown as typeof fetch } });
    expect(result).toMatchObject({ kind: "transport-failure", operationId: getUser.id, reason: "adapter" });
    expect(result.kind === "transport-failure" ? result.cause : undefined).toBe(own);
    if (result.kind === "transport-failure") {
      const envelope = failureEnvelopeOf({ operationId: getUser.id, semanticHash: "sha256:" + "0".repeat(64), requestIdentity: "rid:sha256:" + "0".repeat(64), scopeNonce: "n" }, result);
      expect(envelope).toMatchObject({ kind: "failure", code: "transport", safeMessageId: "transport.adapter" });
      expect(JSON.stringify(envelope)).not.toContain("secret");
    }
  });

  it("counts an adapter's own retries against the call's deadline and aborts the signal it was given", async () => {
    // the application's stack behind the adapter retries every 5 ms until it is told to stop
    let attempts = 0;
    let given: AbortSignal | undefined;
    const fetch = (async (_input: RequestInfo | URL, init?: RequestInit): Promise<Response> => {
      const signal = init?.signal;
      if (!signal) { throw new Error("no signal reached the adapter"); }
      given = signal;
      while (!signal.aborted) {
        attempts++;
        await new Promise(resolve => setTimeout(resolve, 5));
      }
      throw new AdapterFailure("stopped");
    }) as unknown as typeof globalThis.fetch;
    const result = await execute(getUser, { id, verbose: true }, { baseUrl, limits: { timeoutMs: 50 }, transport: { fetch } });
    expect(result).toMatchObject({ kind: "timeout", operationId: getUser.id, timeoutMs: 50 });
    expect(given?.aborted).toBe(true);
    expect(attempts).toBeGreaterThan(1);
  });

  it("classifies problem+json, text and bodyless cases by status and media type", async () => {
    await expect(execute(getUser, { id, mode: "notfound" }, { baseUrl })).resolves.toMatchObject({ kind: "response", caseId: "users.get.not-found", data: { title: "nope", status: 404 } });
    await expect(execute(getUser, { id, mode: "gone" }, { baseUrl })).resolves.toMatchObject({ kind: "response", caseId: "users.get.gone", data: "it is gone é" });
    const noContent = await execute(getUser, { id, mode: "nocontent" }, { baseUrl });
    expect(noContent).toMatchObject({ kind: "response", caseId: "users.get.no-content", status: 204 });
    expect("data" in noContent).toBe(false);
  });

  it("asks for the text types before the others, because MVC writes a string as JSON when JSON comes first", async () => {
    await expect(execute(getUser, { id, mode: "accept" }, { baseUrl })).resolves.toMatchObject({ kind: "response", caseId: "users.get.gone", data: "text/plain, application/json, application/problem+json" });
  });

  it("distinguishes codec-failure from unexpected-response", async () => {
    await expect(execute(getUser, { id, mode: "badjson" }, { baseUrl })).resolves.toMatchObject({ kind: "codec-failure", caseId: "users.get.ok", code: "unexpected-end" });
    await expect(execute(getUser, { id, mode: "badshape" }, { baseUrl })).resolves.toMatchObject({ kind: "codec-failure", caseId: "users.get.ok", code: "type-mismatch", path: "/revision" });
    await expect(execute(getUser, { id, mode: "html" }, { baseUrl })).resolves.toMatchObject({ kind: "unexpected-response", reason: "undeclared-media" });
    await expect(execute(getUser, { id, mode: "teapot" }, { baseUrl })).resolves.toMatchObject({ kind: "unexpected-response", reason: "undeclared-status" });
    await expect(execute(getUser, { id, mode: "empty" }, { baseUrl })).resolves.toMatchObject({ kind: "codec-failure", code: "empty-body" });
    await expect(execute(getUser, { id, mode: "null" }, { baseUrl })).resolves.toMatchObject({ kind: "codec-failure", code: "null-not-allowed" });
    await expect(execute(getUser, { id, mode: "latin" }, { baseUrl })).resolves.toMatchObject({ kind: "codec-failure", code: "charset" });
    const failure = await execute(getUser, { id, mode: "badshape" }, { baseUrl });
    expect("rawBody" in failure).toBe(false);
    const retained = await execute(getUser, { id, mode: "badshape" }, { baseUrl, retainRawBody: true });
    expect((retained as { rawBody?: Uint8Array }).rawBody?.byteLength).toBeGreaterThan(0);
  });

  it("reads a JSON null as the value of a body whose type has one", async () => {
    const answer = (codec: Codec<unknown>, nullable: boolean) => execute({ ...getUser, route: "/", parameters: [], responses: [{ ...getUser.responses[0]!, body: { kind: "json", mediaType: "application/json", codec, nullable } }] }, {},
      { baseUrl: "http://api.test", transport: { fetch: async () => new Response("null", { headers: { "content-type": "application/json" } }) } });
    const anyJson = scalarCodec("json-value");
    expect(await answer(anyJson, false)).toMatchObject({ kind: "response", data: { kind: "null" } });
    expect(await answer(anyJson, true)).toMatchObject({ kind: "response", data: null });
    // a converter of the application that writes a null for one of its values
    const unlimited: Codec<unknown> = { ...anyJson, id: "demo.Unlimited", decodeResponse: () => "unlimited" };
    expect(await answer(tokenUnionCodec("demo.Limit", "demo.Limit", [{ token: "null", codec: unlimited }], unlimited), false)).toMatchObject({ kind: "response", data: "unlimited" });
    expect(await answer(tokenUnionCodec("demo.Limit", "demo.Limit", [{ token: "object", codec: unlimited }], unlimited), false)).toMatchObject({ kind: "codec-failure", code: "null-not-allowed" });
    expect(await answer(user as Codec<unknown>, false)).toMatchObject({ kind: "codec-failure", code: "null-not-allowed", path: "" });
  });

  it("never follows redirects, enforces body limits and timeouts, and reports cancellation", async () => {
    await expect(execute(getUser, { id, mode: "redirect" }, { baseUrl })).resolves.toMatchObject({ kind: "transport-failure", reason: "redirect" });
    await expect(execute(getUser, { id, mode: "big" }, { baseUrl, limits: { maxBodyBytes: 1000 } })).resolves.toMatchObject({ kind: "limit-failure", limit: "maxBodyBytes" });
    await expect(execute(getUser, { id, mode: "slow" }, { baseUrl, limits: { timeoutMs: 50 } })).resolves.toMatchObject({ kind: "timeout" });
    const controller = new AbortController();
    const pending = execute(getUser, { id, mode: "slow" }, { baseUrl, signal: controller.signal });
    controller.abort();
    await expect(pending).resolves.toMatchObject({ kind: "cancelled" });
    // a signal aborted before the call: cancelled without a request
    await expect(execute(getUser, { id }, { baseUrl, signal: AbortSignal.abort() })).resolves.toMatchObject({ kind: "cancelled" });
    await expect(execute(getUser, { id }, { baseUrl: "http://127.0.0.1:9" })).resolves.toMatchObject({ kind: "transport-failure", reason: "network" });
  });

  it("refuses limits that would silently disable a check instead of applying them", async () => {
    // NaN compares false against every size: before limits were validated, maxBodyBytes: NaN switched the body limit off
    await expect(execute(getUser, { id, mode: "big" }, { baseUrl, limits: { maxBodyBytes: Number.NaN } })).rejects.toThrow(RangeError);
    await expect(execute(getUser, { id }, { baseUrl, limits: { maxDepth: 0 } })).rejects.toThrow(/maxDepth/);
    expect(() => resolveLimits({ timeoutMs: -1 })).toThrow(RangeError);
    expect(() => parseJson("[]", { limits: { maxTokens: 1.5 } })).toThrow(RangeError);
    // an undefined entry keeps its default
    expect(resolveLimits({ maxDepth: undefined as unknown as number, timeoutMs: 1000 })).toMatchObject({ maxDepth: 64, timeoutMs: 1000 });
  });

  it("ends a call whose response writes a number as text longer than maxNumberCharacters as a limit failure", async () => {
    // a dictionary key, a number in a string, the text of an XML element: numbers the parser's limit on number tokens does not see
    const answer = (body: ResponseCaseDescriptor["body"], text: string, limits: Partial<Limits> = {}): Promise<unknown> => {
      const operation: OperationDescriptor = { id: "numbers.get", method: "GET", route: "/numbers", profileId: "web", parameters: [], requestExecution: "browser-allowed", requestHeaderAllowlist: [], responses: [{ caseId: "numbers.ok", status: 200, hydration: "browser-safe", exposedHeaders: [], body }] };
      const fetch = async (): Promise<Response> => new Response(text, { status: 200, headers: { "content-type": body.kind === "xml" ? "application/xml" : "application/json" } });
      return execute(operation, {}, { baseUrl: "http://api.test/", limits, transport: { fetch } });
    };
    const json = (codec: Codec<unknown>): ResponseCaseDescriptor["body"] => ({ kind: "json", mediaType: "application/json", codec, nullable: false });
    const tooLong = { kind: "limit-failure", operationId: "numbers.get", limit: "maxNumberCharacters" };

    const prices = json(mapCodec({ id: "prices", typeId: "prices", key: scalarCodec("decimal"), value: scalarCodec("int32"), valueNullable: false, comparer: "structural" }));
    const longest = "1." + "0".repeat(4094);
    await expect(answer(prices, `{"${longest}":1}`)).resolves.toMatchObject({ kind: "response" });
    await expect(answer(prices, `{"${longest}0":1}`)).resolves.toMatchObject(tooLong);
    const ratio = json(scalarCodec("float64", { numbers: { readFromString: true, writeAsString: true, namedLiterals: false } }));
    await expect(answer(ratio, `"1.${"1".repeat(4094)}"`)).resolves.toMatchObject({ kind: "response", data: 10 / 9 });
    await expect(answer(ratio, `"1.${"1".repeat(4095)}"`)).resolves.toMatchObject(tooLong);

    // the limit the caller sets is the one applied, to a number token and to a number in text alike
    const counts = json(mapCodec({ id: "counts", typeId: "counts", key: scalarCodec("int32"), value: scalarCodec("int32"), valueNullable: false, comparer: "structural" }));
    await expect(answer(counts, '{"00000012":12345678}', { maxNumberCharacters: 8 })).resolves.toMatchObject({ kind: "response" });
    await expect(answer(counts, '{"00000012":123456789}', { maxNumberCharacters: 8 })).resolves.toMatchObject(tooLong);
    await expect(answer(counts, '{"000000012":12345678}', { maxNumberCharacters: 8 })).resolves.toMatchObject(tooLong);
    const quantity: ResponseCaseDescriptor["body"] = { kind: "xml", decode: decodeXmlResponse, mediaType: "application/xml", codec: xmlTextCodec({ id: "q", typeId: "std.int32", scalar: "int32", grammar: "xml-integer" }), root: { name: "Quantity" }, nullable: false };
    await expect(answer(quantity, "<Quantity>\n  00000012\n</Quantity>", { maxNumberCharacters: 8 })).resolves.toMatchObject({ kind: "response", data: 12 });
    await expect(answer(quantity, "<Quantity>000000012</Quantity>", { maxNumberCharacters: 8 })).resolves.toMatchObject(tooLong);
  });

  it("detects a contract mismatch only when opted in", async () => {
    const opts = { baseUrl, expectedSemanticHash: "sha256:" + "a".repeat(64), semanticHashHeader: "x-secret" };
    await expect(execute(getUser, { id }, opts)).resolves.toMatchObject({ kind: "contract-mismatch", actualSemanticHash: "hide" });
    await expect(execute(getUser, { id }, { baseUrl })).resolves.toMatchObject({ kind: "response" });
  });

  it("can require a visible contract hash on successes or on every response", async () => {
    const guard = { baseUrl, expectedSemanticHash: "current", semanticHashHeader: "X-Contract" };
    const required = { ...guard, semanticHashHeaderPolicy: "required" as const };
    const success = { ...guard, semanticHashHeaderPolicy: "required-on-success" as const };
    const absent = { kind: "unexpected-response", reason: "missing-contract-header" };
    await expect(execute(getUser, { id }, guard)).resolves.toMatchObject({ kind: "response" });
    await expect(execute(getUser, { id }, required)).resolves.toMatchObject(absent);
    await expect(execute(getUser, { id }, success)).resolves.toMatchObject(absent);
    const noContent = { ...getUser, responses: [{ status: 204, caseId: "empty", body: { kind: "none" as const }, hydration: "browser-safe" as const, exposedHeaders: [] }] };
    const empty = (status: number, headers: Record<string, string> = {}) => ({ fetch: async () => new Response(null, { status, headers }) });
    await expect(execute(noContent, { id }, { ...required, transport: empty(204) })).resolves.toMatchObject({ ...absent, metadata: { status: 204 } });
    await expect(execute(noContent, { id }, { ...success, transport: empty(204, { "x-contract": "current" }) })).resolves.toMatchObject({ kind: "response", status: 204 });
    await expect(execute(getUser, { id }, { ...required, transport: empty(401) })).resolves.toMatchObject(absent);
    await expect(execute(getUser, { id }, { ...success, transport: empty(401) })).resolves.toMatchObject({ kind: "unexpected-response", reason: "undeclared-status" });
    await expect(execute(getUser, { id }, { ...success, transport: empty(401, { "x-contract": "old" }) })).resolves.toMatchObject({ kind: "contract-mismatch" });
  });

  it.each([
    { semanticHashHeaderPolicy: "require", semanticHashHeader: "x-contract", expectedSemanticHash: "current" },
    { semanticHashHeaderPolicy: "required", semanticHashHeader: "invalid header", expectedSemanticHash: "current" },
    { semanticHashHeaderPolicy: "required", semanticHashHeader: "Set-Cookie", expectedSemanticHash: "current" },
    { semanticHashHeaderPolicy: "required", semanticHashHeader: "x-contract", expectedSemanticHash: " " },
  ])("rejects a misconfigured guard before sending: %o", async (settings) => {
    let sent = 0;
    const transport = { fetch: async () => { sent++; return new Response(null, { status: 204 }); } };
    // A JavaScript caller or an application setting can supply a value outside the TypeScript union.
    const options = { baseUrl, transport, ...settings } as Parameters<typeof execute>[2];
    await expect(execute(getUser, { id }, options)).resolves.toMatchObject({ kind: "transport-failure", reason: "request-encoding" });
    expect(sent).toBe(0);
  });

  it("rejects an incomplete required guard before sending", async () => {
    let sent = 0;
    const transport = { fetch: async () => { sent++; return new Response(null, { status: 204 }); } };
    for (const partial of [{ expectedSemanticHash: "current" }, { semanticHashHeader: "x-contract" }]) {
      const options = { baseUrl, transport, ...partial, semanticHashHeaderPolicy: "required" as const };
      await expect(execute(getUser, { id }, options)).resolves.toMatchObject({ kind: "transport-failure", reason: "request-encoding" });
    }
    expect(sent).toBe(0);
  });

  it("prepareRequest produces the same bytes the client sends and rejects GET bodies", () => {
    const prepared = prepareRequest(putUser, { id, mode: "echo", body: { id: "550e8400-e29b-41d4-a716-446655440000", revision: 1n } }, { baseUrl });
    expect(prepared.bodyText).toBe('{"id":"550e8400-e29b-41d4-a716-446655440000","revision":1}');
    expect(prepared.headers).toEqual([["content-type", "application/json"]]);
    expect(() => prepareRequest({ ...getUser, requestBody: putUser.requestBody! }, { id, mode: "echo", body: {} }, { baseUrl })).toThrow(CodecError);
    expect(() => prepareRequest(getUser, { id: "not a guid" }, { baseUrl })).toThrow(CodecError);
    expect(() => prepareRequest(getUser, {}, { baseUrl })).toThrow(/required/);
  });

  it("refuses a malformed JSON value before a request can reach the transport", async () => {
    const op: OperationDescriptor = { ...putUser, requestBody: { mediaType: "application/json", codec: scalarCodec("json-value"), presence: "required", nullable: false, get: a => a } };
    let sent = 0;
    const transport = { fetch: async () => { sent++; return new Response(null, { status: 204 }); } };
    for (const bad of [{ kind: "number", text: "1,2" }, { kind: "boolean", value: "false" }, { kind: "number", text: 4 }]) {
      const args = { id, kind: "array", items: [bad] };
      await expect.soft(execute(op, args, { baseUrl, transport })).resolves.toMatchObject({ kind: "transport-failure", reason: "request-encoding" });
    }
    expect(sent).toBe(0);
    await execute(op, { id, kind: "array", items: [{ kind: "number", text: "1.20" }] }, { baseUrl, transport });
    expect(sent).toBe(1);
  });

  it("applies the depth and byte limits to request bodies, including the server profile's MaxDepth", async () => {
    type Node = { child?: Node | null };
    const node: ReturnType<typeof objectCodec<Node>> = objectCodec<Node>({
      id: "demo.Node.codec",
      typeId: "demo.Node",
      properties: [{ name: "child", codec: () => node, presence: "optional", nullable: true }],
      nameMatching: "ordinal-ignore-case",
      duplicates: "last-wins",
      readAdditional: "ignore",
      writeAdditional: "ignore",
      request: true,
      response: true,
    });
    const postNode: OperationDescriptor = { ...putUser, id: "nodes.post", requestBody: { mediaType: "application/json", codec: node, presence: "required", nullable: false, get: (a) => (a as { body: unknown }).body, maxDepth: 3 } };
    const nested = (n: number): Node => (n === 1 ? {} : { child: nested(n - 1) });
    expect(prepareRequest(postNode, { id, body: nested(3) }, { baseUrl }).bodyText).toBe('{"child":{"child":{}}}');
    expect(() => prepareRequest(postNode, { id, body: nested(4) }, { baseUrl })).toThrow(/nests 4 containers; the limit is 3/);
    expect(() => prepareRequest(postNode, { id, body: nested(3) }, { baseUrl, limits: { maxDepth: 2 } })).toThrow(/the limit is 2/);
    await expect(execute(postNode, { id, mode: "echo", body: nested(4) }, { baseUrl })).resolves.toMatchObject({ kind: "limit-failure", operationId: "nodes.post", limit: "maxDepth" });
    await expect(execute(postNode, { id, mode: "echo", body: nested(3) }, { baseUrl, limits: { maxBodyBytes: 10 } })).resolves.toMatchObject({ kind: "limit-failure", limit: "maxBodyBytes" });
  });
});

describe("request identity and envelopes", () => {
  it("computes rid:sha256 over the prefixed JCS record", async () => {
    const record = createRequestIdentityRecord({
      operationId: "users.get",
      method: "GET",
      encodedPath: "/users/550e8400-e29b-41d4-a716-446655440000",
      queryEntries: [],
      selectedHeaderEntries: [{ name: "Accept-Language", value: "ja" }],
      bodyKind: "none",
      bodyText: "ignored",
      semanticHash: "sha256:" + "a".repeat(64),
      scopeNonce: "0123456789abcdef0123456789abcdef",
    });
    const bytes = requestIdentityBytes(record);
    const text = new TextDecoder().decode(bytes);
    expect(text.startsWith("TISILIA-REQUEST/0.1\n{")).toBe(true);
    expect(text).toContain('"selectedHeaderEntries":[{"name":"accept-language","value":"ja"}]');
    expect(text).toContain('"bodyText":""');
    const rid = await computeRequestIdentity(record);
    expect(rid).toMatch(/^rid:sha256:[a-f0-9]{64}$/);
    expect(await computeRequestIdentity(record)).toBe(rid);
  });

  describe("hydration envelope structure", () => {
    const data = {
      format: "tisilia.hydration-envelope", version: "0.1", semanticHash: "sha256:" + "a".repeat(64), operationId: "users.get",
      requestIdentity: "rid:sha256:" + "b".repeat(64), scopeNonce: "😀".repeat(16), kind: "json", responseCaseId: "users.get.ok",
      status: 200, mediaType: "application/json", headers: [], bodyText: "null",
    };

    it("counts nonce characters, not UTF-16 code units", () => {
      expect(parseHydrationEnvelope(data).scopeNonce).toBe(data.scopeNonce);
      expect(() => parseHydrationEnvelope({ ...data, scopeNonce: "😀".repeat(15) })).toThrow(/scopeNonce/);
    });

    it.each(["json", "text"])("requires a nonempty media type for %s envelopes", kind => {
      expect(() => parseHydrationEnvelope({ ...data, kind, mediaType: "" })).toThrow(/mediaType/);
    });

    it.each(["json", "text"])("rejects a %s body that cannot survive UTF-8 encoding", kind => {
      const envelope = { ...data, kind, bodyText: '"\ud800"' };
      expect(() => parseHydrationEnvelope(envelope)).toThrow(/bodyText/);
      expect(parseHydrationEnvelope({ ...envelope, bodyText: '"😀"' })).toMatchObject({ bodyText: '"😀"' });
    });

    it("rejects sparse header arrays even when a missing entry can be inherited", () => {
      const headers = new Array(1);
      expect(() => parseHydrationEnvelope({ ...data, headers })).toThrow(/header/);
      Object.setPrototypeOf(headers, [{ name: "etag", value: "v" }]);
      expect(() => parseHydrationEnvelope({ ...data, headers })).toThrow(/header/);
    });

    it("requires the record itself to contain all the fields", () => {
      for (const key of Object.keys(data)) {
        const record = Object.assign(Object.create(data), data);
        delete record[key];
        expect(() => parseHydrationEnvelope(record), key).toThrow();
      }
    });
  });

  it("validates envelopes fail-closed", () => {
    const base = { format: "tisilia.hydration-envelope", version: "0.1", semanticHash: "sha256:" + "a".repeat(64), operationId: "users.get", requestIdentity: "rid:sha256:" + "b".repeat(64), scopeNonce: "0123456789abcdef" };
    expect(parseHydrationEnvelope({ ...base, kind: "bodyless", responseCaseId: "users.get.no-content", status: 204, headers: [] }).kind).toBe("bodyless");
    expect(() => parseHydrationEnvelope({ ...base, kind: "bodyless", responseCaseId: "x", status: 204, headers: [], bodyText: "null" })).toThrow(/unknown envelope field/);
    expect(() => parseHydrationEnvelope({ ...base, kind: "json", responseCaseId: "x", status: 200, mediaType: "application/json", bodyText: "null", headers: [] })).not.toThrow();
    expect(() => parseHydrationEnvelope({ ...base, kind: "failure", code: "server-only", safeMessageId: "hydration.server-only" })).not.toThrow();
    expect(() => parseHydrationEnvelope({ ...base, kind: "failure", code: "nope", safeMessageId: "x" })).toThrow(/failure code/);
    expect(() => parseHydrationEnvelope({ ...base, requestIdentity: "rid:md5:x", kind: "bodyless", responseCaseId: "x", status: 204, headers: [] })).toThrow(/request identity/);
  });

  it("turns a body that is not UTF-8 into a codec failure envelope instead of failing the SSR render", () => {
    const context = { semanticHash: "sha256:" + "a".repeat(64), operationId: getUser.id, requestIdentity: "rid:sha256:" + "b".repeat(64), scopeNonce: "0123456789abcdef" };
    const raw = { kind: "raw" as const, caseId: "users.get.ok", status: 200, mediaType: "application/json", headers: [], bodyKind: "json" as const, metadata: { status: 200, mediaType: "application/json", bodyBytes: 3, headers: [] } };
    expect(createHydrationEnvelope(getUser, { ...raw, body: Uint8Array.of(0x22, 0xff, 0x22) }, context)).toMatchObject({ kind: "failure", code: "codec", safeMessageId: "codec.invalid-utf8" });
    expect(createHydrationEnvelope(getUser, { ...raw, body: Uint8Array.of(0xef, 0xbb, 0xbf, 0x7b, 0x7d) }, context)).toMatchObject({ kind: "failure", code: "codec", safeMessageId: "codec.bom" });
    expect(createHydrationEnvelope(getUser, { ...raw, body: new TextEncoder().encode("{}") }, context)).toMatchObject({ kind: "json", bodyText: "{}" });
  });
});
