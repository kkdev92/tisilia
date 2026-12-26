// Code for the request on screen: curl, fetch, and the call through the generated client. Credentials appear only as
// placeholders ($TOKEN …) — the values are never written into text that leaves the page — and request values follow the screen's
// redaction mode: masked unless revealed for this session.
import {
  encodeBase64,
  formatDateOnly,
  formatDateTimeLocalWire,
  formatDateTimeOffset,
  formatDateTimeUnspecified,
  formatDateTimeUtc,
  formatDecimal,
  formatDuration,
  formatTimeOnly,
  isDecimal,
  isNumberLexeme,
  TisiliaMap,
  writeJson,
  type Decimal,
  type JsonValue,
  type ContractDocument,
  type ContractFormField,
  type PreparedRequest,
} from "@kkdev92/tisilia-runtime";
import type { CredentialShape } from "./auth.js";
import { ContractTypes, type ValueType } from "./types.js";

// ---------------------------------------------------------------- names (Tisilia.Generator TsNames)

const reserved = new Set([
  "break", "case", "catch", "class", "const", "continue", "debugger", "default", "delete", "do", "else", "enum", "export", "extends", "false", "finally", "for", "function", "if", "import", "in", "instanceof", "new", "null", "return", "super", "switch", "this", "throw", "true", "try", "typeof", "var", "void", "while", "with", "as", "implements", "interface", "let", "package", "private", "protected", "public", "static", "yield", "any", "boolean", "constructor", "declare", "get", "module", "require", "number", "set", "string", "symbol", "type", "from", "of", "async", "await", "namespace", "readonly", "unknown", "never", "object", "bigint", "undefined", "NaN", "Infinity", "globalThis", "eval", "arguments",
]);
const identifierStart = /^[\p{Lu}\p{Ll}\p{Lt}\p{Lm}\p{Lo}\p{Nl}_$]$/u;
const identifierPart = /^[\p{Lu}\p{Ll}\p{Lt}\p{Lm}\p{Lo}\p{Nl}\p{Mn}\p{Mc}\p{Nd}\p{Pc}_$]$/u;

// per UTF-16 code unit, as the generator's char-based check: a surrogate is never part of a name
function isIdentifier(name: string): boolean {
  const units = name.split("");
  return units.length > 0 && identifierStart.test(units[0]!) && units.every((u) => identifierPart.test(u));
}

const firstCase = (s: string, upper: boolean): string => {
  if (s.length === 0) {
    return s;
  }
  const c = upper ? s[0]!.toUpperCase() : s[0]!.toLowerCase();
  return (c.length === 1 ? c : s[0]!) + s.slice(1);
};

/** `users.get` → `usersGet`, as the generated client names its methods. */
export function operationMethodName(operationId: string): string {
  const parts = operationId.split(/[.\-_:/@]/).filter((p) => p.length > 0);
  let name = parts.map((p, i) => firstCase(p, i > 0)).join("");
  if (!isIdentifier(name) || reserved.has(name)) {
    name = "op" + firstCase(name, true);
  }
  return name;
}

/** `sample-api` → `createSampleApiClient`. */
export function clientFactoryName(apiId: string): string {
  return "create" + firstCase(operationMethodName(apiId), true) + "Client";
}

export function propertyKey(name: string): string {
  if (name === "__proto__") return '["__proto__"]';
  return isIdentifier(name) && !reserved.has(name) ? name : JSON.stringify(name);
}

// ---------------------------------------------------------------- TypeScript literals of domain values

export const dateHelpers: Readonly<Record<string, readonly [string, (v: never) => string]>> = {
  "date-only": ["parseDateOnly", formatDateOnly as (v: never) => string],
  "time-only": ["parseTimeOnly", formatTimeOnly as (v: never) => string],
  "datetime-utc": ["parseDateTimeUtc", formatDateTimeUtc as (v: never) => string],
  "datetime-unspecified": ["parseDateTimeUnspecified", formatDateTimeUnspecified as (v: never) => string],
  "datetime-local-wire": ["parseDateTimeLocalWire", formatDateTimeLocalWire as (v: never) => string],
  "datetime-offset": ["parseDateTimeOffset", formatDateTimeOffset as (v: never) => string],
  duration: ["parseDuration", formatDuration as (v: never) => string],
};

// An application record may have a "kind" discriminator too. A helper must preserve every field.
export function isJsonNode(value: unknown): value is JsonValue {
  if (value === null || typeof value !== "object" || !Object.hasOwn(value, "kind")) return false;
  const node = value as JsonValue;
  const count = Object.keys(node).length;
  if (node.kind === "null") return count === 1;
  if (count !== 2) return false;
  switch (node.kind) {
    case "boolean": return typeof node.value === "boolean";
    case "string": return typeof node.value === "string";
    case "number": return isNumberLexeme(node.text);
    case "array": return Array.isArray(node.items) && node.items.every(isJsonNode);
    case "object": return Array.isArray(node.entries) && node.entries.every(entry =>
      entry !== null && typeof entry === "object" && Object.keys(entry).length === 2 && typeof entry.name === "string" && isJsonNode(entry.value));
    default: return false;
  }
}

export const isDecimalRecord = (value: object): value is Decimal => isDecimal(value) && Object.keys(value).length === 4;

export function isDateRecord(kind: string, record: Record<string, unknown>): boolean {
  if (!Object.hasOwn(dateHelpers, kind)) return false;
  const count = Object.keys(record).length;
  if (kind === "date-only") {
    return count === 4 && ["year", "month", "day"].every(key => typeof record[key] === "number");
  }
  if (typeof record["ticks"] !== "bigint") return false;
  return kind === "datetime-offset" || kind === "datetime-local-wire"
    ? count === 3 && typeof record["offsetMinutes"] === "number" : count === 2;
}

type Write = (value: unknown, indent: string) => string;

/** The items of an array literal, one on each line. */
function itemsLiteral(items: readonly unknown[], indent: string, write: Write): string {
  const inner = indent + "  ";
  return items.length === 0 ? "[]" : "[\n" + items.map((v) => inner + write(v, inner)).join(",\n") + `,\n${indent}]`;
}

/** A dictionary: the runtime's `TisiliaMap` in a JSON body, a `Map` in a form and for captured extension data. */
function mapLiteral(map: TisiliaMap<unknown, unknown> | ReadonlyMap<unknown, unknown>, helpers: Set<string>, indent: string, key: Write, value: Write): string {
  const own = map instanceof TisiliaMap;
  if (own) {
    helpers.add("TisiliaMap");
  }
  const entries = [...map.entries()];
  return (own ? "TisiliaMap.of(" : "new Map(") + (entries.length === 0 ? "" : itemsLiteral(entries, indent, (e, inner) => {
    const [k, v] = e as readonly [unknown, unknown];
    return `[${key(k, inner)}, ${value(v, inner)}]`;
  })) + ")";
}

/** The members of an object literal that have a value. */
function membersLiteral(record: Readonly<Record<string, unknown>>, indent: string, write: (name: string, value: unknown, indent: string) => string): string {
  const inner = indent + "  ";
  const keys = Object.keys(record).filter((k) => record[k] !== undefined);
  return keys.length === 0 ? "{}" : "{\n" + keys.map((k) => `${inner}${propertyKey(k)}: ${write(k, record[k], inner)}`).join(",\n") + `,\n${indent}}`;
}

/** A TypeScript expression that builds a public domain value, with the runtime helpers it needs. */
export function tsLiteral(value: unknown, helpers: Set<string>, indent = ""): string {
  const write: Write = (v, inner) => tsLiteral(v, helpers, inner);
  if (value === null) {
    return "null";
  }
  switch (typeof value) {
    case "undefined":
      return "undefined";
    case "boolean":
      return value ? "true" : "false";
    case "bigint":
      return value.toString() + "n";
    case "number":
      return Number.isNaN(value) ? "Number.NaN" : value === Infinity ? "Number.POSITIVE_INFINITY" : value === -Infinity ? "Number.NEGATIVE_INFINITY" : Object.is(value, -0) ? "-0" : String(value);
    case "string":
      return JSON.stringify(value);
    case "object":
      break;
    default:
      return String(value);
  }
  if (value instanceof Uint8Array) {
    helpers.add("decodeBase64");
    return `decodeBase64(${JSON.stringify(encodeBase64(value))}, "")`;
  }
  if (isDecimalRecord(value)) {
    helpers.add("decimalFromString");
    return `decimalFromString(${JSON.stringify(formatDecimal(value))})`;
  }
  if (value instanceof TisiliaMap || value instanceof Map) {
    return mapLiteral(value, helpers, indent, write, write);
  }
  if (Array.isArray(value)) {
    return itemsLiteral(value, indent, write);
  }
  const record = value as Record<string, unknown>;
  const kind = record["kind"];
  if (typeof kind === "string" && isDateRecord(kind, record)) {
    const [name, format] = dateHelpers[kind]!;
    helpers.add(name);
    return `${name}(${JSON.stringify(format(value as never))})`;
  }
  if (isJsonNode(value)) {
    // a lossless JSON value (JsonElement, JsonNode): built from its text
    helpers.add("parseJson");
    return `parseJson(${JSON.stringify(writeJson(value as JsonValue))})`;
  }
  return membersLiteral(record, indent, (_, v, inner) => write(v, inner));
}

/** The builtin scalars that TypeScript tells from any other `bigint` or `string`, and the helper that makes each. */
const scalarHelpers: Readonly<Record<string, string>> = { "tisilia.int64@0.1": "int64", "tisilia.uint64@0.1": "uint64", "tisilia.guid@0.1": "guid" };

/** What the expressions of a snippet refer to: the runtime helpers and the types of the client, which the snippet imports. */
interface Imports {
  readonly contract: ContractTypes;
  readonly helpers: Set<string>;
  readonly types: Set<string>;
}

/**
 * A TypeScript expression that builds a value of a contract type, as the generated client declares it: an `Int64` or a `Guid` through
 * its helper, and a module type (Int128, Uri, …), which is a brand in the generated models, cast to that type.
 */
function typedLiteral(value: unknown, type: ValueType | undefined, imports: Imports, indent: string): string {
  const { contract, helpers } = imports;
  if (value === null || value === undefined || type === undefined) {
    return tsLiteral(value, helpers, indent);
  }
  if ("captured" in type) {
    return mapLiteral(value as ReadonlyMap<string, unknown>, helpers, indent, (k) => JSON.stringify(k), (v, inner) => typedLiteral(v, type.captured, imports, inner));
  }
  const model = contract.get(type.typeId);
  const shape = model?.shape;
  switch (shape?.kind) {
    case "brand":
      imports.types.add(model!.tsName);
      return `${typedLiteral(value, shape.base, imports, indent)} as ${model!.tsName}`;
    case "primitive": {
      const helper = scalarHelpers[shape.primitiveId];
      if (helper === undefined) {
        break;
      }
      helpers.add(helper);
      return `${helper}(${tsLiteral(value, helpers, indent)})`;
    }
    case "array":
      return itemsLiteral(value as readonly unknown[], indent, (v, inner) => typedLiteral(v, shape.element, imports, inner));
    case "map":
      return mapLiteral(value as TisiliaMap<unknown, unknown>, helpers, indent, (k, inner) => typedLiteral(k, shape.key, imports, inner), (v, inner) => typedLiteral(v, shape.value, imports, inner));
    case "object":
      return membersLiteral(value as Record<string, unknown>, indent, (name, v, inner) => typedLiteral(v, contract.member(shape, name), imports, inner));
    case "union": {
      const held = contract.typeOf(type, value);
      if (held !== type) {
        return typedLiteral(value, held, imports, indent);
      }
    }
  }
  return tsLiteral(value, helpers, indent);
}

// ---------------------------------------------------------------- snippets

export type SnippetKind = "client" | "fetch" | "curl";

export interface SnippetOptions {
  readonly document?: ContractDocument;
  readonly apiId: string;
  readonly operationId: string;
  /** Where the API is (the client's baseUrl): the origin plus any PathBase. */
  readonly baseUrl: string;
  /** Public domain arguments of the call (the typed request); absent in raw mode. */
  readonly args?: Record<string, unknown>;
  /** The credential headers the call goes with (named as placeholders, never with their values). */
  readonly credentials: readonly CredentialShape[];
  readonly reveal: boolean;
}

const knownSafeHeaders = new Set(["content-type", "accept", "accept-language", "content-length"]);
const hidden = "•••";

/** Placeholder headers for the credentials in use: the code names them, the values stay on this page. */
function credentialPlaceholders(credentials: readonly CredentialShape[]): { readonly name: string; readonly value: string; readonly variable: string }[] {
  const out = new Map<string, { name: string; value: string; variable: string }>();
  for (const c of credentials) {
    switch (c.kind) {
      case "bearer":
        out.set("authorization", { name: "authorization", value: "Bearer $TOKEN", variable: "TOKEN" });
        break;
      case "basic":
        out.set("authorization", { name: "authorization", value: "Basic $BASIC_CREDENTIALS", variable: "BASIC_CREDENTIALS" });
        break;
      case "api-key":
        out.set(c.header.toLowerCase(), { name: c.header.toLowerCase(), value: "$API_KEY", variable: "API_KEY" });
        break;
      case "header": {
        const variable = c.name.toUpperCase().replace(/[^A-Z0-9]+/g, "_").replace(/^_+|_+$/g, "") || "HEADER";
        out.set(c.name.toLowerCase(), { name: c.name.toLowerCase(), value: "$" + variable, variable });
        break;
      }
    }
  }
  return [...out.values()];
}

const quoteShell = (s: string): string => "'" + s.replace(/'/g, "'\\''") + "'";

export function curlSnippet(prepared: PreparedRequest, options: SnippetOptions): string {
  // `-X HEAD` changes only the word that is sent, and curl then waits for the body that the answer to a HEAD request never has
  const lines = [`curl ${prepared.method === "HEAD" ? "--head" : `-X ${prepared.method}`} ${quoteShell(prepared.url.href)}`];
  for (const [name, value] of prepared.headers) {
    const shown = options.reveal || knownSafeHeaders.has(name) ? value : hidden;
    // `name:` tells curl to leave a header out; `name;` is how it sends one without a value
    lines.push(`  -H ${quoteShell(shown === "" ? `${name};` : `${name}: ${shown}`)}`);
  }
  for (const p of credentialPlaceholders(options.credentials)) {
    lines.push(`  -H "${p.name}: ${p.value}"`);
  }
  if (prepared.bodyText !== undefined) {
    lines.push(`  --data-raw ${quoteShell(options.reveal ? prepared.bodyText : hidden)}`);
  } else if (prepared.bodyBytes !== undefined) {
    lines.push("  --data-binary '@<file>'");
  }
  return lines.join(" \\\n");
}

export function fetchSnippet(prepared: PreparedRequest, options: SnippetOptions): string {
  const headers = prepared.headers.map(([n, v]) => `    ${JSON.stringify(n)}: ${JSON.stringify(options.reveal || knownSafeHeaders.has(n) ? v : hidden)},`);
  for (const p of credentialPlaceholders(options.credentials)) {
    headers.push(`    ${JSON.stringify(p.name)}: \`${p.value.replace("$" + p.variable, "${" + p.variable + "}")}\`,`);
  }
  const lines = [`const response = await fetch(${JSON.stringify(prepared.url.href)}, {`, `  method: ${JSON.stringify(prepared.method)},`];
  if (headers.length > 0) {
    lines.push("  headers: {", ...headers, "  },");
  }
  if (prepared.bodyText !== undefined) {
    // the exact text the generated encoder wrote: JSON.stringify would round int64 and decimal values
    lines.push(`  body: ${JSON.stringify(options.reveal ? prepared.bodyText : hidden)},`);
  } else if (prepared.bodyBytes !== undefined) {
    lines.push(options.reveal ? `  body: new Uint8Array([${[...prepared.bodyBytes].join(", ")}]),` : "  body: fileBytes, // Uint8Array of the selected file");
  }
  lines.push("});");
  return lines.join("\n");
}

/** The value of a form: the contract has the type of each field, and none for the form. */
function formLiteral(fields: readonly ContractFormField[], value: unknown, imports: Imports, indent: string): string {
  const write = (field: ContractFormField, item: unknown, inner: string): string =>
    field.kind === "object" ? formLiteral(field.fields ?? [], item, imports, inner) : typedLiteral(item, field.use, imports, inner);
  return membersLiteral(value as Record<string, unknown>, indent, (name, v, inner) => {
    const field = fields.find((f) => f.name === name);
    if (field === undefined) {
      return tsLiteral(v, imports.helpers, inner);
    }
    if (field.kind === "map") {
      return mapLiteral(v as ReadonlyMap<unknown, unknown>, imports.helpers, inner, (k, at) => typedLiteral(k, field.keyUse, imports, at), (item, at) => typedLiteral(item, field.use, imports, at));
    }
    return field.repeated ? itemsLiteral(v as readonly unknown[], inner, (item, at) => write(field, item, at)) : write(field, v, inner);
  });
}

/** The arguments of a call: the parameters by name, and the body. */
function argumentsLiteral(args: Record<string, unknown>, document: ContractDocument, operationId: string, imports: Imports): string {
  const op = document.operations.find((o) => o.id === operationId);
  const body = op?.requestBody;
  return membersLiteral(args, "", (name, v, inner) => {
    const parameter = op?.parameters.find((p) => p.name === name);
    if (parameter !== undefined) {
      // a repeated parameter holds an array of values of its type
      return Array.isArray(v) ? itemsLiteral(v, inner, (item, at) => typedLiteral(item, parameter.use, imports, at)) : typedLiteral(v, parameter.use, imports, inner);
    }
    return body?.kind === "form" ? formLiteral(body.fields, v, imports, inner) : typedLiteral(v, body !== undefined && "use" in body ? body.use : undefined, imports, inner);
  });
}

/** The call through the generated client (typed mode): the same arguments the Explorer built, as TypeScript. */
export function clientSnippet(options: SnippetOptions): string {
  const helpers = new Set<string>();
  const types = new Set<string>();
  const factory = clientFactoryName(options.apiId);
  const method = operationMethodName(options.operationId);
  const credentials = credentialPlaceholders(options.credentials);
  let args: string;
  if (options.args === undefined) {
    args = "{ /* raw mode: the generated client sends what its encoder writes, not edited text */ }";
  } else if (options.reveal) {
    args = options.document === undefined
      ? tsLiteral(options.args, helpers)
      : argumentsLiteral(options.args, options.document, options.operationId, { contract: new ContractTypes(options.document), helpers, types });
  } else {
    const keys = Object.keys(options.args).filter((k) => options.args![k] !== undefined);
    args = keys.length === 0 ? "{}" : "{ " + keys.map((k) => `${propertyKey(k)}: …`).join(", ") + " }";
  }
  const lines: string[] = [`import { ${[factory, ...[...types].sort().map(t => "type " + t)].join(", ")} } from "./api/index.js";`];
  if (helpers.size > 0) {
    lines.push(`import { ${[...helpers].sort().join(", ")} } from "@kkdev92/tisilia-runtime";`);
  }
  lines.push("", `const client = ${factory}({`, `  baseUrl: ${JSON.stringify(options.baseUrl)},`);
  if (credentials.length > 0) {
    lines.push(`  credentialProvider: () => [${credentials.map((p) => `[${JSON.stringify(p.name)}, \`${p.value.replace("$" + p.variable, "${" + p.variable + "}")}\`]`).join(", ")}],`);
  }
  lines.push("});", "");
  if (options.args !== undefined && !options.reveal && Object.keys(options.args).length > 0) {
    lines.push("// values hidden: show values to include them");
  }
  lines.push(`const result = await client.${method}(${args});`);
  lines.push(`if (result.kind === "response") {`, `  console.log(result.status, result.caseId, "data" in result ? result.data : undefined);`, `} else {`, `  console.error(result.kind);`, `}`);
  return lines.join("\n");
}

export function snippet(kind: SnippetKind, prepared: PreparedRequest, options: SnippetOptions): string {
  switch (kind) {
    case "curl":
      return curlSnippet(prepared, options);
    case "fetch":
      return fetchSnippet(prepared, options);
    case "client":
      return clientSnippet(options);
  }
}
