import { describe, expect, it, vi } from "vitest";
import tisilia, { type ModuleOptions } from "../src/module.js";

vi.mock("@nuxt/kit", () => ({
  addImports: () => undefined,
  addPlugin: () => undefined,
  createResolver: () => ({ resolve: (path: string) => path }),
  defineNuxtModule: (definition: unknown) => definition,
}));

/** The public runtime config the module leaves behind, on top of what nuxt.config sets there itself. */
function publicConfigOf(options: Record<string, unknown>, own?: Record<string, unknown>): unknown {
  const nuxt = { options: { runtimeConfig: { public: { tisilia: own } }, build: { transpile: [] } } };
  const { defaults, setup } = tisilia as unknown as { defaults: ModuleOptions; setup(options: ModuleOptions, nuxt: unknown): void };
  setup({ ...defaults, ...options }, nuxt);
  return nuxt.options.runtimeConfig.public.tisilia;
}

describe("the module's contract guard options", () => {
  it("leave the guard off by default and accept a response without the header", () => {
    expect(publicConfigOf({})).toMatchObject({ semanticHashHeader: "", semanticHashHeaderPolicy: "if-present" });
  });

  it.each(["if-present", "required", "required-on-success"])("put the policy %s into the runtime config", (semanticHashHeaderPolicy) => {
    expect(publicConfigOf({ semanticHashHeader: "x-tisilia-contract", semanticHashHeaderPolicy })).toMatchObject({ semanticHashHeader: "x-tisilia-contract", semanticHashHeaderPolicy });
  });

  it("give way to the runtime config of the application", () => {
    expect(publicConfigOf({ semanticHashHeaderPolicy: "required" }, { semanticHashHeaderPolicy: "if-present" })).toMatchObject({ semanticHashHeaderPolicy: "if-present" });
  });

  it("refuse a policy the runtime does not know", () => {
    expect(() => publicConfigOf({ semanticHashHeaderPolicy: "always" })).toThrow("semanticHashHeaderPolicy must be one of 'if-present', 'required', 'required-on-success'");
  });
});
