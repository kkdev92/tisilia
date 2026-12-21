import { describe, expect, it, vi } from "vitest";
import { effectScope, ref, type Ref } from "vue";
import type { OperationDescriptor } from "@kkdev92/tisilia-runtime";
import { useTisiliaOperation } from "../src/runtime/composables/operation.js";
import { useTisiliaScope } from "../src/runtime/composables/scope.js";

function createApp() {
  return {
    nonce: ref("original-scope"),
    payload: { data: {} as Record<string, unknown> },
    pending: new Set<string>(),
    runWithContext: (fn: () => void) => fn(),
  };
}
let app = createApp();

vi.mock("nuxt/app", () => ({
  useNuxtApp: () => app,
  useRuntimeConfig: () => ({ public: { tisilia: { baseUrl: "https://example.test" } } }),
  useState: () => app.nonce,
  useAsyncData: (key: Ref<string>) => {
    app.pending.add(key.value);
    return Object.assign(Promise.resolve(), { data: ref() });
  },
  // Nuxt 4 filters only the keys in payload.data. A pending request need not have written a payload yet.
  clearNuxtData: (keys: string[] | ((key: string) => boolean)) => {
    for (const key of typeof keys === "function" ? Object.keys(app.payload.data).filter(keys) : keys) {
      delete app.payload.data[key];
      app.pending.delete(key);
    }
  },
}));

const operation: OperationDescriptor = {
  id: "read", method: "GET", route: "/read", parameters: [], responses: [],
  requestExecution: "browser-allowed", requestHeaderAllowlist: [],
};
const api = { semanticHash: "sha256:" + "a".repeat(64) };

describe("scope reset", () => {
  it("clears pending operations before their first payload, including an explicit key", () => {
    app = createApp();
    const page = effectScope();
    page.run(() => {
      void useTisiliaOperation(api, operation, {});
      void useTisiliaOperation(api, operation, {}, { key: "counter" });
    });
    expect(app.pending.size).toBe(2);
    app.pending.add("unrelated");
    useTisiliaScope().reset();
    expect([...app.pending]).toEqual(["unrelated"]);
    expect(app.nonce.value).not.toBe("original-scope");
    page.stop();
  });

  it("recognizes cached envelopes after unmount and leaves unrelated keys alone", () => {
    app = createApp();
    const page = effectScope();
    page.run(() => { void useTisiliaOperation(api, operation, {}, { key: "reused" }); });
    page.stop();
    app.payload.data = {
      reused: "other page", "tisilia:default": {}, unrelated: { format: "other" },
      counter: { format: "tisilia.hydration-envelope", scopeNonce: app.nonce.value },
    };
    useTisiliaScope().reset();
    expect(app.payload.data).toEqual({ reused: "other page", unrelated: { format: "other" } });
  });

  it("keeps active keys local to each Nuxt application", () => {
    app = createApp();
    const page = effectScope();
    page.run(() => { void useTisiliaOperation(api, operation, {}, { key: "counter" }); });
    const first = app;
    app = createApp();
    app.payload.data["counter"] = "unrelated";
    useTisiliaScope().reset();
    expect(app.payload.data["counter"]).toBe("unrelated");
    expect(first.pending.has("counter")).toBe(true);
    page.stop();
  });
});
