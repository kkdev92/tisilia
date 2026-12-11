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

  *push(bytes: Uint8Array): Generator<ServerSentEvent<string>> {
    let text: string;
    try { text = this.decoder.decode(bytes, { stream: true }); }
    catch { throw new JsonParseError("invalid-utf8", 0, "event stream is not valid UTF-8"); }
    let start = 0;
    for (let i = 0; i < text.length; i++) {
      const c = text.charCodeAt(i);
      if (this.skipLf) {
        this.skipLf = false;
        if (c === 10) { start = i + 1; continue; }
      }
      if (c !== 10 && c !== 13) { continue; }
      this.parts.push(text.slice(start, i));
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
    if (start < text.length) { this.parts.push(text.slice(start)); }
  }

  finish(): void {
    // EOF never dispatches an unfinished event. A truncated UTF-8 sequence is still an encoding failure.
    try { this.decoder.decode(); }
    catch { throw new JsonParseError("invalid-utf8", 0, "event stream is not valid UTF-8"); }
    this.parts = [];
    this.data = [];
  }
}
