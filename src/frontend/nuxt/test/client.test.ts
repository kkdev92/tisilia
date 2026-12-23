import { beforeEach, describe, expect, it, vi } from "vitest";
import type { ClientOptions } from "@kkdev92/tisilia-runtime";
import { useTisiliaClient } from "../src/runtime/composables/client.js";

let config: Record<string, string> = {};

vi.mock("nuxt/app", () => ({
  useRuntimeConfig: () => ({ public: { tisilia: config } }),
  useRequestHeaders: () => ({}),
}));

describe("an imperative client", () => {
  const optionsOf = (overrides?: Partial<ClientOptions>): ClientOptions => useTisiliaClient((options) => options, overrides);

  beforeEach(() => { config = { baseUrl: "https://example.test" }; });

  it("has no contract guard until the module names the header", () => {
    config = { ...config, semanticHashHeader: "", semanticHashHeaderPolicy: "if-present" };
    expect(optionsOf()).not.toHaveProperty("semanticHashHeader");
  });

  it("gets the header and the policy of the module", () => {
    config = { ...config, semanticHashHeader: "x-tisilia-contract", semanticHashHeaderPolicy: "required" };
    expect(optionsOf()).toMatchObject({ semanticHashHeader: "x-tisilia-contract", semanticHashHeaderPolicy: "required" });
    expect(optionsOf({ semanticHashHeaderPolicy: "required-on-success" })).toMatchObject({ semanticHashHeaderPolicy: "required-on-success" });
  });
});
