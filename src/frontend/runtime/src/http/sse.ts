import { JsonParseError } from "../json/parser.js";

/** An SSE event. IDs and retry delays persist according to the event-stream protocol. */
export interface ServerSentEvent<T> {
  readonly data: T;
  readonly event: string;
  readonly id: string;
  /** Decimal milliseconds as text, so even a large server value is preserved exactly. No automatic retry is performed. */
  readonly retryMilliseconds?: string;
}

/**
 * The value of Last-Event-ID for an event id: its UTF-8 bytes (HTML Standard, server-sent events), one character for each byte,
 * which is how fetch takes a header value. Where no header carries the id as it is, why: a control character other than a tab
 * is not a field value, a field value does not keep a space or a tab at either end, and a byte outside ASCII arrives as it was
 * sent only where fetch sends header bytes as they are (`bytesAsTheyAre`).
 */
export function lastEventIdHeader(id: string, bytesAsTheyAre: boolean): { readonly value: string } | { readonly unsendable: string } {
  const bytes = new TextEncoder().encode(id);
  const blank = (byte: number | undefined): boolean => byte === 0x20 || byte === 0x09;
  if (blank(bytes[0]) || blank(bytes[bytes.length - 1]) || bytes.some(byte => byte < 0x20 && byte !== 0x09 || byte === 0x7f)) {
    return { unsendable: "has a control character, or a space or a tab at either end, which Last-Event-ID does not carry" };
  }
  if (!bytesAsTheyAre && bytes.some(byte => byte > 0x7f)) {
    return { unsendable: "is outside ASCII, which browsers do not send alike in Last-Event-ID" };
  }
  return { value: Array.from(bytes, byte => String.fromCharCode(byte)).join("") };
}

/** Reads the events of a complete response body: the `decode` of its descriptor. `decode` reads the data of one event. */
export function decodeEventsResponse(bytes: Uint8Array, decode: (event: ServerSentEvent<string>) => ServerSentEvent<unknown>): readonly ServerSentEvent<unknown>[] {
  const parser = new SseParser();
  const events: ServerSentEvent<unknown>[] = [];
  for (const event of parser.push(bytes)) { events.push(decode(event)); }
  parser.finish();
  return events;
}

/** Incremental line parser; completed events are yielded before later input is inspected. */
export class SseParser {
  private readonly decoder = new TextDecoder("utf-8", { fatal: true });
  private parts: string[] = [];
  private skipLf = false;
  private data: string[] = [];
  private event = "";
  private id: string;
  private retry: string | undefined;
  private ownId = false;
  /** Whether the last yielded event named its own id (an `id` field in its block) rather than carrying an earlier one. */
  lastHadOwnId = false;

  /** A reconnected stream continues the last event ID of the one before (HTML Standard, server-sent events). */
  constructor(lastEventId = "") {
    this.id = lastEventId;
  }

  /** A complete retry field takes effect even if no event follows before the stream drops. */
  get retryMilliseconds(): string | undefined { return this.retry; }

  private decode(bytes: Uint8Array): string {
    try { return this.decoder.decode(bytes, { stream: true }); }
    catch { throw new JsonParseError("invalid-utf8", 0, "event stream is not valid UTF-8"); }
  }

  *push(bytes: Uint8Array): Generator<ServerSentEvent<string>> {
    // CR and LF cannot occur inside a UTF-8 sequence. Decode through each delimiter so a later
    // malformed line cannot prevent delivery of an earlier event in the same network chunk.
    let start = 0;
    for (let i = 0; i < bytes.length; i++) {
      const c = bytes[i];
      if (this.skipLf) {
        this.skipLf = false;
        if (c === 10) { start = i + 1; continue; }
      }
      if (c !== 10 && c !== 13) { continue; }
      this.parts.push(this.decode(bytes.subarray(start, i + 1)).slice(0, -1));
      const line = this.parts.join("");
      this.parts = [];
      this.skipLf = c === 13;
      start = i + 1;
      if (line === "") {
        const event = this.data.length === 0 ? undefined : { data: this.data.join("\n"), event: this.event || "message", id: this.id, ...(this.retry === undefined ? {} : { retryMilliseconds: this.retry }) };
        const ownId = this.ownId;
        this.data = [];
        this.event = "";
        this.ownId = false;
        if (event !== undefined) { this.lastHadOwnId = ownId; yield event; }
      } else {
        const colon = line.indexOf(":");
        const name = colon < 0 ? line : line.slice(0, colon);
        let value = colon < 0 ? "" : line.slice(colon + 1);
        if (value.startsWith(" ")) { value = value.slice(1); }
        switch (name) {
          case "data": this.data.push(value); break;
          case "event": this.event = value; break;
          case "id": if (!value.includes("\0")) { this.id = value; this.ownId = true; } break;
          case "retry": if (/^[0-9]+$/.test(value)) { this.retry = value; } break;
        }
      }
    }
    if (start < bytes.length) { this.parts.push(this.decode(bytes.subarray(start))); }
  }

  finish(): void {
    // EOF never dispatches an unfinished event. A truncated UTF-8 sequence is still an encoding failure.
    try { this.decoder.decode(); }
    catch { throw new JsonParseError("invalid-utf8", 0, "event stream is not valid UTF-8"); }
    this.parts = [];
    this.data = [];
  }
}
