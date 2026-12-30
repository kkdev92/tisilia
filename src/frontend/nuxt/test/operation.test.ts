import { describe, expect, it, vi } from "vitest";
import { ref, shallowRef, type Ref } from "vue";
import { CodecError, encodeFormRequest, type HydrationEnvelope, type OperationDescriptor, type RequestBodyDescriptor } from "@kkdev92/tisilia-runtime";
import { useTisiliaOperation } from "../src/runtime/composables/operation.js";

const nonce = ref("nonce-0123456789abcdef");
const api = { semanticHash: "sha256:" + "a".repeat(64) };
const operation: OperationDescriptor = {
  id: "read", method: "GET", route: "/read", parameters: [],
  requestExecution: "browser-allowed", requestHeaderAllowlist: [],
  responses: [
    { caseId: "read.ok", status: 204, body: { kind: "none" }, hydration: "browser-safe", exposedHeaders: [] },
    { caseId: "read.private", status: 403, body: { kind: "none" }, hydration: "server-only", exposedHeaders: [] },
  ],
};
const identity = {
  format: "tisilia.hydration-envelope", version: "0.1", operationId: operation.id, semanticHash: api.semanticHash,
  requestIdentity: "rid:sha256:" + "b".repeat(64), scopeNonce: nonce.value,
} as const;
const success = { ...identity, kind: "bodyless", responseCaseId: "read.ok", status: 204, headers: [] } as const;
const app = { isHydrating: true, payload: { data: {} as Record<string, unknown> }, static: { data: {} as Record<string, unknown> } };
let cause = "initial";
let config: object = { public: { tisilia: { baseUrl: "https://example.test" } } };
let lastKey = "";
let deepByDefault = false;

vi.mock("nuxt/app", () => ({
  useNuxtApp: () => app,
  useRuntimeConfig: () => config,
  useState: () => nonce,
  // Like Nuxt, skip the initial fetch on a cache hit, and keep the envelope in a shallow ref unless the option or the
  // application's default for it (experimental.defaults.useAsyncData.deep) says otherwise.
  useAsyncData(key: Ref<string>, handler: (app: unknown, options: { signal: AbortSignal }) => Promise<HydrationEnvelope>,
    options: { deep?: boolean; getCachedData: (key: string, instance: typeof app, ctx: { cause: string }) => HydrationEnvelope | undefined }) {
    lastKey = key.value;
    const data = (options.deep ?? deepByDefault ? ref : shallowRef)<HydrationEnvelope>();
    const cached = options.getCachedData(key.value, app, { cause });
    const result = cached === undefined ? handler(app, { signal: new AbortController().signal }) : Promise.resolve(cached);
    return Object.assign(result.then(value => { data.value = value; }), { data });
  },
}));

describe("Nuxt envelope reuse", () => {
  const serverOnly = { ...identity, kind: "failure", code: "server-only", safeMessageId: "hydration.server-only" };
  it.each([
    ["a matching response", success, "initial", 0],
    ["a server-only failure", serverOnly, "initial", 0],
    ["a different status", { ...success, status: 201 }, "initial", 1],
    ["a body for a bodyless case", { ...success, kind: "text", mediaType: "text/plain", bodyText: "stale" }, "initial", 1],
    ["incomplete headers", { ...success, headers: new Array(1) }, "initial", 1],
    ["an unknown case", { ...success, responseCaseId: "read.unknown" }, "initial", 1],
    ["a private case", { ...success, responseCaseId: "read.private", status: 403 }, "initial", 1],
    ["a manual refresh", success, "refresh:manual", 1],
    ["a refresh hook", success, "refresh:hook", 1],
  ] as const)("fetch count for %s", async (_, value, requestCause, calls) => {
    app.payload.data["example"] = value;
    cause = requestCause;
    const fetch = vi.fn(async () => new Response(null, { status: 204 }));
    const result = await useTisiliaOperation(api, operation, {}, { key: "example", client: { transport: { fetch } } });
    expect(fetch).toHaveBeenCalledTimes(calls);
    expect(result.result.value?.kind).toBe(value === serverOnly ? "hydration-failure" : "response");
    if (calls) expect(result.serverResult.value).toMatchObject({ kind: "response", status: 204 });
  });
});

describe("an application whose useAsyncData is deep by default", () => {
  it("gets the outcome on the server as any other", async () => {
    app.payload.data = {};
    cause = "initial";
    deepByDefault = true;
    try {
      const fetch = async () => new Response(null, { status: 403 });
      const result = await useTisiliaOperation(api, operation, {}, { key: "deep", client: { transport: { fetch } } });
      expect(result.result.value).toMatchObject({ kind: "hydration-failure" });
      expect(result.serverResult.value).toMatchObject({ kind: "response", status: 403 });
    } finally { deepByDefault = false; }
  });
});

describe("the default key", () => {
  const browser = { public: { tisilia: { baseUrl: "https://example.test" } } };
  const server = { ...browser, tisilia: { serverBaseUrl: "http://internal.test:8080" } };
  const keyOf = async (side: object, baseUrl?: string): Promise<string> => {
    config = side;
    try {
      await useTisiliaOperation(api, operation, {}, { client: { ...(baseUrl === undefined ? {} : { baseUrl }), transport: { fetch: async () => new Response(null, { status: 204 }) } } });
      return lastKey;
    } finally { config = browser; }
  };

  it("is one for each API that a page calls, the same on the server and in the browser", async () => {
    const keys = new Set([await keyOf(browser)]);
    for (const baseUrl of ["https://eu.example.test", "https://us.example.test", "http://example.test", "https://example.test:8443"]) {
      const key = await keyOf(browser, baseUrl);
      expect(await keyOf(server, baseUrl)).toBe(key);
      expect(await keyOf(browser, baseUrl + "/")).toBe(key);
      keys.add(key);
    }
    expect(keys.size).toBe(5);
  });

  it("does not depend on which address of the configured API a side uses", async () => {
    const key = await keyOf(browser);
    expect(await keyOf(server)).toBe(key);
    expect(await keyOf(browser, "https://example.test")).toBe(key);
    expect(await keyOf(browser, "https://EXAMPLE.test:443/")).toBe(key);
    expect(await keyOf(server, "https://example.test")).toBe(key);
    expect(await keyOf(server, "http://internal.test:8080")).toBe(key);
    const below = { public: { tisilia: { baseUrl: "https://example.test/v2/" } } };
    expect(await keyOf(below, "https://example.test/v2")).toBe(await keyOf(below));
  });

  it("does not depend on the path that a proxy puts in front of the routes on one side", async () => {
    const paths = ["", "/api", "/api/", "/tenants/a%20b"];
    const keys = new Set<string>();
    for (const outside of paths) {
      for (const inside of paths) {
        const configured = { public: { tisilia: { baseUrl: "https://example.test" + outside } } };
        keys.add(await keyOf(configured));
        keys.add(await keyOf({ ...configured, tisilia: { serverBaseUrl: "http://internal.test:8080" + inside } }));
      }
    }
    expect([...keys]).toEqual([await keyOf(browser)]);
  });

  it("tells the APIs below one origin apart", async () => {
    const below = { public: { tisilia: { baseUrl: "https://example.test/shop" } } };
    const inside = { ...below, tisilia: { serverBaseUrl: "http://internal.test:8080" } };
    const own = await keyOf(below);
    const keys = new Set([own]);
    for (const baseUrl of ["https://example.test", "https://example.test/stock", "https://example.test/shop/v2", "https://example.test/Shop"]) {
      const key = await keyOf(below, baseUrl);
      expect(await keyOf(inside, baseUrl)).toBe(key);
      expect(await keyOf(below, baseUrl + "/")).toBe(key);
      keys.add(key);
    }
    expect(keys.size).toBe(5);
    expect(await keyOf(inside, "https://example.test/shop/")).toBe(own);
  });

  it("does not need the configured address when the call has its own", async () => {
    const relative = { public: { tisilia: { baseUrl: "/api" } } };
    expect(await keyOf(relative, "https://eu.example.test")).toBe(await keyOf(browser, "https://eu.example.test"));
  });
});

describe("SSR request preparation failures", () => {
  const binary = { kind: "binary", mediaType: "application/octet-stream", presence: "required", get: (a: unknown) => a } as const;
  const cases: [string, RequestBodyDescriptor, unknown, object, string][] = [
    ["required body", binary, undefined, { kind: "transport-failure", reason: "request-encoding" }, "transport"],
    ["body size", binary, new Uint8Array(10), { kind: "limit-failure", limit: "maxBodyBytes" }, "limit"],
    ["form size", {
      kind: "form", encode: encodeFormRequest, mediaType: "application/x-www-form-urlencoded", presence: "required", get: a => a,
      fields: [{ name: "title", kind: "value", scalar: "string", presence: "required", repeated: false }],
    }, { title: "sample" }, { kind: "limit-failure", limit: "maxBodyBytes" }, "limit"],
    ["codec limit", { ...binary, get: () => { throw new CodecError("limit", "/body", "local detail"); } },
      {}, { kind: "transport-failure", reason: "request-encoding", message: "limit at /body: local detail" }, "transport"],
    ["module error", { ...binary, get: () => { throw Object.assign(new Error("local detail"), { name: "CodecError", code: "range", path: "/body" }); } },
      {}, { kind: "transport-failure", reason: "request-encoding", message: "range at /body: local detail" }, "transport"],
    ["cancellation", { ...binary, get: () => { throw new CodecError("cancelled", "/body", "local detail"); } },
      {}, { kind: "cancelled" }, "cancelled"],
  ];

  it.each(cases)("retains %s on the server and serializes only the safe failure", async (_, requestBody, args, expected, code) => {
    const fetch = vi.fn(async () => new Response(null, { status: 204 }));
    const result = await useTisiliaOperation(api, { ...operation, method: "POST", requestBody }, args, {
      client: { limits: { maxBodyBytes: 2 }, transport: { fetch } },
    });
    expect(fetch).not.toHaveBeenCalled();
    expect(result.result.value).toMatchObject({ kind: "hydration-failure", code });
    expect(result.envelope.value).toMatchObject({ kind: "failure", code });
    expect(JSON.stringify(result.envelope.value)).not.toContain("local detail");
    expect(result.serverResult.value).toMatchObject({ ...expected, operationId: operation.id });
  });
});
