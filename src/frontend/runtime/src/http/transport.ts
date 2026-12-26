import { resolveLimits, type Limits } from "../json/limits.js";
import type { ResponseMetadata } from "./result.js";
import { BudgetEnded, discard, ExecutionBudget } from "./budget.js";
import { isAdapterFailure } from "./adapterFailure.js";

/**
 * Fetch wrapper enforcing the transport rules: redirect:"error", no retry, explicit credentials mode, timeout via
 * AbortSignal, and streaming body reads bounded by maxBodyBytes (decompressed bytes as delivered to the application).
 */
export interface TransportRequest {
  readonly url: URL;
  readonly method: string;
  readonly headers: readonly (readonly [string, string])[];
  /** A stream is sent as it is read (duplex "half"); only where {@link supportsRequestStreams} holds. */
  readonly body?: Uint8Array | ReadableStream<Uint8Array>;
  readonly signal?: AbortSignal;
  readonly credentials?: RequestCredentials;
}

export interface TransportResponse {
  readonly status: number;
  readonly headers: readonly (readonly [string, string])[];
  readonly mediaType: string | undefined;
  readonly body: Uint8Array;
  readonly metadata: ResponseMetadata;
  /** The body was delivered to the consumer; body is empty, metadata.bodyBytes is the received size. */
  readonly streamed?: true;
}

export type ResponseConsumer = (metadata: ResponseMetadata) => ((chunk: Uint8Array, signal: AbortSignal) => void | Promise<void>) | undefined;

/** What a consumer throws for the error of an application's own function in it (an event handler, a download sink). */
export class HandlerFailure extends Error {
  constructor(cause: unknown) { super("the event handler or the download sink threw", { cause }); }
}

export type TransportOutcome =
  | { readonly kind: "ok"; readonly response: TransportResponse }
  | { readonly kind: "transport-failure"; readonly reason: "network" | "redirect" | "read" | "cors" | "adapter" | "handler"; readonly message: string; readonly metadata?: ResponseMetadata; readonly cause?: unknown }
  | { readonly kind: "timeout" }
  | { readonly kind: "cancelled" }
  | { readonly kind: "limit-failure"; readonly limit: "maxBodyBytes"; readonly metadata: ResponseMetadata };

/**
 * Whether fetch here sends a ReadableStream request body as a stream: Node's fetch does. Browsers are never trusted with one:
 * Firefox 155 sends the text "[object ReadableStream]", WebKit 26.6 passes the Fetch feature check (it reads `duplex` and sets no
 * Content-Type) yet sends an empty body, both answered 200, and Chromium refuses the request over HTTP/1.1. Within Node the Fetch
 * check still applies: a stream body asks for `duplex` and gets no Content-Type.
 */
export function supportsRequestStreams(): boolean {
  if (typeof (globalThis as { process?: { versions?: { node?: unknown } } }).process?.versions?.node !== "string") {
    return false;
  }
  let duplexAccessed = false;
  try {
    const init = { method: "POST", body: new ReadableStream(), get duplex() { duplexAccessed = true; return "half"; } };
    const hasContentType = new Request("http://localhost/", init as RequestInit).headers.has("content-type");
    return duplexAccessed && !hasContentType;
  } catch {
    return false;
  }
}

/**
 * Whether fetch here sends a header value outside ASCII byte for byte: Node's fetch does. Browsers are never trusted with one:
 * Chromium 159 and Firefox 159 send the bytes as they are, while WebKit encodes them as UTF-8 once more: every header where
 * its network layer is not Apple's (WebKit 27.2), and Last-Event-ID on Apple's platforms until a change of October 2026.
 */
export function sendsHeaderBytes(): boolean {
  return typeof (globalThis as { process?: { versions?: { node?: unknown } } }).process?.versions?.node === "string";
}

export interface TransportOptions {
  readonly limits?: Partial<Limits>;
  /** Injected fetch for tests and Node adapters; defaults to globalThis.fetch. */
  readonly fetch?: typeof fetch;
  /** Epoch-millisecond clock; injectable for deterministic deadline tests. */
  readonly now?: () => number;
}

function headerList(headers: Headers): (readonly [string, string])[] {
  const list: (readonly [string, string])[] = [];
  headers.forEach((value, name) => {
    list.push([name.toLowerCase(), value]);
  });
  return list;
}

export function send(request: TransportRequest, options: TransportOptions = {}, sharedBudget?: ExecutionBudget, consumer?: ResponseConsumer): Promise<TransportOutcome> {
  return sendChecked<never>(request, options, sharedBudget, consumer);
}

/** Reject a response at its headers. The same cleanup cancels an unread body and a partially read one. */
export async function sendChecked<T>(request: TransportRequest, options: TransportOptions, sharedBudget: ExecutionBudget | undefined,
  consumer: ResponseConsumer | undefined, check?: (metadata: ResponseMetadata) => T | undefined): Promise<TransportOutcome | T> {
  const limits = resolveLimits(options.limits);
  const fetchImpl = options.fetch ?? globalThis.fetch;
  // the runtime targets the current browsers and Node 24 (no polyfills for older environments); both have these
  const budget = sharedBudget ?? new ExecutionBudget(limits.timeoutMs, request.signal, options.now);
  const signal = budget.signal;
  const init: RequestInit = {
    method: request.method,
    headers: request.headers.map(([n, v]) => [n, v] as [string, string]),
    redirect: "error",
    credentials: request.credentials ?? "same-origin",
    signal,
    cache: "no-store",
  };
  if (request.body !== undefined) {
    init.body = request.body as BodyInit;
    // Fetch requires duplex "half" for a stream body (the request is sent while the response may already arrive)
    if (request.body instanceof ReadableStream) { (init as RequestInit & { duplex?: "half" }).duplex = "half"; }
  }
  let response: Response | undefined;
  // the response the adapter returned while the budget lasted, which is never read when the budget ends on the clock as it arrives
  let arrived: Response | undefined;
  let reader: ReadableStreamDefaultReader<Uint8Array> | undefined;
  let metadata: ResponseMetadata | undefined;
  let stage: "network" | "read" = "network";
  const chunks: Uint8Array[] = [];
  let complete = false;
  try {
    response = await budget.wait(() => {
      const pending = fetchImpl(request.url, init);
      // a response that arrives once the budget has ended is never read: its body is cancelled here, or in the cleanup below
      // when the budget ends on the clock just as it arrives
      void pending.then(r => { if (signal.aborted) { discard(() => r.body?.cancel()); } else { arrived = r; } }, () => {});
      return pending;
    });
    if (response.type === "opaqueredirect") {
      return { kind: "transport-failure", reason: "redirect", message: "redirect responses are not followed (redirect:error)" };
    }
    if (response.type === "opaque" || response.type === "error" || response.status === 0) {
      return { kind: "transport-failure", reason: "cors", message: "an opaque/error response cannot be read as a file" };
    }
    stage = "read";
    const headers = headerList(response.headers);
    const mediaType = response.headers.get("content-type") ?? undefined;
    let total = 0;
    const updateMetadata = (): ResponseMetadata => ({ status: response!.status, mediaType, bodyBytes: total, headers });
    metadata = updateMetadata();
    const rejection = check?.(metadata);
    if (rejection !== undefined) { return rejection; }
    const consume = consumer?.(metadata);
    const stream: unknown = response.body;
    if (stream !== null) {
      if (typeof (stream as ReadableStream<Uint8Array> | undefined)?.getReader !== "function") {
        return { kind: "transport-failure", reason: "read", message: "fetch adapter must provide a bounded Web Stream or null body; arrayBuffer fallback is not supported", metadata };
      }
      reader = (stream as ReadableStream<Uint8Array>).getReader();
      for (;;) {
        const chunk = await budget.wait(() => reader!.read());
        if (chunk.done) { break; }
        if (!(chunk.value instanceof Uint8Array)) { throw new TypeError("response stream yielded a non-byte chunk"); }
        total += chunk.value.byteLength;
        metadata = updateMetadata();
        if (total > limits.maxBodyBytes) {
          // Fix the primary outcome before attempting cleanup. Cleanup never blocks or replaces it.
          return { kind: "limit-failure", limit: "maxBodyBytes", metadata };
        }
        // An adapter can refill the same view on the next read. Snapshot just its visible
        // bytes before storing or delivering them, including for Buffer subclasses.
        const bytes = new Uint8Array(chunk.value);
        if (consume === undefined) {
          if (bytes.length > 0) { chunks.push(bytes); }
        } else {
          await budget.wait(() => consume(bytes, signal));
        }
      }
    }
    budget.check();
    const body = consume !== undefined ? new Uint8Array() : chunks.length === 1 ? chunks[0]! : new Uint8Array(total);
    if (chunks.length > 1) {
      let offset = 0;
      for (const chunk of chunks) { body.set(chunk, offset); offset += chunk.byteLength; }
    }
    complete = true;
    return { kind: "ok", response: { status: response.status, headers, mediaType, body, metadata: updateMetadata(), ...(consume === undefined ? {} : { streamed: true as const }) } };
  } catch (error) {
    if (error instanceof BudgetEnded) { return { kind: error.kind }; }
    // the error of the caller's own function: the connection did not fail, and the caller gets back what it threw, never read
    if (error instanceof HandlerFailure) {
      return { kind: "transport-failure", reason: "handler", message: error.message, cause: error.cause, ...(metadata === undefined ? {} : { metadata }) };
    }
    // the application's own failure, which its fetch adapter hands back on purpose (AdapterFailure): returned as it is, never read
    if (isAdapterFailure(error)) {
      return { kind: "transport-failure", reason: "adapter", message: "the fetch adapter failed the request", cause: error.cause, ...(metadata === undefined ? {} : { metadata }) };
    }
    // Node's fetch (undici) names the reason in `cause` ("unexpected redirect", "connect ECONNREFUSED …"). Browsers never say why:
    // a refused redirect is a plain network error (Fetch, redirect mode "error") and CORS details only reach the console — Chrome
    // "Failed to fetch", Firefox "NetworkError when attempting to fetch resource.", Safari "Load failed". The reason stays
    // "network" there, and the message says what it may have been.
    // An adapter or stream error can contain request headers, bodies or arbitrary thrown values. Inspect it only for
    // classification; public diagnostics use fixed text and never stringify it or copy its message/cause/stack.
    let detail = "";
    try {
      if (error instanceof Error) {
        if (typeof error.message === "string") { detail = error.message; }
        if (error.cause instanceof Error && typeof error.cause.message === "string") { detail += ": " + error.cause.message; }
      }
    } catch { /* Error-like values may have throwing accessors; retain the generic classification. */ }
    const reason = stage === "read" ? "read" : /redirect/i.test(detail) ? "redirect" : /cors/i.test(detail) ? "cors" : "network";
    const messages = {
      read: "the response body could not be read",
      redirect: "redirect responses are not followed (redirect:error)",
      cors: "the request was refused by CORS",
      network: "the request failed: an unreachable server, a CORS refusal and a refused redirect can fail alike",
    };
    return { kind: "transport-failure", reason, message: messages[reason], ...(metadata === undefined ? {} : { metadata }) };
  } finally {
    if (reader !== undefined) {
      if (!complete) { discard(() => reader!.cancel()); }
      discard(() => reader!.releaseLock());
    } else if (!complete) {
      const unread = response ?? arrived;
      if (unread !== undefined) { discard(() => unread.body?.cancel()); }
    }
    chunks.length = 0;
    if (sharedBudget === undefined) { budget.dispose(); }
  }
}
