// What became of a call, in words: the status line and, where there is no declared answer, what went wrong and what to do about it.
// The response panel shows them, and the page's status region says the short form of them.
import { isFailure } from "@kkdev92/tisilia-runtime";
import { responseOf, type Execution } from "./explorer.js";
import { t } from "./i18n.js";

const reasons: Readonly<Record<number, string>> = { 200: "OK", 201: "Created", 202: "Accepted", 204: "No Content", 301: "Moved Permanently", 302: "Found", 304: "Not Modified", 400: "Bad Request", 401: "Unauthorized", 403: "Forbidden", 404: "Not Found", 405: "Method Not Allowed", 406: "Not Acceptable", 409: "Conflict", 410: "Gone", 412: "Precondition Failed", 413: "Content Too Large", 415: "Unsupported Media Type", 422: "Unprocessable Content", 429: "Too Many Requests", 500: "Internal Server Error", 502: "Bad Gateway", 503: "Service Unavailable", 504: "Gateway Timeout" };

/** `404 Not Found`, or that there was no response. */
export function statusText(status: number | undefined): string {
  return status === undefined ? t().noResponse : [String(status), reasons[status]].filter((part) => part !== undefined).join(" ");
}

export interface CallFailure {
  readonly title: string;
  readonly detail: string;
  readonly hint: string;
  /** Authorize is the next step. */
  readonly authorize?: boolean;
}

export function failureOf(execution: Execution): CallFailure | undefined {
  const r = execution.result;
  if (execution.error !== undefined) {
    return { title: t().failNotSent, detail: execution.error, hint: t().failNotSentHint };
  }
  if (r === undefined || !isFailure(r)) {
    return undefined;
  }
  switch (r.kind) {
    case "unexpected-response": {
      const credentials = r.metadata?.status === 401 || r.metadata?.status === 403;
      return {
        title: t().failUndocumented(r.reason === "undeclared-media"),
        detail: `HTTP ${r.metadata?.status ?? "?"}${r.metadata?.mediaType ? " · " + r.metadata.mediaType : ""}`,
        hint: credentials ? t().failCredentialsHint : r.metadata?.status === 404 ? t().failNotFoundHint : t().failUndeclaredHint,
        authorize: credentials,
      };
    }
    case "codec-failure":
      return { title: t().failDecode, detail: t().failDecodeDetail(r.code, r.path, r.caseId), hint: t().failDecodeHint };
    case "transport-failure":
      return {
        title: r.reason === "request-encoding" ? t().failEncode : t().failFetch,
        detail: r.message,
        hint: r.reason === "network" ? t().failNetworkHint : r.reason === "redirect" ? t().failRedirectHint : "",
      };
    case "timeout":
      return { title: t().failTimeout, detail: t().failTimeoutDetail(r.timeoutMs), hint: "" };
    case "cancelled":
      return { title: t().failCancelled, detail: "", hint: "" };
    case "limit-failure":
      return { title: t().failLimit, detail: r.limit, hint: t().failLimitHint };
    case "contract-mismatch":
      return { title: t().failMismatch, detail: t().failMismatchDetail, hint: t().failMismatchHint };
    default:
      return { title: (r as { kind: string }).kind, detail: "", hint: "" };
  }
}

/** The short form: `200 OK`, `418 — Undocumented status`, `No response — Failed to fetch`. */
export function outcomeText(execution: Execution): string {
  const failure = failureOf(execution);
  return statusText(responseOf(execution).status) + (failure === undefined ? "" : " — " + failure.title);
}
