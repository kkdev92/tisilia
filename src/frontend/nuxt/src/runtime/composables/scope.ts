import { clearNuxtData, useNuxtApp, useState, type NuxtApp } from "nuxt/app";
import { createScopeNonce } from "@kkdev92/tisilia-runtime";
import { getCurrentScope, onScopeDispose, type Ref } from "vue";

export const scopeStateKey = "tisilia:scope-nonce";
export const asyncDataKeyPrefix = "tisilia:";

// A pending operation may have no entry in payload.data yet. Track its reactive key only for
// the lifetime of its owner, separately for each browser app and each server render.
const activeKeys = new WeakMap<NuxtApp, Set<Readonly<Ref<string>>>>();

export function trackOperationKey(key: Readonly<Ref<string>>): void {
  const app = useNuxtApp();
  const keys = activeKeys.get(app) ?? new Set<Readonly<Ref<string>>>();
  activeKeys.set(app, keys);
  keys.add(key);
  if (getCurrentScope()) {
    onScopeDispose(() => { keys.delete(key); });
  }
}

export interface TisiliaScope {
  /** Opaque ≥128-bit public nonce bound to the current user/tenant scope. */
  readonly nonce: Ref<string>;
  /** Rotates the nonce and discards every cached envelope: call on login, logout and tenant changes. */
  reset(): void;
}

export function useTisiliaScope(): TisiliaScope {
  const app = useNuxtApp();
  const nonce = useState<string>(scopeStateKey, () => createScopeNonce());
  return {
    nonce,
    reset() {
      // Snapshot before rotating the nonce and notifying watchers. A cached envelope may
      // outlive its component, including under an explicit key without the default prefix.
      const keys = new Set<string>();
      for (const key of activeKeys.get(app) ?? []) { keys.add(key.value); }
      for (const [key, value] of Object.entries(app.payload.data)) {
        if (key.startsWith(asyncDataKeyPrefix) || value?.format === "tisilia.hydration-envelope") {
          keys.add(key);
        }
      }
      app.runWithContext(() => clearNuxtData([...keys]));
      nonce.value = createScopeNonce();
    },
  };
}
