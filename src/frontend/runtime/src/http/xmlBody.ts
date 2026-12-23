import type { CodecContext } from "../codec/abi.js";
import { CodecError } from "../codec/errors.js";
import { readXmlBody, writeXmlBody } from "../codec/xml.js";
import type { XmlElement } from "../xml/dom.js";
import { parseXmlBytes, XmlParseError } from "../xml/parser.js";
import { RequestLimitError, ResponseBodyError, withinByteLimit, type EncodedRequestBody } from "./bodies.js";
import type { XmlRequestBodyDescriptor, XmlResponseBodyDescriptor } from "./client.js";

/** Writes an XML request body: the `encode` of its descriptor. */
export function encodeXmlRequest(body: XmlRequestBodyDescriptor, value: unknown, ctx: CodecContext): EncodedRequestBody {
  if (value === null) {
    throw new CodecError("null-not-allowed", ctx.path, "an XML request body is never null; leave an optional body out");
  }
  // the server reads elements nested MaxDepth levels deep at most (XmlDictionaryReaderQuotas, the root is level 1)
  const maxDepth = Math.min(ctx.limits.maxDepth, body.maxDepth);
  const { text, depth } = writeXmlBody(body.codec, body.root, value, ctx, maxDepth);
  if (depth > maxDepth) {
    throw new RequestLimitError("maxDepth", ctx.path, `request body nests ${depth} elements; the limit is ${maxDepth}`);
  }
  return { bytes: withinByteLimit(new TextEncoder().encode(text), ctx), contentType: body.mediaType, text };
}

/** Reads an XML response body: the `decode` of its descriptor. */
export function decodeXmlResponse(body: XmlResponseBodyDescriptor, bytes: Uint8Array, ctx: CodecContext): unknown {
  if (bytes.byteLength === 0) {
    throw new ResponseBodyError({ code: "empty-body" }, "declared XML case received an empty body");
  }
  return readXmlBody(body.codec, body.root, documentOf(bytes, ctx), body.nullable, ctx);
}

function documentOf(bytes: Uint8Array, ctx: CodecContext): XmlElement {
  try {
    return parseXmlBytes(bytes, { limits: ctx.limits, checkpoint: ctx.checkpoint });
  } catch (error) {
    if (!(error instanceof XmlParseError)) { throw error; }
    throw new ResponseBodyError(
      error.code === "depth-limit" ? { limit: "maxDepth" } : error.code === "token-limit" ? { limit: "maxTokens" } : { code: "xml-" + error.code },
      error.message);
  }
}
