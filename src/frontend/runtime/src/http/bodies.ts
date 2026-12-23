import type { CodecContext } from "../codec/abi.js";
import { CodecError } from "../codec/errors.js";

/** A request body as it is sent. */
export interface EncodedRequestBody {
  readonly bytes: Uint8Array;
  readonly contentType: string;
  /** The body as text, for a preview; absent where it holds bytes that are no text. */
  readonly text?: string;
}

/** A request body beyond a limit: reported as a limit failure, never sent. */
export class RequestLimitError extends CodecError {
  constructor(
    readonly limit: "maxDepth" | "maxBodyBytes",
    path: string,
    message: string,
  ) {
    super("limit", path, message);
  }
}

/** A response body that the function of its kind cannot read: beyond a limit, or malformed (`code` names the codec failure). */
export class ResponseBodyError extends Error {
  constructor(
    readonly reason: { readonly limit: "maxDepth" | "maxTokens" } | { readonly code: string },
    message: string,
  ) {
    super(message);
    this.name = "ResponseBodyError";
  }
}

/** The bytes of a request body, unless they are more than `maxBodyBytes`. */
export function withinByteLimit(bytes: Uint8Array, ctx: CodecContext): Uint8Array {
  if (bytes.byteLength > ctx.limits.maxBodyBytes) {
    throw new RequestLimitError("maxBodyBytes", ctx.path, `request body has ${bytes.byteLength} bytes; the limit is ${ctx.limits.maxBodyBytes}`);
  }
  return bytes;
}
