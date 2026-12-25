import { describe, expect, it, vi } from "vitest";
import { download, execute, type OperationDescriptor } from "../src/http/client.js";
import { decodeFileResponse } from "../src/http/filename.js";
import { scalarCodec } from "../src/codec/scalars.js";

const operation: OperationDescriptor = {
  id: "file", method: "GET", route: "/file", parameters: [], requestExecution: "browser-allowed", requestHeaderAllowlist: [],
  responses: [
    { caseId: "file.ok", status: 200, body: { kind: "binary", decode: decodeFileResponse, mediaType: "application/octet-stream" }, hydration: "server-only", exposedHeaders: ["content-disposition"] },
    { caseId: "file.error", status: 400, body: { kind: "json", mediaType: "application/json", codec: scalarCodec("string"), nullable: false }, hydration: "browser-safe", exposedHeaders: [] },
  ],
};
const options = { baseUrl: "http://api.test" };
const headers = { "content-type": "application/octet-stream", "content-disposition": 'attachment; filename="report.bin"' };

describe("streaming finite downloads", () => {
  // A custom fetch adapter can fill one scratch view on each pull. Only the range returned
  // by that read belongs to the response; neither reuse nor a later write can change it.
  function reusedView(pieces: number[][]) {
    const buffer = new Uint8Array(8).fill(255);
    let index = 0;
    const stream = new ReadableStream<Uint8Array>({
      pull(controller) {
        const piece = pieces[index++];
        if (piece === undefined) {
          controller.close();
          return;
        }
        buffer.set(piece, 1);
        controller.enqueue(buffer.subarray(1, 1 + piece.length));
      },
    }, { highWaterMark: 0 });
    return { buffer, transport: { fetch: async () => new Response(stream, { headers }) } };
  }

  it.each([
    { pieces: [[1, 2, 3]] },
    { pieces: [[1], [2], [3]] },
    { pieces: [[1, 2], [], [3]] },
  ])("preserves buffered bytes across reads and after completion ($pieces)", async ({ pieces }) => {
    const { buffer, transport } = reusedView(pieces);
    const result = await execute(operation, {}, { ...options, transport });
    expect(result).toMatchObject({ kind: "response", data: { bytes: new Uint8Array([1, 2, 3]) } });
    buffer.fill(0);
    expect(result).toMatchObject({ data: { bytes: new Uint8Array([1, 2, 3]) } });
  });

  it("allows a download sink to keep the delivered chunks when an adapter reuses its buffer", async () => {
    const { buffer, transport } = reusedView([[1, 2], [3]]);
    const writes: Uint8Array[] = [];
    const result = await download(operation, {}, { ...options, transport }, chunk => { writes.push(chunk); });
    expect(result).toMatchObject({ kind: "download", file: { bytesWritten: 3 } });
    buffer.fill(0);
    expect(writes.map(chunk => [...chunk])).toEqual([[1, 2], [3]]);
  });

  it("delivers bytes incrementally, awaits each write, and returns metadata without a buffer", async () => {
    let release!: () => void;
    const blocked = new Promise<void>(resolve => { release = resolve; });
    let entered!: () => void;
    const firstWrite = new Promise<void>(resolve => { entered = resolve; });
    let reads = 0;
    const stream = new ReadableStream<Uint8Array>({
      pull(controller) { reads++; if (reads <= 3) { controller.enqueue(new Uint8Array([reads, 255])); } else { controller.close(); } },
    }, { highWaterMark: 0 });
    const writes: number[][] = [];
    const sink = async (chunk: Uint8Array) => { writes.push([...chunk]); if (writes.length === 1) { entered(); await blocked; } };
    const pending = download(operation, {}, { ...options, transport: { fetch: async () => new Response(stream, { headers }) } }, sink);
    await firstWrite;
    expect(reads).toBe(1);
    expect(writes).toEqual([[1, 255]]);
    release();
    const result = await pending;
    expect(writes).toEqual([[1, 255], [2, 255], [3, 255]]);
    expect(result).toMatchObject({ kind: "download", file: { bytesWritten: 6, contentType: "application/octet-stream", suggestedFileName: "report.bin" } });
    expect(JSON.stringify(result)).not.toContain('"bytes":');
  });

  it("checks byte limits before writing the exceeding chunk and cancels the reader", async () => {
    const cancel = vi.fn();
    let count = 0;
    const stream = new ReadableStream<Uint8Array>({ pull(controller) { count++; controller.enqueue(new Uint8Array([count, 255])); }, cancel }, { highWaterMark: 0 });
    const sink = vi.fn();
    const result = await download(operation, {}, { ...options, limits: { maxBodyBytes: 3 }, transport: { fetch: async () => new Response(stream, { headers }) } }, sink);
    expect(result.kind).toBe("limit-failure");
    expect(sink).toHaveBeenCalledTimes(1);
    expect(cancel).toHaveBeenCalledTimes(1);
  });

  it.each(["timeout", "cancelled", "throw"] as const)("bounds and sanitizes a sink that ends with %s", async mode => {
    const abort = new AbortController();
    const cancel = vi.fn();
    let sinkSignal: AbortSignal | undefined;
    const stream = new ReadableStream<Uint8Array>({ pull(controller) { controller.enqueue(new Uint8Array([1])); }, cancel }, { highWaterMark: 0 });
    // a clock that stands still: only the timer ends the call, and it cannot fire before the sink holds it, however slow the machine
    const transport = { now: () => 0, fetch: async () => new Response(stream, { headers }) };
    const result = await download(operation, {}, { ...options, signal: abort.signal, limits: { timeoutMs: 30 }, transport }, async (_chunk, signal) => {
      sinkSignal = signal;
      if (mode === "throw") { throw new Error("SECRET token"); }
      if (mode === "cancelled") { abort.abort(); }
      await new Promise<void>(() => {});
    });
    expect(result.kind).toBe(mode === "throw" ? "transport-failure" : mode);
    expect(cancel).toHaveBeenCalledTimes(1);
    expect(JSON.stringify(result)).not.toContain("SECRET");
    if (mode !== "throw") { expect(sinkSignal?.aborted).toBe(true); }
  });

  it("gives back what the sink threw, and tells it from a connection that broke", async () => {
    const full = new Error("the disk is full");
    const answer = { ...options, transport: { fetch: async () => new Response(new Uint8Array([1, 2]), { headers }) } };
    const result = await download(operation, {}, answer, () => { throw full; });
    expect(result).toMatchObject({ kind: "transport-failure", operationId: "file", reason: "handler", message: "the event handler or the download sink threw", metadata: { status: 200, bodyBytes: 2 } });
    expect(result.kind === "transport-failure" ? result.cause : undefined).toBe(full);
    const broken = { ...options, transport: { fetch: async () => new Response(new ReadableStream<Uint8Array>({ pull(c) { c.error(full); } }), { headers }) } };
    const read = await download(operation, {}, broken, () => {});
    expect(read).toMatchObject({ kind: "transport-failure", reason: "read" });
    expect("cause" in read).toBe(false);
  });

  it("cancels the body of a response that arrives as the deadline passes", async () => {
    // the adapter answers just as the clock passes the deadline: the call times out before it reads the response, which nothing
    // else would close (an adapter need not follow the abort signal)
    const cancel = vi.fn();
    const stream = new ReadableStream<Uint8Array>({ pull(controller) { controller.enqueue(new Uint8Array([1])); }, cancel }, { highWaterMark: 0 });
    let now = 0;
    const sink = vi.fn();
    const result = await download(operation, {}, { ...options, limits: { timeoutMs: 30 }, transport: { now: () => now, fetch: async () => { now = 1_000; return new Response(stream, { headers }); } } }, sink);
    expect(result.kind).toBe("timeout");
    expect(sink).not.toHaveBeenCalled();
    expect(cancel).toHaveBeenCalledTimes(1);
  });

  it("rejects a missing required hash before reading a file that exceeds the byte limit", async () => {
    const sink = vi.fn();
    const guarded = {
      ...options, expectedSemanticHash: "current", semanticHashHeader: "x-contract", semanticHashHeaderPolicy: "required" as const,
      limits: { maxBodyBytes: 1 },
      transport: { fetch: async () => new Response(new Uint8Array([1, 2]), { headers }) },
    };
    expect(await download(operation, {}, guarded, sink)).toMatchObject({
      kind: "unexpected-response", reason: "missing-contract-header", metadata: { status: 200, bodyBytes: 0 },
    });
    expect(sink).not.toHaveBeenCalled();
  });

  it("decodes declared JSON errors without passing them to the file sink", async () => {
    const sink = vi.fn();
    const result = await download(operation, {}, { ...options, transport: { fetch: async () => new Response('"no file"', { status: 400, headers: { "content-type": "application/json" } }) } }, sink);
    expect(result).toMatchObject({ kind: "response", caseId: "file.error", data: "no file" });
    expect(sink).not.toHaveBeenCalled();
  });

  it.each(["status", "media", "hash"] as const)("refuses %s mismatches before writing", async mismatch => {
    const sink = vi.fn();
    const result = await download(operation, {}, {
      ...options, expectedSemanticHash: "expected", semanticHashHeader: "x-tisilia-contract",
      transport: { fetch: async () => new Response(new Uint8Array([1]), {
        status: mismatch === "status" ? 404 : 200,
        headers: { ...headers, ...(mismatch === "media" ? { "content-type": "text/plain" } : {}), ...(mismatch === "hash" ? { "x-tisilia-contract": "different" } : {}) },
      }) },
    }, sink);
    expect(result.kind).toBe(mismatch === "hash" ? "contract-mismatch" : "unexpected-response");
    expect(sink).not.toHaveBeenCalled();
  });

  it("accepts a native null body as an empty file", async () => {
    const sink = vi.fn();
    const result = await download(operation, {}, { ...options, transport: { fetch: async () => new Response(null, { headers }) } }, sink);
    expect(result).toMatchObject({ kind: "download", file: { bytesWritten: 0 } });
    expect(sink).not.toHaveBeenCalled();
  });
});
