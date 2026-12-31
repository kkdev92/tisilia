import { useAsyncData } from "nuxt/app";
import type { AsyncData } from "nuxt/app";
import type { ClientOptions, HydrationEnvelope, OperationResult, PreparedRequest, TypedOperation } from "@kkdev92/tisilia-runtime";
import { asCodecError, CodecError, createHydrationEnvelope, executeWithRaw, failureEnvelopeOf, prepareRequest, requestEncodingFailure } from "@kkdev92/tisilia-runtime";
import { computed, toValue, type ComputedRef, type MaybeRefOrGetter, type MultiWatchSources } from "vue";
import { addressOf, asyncDataKeyOf, envelopeMatchesScope, hiddenGuardHeader, hydrate, identityOf, identityRecordOf, type HydratedResult } from "../core.js";
import { clientOptionsFor, configuredAddresses, useTisiliaRequestScope } from "./client.js";
import { trackOperationKey, useTisiliaScope } from "./scope.js";

/** What the generated client module exports: the contract identity the envelopes are bound to. */
export interface TisiliaApi {
  readonly semanticHash: string;
  readonly apiId?: string;
}

export interface UseTisiliaOperationOptions {
  /**
   * Explicit useAsyncData key; the default derives from the canonical request (never from credentials) and, when
   * `client.baseUrl` names another address than the module's configuration, from that address.
   */
  readonly key?: string;
  readonly server?: boolean;
  readonly lazy?: boolean;
  readonly immediate?: boolean;
  readonly watch?: MultiWatchSources;
  readonly client?: Partial<ClientOptions>;
}

export interface TisiliaOperationData<TResult extends OperationResult> {
  /** The hydration envelope (JSON-safe control data + bodyText) that travels in the Nuxt payload. */
  readonly envelope: AsyncData<HydrationEnvelope | undefined, unknown>["data"];
  /**
   * The typed result decoded from the envelope with the case codec; `undefined` until an envelope exists. The same on the
   * server and in the browser, so what a page renders from it hydrates without a mismatch: a failure or a server-only case
   * is `hydration-failure` with the envelope's code on both sides.
   */
  readonly result: ComputedRef<HydratedResult<TResult> | undefined>;
  /**
   * During SSR only: the full outcome behind the envelope — a server-only body, the failure's details — for decisions the
   * server makes (the page's response status, logging). `undefined` in the browser: rendering from it would put what the
   * envelope deliberately leaves out into the HTML, and the browser could not hydrate it.
   */
  readonly serverResult: ComputedRef<TResult | undefined>;
  readonly status: AsyncData<HydrationEnvelope | undefined, unknown>["status"];
  readonly pending: AsyncData<HydrationEnvelope | undefined, unknown>["pending"];
  readonly error: AsyncData<HydrationEnvelope | undefined, unknown>["error"];
  readonly refresh: AsyncData<HydrationEnvelope | undefined, unknown>["refresh"];
  readonly execute: AsyncData<HydrationEnvelope | undefined, unknown>["execute"];
  readonly clear: AsyncData<HydrationEnvelope | undefined, unknown>["clear"];
}

// Server-side: the raw outcome behind an envelope, for serverResult (server-only or failure details the envelope
// deliberately does not carry). Never serialized.
const serverOutcomes = new WeakMap<object, OperationResult>();

// Development, browser: guard headers already reported as hidden by CORS (once per page load).
const warnedGuardHeaders = new Set<string>();

/**
 * useAsyncData over one operation: the handler returns a hydration envelope, the payload carries
 * `bodyText` (no BigInt/Decimal in the payload), and the browser decodes with the same case codec after checking the
 * contract hash, operation, scope nonce and declared case. Server-only cases hydrate as `failure/server-only`.
 * A generated operation gives the types of the arguments and of the result.
 */
export function useTisiliaOperation<TArgs, TResult extends OperationResult = OperationResult>(
  api: TisiliaApi,
  operation: TypedOperation<TArgs, TResult>,
  args: MaybeRefOrGetter<NoInfer<TArgs>>,
  options: UseTisiliaOperationOptions = {},
): TisiliaOperationData<TResult> & Promise<TisiliaOperationData<TResult>> {
  const scope = useTisiliaScope();
  const requestScope = useTisiliaRequestScope();
  const clientOptions = clientOptionsFor(requestScope, operation, {
    ...(requestScope.semanticHashHeader !== undefined ? { expectedSemanticHash: api.semanticHash } : {}),
    ...options.client,
  });
  const expected = () => ({ semanticHash: api.semanticHash, operationId: operation.id, scopeNonce: scope.nonce.value });

  // Only the server knows the incoming request's forwarded headers. Keep them in the
  // actual request identity, but derive the hydration key from inputs both sides have.
  const keyOptions = options.client?.headers === undefined && requestScope.forwarded.other.length > 0
    ? { ...clientOptions, headers: [] }
    : clientOptions;
  const configured = options.client?.baseUrl === undefined ? undefined : configuredAddresses();
  const prepare = (config: ClientOptions = clientOptions): PreparedRequest | CodecError => {
    try {
      return prepareRequest(operation, toValue(args), config);
    } catch (error) {
      const codecError = asCodecError(error);
      if (codecError === undefined) { throw error; }
      return codecError;
    }
  };

  const key = computed(() => {
    if (options.key !== undefined) {
      return options.key;
    }
    const prepared = prepare(keyOptions);
    if (prepared instanceof CodecError) {
      return `tisilia:${operation.id}:invalid:${prepared.code}`;
    }
    const { origin, path } = addressOf(keyOptions.baseUrl);
    const address = configured === undefined || configured.includes(origin + path) ? undefined : origin + path;
    return asyncDataKeyOf(identityRecordOf(operation, prepared, api.semanticHash, scope.nonce.value), path, address);
  });

  trackOperationKey(key);
  const asyncData = useAsyncData<HydrationEnvelope | undefined>(
    key,
    async (_app, { signal }) => {
      const nonce = scope.nonce.value;
      const context = { semanticHash: api.semanticHash, operationId: operation.id, scopeNonce: nonce };
      const prepared = prepare();
      if (prepared instanceof CodecError) {
        const failure = requestEncodingFailure(operation.id, prepared);
        const envelope = failureEnvelopeOf({ ...context, requestIdentity: "rid:sha256:" + "0".repeat(64) }, failure);
        if (import.meta.server) {
          serverOutcomes.set(envelope, failure);
        }
        return envelope;
      }
      const record = identityRecordOf(operation, prepared, api.semanticHash, nonce);
      const requestIdentity = await identityOf(record, requestScope.forwarded.credentials.length > 0, requestScope.identityKey);
      const { raw, result } = await executeWithRaw(operation, toValue(args), { ...clientOptions, signal }, prepared);
      if (import.meta.dev && import.meta.client) {
        const hidden = hiddenGuardHeader(raw, requestScope.semanticHashHeader);
        if (hidden !== undefined && !warnedGuardHeaders.has(requestScope.semanticHashHeader!)) {
          warnedGuardHeaders.add(requestScope.semanticHashHeader!);
          console.warn(hidden);
        }
      }
      const envelope = createHydrationEnvelope(operation, raw, { ...context, requestIdentity });
      if (import.meta.server) {
        serverOutcomes.set(envelope, result);
      }
      return envelope;
    },
    {
      ...(options.server !== undefined ? { server: options.server } : {}),
      ...(options.lazy !== undefined ? { lazy: options.lazy } : {}),
      ...(options.immediate !== undefined ? { immediate: options.immediate } : {}),
      ...(options.watch !== undefined ? { watch: options.watch } : {}),
      // Whatever the application's default is: with a deep ref, `data` is a reactive copy of the envelope, and serverResult
      // looks the outcome up by the envelope itself.
      deep: false,
      // Reject mismatches here: once Nuxt accepts a cache hit it skips the initial fetch.
      getCachedData: (k, app, ctx) => {
        if (ctx.cause === "refresh:manual" || ctx.cause === "refresh:hook") {
          return undefined;
        }
        const cached: unknown = app.isHydrating ? app.payload.data[k] : app.static.data[k];
        return envelopeMatchesScope(cached, expected(), operation) ? cached : undefined;
      },
    },
  );

  // from the envelope on both sides: the browser hydrates exactly what the server rendered
  const result = computed<HydratedResult<TResult> | undefined>(() => {
    const envelope = asyncData.data.value;
    if (envelope === undefined || envelope === null) {
      return undefined;
    }
    return hydrate<TResult>(operation, envelope, expected(), clientOptions);
  });

  const serverResult = computed<TResult | undefined>(() => {
    const envelope = asyncData.data.value;
    if (!import.meta.server || envelope === undefined || envelope === null) {
      return undefined;
    }
    return serverOutcomes.get(envelope) as TResult | undefined;
  });

  const data: TisiliaOperationData<TResult> = {
    envelope: asyncData.data,
    result,
    serverResult,
    status: asyncData.status,
    pending: asyncData.pending,
    error: asyncData.error,
    refresh: asyncData.refresh,
    execute: asyncData.execute,
    clear: asyncData.clear,
  };
  const promise = asyncData.then(() => data) as Promise<TisiliaOperationData<TResult>>;
  return Object.assign(promise, data);
}
