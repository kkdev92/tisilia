import { describe, expect, it, vi } from "vitest";
import { decodeEventsResponse, SseParser } from "../src/http/sse.js";
import { execute, subscribe, type OperationDescriptor } from "../src/http/client.js";
import { AdapterFailure } from "../src/http/adapterFailure.js";
import { scalarCodec } from "../src/codec/scalars.js";
import { createHydrationEnvelope } from "../src/hydration.js";

const encoder = new TextEncoder();
const operation: OperationDescriptor = {
  id: "events", method: "GET", route: "/events", parameters: [], requestExecution: "browser-allowed", requestHeaderAllowlist: [],
  responses: [
    { caseId: "events.ok", status: 200, body: { kind: "sse", decode: decodeEventsResponse, mediaType: "text/event-stream", dataFormat: "json", codec: scalarCodec("int64"), nullable: true }, hydration: "server-only", exposedHeaders: [] },
    { caseId: "events.error", status: 400, body: { kind: "json", mediaType: "application/json", codec: scalarCodec("string"), nullable: false }, hydration: "browser-safe", exposedHeaders: [] },
  ],
};
const options = (text: string, headers: Record<string, string> = { "content-type": "text/event-stream" }, status = 200) => ({ baseUrl: "http://api.test", transport: { fetch: async () => new Response(text, { headers, status }) } });

describe("server-sent events", () => {
  it("never puts SSE bytes in a hydration envelope, even with a forged browser-safe descriptor", () => {
    const op = { ...operation, responses: operation.responses.map(r => ({ ...r, hydration: "browser-safe" as const })) };
    const bytes = encoder.encode("data: SECRET\n\n");
    const envelope = createHydrationEnvelope(op, { kind: "raw", caseId: "events.ok", status: 200, mediaType: "text/event-stream", bodyKind: "sse", body: bytes, headers: [], metadata: { status: 200, mediaType: "text/event-stream", bodyBytes: bytes.length, headers: [] } }, { semanticHash: "hash", operationId: "events", scopeNonce: "scope", requestIdentity: "identity" });
    expect(envelope).toMatchObject({ kind: "failure", code: "server-only" }); expect(JSON.stringify(envelope)).not.toContain("SECRET");
  });
  it("parses BOM, UTF-8, CR/LF/CRLF, comments, fields, ID and retry state at every byte boundary", () => {
    const bytes = encoder.encode("\ufeff: comment\rid: first\r\nretry: 9007199254740993\ndata: 日本😀\rdata: two\nevent: update\r\n\r\nid: bad\0id\ndata:\n\nid\nretry: no\nevent:\ndata: tail\n\ndata: unfinished");
    for (let split = 0; split <= bytes.length; split++) {
      const p = new SseParser();
      const events = [...p.push(bytes.subarray(0, split)), ...p.push(bytes.subarray(split))];
      p.finish();
      expect(events).toEqual([
        { data: "日本😀\ntwo", event: "update", id: "first", retryMilliseconds: "9007199254740993" },
        { data: "", event: "message", id: "first", retryMilliseconds: "9007199254740993" },
        { data: "tail", event: "message", id: "", retryMilliseconds: "9007199254740993" },
      ]);
    }
    const p = new SseParser();
    expect([...bytes].flatMap(b => [...p.push(new Uint8Array([b]))])).toHaveLength(3);
    p.finish();
  });

  it("uses the same exact-number decoder for buffered calls and subscriptions, including .NET's empty null", async () => {
    const text = "data: 9007199254740993\n\ndata:\n\n";
    const buffered = await execute(operation, {}, options(text));
    expect(buffered).toMatchObject({ kind: "response", data: [{ data: 9007199254740993n }, { data: null }] });
    // an event of any JSON has the JSON null as its value
    const anyJson: OperationDescriptor = { ...operation, responses: [{ ...operation.responses[0]!, body: { kind: "sse", decode: decodeEventsResponse, mediaType: "text/event-stream", dataFormat: "json", codec: scalarCodec("json-value"), nullable: false } }] };
    expect(await execute(anyJson, {}, options("data: null\n\n"))).toMatchObject({ kind: "response", data: [{ data: { kind: "null" } }] });
    expect(await execute(anyJson, {}, options("data:\n\n"))).toMatchObject({ kind: "codec-failure", caseId: "events.ok", code: "null-not-allowed", path: "" });
    const events: unknown[] = [];
    expect(await subscribe(operation, {}, options(text), e => { events.push(e); })).toMatchObject({ kind: "subscription", eventsReceived: 2 });
    expect(events).toEqual("data" in buffered ? buffered.data : undefined);
  });

  it("delivers before EOF and awaits the event handler before reading again", async () => {
    let release!: () => void;
    const blocked = new Promise<void>(r => { release = r; });
    let entered!: () => void;
    const first = new Promise<void>(r => { entered = r; });
    let reads = 0;
    const stream = new ReadableStream<Uint8Array>({ pull(c) { if (++reads <= 2) { c.enqueue(encoder.encode(`data: ${reads}\n\n`)); } else { c.close(); } } }, { highWaterMark: 0 });
    const events: unknown[] = [];
    const pending = subscribe(operation, {}, { baseUrl: "http://api.test", transport: { fetch: async () => new Response(stream, { headers: { "content-type": "text/event-stream" } }) } }, async e => {
      events.push(e.data);
      if (events.length === 1) { entered(); await blocked; }
    });
    await first; expect(events).toEqual([1n]); expect(reads).toBe(1);
    release(); expect(await pending).toMatchObject({ kind: "subscription", eventsReceived: 2 });
    expect(events).toEqual([1n, 2n]);
  });

  it.each(["timeout", "cancelled", "throw"] as const)("bounds handlers and sanitizes %s", async mode => {
    const abort = new AbortController(); const cancel = vi.fn();
    const stream = new ReadableStream<Uint8Array>({ pull(c) { c.enqueue(encoder.encode("data: 1\n\n")); }, cancel }, { highWaterMark: 0 });
    // a clock that stands still: only the timer ends the call, and it cannot fire before the handler holds it, however slow the machine
    const transport = { now: () => 0, fetch: async () => new Response(stream, { headers: { "content-type": "text/event-stream" } }) };
    const result = await subscribe(operation, {}, { baseUrl: "http://api.test", signal: abort.signal, limits: { timeoutMs: 30 }, transport }, async () => {
      if (mode === "throw") { throw new Error("SECRET token"); }
      if (mode === "cancelled") { abort.abort(); }
      await new Promise<void>(() => {});
    });
    expect(result.kind).toBe(mode === "throw" ? "transport-failure" : mode);
    expect(JSON.stringify(result)).not.toContain("SECRET"); expect(cancel).toHaveBeenCalledOnce();
  });

  it("gives back what an event handler threw, and tells it from a connection that broke", async () => {
    const own = new Error("SECRET of the page");
    for (const thrown of [own, "a string", undefined, new AdapterFailure(own)]) {
      for (const handler of [() => { throw thrown; }, async () => { await Promise.resolve(); throw thrown; }]) {
        const result = await subscribe(operation, {}, options("data: 1\n\ndata: 2\n\n"), handler);
        expect(result).toMatchObject({ kind: "transport-failure", operationId: "events", reason: "handler", metadata: { status: 200 } });
        expect(result.kind === "transport-failure" && "cause" in result ? [result.cause] : []).toEqual([thrown]);
        expect(result.kind === "transport-failure" ? result.message : "").toBe("the event handler or the download sink threw");
      }
    }
    // the stream breaks after an event that the handler took
    let pulls = 0;
    const broken = new ReadableStream<Uint8Array>({ pull(c) { if (++pulls === 1) { c.enqueue(encoder.encode("data: 1\n\n")); } else { c.error(own); } } }, { highWaterMark: 0 });
    const events: unknown[] = [];
    const result = await subscribe(operation, {}, { baseUrl: "http://api.test", transport: { fetch: async () => new Response(broken, { headers: { "content-type": "text/event-stream" } }) } }, e => { events.push(e.data); });
    expect(events).toEqual([1n]);
    expect(result).toMatchObject({ kind: "transport-failure", reason: "read" });
    expect("cause" in result).toBe(false);
  });

  it("delivers a complete event before a UTF-8 error regardless of the chunk boundary", () => {
    for (const end of ["\n", "\r", "\r\n"]) {
      const bytes = new Uint8Array([...encoder.encode("data: café" + end + end + "data: "), 0xc3, 0xff]);
      for (let split = 0; split <= bytes.length; split++) {
        const parser = new SseParser();
        const received: string[] = [];
        expect(() => {
          for (const chunk of [bytes.subarray(0, split), bytes.subarray(split)]) {
            for (const event of parser.push(chunk)) { received.push(event.data); }
          }
        }).toThrow("not valid UTF-8");
        expect(received).toEqual(["café"]);
      }
    }
  });

  it("classifies malformed event data, UTF-8, and JSON/connection limits", async () => {
    expect(await subscribe(operation, {}, options("data: SECRET\n\n"), () => {})).toMatchObject({ kind: "codec-failure", code: "unexpected-token" });
    expect(await subscribe(operation, {}, { ...options("data: 1\n\n"), limits: { maxBodyBytes: 3 } }, () => {})).toMatchObject({ kind: "limit-failure", limit: "maxBodyBytes" });
    expect(await subscribe(operation, {}, { ...options("data: 123\n\n"), limits: { maxNumberCharacters: 2 } }, () => {})).toMatchObject({ kind: "limit-failure", limit: "maxNumberCharacters" });
    // a number the event writes in a string is held to the same limit
    const inText: OperationDescriptor = { ...operation, responses: [{ ...operation.responses[0]!, body: { kind: "sse", decode: decodeEventsResponse, mediaType: "text/event-stream", dataFormat: "json", codec: scalarCodec("int64", { numbers: { readFromString: true, writeAsString: true, namedLiterals: false } }), nullable: true } }] };
    expect(await subscribe(inText, {}, { ...options('data: "12"\n\n'), limits: { maxNumberCharacters: 2 } }, () => {})).toMatchObject({ kind: "subscription", eventsReceived: 1 });
    expect(await subscribe(inText, {}, { ...options('data: "123"\n\n'), limits: { maxNumberCharacters: 2 } }, () => {})).toMatchObject({ kind: "limit-failure", limit: "maxNumberCharacters" });
    const truncated = { baseUrl: "http://api.test", transport: { fetch: async () => new Response(new Uint8Array([0xc3]), { headers: { "content-type": "text/event-stream" } }) } };
    expect(await subscribe(operation, {}, truncated, () => {})).toMatchObject({ kind: "codec-failure", code: "invalid-utf8" });
    expect(await execute(operation, {}, truncated)).toMatchObject({ kind: "codec-failure", code: "invalid-utf8" });
  });

  it("cancels an open stream as soon as the header fails the guard, without waiting for an event", async () => {
    const cancel = vi.fn();
    const sink = vi.fn();
    const fetch = vi.fn(async () => new Response(new ReadableStream({ cancel }), {
      headers: { "content-type": "text/event-stream", "x-contract": "old" },
    }));
    const result = await subscribe(operation, {}, {
      baseUrl: "http://api.test", expectedSemanticHash: "current", semanticHashHeader: "x-contract",
      transport: { fetch }, limits: { timeoutMs: 500 }, reconnect: { maxAttempts: 3 },
    }, sink);
    expect(result).toMatchObject({ kind: "contract-mismatch", actualSemanticHash: "old", metadata: { bodyBytes: 0 } });
    expect(fetch).toHaveBeenCalledOnce();
    expect(cancel).toHaveBeenCalledOnce();
    expect(sink).not.toHaveBeenCalled();
  });

  it("checks status, media, charset, and contract guard before any handler receives data; decodes errors", async () => {
    const sink = vi.fn();
    expect(await subscribe(operation, {}, options('"no"', { "content-type": "application/json" }, 400), sink)).toMatchObject({ kind: "response", data: "no" });
    expect(await subscribe(operation, {}, options("data: 1\n\n", { "content-type": "text/event-stream; charset=latin1" }), sink)).toMatchObject({ kind: "codec-failure", code: "charset" });
    expect(await subscribe(operation, {}, options("data: 1\n\n", undefined, 201), sink)).toMatchObject({ kind: "unexpected-response" });
    expect(await subscribe(operation, {}, { ...options("data: 1\n\n", { "content-type": "text/event-stream", "x-contract": "other" } as Record<string, string>), expectedSemanticHash: "expected", semanticHashHeader: "x-contract" }, sink)).toMatchObject({ kind: "contract-mismatch" });
    expect(sink).not.toHaveBeenCalled();
  });
});

describe("reconnecting a dropped event stream", () => {
  const resumable: OperationDescriptor = { ...operation, responses: [{ ...operation.responses[0]!, body: { ...(operation.responses[0]!.body as object), resume: "last-event-id" } as never }, operation.responses[1]!] };
  // a stream that sends its text, then drops the connection
  const dropping = (text: string) => { let sent = false; return new ReadableStream<Uint8Array>({ pull(c) { if (sent) { c.error(new TypeError("terminated")); } else { sent = true; c.enqueue(encoder.encode(text)); } } }); };
  const connections = (...bodies: (string | ReadableStream<Uint8Array> | Error)[]) => {
    const lastEventIds: (string | null)[] = [];
    const fetch = vi.fn<typeof globalThis.fetch>(async (_url, init) => {
      lastEventIds.push(new Headers(init?.headers).get("last-event-id"));
      const body = bodies.shift();
      if (body instanceof Error) { throw body; }
      return new Response(body ?? "", { headers: { "content-type": "text/event-stream" } });
    });
    return { fetch, lastEventIds };
  };
  const collect = () => { const data: unknown[] = []; return { data, sink: (e: { data: unknown }) => { data.push(e.data); } }; };

  it.each([[400, "application/json"], [503, "text/event-stream"], [200, "text/plain"]] as const)(
    "never reconnects when the body of a non-event response drops (%i %s)", async (status, media) => {
      const fetch = vi.fn<typeof globalThis.fetch>()
        .mockResolvedValueOnce(new Response(dropping("incomplete"), { status, headers: { "content-type": media } }))
        .mockResolvedValueOnce(new Response("data: 2\n\n", { headers: { "content-type": "text/event-stream" } }));
      const { data, sink } = collect();
      const result = await subscribe(resumable, {}, {
        baseUrl: "http://api.test", transport: { fetch }, reconnect: { maxAttempts: 1, delayMs: 0 },
      }, sink);
      expect(result).toMatchObject({ kind: "transport-failure", reason: "read", metadata: { status } });
      expect(fetch).toHaveBeenCalledTimes(1);
      expect(data).toEqual([]);
    },
  );

  it("reconnects after the server's retry with Last-Event-ID and delivers every event once", async () => {
    const { fetch, lastEventIds } = connections(dropping("retry: 5\nid: 1\ndata: 1\n\nid: 2\ndata: 2\n\n"), "id: 3\ndata: 3\n\n");
    const { data, sink } = collect();
    const result = await subscribe(resumable, {}, { baseUrl: "http://api.test", transport: { fetch }, reconnect: { maxAttempts: 2, delayMs: 60_000 } }, sink);
    expect(result).toMatchObject({ kind: "subscription", eventsReceived: 3, reconnections: 1 });
    expect(data).toEqual([1n, 2n, 3n]);
    expect(lastEventIds).toEqual([null, "2"]);
  });

  it.each(["retry: 7\n", "retry: 7\r\n\r\nretry: invalid\n", "retry: 7\rretry: 800"])(
    "uses the last complete retry field even without a data event: %j", async text => {
      vi.useFakeTimers();
      try {
        const { fetch, lastEventIds } = connections(dropping("id: 1\ndata: 1\n\n" + text), "id: 2\ndata: 2\n\n");
        const { data, sink } = collect();
        const pending = subscribe(resumable, {}, {
          baseUrl: "http://api.test", transport: { fetch }, limits: { timeoutMs: 100 }, reconnect: { maxAttempts: 1, delayMs: 200 },
        }, sink);
        await vi.advanceTimersByTimeAsync(6);
        expect(fetch).toHaveBeenCalledOnce();
        await vi.advanceTimersByTimeAsync(1);
        expect(fetch).toHaveBeenCalledTimes(2);
        expect(await pending).toMatchObject({ kind: "subscription", eventsReceived: 2 });
        expect(data).toEqual([1n, 2n]);
        expect(lastEventIds).toEqual([null, "1"]);
      } finally { vi.useRealTimers(); }
    },
  );

  it("does not reconnect immediately when a configured delay exceeds the timer range", async () => {
    vi.useFakeTimers();
    try {
      const { fetch } = connections(dropping(""), "id: 1\ndata: 1\n\n");
      const pending = subscribe(resumable, {}, {
        baseUrl: "http://api.test", transport: { fetch }, limits: { timeoutMs: 100 }, reconnect: { maxAttempts: 1, delayMs: 2 ** 31 },
      }, () => {});
      await vi.advanceTimersByTimeAsync(100);
      expect(await pending).toMatchObject({ kind: "timeout" });
      expect(fetch).toHaveBeenCalledOnce();
    } finally { vi.useRealTimers(); }
  });

  // the bytes fetch sends for a header value: one for each character
  const sent = (value: string | null) => value === null ? null : Array.from(value, c => c.charCodeAt(0).toString(16).padStart(2, "0")).join(" ");

  it.each([
    ["in Latin-1", 0xe9, "c3 a9"],
    ["beyond Latin-1", 0x3042, "e3 81 82"],
    ["beyond the Basic Multilingual Plane", 0x1f600, "f0 9f 98 80"],
  ])("sends an event id %s as its UTF-8 bytes", async (_where, codePoint, utf8) => {
    const { fetch, lastEventIds } = connections(dropping(`id: ${String.fromCodePoint(codePoint)}2\ndata: 2\n\n`), "id: 3\ndata: 3\n\n");
    const { data, sink } = collect();
    const result = await subscribe(resumable, {}, { baseUrl: "http://api.test", transport: { fetch }, reconnect: { maxAttempts: 2, delayMs: 1 } }, sink);
    expect(result).toMatchObject({ kind: "subscription", eventsReceived: 2, reconnections: 1 });
    expect(data).toEqual([2n, 3n]);
    expect(lastEventIds.map(sent)).toEqual([null, utf8 + " 32"]);
  });

  it("does not reconnect after an id that no header carries as it is, and says so", async () => {
    // a control character or DEL, which is not sent, and a space or a tab at either end, which is sent without it: another id
    const control = String.fromCharCode(0x01);
    const del = String.fromCharCode(0x7f);
    for (const id of [`a${control}b`, `a${del}`, " a", "a ", "\ta", "a\t"]) {
      const { fetch } = connections(dropping(`id: ${id}\ndata: 1\n\n`), "id: 9\ndata: 9\n\n");
      const { data, sink } = collect();
      const result = await subscribe(resumable, {}, { baseUrl: "http://api.test", transport: { fetch }, reconnect: { maxAttempts: 2, delayMs: 1 } }, sink);
      expect(result).toMatchObject({ kind: "transport-failure", reason: "read", message: "the response body could not be read; not resumed: the id of the last event has a control character, or a space or a tab at either end, which Last-Event-ID does not carry" });
      expect(data).toEqual([1n]);
      expect(fetch).toHaveBeenCalledTimes(1);
    }
    // a tab or a space inside the id is sent as it is
    const inside = connections(dropping("id: a\tb c\ndata: 1\n\n"), "id: 2\ndata: 2\n\n");
    expect(await subscribe(resumable, {}, { baseUrl: "http://api.test", transport: { fetch: inside.fetch }, reconnect: { maxAttempts: 2, delayMs: 1 } }, collect().sink)).toMatchObject({ kind: "subscription", reconnections: 1 });
    expect(inside.lastEventIds.map(sent)).toEqual([null, "61 09 62 20 63"]);
  });

  it("in a browser, reconnects after an ASCII id and not after one outside ASCII, which browsers do not send alike", async () => {
    // a browser for the subscription: where it runs is read once, as the subscription starts
    const inBrowser = (start: () => ReturnType<typeof subscribe>) => {
      const node = Object.getOwnPropertyDescriptor(globalThis, "process")!;
      Object.defineProperty(globalThis, "process", { value: undefined, configurable: true, writable: true });
      try { return start(); } finally { Object.defineProperty(globalThis, "process", node); }
    };
    const ascii = connections(dropping("id: a-1\ndata: 1\n\n"), "id: a-2\ndata: 2\n\n");
    expect(await inBrowser(() => subscribe(resumable, {}, { baseUrl: "http://api.test", transport: { fetch: ascii.fetch }, reconnect: { maxAttempts: 2, delayMs: 1 } }, collect().sink))).toMatchObject({ kind: "subscription", eventsReceived: 2, reconnections: 1 });
    expect(ascii.lastEventIds).toEqual([null, "a-1"]);
    for (const codePoint of [0xe9, 0x3042, 0x1f600]) {
      const { fetch } = connections(dropping(`id: ${String.fromCodePoint(codePoint)}1\ndata: 1\n\n`), "id: 9\ndata: 9\n\n");
      const { data, sink } = collect();
      const result = await inBrowser(() => subscribe(resumable, {}, { baseUrl: "http://api.test", transport: { fetch }, reconnect: { maxAttempts: 2, delayMs: 1 } }, sink));
      expect(result).toMatchObject({ kind: "transport-failure", reason: "read", message: "the response body could not be read; not resumed: the id of the last event is outside ASCII, which browsers do not send alike in Last-Event-ID" });
      expect(data).toEqual([1n]);
      expect(fetch).toHaveBeenCalledTimes(1);
    }
  });

  it("reconnects before any event without Last-Event-ID, and gives up after maxAttempts in a row", async () => {
    const { fetch, lastEventIds } = connections(new TypeError("connect refused"), "id: 1\ndata: 1\n\n");
    const { data, sink } = collect();
    expect(await subscribe(resumable, {}, { baseUrl: "http://api.test", transport: { fetch }, reconnect: { maxAttempts: 1, delayMs: 1 } }, sink)).toMatchObject({ kind: "subscription", reconnections: 1 });
    expect(data).toEqual([1n]);
    expect(lastEventIds).toEqual([null, null]);
    const refused = connections(new TypeError("a"), new TypeError("b"), new TypeError("c"));
    expect(await subscribe(resumable, {}, { baseUrl: "http://api.test", transport: { fetch: refused.fetch }, reconnect: { maxAttempts: 2, delayMs: 1 } }, sink)).toMatchObject({ kind: "transport-failure", reason: "network" });
    expect(refused.fetch).toHaveBeenCalledTimes(3);
  });

  it("does not reconnect where an event could arrive twice, or without both the declaration and the option", async () => {
    // the last delivered event carried an earlier id: resuming after it would send the event again
    const inherited = connections(dropping("id: 1\ndata: 1\n\ndata: 2\n\n"), "id: 3\ndata: 3\n\n");
    expect(await subscribe(resumable, {}, { baseUrl: "http://api.test", transport: { fetch: inherited.fetch }, reconnect: { maxAttempts: 3, delayMs: 1 } }, collect().sink)).toMatchObject({ kind: "transport-failure", reason: "read" });
    expect(inherited.fetch).toHaveBeenCalledTimes(1);
    // events without any id cannot be resumed after
    const anonymous = connections(dropping("data: 1\n\n"), "data: 2\n\n");
    expect(await subscribe(resumable, {}, { baseUrl: "http://api.test", transport: { fetch: anonymous.fetch }, reconnect: { maxAttempts: 3, delayMs: 1 } }, collect().sink)).toMatchObject({ kind: "transport-failure" });
    expect(anonymous.fetch).toHaveBeenCalledTimes(1);
    const undeclared = connections(dropping("id: 1\ndata: 1\n\n"), "id: 2\ndata: 2\n\n");
    expect(await subscribe(operation, {}, { baseUrl: "http://api.test", transport: { fetch: undeclared.fetch }, reconnect: { maxAttempts: 3, delayMs: 1 } }, collect().sink)).toMatchObject({ kind: "transport-failure" });
    const notAsked = connections(dropping("id: 1\ndata: 1\n\n"), "id: 2\ndata: 2\n\n");
    expect(await subscribe(resumable, {}, { baseUrl: "http://api.test", transport: { fetch: notAsked.fetch } }, collect().sink)).toMatchObject({ kind: "transport-failure" });
    expect([undeclared.fetch.mock.calls.length, notAsked.fetch.mock.calls.length]).toEqual([1, 1]);
  });

  it("ends at EOF and on a handler error without reconnecting, and checks its options", async () => {
    const eof = connections("id: 1\ndata: 1\n\n", "id: 2\ndata: 2\n\n");
    expect(await subscribe(resumable, {}, { baseUrl: "http://api.test", transport: { fetch: eof.fetch }, reconnect: { maxAttempts: 3, delayMs: 1 } }, collect().sink)).toMatchObject({ kind: "subscription", eventsReceived: 1, reconnections: 0 });
    expect(eof.fetch).toHaveBeenCalledTimes(1);
    const failing = connections("id: 1\ndata: 1\n\nid: 2\ndata: 2\n\n", "id: 3\ndata: 3\n\n");
    expect(await subscribe(resumable, {}, { baseUrl: "http://api.test", transport: { fetch: failing.fetch }, reconnect: { maxAttempts: 3, delayMs: 1 } }, () => { throw new Error("handler"); })).toMatchObject({ kind: "transport-failure", reason: "handler" });
    expect(failing.fetch).toHaveBeenCalledTimes(1);
    for (const reconnect of [{ maxAttempts: 0 }, { maxAttempts: 1.5 }, { maxAttempts: 1, delayMs: -1 }, { maxAttempts: 1, delayMs: Number.NaN }]) {
      await expect(subscribe(resumable, {}, { baseUrl: "http://api.test", reconnect }, collect().sink)).rejects.toThrow(TypeError);
    }
  });
});

describe("event IDs across connections", () => {
  it("continues the last event ID of the connection before, and tells an event's own id from an inherited one", () => {
    const p = new SseParser("7");
    const events = [...p.push(encoder.encode("data: a\n\nid: 8\ndata: b\n\n"))];
    expect(events.map(e => e.id)).toEqual(["7", "8"]);
    expect(p.lastHadOwnId).toBe(true);
    [...p.push(encoder.encode("data: c\n\n"))];
    expect(p.lastHadOwnId).toBe(false);
  });
});
