import { createCodecContext, type Codec, type CodecContext } from "../codec/abi.js";
import { asCodecError, CodecError } from "../codec/errors.js";
import type { CodecRef } from "../codec/structural.js";
import { decodeUtf8Strict, JsonParseError, parseJsonBytes } from "../json/parser.js";
import { inspectJson, type JsonValue } from "../json/ast.js";
import { writeJsonBytes } from "../json/writer.js";
import { resolveLimits, type Limits } from "../json/limits.js";
import { isBlank, type Binder } from "./binders.js";
import { isUtf8OrUnspecified, parseMediaType } from "./mediaType.js";
import type { BodylessCaseResult, ContractMismatch, DownloadCaseResult, ResponseCaseResult, ResponseMetadata, RuntimeFailure, SubscriptionCaseResult, UnexpectedResponse } from "./result.js";
import { HandlerFailure, sendChecked, sendsHeaderBytes, supportsRequestStreams, type TransportOptions } from "./transport.js";
import { buildUrl, encodePathSegment, encodeQueryComponent, headerListItem, isCredentialHeader, validateHeaderName, validateHeaderToken, validateHeaderValue, type QueryEntry } from "./url.js";
import { buildPlannedUrl, type RoutePlan } from "./routes.js";
import { suggestedFileName, type decodeFileResponse } from "./filename.js";
import { BudgetEnded, discard, ExecutionBudget } from "./budget.js";
import { RequestLimitError, ResponseBodyError, withinByteLimit, type EncodedRequestBody } from "./bodies.js";
import { lastEventIdHeader, SseParser, type decodeEventsResponse, type ServerSentEvent } from "./sse.js";
import type { encodeFormRequest, FormFieldDescriptor } from "./forms.js";
import type { decodeXmlResponse, encodeXmlRequest } from "./xmlBody.js";
import type { XmlRoot } from "../codec/xml.js";
import { exposedResponseHeaders, isCredentialResponseHeader } from "./responseHeaders.js";

export type HttpMethod = "GET" | "HEAD" | "POST" | "PUT" | "PATCH" | "DELETE" | "OPTIONS";

export interface ParameterDescriptor {
  readonly id?: string;
  readonly name: string;
  readonly location: "path" | "query" | "header";
  readonly binder: Binder<unknown>;
  readonly presence: "required" | "optional";
  readonly nullable: boolean;
  /** Reads the argument from the typed args object. */
  readonly get: (args: unknown) => unknown;
}

/**
 * A form or an XML document names the function that writes it (`encode`), as the response bodies that are neither JSON nor text
 * name the one that reads them (`decode`). This module does not refer to these functions, so an application holds only those
 * of the bodies that its operations have.
 */
export type RequestBodyDescriptor = JsonRequestBodyDescriptor | BinaryRequestBodyDescriptor | FormRequestBodyDescriptor | XmlRequestBodyDescriptor;

/** A UTF-8 XML document read by MVC's XmlSerializerInputFormatter: the value's content in the root element. */
export interface XmlRequestBodyDescriptor {
  readonly kind: "xml";
  readonly mediaType: string;
  readonly codec: CodecRef<unknown>;
  readonly root: XmlRoot;
  readonly presence: "required" | "optional";
  /** The deepest element nesting the server reads (the formatter's MaxDepth; the root is level 1). */
  readonly maxDepth: number;
  readonly get: (args: unknown) => unknown;
  readonly encode: typeof encodeXmlRequest;
}

export interface FormRequestBodyDescriptor {
  readonly kind: "form";
  readonly mediaType: string;
  readonly presence: "required" | "optional";
  readonly fields: readonly FormFieldDescriptor[];
  readonly get: (args: unknown) => unknown;
  readonly encode: typeof encodeFormRequest;
}

export interface BinaryRequestBodyDescriptor {
  readonly kind: "binary";
  readonly mediaType: string;
  readonly presence: "required" | "optional";
  readonly get: (args: unknown) => unknown;
}

export interface JsonRequestBodyDescriptor {
  readonly kind?: "json";
  readonly mediaType: string;
  readonly codec: CodecRef<unknown>;
  readonly presence: "required" | "optional";
  readonly nullable: boolean;
  readonly get: (args: unknown) => unknown;
  /** The server profile's effective JSON depth (System.Text.Json MaxDepth): a deeper body is a limit failure before it is sent. */
  readonly maxDepth?: number;
}

export type ResponseBodyDescriptor =
  | { readonly kind: "sse"; readonly mediaType: string; readonly dataFormat: "text" | "json"; readonly codec: CodecRef<unknown>; readonly nullable: boolean; readonly profileId?: string; readonly resume?: "last-event-id"; readonly decode: typeof decodeEventsResponse }
  | { readonly kind: "none" }
  | { readonly kind: "json"; readonly mediaType: string; readonly codec: CodecRef<unknown>; readonly nullable: boolean; readonly profileId?: string }
  | { readonly kind: "text"; readonly mediaType: string }
  | { readonly kind: "binary"; readonly mediaType: string; readonly decode: typeof decodeFileResponse }
  | XmlResponseBodyDescriptor;

/** A UTF-8 XML document written by MVC's XmlSerializerOutputFormatter: the value's content in the root element. */
export interface XmlResponseBodyDescriptor {
  readonly kind: "xml";
  readonly mediaType: string;
  readonly codec: CodecRef<unknown>;
  readonly root: XmlRoot;
  readonly nullable: boolean;
  readonly decode: typeof decodeXmlResponse;
}

/** Complete content-decoded bytes. Uint8Array elements remain mutable. */
export interface BufferedFile {
  readonly bytes: Uint8Array;
  readonly contentType: string;
  readonly suggestedFileName?: string;
}

/** Writes are awaited in order. Observe signal to stop an in-flight write on cancellation or timeout. */
export type DownloadSink = (chunk: Uint8Array, signal: AbortSignal) => void | Promise<void>;
export type DownloadResult = DownloadCaseResult<string, number> | OperationResult;
export type EventSink<T = unknown> = (event: ServerSentEvent<T>, signal: AbortSignal) => void | Promise<void>;
export type SubscriptionResult = SubscriptionCaseResult<string, number> | OperationResult;

export interface ResponseCaseDescriptor {
  readonly caseId: string;
  readonly status: number;
  readonly body: ResponseBodyDescriptor;
  readonly hydration: "server-only" | "browser-safe";
  readonly exposedHeaders: readonly string[];
}

export interface OperationDescriptor {
  readonly id: string;
  readonly method: HttpMethod;
  readonly route: string;
  /** Required on descriptors generated from contract format 0.1. Absence retains legacy required-segment descriptors only. */
  readonly routePlan?: RoutePlan;
  readonly profileId?: string;
  readonly parameters: readonly ParameterDescriptor[];
  readonly requestBody?: RequestBodyDescriptor;
  readonly responses: readonly ResponseCaseDescriptor[];
  readonly requestExecution: "browser-allowed" | "server-only";
  readonly requestHeaderAllowlist: readonly string[];
}

declare const operationTypes: unique symbol;

/**
 * The descriptor of a generated operation, with the types of its arguments, of its result and of its event data. The functions
 * that take a descriptor check the arguments against them and give the result its type. The types are for the compiler only: no
 * descriptor has the member that holds them, and one without them, from a contract read at run time, takes any arguments.
 */
export interface TypedOperation<in TArgs, out TResult extends OperationResult = OperationResult, out TEvent = unknown> extends OperationDescriptor {
  readonly [operationTypes]?: (args: TArgs) => { readonly result: TResult; readonly event: TEvent };
}

export interface CredentialProvider {
  /** Returns credential headers (e.g. Authorization). Values are never logged or persisted by the runtime. */
  (operation: OperationDescriptor): Promise<readonly (readonly [string, string])[]> | readonly (readonly [string, string])[];
}

export interface ClientOptions {
  readonly baseUrl: string;
  readonly limits?: Partial<Limits>;
  readonly credentials?: RequestCredentials;
  readonly credentialProvider?: CredentialProvider;
  /** Additional non-credential headers (must be allowlisted by the operation, e.g. accept-language). */
  readonly headers?: readonly (readonly [string, string])[];
  /** The hash the contract guard expects. A generated client gives its own contract's; `execute`, `download` and `subscribe` take it here. */
  readonly expectedSemanticHash?: string;
  /** Opt-in contract guard: the response header in which the server names the hash of its contract. */
  readonly semanticHashHeader?: string;
  /** A visible hash is always compared. Require the header on every response or just on 2xx responses. */
  readonly semanticHashHeaderPolicy?: "if-present" | "required" | "required-on-success";
  readonly signal?: AbortSignal;
  /** Keep raw response bytes on failures (Explorer only; redaction is the caller's responsibility). */
  readonly retainRawBody?: boolean;
  readonly context?: Record<string, string>;
  readonly transport?: TransportOptions;
  /** subscribe() only: reconnects a dropped event stream of an operation whose server resumes from Last-Event-ID (`resume`). */
  readonly reconnect?: ReconnectOptions;
}

/**
 * Reconnection of a dropped event stream (a transport failure while connecting or reading — never at EOF), for an operation whose
 * server declares that it resumes after `Last-Event-ID`. The stream reconnects only where no event would arrive twice: before any
 * event, or after an event that named its own id, where the header carries that id as it is: an id of visible ASCII, with spaces
 * and tabs only inside it, everywhere, and an id outside ASCII in Node, as its UTF-8 bytes. Otherwise the failure of the dropped
 * stream is returned, and after an id the header does not carry its message says so.
 */
export interface ReconnectOptions {
  /** Attempts in a row without a delivered event before the failure is returned (at least 1). */
  readonly maxAttempts: number;
  /** Milliseconds before reconnecting until the server sets its own with `retry:` (default 3000). */
  readonly delayMs?: number;
}

export interface PreparedRequest {
  readonly url: URL;
  readonly encodedPath: string;
  readonly queryEntries: readonly QueryEntry[];
  readonly method: HttpMethod;
  /** Headers excluding credentials (safe for previews and request identity). */
  readonly headers: readonly (readonly [string, string])[];
  readonly bodyText: string | undefined;
  readonly bodyBytes: Uint8Array | undefined;
  /** A raw body the caller passed as a ReadableStream: sent as it is read, so it has no text, no bytes and no request identity. */
  readonly bodyStream?: ReadableStream<Uint8Array>;
}

export type OperationResult = ResponseCaseResult<string, number, unknown> | BodylessCaseResult<string, number> | RuntimeFailure;

function resolveCodec(ref: CodecRef<unknown>): Codec<unknown> {
  return typeof ref === "function" ? ref() : ref;
}

/** The `encode` or `decode` of a descriptor. The type has it; a client that an earlier version generated has none when nobody checks its types. */
function named<T>(convert: T | undefined, path = ""): T {
  if (convert === undefined) {
    throw new CodecError("unsupported", path, "the client does not name the function for this body, because an earlier version of Tisilia generated it: generate it again");
  }
  return convert;
}

/**
 * Encodes arguments into a concrete request without sending it (Explorer preview uses the same writer).
 * Throws CodecError for domain / binder / URL violations.
 */
export function prepareRequest<TArgs = unknown>(operation: TypedOperation<TArgs>, args: NoInfer<TArgs>, options: ClientOptions, ctx?: CodecContext): PreparedRequest {
  const context =
    ctx ??
    createCodecContext({
      ...(operation.profileId === undefined ? {} : { profileId: operation.profileId }),
      ...(options.limits !== undefined ? { limits: options.limits } : {}),
      ...(options.signal !== undefined ? { signal: options.signal } : {}),
      ...(options.context !== undefined ? { context: options.context } : {}),
    });
  const pathValues = new Map<string, string>();
  const queryEntries: QueryEntry[] = [];
  const headers: (readonly [string, string])[] = [];
  const allow = new Set(operation.requestHeaderAllowlist.map((h) => h.toLowerCase()));
  for (const p of operation.parameters) {
    const pctx = context.child(p.name);
    const raw = p.get(args);
    if (raw === undefined) {
      if (p.presence === "required") {
        throw new CodecError("missing-required", pctx.path, `parameter '${p.name}' is required`);
      }
      continue;
    }
    const values: string[] = [];
    if (raw === null) {
      if (!p.nullable || p.binder.nullPolicy === "reject") {
        throw new CodecError("null-not-allowed", pctx.path, `parameter '${p.name}' does not allow null`);
      }
      if (p.binder.nullPolicy === "omit") {
        continue;
      }
      values.push(p.binder.nullLiteral ?? "");
    } else if (p.binder.cardinality === "repeated") {
      if (!Array.isArray(raw)) {
        throw new CodecError("type-mismatch", pctx.path, `parameter '${p.name}' must be an array`);
      }
      // Check every index so a missing entry cannot shorten the list.
      for (let i = 0; i < raw.length; i++) {
        const itemContext = pctx.child(i);
        const item: unknown = Object.hasOwn(raw, i) ? raw[i] : undefined;
        if (item === undefined) {
          throw new CodecError("undefined-not-allowed", itemContext.path, "repeated parameters cannot contain holes or undefined");
        }
        values.push(p.binder.format(item, itemContext));
      }
      if (values.length === 0 && p.presence === "required") {
        throw new CodecError("missing-required", pctx.path, `parameter '${p.name}' requires at least one item`);
      }
    } else {
      values.push(p.binder.format(raw, pctx));
    }
    for (const [i, v] of values.entries()) {
      const vctx = p.binder.cardinality === "repeated" ? pctx.child(i) : pctx;
      if (v.length === 0 && p.binder.emptyPolicy === "reject") {
        throw new CodecError("grammar", vctx.path, `parameter '${p.name}' cannot be empty`);
      }
      if (p.binder.emptyPolicy === "reject-blank" && isBlank(v)) {
        throw new CodecError("grammar", vctx.path, `parameter '${p.name}' cannot be empty or white space alone: the server reads such a text as null`);
      }
      switch (p.location) {
        case "path":
          if (operation.routePlan !== undefined && p.id === undefined) { throw new CodecError("unsupported", pctx.path, "resolved routes require a stable parameter id"); }
          pathValues.set(operation.routePlan === undefined ? p.name : p.id!, operation.routePlan === undefined ? encodePathSegment(v, pctx.path) : v);
          break;
        case "query":
          queryEntries.push({ name: encodeQueryComponent(p.name), value: encodeQueryComponent(v) });
          break;
        case "header":
          validateHeaderName(p.name, pctx.path);
          headers.push([p.name.toLowerCase(), p.binder.cardinality === "repeated" ? headerListItem(v, i === values.length - 1, vctx.path) : validateHeaderValue(v, vctx.path)]);
          break;
      }
    }
  }
  for (const [name, value] of options.headers ?? []) {
    validateHeaderName(name);
    if (isCredentialHeader(name)) {
      throw new CodecError("unsupported", "", "credential headers are supplied by the credential provider only");
    }
    if (!allow.has(name.toLowerCase())) {
      throw new CodecError("unsupported", "", `header '${name}' is not allowlisted for operation '${operation.id}'`);
    }
    headers.push([name.toLowerCase(), validateHeaderValue(value)]);
  }
  let bodyText: string | undefined;
  let bodyBytes: Uint8Array | undefined;
  let bodyStream: ReadableStream<Uint8Array> | undefined;
  if (operation.requestBody !== undefined) {
    const raw = operation.requestBody.get(args);
    const bctx = context.child("body");
    const written = (body: EncodedRequestBody): void => {
      bodyBytes = body.bytes;
      bodyText = body.text;
      headers.push(["content-type", body.contentType]);
    };
    if (raw === undefined) {
      if (operation.requestBody.presence === "required") {
        throw new CodecError("missing-required", bctx.path, "request body is required");
      }
    } else if (operation.requestBody.kind === "form") {
      written(named(operation.requestBody.encode, bctx.path)(operation.requestBody, raw, bctx));
    } else if (operation.requestBody.kind === "xml") {
      written(named(operation.requestBody.encode, bctx.path)(operation.requestBody, raw, bctx));
    } else if (operation.requestBody.kind === "binary" && raw instanceof ReadableStream) {
      // Sent as it is read; maxBodyBytes is counted while fetch reads it. Browsers send a stream as text or as nothing, or refuse
      // it, so it is refused before sending wherever fetch is not known to stream a request body (supportsRequestStreams).
      if (!supportsRequestStreams()) {
        throw new CodecError("unsupported", bctx.path, "only Node's fetch streams a request body (Firefox sends a stream as text, Safari as an empty body, Chromium refuses it over HTTP/1.1): pass a Uint8Array");
      }
      if (raw.locked) {
        throw new CodecError("unsupported", bctx.path, "the request body stream is already being read");
      }
      bodyStream = raw as ReadableStream<Uint8Array>;
      headers.push(["content-type", operation.requestBody.mediaType]);
    } else if (operation.requestBody.kind === "binary") {
      if (!(raw instanceof Uint8Array)) {
        throw new CodecError("type-mismatch", bctx.path, "raw request body requires a Uint8Array or a ReadableStream of them");
      }
      if (raw.byteLength > context.limits.maxBodyBytes) {
        throw new RequestLimitError("maxBodyBytes", bctx.path, "raw request body exceeds the byte limit");
      }
      // Snapshot the view before awaiting credentials: later mutation must not change the prepared request.
      bodyBytes = new Uint8Array(raw);
      headers.push(["content-type", operation.requestBody.mediaType]);
    } else {
      let wire;
      if (raw === null) {
        if (!operation.requestBody.nullable) {
          throw new CodecError("null-not-allowed", bctx.path, "request body does not allow null");
        }
        wire = { kind: "null" } as const;
      } else {
        const codec = resolveCodec(operation.requestBody.codec);
        if (codec.encodeRequest === undefined) {
          throw new CodecError("unsupported", bctx.path, `codec '${codec.id}' has no request capability`, codec.id);
        }
        wire = codec.encodeRequest(raw, bctx);
      }
      // The depth and byte limits bound the request as well as the response; the server profile's MaxDepth is part of the
      // contract, so a body the server would refuse is reported here instead of being sent
      const maxDepth = Math.min(context.limits.maxDepth, operation.requestBody.maxDepth ?? Number.POSITIVE_INFINITY);
      const depth = jsonDepth(wire, bctx.path);
      if (depth > maxDepth) {
        throw new RequestLimitError("maxDepth", bctx.path, `request body nests ${depth} containers; the limit is ${maxDepth}`);
      }
      const bytes = withinByteLimit(writeJsonBytes(wire), bctx);
      written({ bytes, contentType: operation.requestBody.mediaType, text: new TextDecoder().decode(bytes) });
    }
  }
  if (operation.method === "GET" || operation.method === "HEAD") {
    if (bodyBytes !== undefined || bodyStream !== undefined) {
      throw new CodecError("unsupported", "", "GET/HEAD requests cannot carry a body");
    }
  }
  const built = operation.routePlan === undefined ? buildUrl(options.baseUrl, operation.route, pathValues, queryEntries)
    : buildPlannedUrl(options.baseUrl, operation.routePlan, pathValues, queryEntries);
  return { url: built.url, encodedPath: built.encodedPath, queryEntries: built.queryEntries, method: operation.method, headers, bodyText, bodyBytes, ...(bodyStream === undefined ? {} : { bodyStream }) };
}

/** The caller's upload stream as fetch reads it, counted: past maxBodyBytes, or when the caller's stream fails, the request fails. */
function countedUpload(source: ReadableStream<Uint8Array>, maxBytes: number) {
  let total = 0;
  let failure: "limit" | "source" | undefined;
  const reader = source.getReader();
  let released = false;
  const release = (): void => {
    released = true;
    discard(() => reader.releaseLock());
  };
  const cancel = (reason?: unknown): void => {
    if (released) { return; }
    discard(() => reader.cancel(reason));
    release();
  };
  let output!: ReadableStreamDefaultController<Uint8Array>;
  const stream = new ReadableStream<Uint8Array>({
    start(controller) { output = controller; },
    async pull(controller) {
      let chunk: ReadableStreamReadResult<Uint8Array>;
      try {
        chunk = await reader.read();
      } catch (error) {
        if (!released) { failure = "source"; release(); controller.error(error); }
        return;
      }
      if (released) { return; }
      if (chunk.done) { release(); controller.close(); return; }
      if (!(chunk.value instanceof Uint8Array)) {
        failure = "source"; controller.error(new TypeError("the request body stream yielded a non-byte chunk")); cancel(); return;
      }
      total += chunk.value.byteLength;
      if (total > maxBytes) {
        failure = "limit"; controller.error(new RangeError("the request body exceeds maxBodyBytes")); cancel(); return;
      }
      controller.enqueue(chunk.value);
    },
    cancel,
  }, { highWaterMark: 0 });
  // A failed fetch or an early response can leave a read pending even when the adapter owns
  // the stream lock. Stop both ends without waiting for the source's cancellation callback.
  const dispose = (): void => {
    if (!released) {
      output.error(new TypeError("the request ended before the upload completed"));
      cancel();
    }
  };
  return { stream, failure: () => failure, dispose };
}

/** A selected response case before decoding: what a hydration envelope carries. */
export interface RawResponse {
  readonly kind: "raw";
  readonly caseId: string;
  readonly status: number;
  readonly mediaType: string | undefined;
  /** Exposed headers of the case only (lowercase names). */
  readonly headers: readonly (readonly [string, string])[];
  readonly bodyKind: "none" | "json" | "text" | "binary" | "sse" | "xml";
  readonly body: Uint8Array;
  readonly metadata: ResponseMetadata;
}

export type RawOutcome = RawResponse | RuntimeFailure;

function codecContextFor(operation: OperationDescriptor, options: ClientOptions, limits: Limits, budget?: ExecutionBudget): CodecContext {
  return createCodecContext({
    ...(operation.profileId === undefined ? {} : { profileId: operation.profileId }),
    limits,
    ...(budget !== undefined ? { deadline: budget.deadline, now: budget.now } : {}),
    ...(options.signal !== undefined ? { signal: options.signal } : {}),
    ...(options.context !== undefined ? { context: options.context } : {}),
  });
}

/**
 * Encodes, sends and selects the response case without decoding the body.
 * The raw case is what SSR hydration envelopes transport; `decodeResponse` turns it into the typed result with the
 * same decoder in every environment. Never throws for classified outcomes.
 */
export async function fetchResponse<TArgs = unknown>(operation: TypedOperation<TArgs>, args: NoInfer<TArgs>, options: ClientOptions, prepared?: PreparedRequest): Promise<RawOutcome> {
  const budget = new ExecutionBudget(resolveLimits(options.limits).timeoutMs, options.signal, options.transport?.now);
  try { return await fetchWithinBudget(operation, args, options, budget, prepared); }
  catch (error) { if (error instanceof BudgetEnded) { return budgetFailure(operation, budget, error); } throw error; }
  finally { budget.dispose(); }
}

function budgetFailure(operation: OperationDescriptor, budget: ExecutionBudget, error: BudgetEnded): RuntimeFailure {
  return error.kind === "cancelled" ? { kind: "cancelled", operationId: operation.id } : { kind: "timeout", operationId: operation.id, timeoutMs: budget.timeoutMs };
}

function contractGuard(operationId: string, options: ClientOptions) {
  const { expectedSemanticHash, semanticHashHeader, semanticHashHeaderPolicy: policy = "if-present" } = options;
  if (policy !== "if-present" && policy !== "required" && policy !== "required-on-success") {
    throw new CodecError("grammar", "/semanticHashHeaderPolicy", "unknown contract header policy");
  }
  if (policy === "if-present" && (expectedSemanticHash === undefined || semanticHashHeader === undefined)) { return undefined; }
  if (typeof expectedSemanticHash !== "string" || !expectedSemanticHash.trim() || typeof semanticHashHeader !== "string") {
    throw new CodecError("grammar", "/expectedSemanticHash", "a contract guard needs expectedSemanticHash and semanticHashHeader");
  }
  const header = validateHeaderToken(semanticHashHeader, "/semanticHashHeader").toLowerCase();
  if (isCredentialResponseHeader(header)) {
    throw new CodecError("grammar", "/semanticHashHeader", "a credential header cannot carry the contract hash");
  }
  return (metadata: ResponseMetadata): ContractMismatch | UnexpectedResponse | undefined => {
    const actualSemanticHash = metadata.headers.find(([name]) => name === header)?.[1];
    if (actualSemanticHash !== undefined) {
      if (actualSemanticHash !== expectedSemanticHash) {
        return { kind: "contract-mismatch", operationId, expectedSemanticHash, actualSemanticHash, metadata };
      }
    } else if (policy === "required" || (policy === "required-on-success" && metadata.status >= 200 && metadata.status < 300)) {
      return { kind: "unexpected-response", operationId, reason: "missing-contract-header", metadata };
    }
    return undefined;
  };
}

/** Classify a preparation error the same way for direct calls and adapters that prepare requests before execution. */
export function requestEncodingFailure(operationId: string, error: CodecError): RuntimeFailure {
  if (error instanceof RequestLimitError) {
    return { kind: "limit-failure", operationId, limit: error.limit };
  }
  if (error.code === "cancelled") {
    return { kind: "cancelled", operationId };
  }
  return { kind: "transport-failure", operationId, reason: "request-encoding", message: `${error.code} at ${error.path}: ${error.message}` };
}

async function fetchWithinBudget(operation: OperationDescriptor, args: unknown, options: ClientOptions, budget: ExecutionBudget, prepared?: PreparedRequest, consumer?: (selected: ResponseCaseDescriptor, metadata: ResponseMetadata) => DownloadSink | undefined, runtimeHeaders: readonly (readonly [string, string])[] = []): Promise<RawOutcome & { readonly streamed?: true }> {
  const limits: Limits = resolveLimits(options.limits);
  budget.check();
  const context = codecContextFor(operation, options, limits, budget);
  let request: PreparedRequest;
  let guard: ReturnType<typeof contractGuard>;
  try {
    guard = contractGuard(operation.id, options);
    request = prepared ?? prepareRequest(operation, args, options, context);
  } catch (error) {
    const codecError = asCodecError(error);
    if (codecError === undefined) { throw error; }
    const failure = requestEncodingFailure(operation.id, codecError);
    if (failure.kind === "cancelled") { budget.check(); }
    return failure;
  }
  // the runtime's own protocol headers (a reconnection's Last-Event-ID), never from the caller's allowlisted ones
  const headers = [...request.headers, ...runtimeHeaders];
  if (options.credentialProvider !== undefined) {
    // names are checked as tokens only: the Nuxt module forwards an incoming cookie during SSR, which Node's fetch sends; a header that
    // cannot be sent is a request-encoding failure like any other argument, never an exception (values never reach the message)
    try {
      for (const [name, value] of await budget.wait(() => options.credentialProvider!(operation))) {
        headers.push([validateHeaderToken(name, "/credentials").toLowerCase(), validateHeaderValue(value, "/credentials/" + name.toLowerCase())]);
      }
    } catch (error) {
      if (error instanceof BudgetEnded) { throw error; }
      // Providers are application code and may put credentials in an exception, including a CodecError.
      return { kind: "transport-failure", operationId: operation.id, reason: "request-encoding", message: "credential provider failed or supplied invalid credential headers" };
    }
  }
  // MVC writes a string as the first of these that a string can be, and JSON is one: the text types go first, which no other value can be
  const acceptable = [...operation.responses.filter((r) => r.body.kind === "text"), ...operation.responses]
    .flatMap((r) => (r.body.kind === "none" ? [] : [r.body.mediaType]));
  if (acceptable.length > 0 && !headers.some(([n]) => n === "accept")) {
    headers.push(["accept", [...new Set(acceptable)].join(", ")]);
  }
  // Another reader can acquire the stream while the credential provider is running.
  if (request.bodyStream?.locked) {
    return { kind: "transport-failure", operationId: operation.id, reason: "request-encoding", message: "the request body stream is already being read" };
  }
  const upload = request.bodyStream === undefined ? undefined : countedUpload(request.bodyStream, limits.maxBodyBytes);
  const outcome = await sendChecked(
    {
      url: request.url,
      method: request.method,
      headers,
      ...(request.bodyBytes !== undefined ? { body: request.bodyBytes } : upload !== undefined ? { body: upload.stream } : {}),
      ...(options.signal !== undefined ? { signal: options.signal } : {}),
      ...(options.credentials !== undefined ? { credentials: options.credentials } : {}),
    },
    { ...options.transport, limits },
    budget,
    consumer === undefined ? undefined : metadata => {
      // Select using headers before any byte reaches application code. JSON errors still use the normal codec path.
      if (operation.method === "HEAD" || metadata.status === 204 || metadata.status === 205 || metadata.status === 304) { return undefined; }
      const media = metadata.mediaType === undefined ? undefined : parseMediaType(metadata.mediaType);
      const cases = operation.responses.filter(c => c.status === metadata.status);
      if (cases.some(c => c.body.kind === "none")) { return undefined; }
      const selected = media === undefined ? undefined : cases.find(c => c.body.kind !== "none" && parseMediaType(c.body.mediaType)?.essence === media.essence);
      if (selected === undefined || (selected.body.kind !== "binary" && !isUtf8OrUnspecified(media!))) { return undefined; }
      return consumer(selected, metadata);
    },
    guard,
  ).finally(() => upload?.dispose());
  // a streamed body that went past the limit, or whose source failed, fails the request with that cause
  if (upload?.failure() === "limit" && outcome.kind !== "cancelled" && outcome.kind !== "timeout") {
    return { kind: "limit-failure", operationId: operation.id, limit: "maxBodyBytes" };
  }
  if (upload?.failure() === "source" && (outcome.kind === "transport-failure" || outcome.kind === "ok")) {
    return { kind: "transport-failure", operationId: operation.id, reason: "network", message: "the request body stream failed" };
  }
  switch (outcome.kind) {
    case "contract-mismatch":
    case "unexpected-response":
      return outcome;
    case "cancelled":
      return { kind: "cancelled", operationId: operation.id };
    case "timeout":
      return { kind: "timeout", operationId: operation.id, timeoutMs: limits.timeoutMs };
    case "limit-failure":
      return { kind: "limit-failure", operationId: operation.id, limit: outcome.limit, metadata: outcome.metadata };
    case "transport-failure":
      return { kind: "transport-failure", operationId: operation.id, reason: outcome.reason, message: outcome.message, ...(outcome.metadata !== undefined ? { metadata: outcome.metadata } : {}), ...("cause" in outcome ? { cause: outcome.cause } : {}) };
    case "ok":
      break;
  }
  const response = outcome.response;
  const raw = options.retainRawBody === true ? { rawBody: response.body } : {};

  const statusCases = operation.responses.filter((r) => r.status === response.status);
  if (statusCases.length === 0) {
    return { kind: "unexpected-response", operationId: operation.id, metadata: response.metadata, reason: "undeclared-status", ...raw };
  }
  const forcedBodyless = operation.method === "HEAD" || response.status === 204 || response.status === 205 || response.status === 304;
  const media = response.mediaType === undefined ? undefined : parseMediaType(response.mediaType);
  const exposed = (c: ResponseCaseDescriptor): (readonly [string, string])[] =>
    exposedResponseHeaders(response.headers, c.exposedHeaders);

  // bodyless case selection: only when the declared case is bodyless
  const bodyless = statusCases.find((c) => c.body.kind === "none");
  if (bodyless !== undefined && (forcedBodyless || response.body.byteLength === 0 || statusCases.length === 1)) {
    if (response.body.byteLength !== 0 && !forcedBodyless) {
      return { kind: "codec-failure", operationId: operation.id, caseId: bodyless.caseId, metadata: response.metadata, code: "unexpected-body", path: "", message: "declared bodyless case received a body", ...raw };
    }
    return { kind: "raw", caseId: bodyless.caseId, status: response.status, mediaType: response.mediaType, headers: exposed(bodyless), bodyKind: "none", body: new Uint8Array(), metadata: response.metadata };
  }
  if (forcedBodyless || media === undefined) {
    return { kind: "unexpected-response", operationId: operation.id, metadata: response.metadata, reason: "undeclared-media", ...raw };
  }
  const selected = statusCases.find((c) => c.body.kind !== "none" && parseMediaType(c.body.mediaType)?.essence === media.essence);
  if (selected === undefined || selected.body.kind === "none") {
    return { kind: "unexpected-response", operationId: operation.id, metadata: response.metadata, reason: "undeclared-media", ...raw };
  }
  if (selected.body.kind !== "binary" && !isUtf8OrUnspecified(media)) {
    return { kind: "codec-failure", operationId: operation.id, caseId: selected.caseId, metadata: response.metadata, code: "charset", path: "", message: "only UTF-8 bodies are supported", ...raw };
  }
  return { kind: "raw", caseId: selected.caseId, status: response.status, mediaType: response.mediaType, headers: exposed(selected), bodyKind: selected.body.kind, body: response.body, metadata: response.metadata, ...(response.streamed === true ? { streamed: true as const } : {}) };
}

/** A stored or caller-supplied response must select the same representation as a live response. */
export function matchesResponseBody(body: ResponseBodyDescriptor, kind: RawResponse["bodyKind"], mediaType: string | undefined): boolean {
  if (body.kind !== kind) { return false; }
  if (body.kind === "none") { return true; }
  const media = mediaType === undefined ? undefined : parseMediaType(mediaType);
  return media !== undefined && media.essence === parseMediaType(body.mediaType)?.essence &&
    (body.kind === "binary" || isUtf8OrUnspecified(media));
}

function nullNotAllowed(operation: OperationDescriptor, selected: ResponseCaseDescriptor, metadata: ResponseMetadata): RuntimeFailure {
  return { kind: "codec-failure", operationId: operation.id, caseId: selected.caseId, metadata, code: "null-not-allowed", path: "", message: "declared case does not allow a null body" };
}

/** Decodes a selected case with the case codec. Failures pass through unchanged. */
export function decodeResponse<TResult extends OperationResult = OperationResult>(operation: TypedOperation<never, TResult>, raw: RawOutcome, options: ClientOptions, budget?: ExecutionBudget): TResult;
export function decodeResponse(operation: OperationDescriptor, raw: RawOutcome, options: ClientOptions, budget?: ExecutionBudget): OperationResult {
  if (raw.kind !== "raw") {
    return raw;
  }
  const limits: Limits = resolveLimits(options.limits);
  const selected = operation.responses.find((c) => c.caseId === raw.caseId);
  if (selected === undefined || raw.status !== selected.status) {
    return { kind: "unexpected-response", operationId: operation.id, metadata: raw.metadata, reason: "undeclared-status" };
  }
  if (!matchesResponseBody(selected.body, raw.bodyKind, raw.mediaType)) {
    return { kind: "unexpected-response", operationId: operation.id, metadata: raw.metadata, reason: "undeclared-media" };
  }
  const context = codecContextFor((selected.body.kind === "json" || selected.body.kind === "sse") && selected.body.profileId !== undefined ? { ...operation, profileId: selected.body.profileId } : operation, options, limits, budget);
  const retained = options.retainRawBody === true ? { rawBody: raw.body } : {};
  // The raw response can also come from a hydration envelope or a caller of this public decoder.
  const headers = exposedResponseHeaders(raw.headers, selected.exposedHeaders);
  if (selected.body.kind === "none") {
    if (raw.body.byteLength !== 0) {
      return { kind: "codec-failure", operationId: operation.id, caseId: selected.caseId, metadata: raw.metadata, code: "unexpected-body", path: "", message: "declared bodyless case received a body", ...retained };
    }
    return { kind: "response", caseId: selected.caseId, status: raw.status, headers };
  }
  try {
    budget?.check();
    if (selected.body.kind === "sse") {
      const data = named(selected.body.decode)(raw.body, event => {
        context.checkpoint();
        return decodeSseEvent(operation, selected, event, raw.metadata, options, budget);
      });
      return { kind: "response", caseId: selected.caseId, status: raw.status, headers, data };
    }
    if (selected.body.kind === "binary") {
      const data = named(selected.body.decode)(raw.body, raw.mediaType!, headers.find(([name]) => name.toLowerCase() === "content-disposition")?.[1]);
      return { kind: "response", caseId: selected.caseId, status: raw.status, headers, data };
    }
    if (selected.body.kind === "text") {
      const text = decodeUtf8Strict(raw.body);
      return { kind: "response", caseId: selected.caseId, status: raw.status, headers, data: text };
    }
    if (selected.body.kind === "xml") {
      const data = named(selected.body.decode)(selected.body, raw.body, context);
      return { kind: "response", caseId: selected.caseId, status: raw.status, headers, data };
    }
    if (raw.body.byteLength === 0) {
      return { kind: "codec-failure", operationId: operation.id, caseId: selected.caseId, metadata: raw.metadata, code: "empty-body", path: "", message: "declared JSON case received an empty body (JSON null is a body)", ...retained };
    }
    const wire = parseJsonBytes(raw.body, { limits, checkpoint: context.checkpoint });
    let data: unknown;
    if (wire.kind === "null" && selected.body.nullable) {
      data = null;
    } else {
      const codec = resolveCodec(selected.body.codec);
      if (wire.kind === "null" && codec.ownsNullToken !== true) {
        return { ...nullNotAllowed(operation, selected, raw.metadata), ...retained };
      }
      if (codec.decodeResponse === undefined) {
        throw new CodecError("unsupported", "", `codec '${codec.id}' has no response capability`, codec.id);
      }
      data = codec.decodeResponse(wire, context);
    }
    return { kind: "response", caseId: selected.caseId, status: raw.status, headers, data };
  } catch (error) {
    if (error instanceof SseDecodeFailure) { return error.failure; }
    if (error instanceof ResponseBodyError) {
      if ("limit" in error.reason) {
        return { kind: "limit-failure", operationId: operation.id, limit: error.reason.limit, metadata: raw.metadata };
      }
      return { kind: "codec-failure", operationId: operation.id, caseId: selected.caseId, metadata: raw.metadata, code: error.reason.code, path: "", message: error.message, ...retained };
    }
    if (error instanceof JsonParseError) {
      if (error.code === "depth-limit" || error.code === "token-limit" || error.code === "number-length-limit") {
        return { kind: "limit-failure", operationId: operation.id, limit: error.code === "depth-limit" ? "maxDepth" : error.code === "token-limit" ? "maxTokens" : "maxNumberCharacters", metadata: raw.metadata };
      }
      return { kind: "codec-failure", operationId: operation.id, caseId: selected.caseId, metadata: raw.metadata, code: error.code, path: "", message: error.message, ...retained };

    }
    const codecError = asCodecError(error);
    if (codecError !== undefined) {
      if (codecError.code === "cancelled") {
        return options.signal?.aborted === true ? { kind: "cancelled", operationId: operation.id } : { kind: "timeout", operationId: operation.id, timeoutMs: limits.timeoutMs };
      }
      if (codecError.code === "number-length-limit") {
        // a number written as text (a dictionary key, a number in a string, XML text) past the limit of a number token: the parser's failure for a token
        return { kind: "limit-failure", operationId: operation.id, limit: "maxNumberCharacters", metadata: raw.metadata };
      }
      return { kind: "codec-failure", operationId: operation.id, caseId: selected.caseId, metadata: raw.metadata, code: codecError.code, path: codecError.path, message: codecError.message, ...retained };
    }
    throw error;
  }
}

/** Container nesting of a JSON value, counted like System.Text.Json's MaxDepth (a scalar is 0, `{}` and `[]` are 1). */
export function jsonDepth(value: JsonValue, path = ""): number {
  const tree = inspectJson(value);
  if ("invalid" in tree) throw new CodecError("type-mismatch", path, "the request codec returned an invalid JSON value");
  return tree.depth;
}

/** Executes one operation end to end: encode → send → case dispatch → decode. Never throws for classified outcomes. */
export async function execute<TArgs = unknown, TResult extends OperationResult = OperationResult>(operation: TypedOperation<TArgs, TResult>, args: NoInfer<TArgs>, options: ClientOptions): Promise<TResult> {
  return (await executeWithRaw(operation, args, options)).result;
}

/**
 * Streams a declared binary response into a caller-owned sink without retaining its chunks.
 * Returns kind:"download" only after EOF and all writes succeed. Declared JSON/text errors are decoded normally.
 * Limits include decompressed bytes and sink time. A failure can leave bytes in the sink; commit only on success.
 */
export async function download<TArgs = unknown>(operation: TypedOperation<TArgs>, args: NoInfer<TArgs>, options: ClientOptions, sink: DownloadSink): Promise<DownloadResult> {
  const budget = new ExecutionBudget(resolveLimits(options.limits).timeoutMs, options.signal, options.transport?.now);
  try {
    const write: DownloadSink = async (chunk, signal) => {
      try { await sink(chunk, signal); } catch (error) { throw new HandlerFailure(error); }
    };
    const raw = await fetchWithinBudget(operation, args, options, budget, undefined, selected => selected.body.kind === "binary" ? write : undefined);
    if (raw.kind === "raw" && raw.bodyKind === "binary" && raw.streamed === true) {
      budget.check();
      const filename = suggestedFileName(raw.headers.find(([name]) => name.toLowerCase() === "content-disposition")?.[1]);
      return { kind: "download", caseId: raw.caseId, status: raw.status, headers: raw.headers, file: { bytesWritten: raw.metadata.bodyBytes, contentType: raw.mediaType!, ...(filename === undefined ? {} : { suggestedFileName: filename }) } };
    }
    const result = decodeResponse(operation, raw, options, budget);
    if (result.kind === "response") { budget.check(); }
    return result;
  } catch (error) { if (error instanceof BudgetEnded) { return budgetFailure(operation, budget, error); } throw error; }
  finally { budget.dispose(); }
}

class SseDecodeFailure extends Error {
  constructor(readonly failure: RuntimeFailure) { super("event data did not match the contract"); }
}

function decodeSseEvent(operation: OperationDescriptor, selected: ResponseCaseDescriptor, event: ServerSentEvent<string>, metadata: ResponseMetadata, options: ClientOptions, budget?: ExecutionBudget): ServerSentEvent<unknown> {
  if (selected.body.kind !== "sse" || selected.body.dataFormat === "text") { return event; }
  const body = selected.body;
  const jsonCase: ResponseCaseDescriptor = { ...selected, body: { ...body, kind: "json", mediaType: "application/json" } };
  // ASP.NET's ServerSentEventsResult writes null data as an empty data field, not the four JSON bytes "null". It writes those bytes
  // for a value that is the JSON null (a JsonElement), so an empty field is never such a value.
  if (event.data === "" && !body.nullable) { throw new SseDecodeFailure(nullNotAllowed(operation, selected, metadata)); }
  const bytes = new TextEncoder().encode(event.data === "" ? "null" : event.data);
  const decoded = decodeResponse({ ...operation, responses: [jsonCase] }, { kind: "raw", caseId: selected.caseId, status: metadata.status, mediaType: "application/json", headers: [], bodyKind: "json", body: bytes, metadata }, { ...options, retainRawBody: false }, budget);
  if (decoded.kind !== "response") { throw new SseDecodeFailure(decoded); }
  return { ...event, data: "data" in decoded ? decoded.data : undefined };
}

/**
 * Receives SSE events as they arrive, awaiting each handler before reading more input. Does not retain events.
 * timeoutMs bounds the whole subscription and maxBodyBytes each connection; each JSON event also uses the codec/parser limits.
 * Events already delivered remain delivered on failure. EOF alone returns kind:"subscription". With `options.reconnect`, a
 * dropped stream of an operation whose server resumes from Last-Event-ID reconnects (see {@link ReconnectOptions}).
 */
export async function subscribe<TEvent = unknown, TArgs = any>(operation: TypedOperation<TArgs, OperationResult, TEvent>, args: NoInfer<TArgs>, options: ClientOptions, onEvent: EventSink<TEvent>): Promise<SubscriptionResult> {
  const reconnect = options.reconnect;
  if (reconnect !== undefined && (!Number.isSafeInteger(reconnect.maxAttempts) || reconnect.maxAttempts < 1
    || reconnect.delayMs !== undefined && !(Number.isFinite(reconnect.delayMs) && reconnect.delayMs >= 0))) {
    throw new TypeError("reconnect.maxAttempts must be a positive integer and reconnect.delayMs a non-negative number of milliseconds");
  }
  const resumable = reconnect !== undefined && operation.responses.some(r => r.body.kind === "sse" && r.body.resume === "last-event-id");
  const budget = new ExecutionBudget(resolveLimits(options.limits).timeoutMs, options.signal, options.transport?.now);
  let eventsReceived = 0;
  let reconnections = 0;
  let attempts = 0;
  let lastEventId = "";
  // a reconnection resumes after Last-Event-ID: exact only when the last delivered event named that id itself
  let resumesExactly = true;
  let resumeHeaders: readonly (readonly [string, string])[] = [];
  const headerBytes = sendsHeaderBytes();
  let delayMs = reconnect?.delayMs ?? 3000;
  try {
    for (;;) {
      const parser = new SseParser(lastEventId);
      let failure: RuntimeFailure | undefined;
      let selectedCase: ResponseCaseDescriptor | undefined;
      let streamMetadata: ResponseMetadata | undefined;
      const parseFailure = (error: unknown): void => {
        if (error instanceof SseDecodeFailure) { failure = error.failure; }
        else if (error instanceof JsonParseError && selectedCase !== undefined && streamMetadata !== undefined) {
          failure = { kind: "codec-failure", operationId: operation.id, caseId: selectedCase.caseId, metadata: streamMetadata, code: error.code, path: "", message: error.message };
        }
      };
      const raw = await fetchWithinBudget(operation, args, options, budget, undefined, (selected, metadata) => {
        if (selected.body.kind !== "sse") { return undefined; }
        selectedCase = selected;
        streamMetadata = metadata;
        return async (chunk, signal) => {
          streamMetadata = { ...metadata, bodyBytes: streamMetadata!.bodyBytes + chunk.byteLength };
          const iterator = parser.push(chunk);
          for (;;) {
            let event: ServerSentEvent<unknown>;
            try {
              budget.check();
              const next = iterator.next();
              if (next.done) { break; }
              event = decodeSseEvent(operation, selected, next.value, streamMetadata, options, budget);
            } catch (error) { parseFailure(error); throw error; }
            // Handler errors are deliberately outside the codec catch: the caller gets its own error back.
            try { await onEvent(event as ServerSentEvent<TEvent>, signal); }
            catch (error) { throw new HandlerFailure(error); }
            eventsReceived++;
            attempts = 0;
            lastEventId = event.id;
            resumesExactly = parser.lastHadOwnId;
          }
        };
      }, resumeHeaders);
      if (failure !== undefined) { return failure; }
      if (raw.kind === "raw" && raw.bodyKind === "sse" && raw.streamed === true) {
        try { parser.finish(); } catch (error) { parseFailure(error); if (failure !== undefined) { return failure; } throw error; }
        budget.check();
        return { kind: "subscription", caseId: raw.caseId, status: raw.status, headers: raw.headers, eventsReceived, reconnections };
      }
      // only a dropped connection reconnects, never a handler error, an HTTP answer or a limit, and only where nothing arrives twice
      // A failed read can also belong to the body of an HTTP error or an unrelated response.
      const readingResumableStream = selectedCase?.body.kind === "sse" && selectedCase.body.resume === "last-event-id" && selectedCase.status < 400;
      if (resumable && raw.kind === "transport-failure" && (raw.reason === "network" || (raw.reason === "read" && readingResumableStream))
        && attempts < reconnect!.maxAttempts && (eventsReceived === 0 || lastEventId !== "" && resumesExactly)) {
        // the header names the id by its UTF-8 bytes; an id it cannot carry as it is would resume after another one, so the drop stands
        const header = lastEventIdHeader(lastEventId, headerBytes);
        if ("unsendable" in header) {
          return { ...raw, message: `${raw.message}; not resumed: the id of the last event ${header.unsendable}` };
        }
        resumeHeaders = header.value === "" ? [] : [["last-event-id", header.value]];
        attempts++;
        reconnections++;
        if (parser.retryMilliseconds !== undefined) { delayMs = Number(parser.retryMilliseconds); }
        // The subscription deadline is at most this long. Larger timers can fire immediately.
        const wait = Math.min(delayMs, 2_147_483_647);
        await budget.wait(() => new Promise<void>(resolve => {
          const done = (): void => { clearTimeout(timer); budget.signal.removeEventListener("abort", done); resolve(); };
          const timer = setTimeout(done, wait);
          budget.signal.addEventListener("abort", done, { once: true });
        }));
        continue;
      }
      return decodeResponse(operation, raw, options, budget);
    }
  } catch (error) { if (error instanceof BudgetEnded) { return budgetFailure(operation, budget, error); } throw error; }
  finally { budget.dispose(); }
}

/** The Explorer and SSR adapter share the same bounded execution, retaining raw bytes only for their own redaction/envelope handling. */
export async function executeWithRaw<TArgs = unknown, TResult extends OperationResult = OperationResult>(operation: TypedOperation<TArgs, TResult>, args: NoInfer<TArgs>, options: ClientOptions, prepared?: PreparedRequest): Promise<{ readonly raw: RawOutcome; readonly result: TResult }> {
  const budget = new ExecutionBudget(resolveLimits(options.limits).timeoutMs, options.signal, options.transport?.now);
  try {
    const raw = await fetchWithinBudget(operation, args, options, budget, prepared);
    const result = decodeResponse(operation, raw, options, budget);
    if (result.kind === "response") { budget.check(); }
    // Never give the envelope adapter a raw success if decoding failed or exceeded the shared deadline.
    return { raw: result.kind === "response" ? raw : result, result };
  } catch (error) {
    if (!(error instanceof BudgetEnded)) { throw error; }
    const failure = budgetFailure(operation, budget, error);
    return { raw: failure, result: failure as TResult }; // the result of every operation includes the failures of the runtime
  } finally { budget.dispose(); }
}
