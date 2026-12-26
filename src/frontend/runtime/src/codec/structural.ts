import { type JsonEntry, type JsonObject, type JsonValue, jsonNull } from "../json/ast.js";
import { graphOf, numberText, type Codec, type CodecContext } from "./abi.js";
import { CodecError } from "./errors.js";
import { carrier, inGraph, registerDecoded, resolveDecoded, validatedCopy, withoutUnusedIds, writeReference } from "./graph.js";
import { TisiliaMap, type KeyComparer } from "./map.js";
import { ordinalEqualsIgnoreCase, ordinalUpper } from "../primitives/ordinalCasing.js";
import { integerRanges, isCanonicalIntegerLexeme } from "../primitives/integers.js";

/** Lazy codec reference so that recursive types do not recurse at module initialization. */
export type CodecRef<T> = Codec<T> | (() => Codec<T>);

function resolve<T>(ref: CodecRef<T>): Codec<T> {
  return typeof ref === "function" ? ref() : ref;
}

export type Presence = "required" | "optional";
export type NameMatching = "ordinal" | "ordinal-ignore-case";
export type DuplicatePolicy = "reject" | "last-wins";
export type AdditionalPolicy = "reject" | "ignore" | "capture";

export interface PropertyDescriptor {
  /** Effective JSON name (already resolved from CLR name / naming policy by the exporter). */
  readonly name: string;
  readonly codec: CodecRef<unknown>;
  /** Presence in the public domain object. */
  readonly presence: Presence;
  /** Presence on the server-read wire (request). */
  readonly readPresence?: Presence;
  /** Presence on the server-write wire (response). */
  readonly writePresence?: Presence;
  readonly nullable: boolean;
}

export interface ObjectCodecDescriptor {
  readonly id: string;
  readonly typeId: string;
  readonly properties: readonly PropertyDescriptor[];
  readonly nameMatching: NameMatching;
  readonly duplicates: DuplicatePolicy;
  readonly readAdditional: AdditionalPolicy;
  readonly writeAdditional: AdditionalPolicy;
  /** Codec for captured extension values (JsonExtensionData); required when either additional policy is "capture". */
  readonly extension?: CodecRef<unknown>;
  /** Property name that receives captured extension entries on the public object. */
  readonly extensionProperty?: string;
  readonly request: boolean;
  readonly response: boolean;
  /** The server writes `$id` first, or `{"$ref"}` for a value it wrote before (ReferenceHandler.Preserve). */
  readonly referenceMetadata?: boolean;
  /**
   * The server reads reference metadata here (ReferenceHandler.Preserve) and makes the value before it reads the members: a value
   * the request reaches again is written once with `$id` first and then as `{"$ref"}`, also inside itself.
   */
  readonly requestReferenceMetadata?: boolean;
}

export type Extension = ReadonlyMap<string, unknown>;

/** The property of the public object that holds captured entries: `extensions`, or the first of `extensions2`, `extensions3` … that no declared property is named. */
export function extensionPropertyOf(properties: readonly { readonly name: string }[]): string {
  let name = "extensions";
  for (let i = 2; properties.some((p) => p.name === name); i++) {
    name = `extensions${i}`;
  }
  return name;
}

/** Null-prototype record so that JSON names can never reach Object.prototype. */
function createRecord(): Record<string, unknown> {
  return Object.create(null) as Record<string, unknown>;
}

/**
 * The id of an object the server writes with reference metadata (ReferenceHandler.Preserve): its `$id` comes first and is not part
 * of the value (`{"$ref": id}` in place of a value written before is read by the caller).
 */
function writtenId(wire: JsonObject, ctx: CodecContext, codecId: string): string {
  const first = wire.entries[0];
  if (first?.name !== "$id" || first.value.kind !== "string") {
    throw new CodecError("type-mismatch", ctx.path, "the server writes this value with \"$id\" first (ReferenceHandler.Preserve)", codecId);
  }
  return first.value.value;
}

/** A collection the server writes inside reference metadata: `{"$id": id, "$values": [...]}`. */
function writtenCollection(wire: JsonValue, ctx: CodecContext, codecId: string): { readonly id: string; readonly items: readonly JsonValue[] } {
  if (wire.kind !== "object") {
    throw new CodecError("type-mismatch", ctx.path, `the server writes this collection as {"$id", "$values"} (ReferenceHandler.Preserve) but found ${wire.kind}`, codecId);
  }
  const id = writtenId(wire, ctx, codecId);
  const values = wire.entries[1];
  if (wire.entries.length !== 2 || values?.name !== "$values" || values.value.kind !== "array") {
    throw new CodecError("type-mismatch", ctx.path, "the server writes this collection as {\"$id\", \"$values\"} (ReferenceHandler.Preserve)", codecId);
  }
  return { id, items: values.value.items };
}

/** `{"$ref": id}`: the server wrote this value before, here or as an ancestor (ReferenceHandler.Preserve). */
function isReference(wire: JsonValue): wire is JsonObject {
  return wire.kind === "object" && wire.entries[0]?.name === "$ref";
}

function referenceTo(id: string): JsonObject {
  return { kind: "object", entries: [{ name: "$ref", value: { kind: "string", value: id } }] };
}

function matchesName(matching: NameMatching, a: string, b: string): boolean {
  if (a === b) {
    return true;
  }
  if (matching === "ordinal-ignore-case") {
    // System.Text.Json matches names with StringComparer.OrdinalIgnoreCase (simple case mapping of .NET's tables)
    return ordinalEqualsIgnoreCase(a, b);
  }
  return false;
}

/**
 * Builtin object codec: domain properties map to same-named wire properties in both directions.
 * Missing optional properties are absent (not undefined); own-property `undefined` is diagnosed.
 */
export function objectCodec<T extends object>(d: ObjectCodecDescriptor): Codec<T> {
  const props = d.properties;
  const validate = (value: unknown, ctx: CodecContext): T => {
    if (typeof value !== "object" || value === null || Array.isArray(value)) {
      throw new CodecError("type-mismatch", ctx.path, "object required", d.id);
    }
    const graph = graphOf(ctx);
    return inGraph(graph, () => validatedCopy(graph, value, d.id, createRecord, (out) => fill(value as Record<string, unknown>, out, ctx))) as T;
  };
  const fill = (source: Record<string, unknown>, out: Record<string, unknown>, ctx: CodecContext): void => {
    for (const p of props) {
      // A reactive consumer tracks the presence of an optional field before it is added.
      const has = p.name in source && Object.hasOwn(source, p.name);
      if (!has) {
        if (p.presence === "required") {
          throw new CodecError("missing-required", ctx.child(p.name).path, `required property '${p.name}' is missing`, d.id);
        }
        continue;
      }
      const v = source[p.name];
      if (v === undefined) {
        throw new CodecError("undefined-not-allowed", ctx.child(p.name).path, `property '${p.name}' is undefined; omit it or set null`, d.id);
      }
      if (v === null) {
        if (!p.nullable) {
          throw new CodecError("null-not-allowed", ctx.child(p.name).path, `property '${p.name}' does not allow null`, d.id);
        }
        out[p.name] = null;
        continue;
      }
      out[p.name] = resolve(p.codec).validateDomain(v, ctx.child(p.name));
    }
    if (d.extensionProperty !== undefined && d.extension !== undefined && d.extensionProperty in source && Object.hasOwn(source, d.extensionProperty)) {
      const ext = source[d.extensionProperty];
      if (!(ext instanceof Map)) {
        throw new CodecError("type-mismatch", ctx.child(d.extensionProperty).path, "extension data must be a Map", d.id);
      }
      const extCodec = resolve(d.extension);
      const copy = new Map<string, unknown>();
      for (const [k, v] of ext) {
        if (typeof k !== "string") {
          throw new CodecError("type-mismatch", ctx.child(d.extensionProperty).path, "extension names must be strings", d.id);
        }
        if (props.some((p) => matchesName(d.nameMatching, p.name, k))) {
          throw new CodecError("unexpected-property", ctx.child(k).path, `extension entry '${k}' collides with a known property`, d.id);
        }
        copy.set(k, extCodec.validateDomain(v, ctx.child(k)));
      }
      out[d.extensionProperty] = copy;
    }
  };

  const encodeRequest = d.request
    ? (value: T, ctx: CodecContext): JsonValue => {
        ctx.checkpoint();
        const graph = graphOf(ctx);
        return inGraph(graph, (outermost) => {
          const validated = validate(value, ctx) as Record<string, unknown>;
          const reference = writeReference(graph, validated, d.id, d.requestReferenceMetadata === true, ctx.path);
          if ("ref" in reference) {
            return referenceTo(reference.ref);
          }
          graph.active.add(validated);
          const entries: JsonEntry[] = [];
          try {
            for (const p of props) {
              const has = Object.prototype.hasOwnProperty.call(validated, p.name);
              if (!has) {
                if ((p.readPresence ?? p.presence) === "required") {
                  throw new CodecError("missing-required", ctx.child(p.name).path, `the server requires '${p.name}'`, d.id);
                }
                continue;
              }
              const v = validated[p.name];
              if (v === null) {
                entries.push({ name: p.name, value: jsonNull });
                continue;
              }
              const codec = resolve(p.codec);
              if (codec.encodeRequest === undefined) {
                throw new CodecError("unsupported", ctx.child(p.name).path, `codec '${codec.id}' has no request capability`, codec.id);
              }
              entries.push({ name: p.name, value: codec.encodeRequest(v, ctx.child(p.name)) });
            }
            if (d.extensionProperty !== undefined && d.extension !== undefined && d.readAdditional === "capture") {
              const ext = validated[d.extensionProperty] as Map<string, unknown> | undefined;
              if (ext !== undefined) {
                const extCodec = resolve(d.extension);
                if (extCodec.encodeRequest === undefined) {
                  throw new CodecError("unsupported", ctx.path, `extension codec '${extCodec.id}' has no request capability`, extCodec.id);
                }
                for (const [k, v] of ext) {
                  entries.push({ name: k, value: extCodec.encodeRequest(v, ctx.child(k)) });
                }
              }
            }
          } finally {
            graph.active.delete(validated);
          }
          const node: JsonValue = reference.id === undefined ? { kind: "object", entries } : carrier(graph, reference.id, entries, false);
          return outermost ? withoutUnusedIds(graph, node) : node;
        });
      }
    : undefined;

  const decodeResponse = d.response
    ? (wire: JsonValue, ctx: CodecContext): T => {
        ctx.checkpoint();
        if (wire.kind !== "object") {
          throw new CodecError("type-mismatch", ctx.path, `object required but found ${wire.kind}`, d.id);
        }
        const graph = graphOf(ctx);
        return inGraph(graph, () => decodeObject(wire, ctx, graph));
      }
    : undefined;

  // a value the server wrote before is that value again; one it writes now is registered before its members, which may refer to it
  const decodeObject = (wire: JsonObject, ctx: CodecContext, graph: ReturnType<typeof graphOf>): T => {
    let entries = wire.entries;
    const out = createRecord();
    if (d.referenceMetadata === true) {
      if (isReference(wire)) {
        return resolveDecoded(graph, wire, [d.id], d.id, ctx.path) as T;
      }
      registerDecoded(graph, writtenId(wire, ctx, d.id), out, d.id, ctx.path);
      entries = entries.slice(1);
    }
    const seen = new Set<string>();
    let extension: Map<string, unknown> | undefined;
    for (const entry of entries) {
      const p = props.find((x) => matchesName(d.nameMatching, x.name, entry.name));
      if (p === undefined) {
        switch (d.writeAdditional) {
          case "reject":
            throw new CodecError("unexpected-property", ctx.child(entry.name).path, `unexpected property '${entry.name}'`, d.id);
          case "ignore":
            continue;
          case "capture": {
            if (d.extension === undefined) {
              throw new CodecError("unsupported", ctx.path, "capture policy without extension codec", d.id);
            }
            extension ??= new Map();
            if (extension.has(entry.name)) {
              if (d.duplicates === "reject") {
                throw new CodecError("duplicate-property", ctx.child(entry.name).path, `duplicate property '${entry.name}'`, d.id);
              }
            }
            const extCodec = resolve(d.extension);
            if (extCodec.decodeResponse === undefined) {
              throw new CodecError("unsupported", ctx.path, `extension codec '${extCodec.id}' has no response capability`, extCodec.id);
            }
            extension.set(entry.name, extCodec.decodeResponse(entry.value, ctx.child(entry.name)));
            continue;
          }
        }
      }
      if (seen.has(p.name)) {
        if (d.duplicates === "reject") {
          throw new CodecError("duplicate-property", ctx.child(entry.name).path, `duplicate property '${entry.name}'`, d.id);
        }
        // last-wins: fall through and overwrite
      }
      seen.add(p.name);
      if (entry.value.kind === "null" && !(resolve(p.codec).ownsNullToken === true && !p.nullable)) {
        if (!p.nullable) {
          throw new CodecError("null-not-allowed", ctx.child(p.name).path, `property '${p.name}' is null but the public type is not nullable`, d.id);
        }
        out[p.name] = null;
        continue;
      }
      const codec = resolve(p.codec);
      if (codec.decodeResponse === undefined) {
        throw new CodecError("unsupported", ctx.child(p.name).path, `codec '${codec.id}' has no response capability`, codec.id);
      }
      out[p.name] = codec.decodeResponse(entry.value, ctx.child(p.name));
    }
    for (const p of props) {
      if (!seen.has(p.name) && (p.writePresence ?? p.presence) === "required") {
        throw new CodecError("missing-required", ctx.child(p.name).path, `required property '${p.name}' is missing`, d.id);
      }
    }
    if (extension !== undefined && d.extensionProperty !== undefined) {
      out[d.extensionProperty] = extension;
    }
    return out as T;
  };

  const codec: Codec<T> = {
    id: d.id,
    typeId: d.typeId,
    validateDomain: validate,
    parseRequestInput: (input, ctx) => {
      if (typeof input === "string") {
        throw new CodecError("unsupported", ctx.path, "object input requires a JSON value editor", d.id);
      }
      // Explorer typed input: decode through the *request* wire shape using the same codecs the encoder uses.
      return validate(inputToDomain(input, ctx), ctx);
    },
  };
  if (encodeRequest !== undefined) {
    (codec as { encodeRequest?: typeof encodeRequest }).encodeRequest = encodeRequest;
  }
  if (decodeResponse !== undefined) {
    (codec as { decodeResponse?: typeof decodeResponse }).decodeResponse = decodeResponse;
  }
  return codec;

  function inputToDomain(input: JsonValue, ctx: CodecContext): unknown {
    if (input.kind !== "object") {
      throw new CodecError("type-mismatch", ctx.path, "object required", d.id);
    }
    const out = createRecord();
    let extension: Map<string, unknown> | undefined;
    for (const entry of input.entries) {
      const p = props.find((x) => matchesName(d.nameMatching, x.name, entry.name));
      if (p === undefined) {
        const path = ctx.child(entry.name);
        if (d.readAdditional !== "capture") {
          throw new CodecError("unexpected-property", path.path, `unknown property '${entry.name}'`, d.id);
        }
        if (d.extension === undefined || d.extensionProperty === undefined) {
          throw new CodecError("unsupported", path.path, "capture policy without extension codec or property", d.id);
        }
        extension ??= new Map();
        if (d.duplicates === "reject" && extension.has(entry.name)) {
          throw new CodecError("duplicate-property", path.path, `duplicate property '${entry.name}'`, d.id);
        }
        const codec = resolve(d.extension);
        if (codec.parseRequestInput === undefined) {
          throw new CodecError("unsupported", path.path, `extension codec '${codec.id}' has no request input capability`, codec.id);
        }
        extension.set(entry.name, codec.parseRequestInput(entry.value, path));
        continue;
      }
      if (d.duplicates === "reject" && Object.hasOwn(out, p.name)) {
        throw new CodecError("duplicate-property", ctx.child(entry.name).path, `duplicate property '${entry.name}'`, d.id);
      }
      const codec = resolve(p.codec);
      if (entry.value.kind === "null" && !(codec.ownsNullToken === true && !p.nullable)) {
        out[p.name] = null;
        continue;
      }
      if (codec.parseRequestInput === undefined) {
        throw new CodecError("unsupported", ctx.child(p.name).path, `codec '${codec.id}' has no request input capability`, codec.id);
      }
      out[p.name] = codec.parseRequestInput(entry.value, ctx.child(p.name));
    }
    if (extension !== undefined && d.extensionProperty !== undefined) {
      out[d.extensionProperty] = extension;
    }
    return out;
  }
}

export interface ArrayCodecDescriptor {
  readonly id: string;
  readonly typeId: string;
  readonly element: CodecRef<unknown>;
  readonly elementNullable: boolean;
  /** The server writes the collection as `{"$id", "$values"}`, or `{"$ref"}` for one it wrote before (ReferenceHandler.Preserve). */
  readonly referenceMetadata?: boolean;
  /**
   * The server reads reference metadata here (ReferenceHandler.Preserve) and makes the collection before it reads the items: a
   * collection the request reaches again is written once as `{"$id", "$values"}` and then as `{"$ref"}`.
   */
  readonly requestReferenceMetadata?: boolean;
}

export function arrayCodec<E>(d: ArrayCodecDescriptor): Codec<readonly (E | null)[]> {
  const validate = (value: unknown, ctx: CodecContext): readonly (E | null)[] => {
    if (!Array.isArray(value)) {
      throw new CodecError("type-mismatch", ctx.path, "array required", d.id);
    }
    const graph = graphOf(ctx);
    return inGraph(graph, () => validatedCopy(graph, value, d.id, (): (E | null)[] => [], (out) => {
      const element = resolve(d.element);
      // an index loop (not Array#map) so that holes are seen instead of skipped
      for (let i = 0; i < value.length; i++) {
        const item: unknown = Object.hasOwn(value, i) ? value[i] : undefined;
        if (item === undefined) {
          throw new CodecError("undefined-not-allowed", ctx.child(i).path, "array holes and undefined are not JSON", d.id);
        }
        if (item === null) {
          if (!d.elementNullable) {
            throw new CodecError("null-not-allowed", ctx.child(i).path, "array element does not allow null", d.id);
          }
          out.push(null);
          continue;
        }
        out.push(element.validateDomain(item, ctx.child(i)) as E);
      }
    }));
  };
  return {
    id: d.id,
    typeId: d.typeId,
    validateDomain: validate,
    encodeRequest: (value, ctx) => {
      ctx.checkpoint();
      const graph = graphOf(ctx);
      return inGraph(graph, (outermost) => {
        const items = validate(value, ctx);
        const reference = writeReference(graph, items, d.id, d.requestReferenceMetadata === true, ctx.path);
        if ("ref" in reference) {
          return referenceTo(reference.ref);
        }
        const element = resolve(d.element);
        if (element.encodeRequest === undefined) {
          throw new CodecError("unsupported", ctx.path, `codec '${element.id}' has no request capability`, element.id);
        }
        graph.active.add(items);
        let array: JsonValue;
        try {
          array = { kind: "array", items: items.map((item, i) => (item === null ? jsonNull : element.encodeRequest!(item, ctx.child(i)))) };
        } finally {
          graph.active.delete(items);
        }
        const node = reference.id === undefined ? array : carrier(graph, reference.id, [{ name: "$values", value: array }], true);
        return outermost ? withoutUnusedIds(graph, node) : node;
      });
    },
    decodeResponse: (wire, ctx) => {
      ctx.checkpoint();
      if (d.referenceMetadata !== true && wire.kind !== "array") {
        throw new CodecError("type-mismatch", ctx.path, `array required but found ${wire.kind}`, d.id);
      }
      const graph = graphOf(ctx);
      return inGraph(graph, () => {
        if (d.referenceMetadata === true && isReference(wire)) {
          return resolveDecoded(graph, wire, [d.id], d.id, ctx.path) as readonly (E | null)[];
        }
        const out: (E | null)[] = [];
        let items: readonly JsonValue[];
        if (d.referenceMetadata === true) {
          const written = writtenCollection(wire, ctx, d.id);
          registerDecoded(graph, written.id, out, d.id, ctx.path);
          items = written.items;
        } else {
          items = (wire as Extract<JsonValue, { kind: "array" }>).items;
        }
        const element = resolve(d.element);
        if (element.decodeResponse === undefined) {
          throw new CodecError("unsupported", ctx.path, `codec '${element.id}' has no response capability`, element.id);
        }
        items.forEach((item, i) => {
          if (item.kind === "null" && !(element.ownsNullToken === true && !d.elementNullable)) {
            if (!d.elementNullable) {
              throw new CodecError("null-not-allowed", ctx.child(i).path, "array element is null but the public type is not nullable", d.id);
            }
            out.push(null);
            return;
          }
          out.push(element.decodeResponse!(item, ctx.child(i)) as E);
        });
        return out;
      });
    },
    parseRequestInput: (input, ctx) => {
      if (typeof input === "string" || input.kind !== "array") {
        throw new CodecError("type-mismatch", ctx.path, "array input required", d.id);
      }
      const element = resolve(d.element);
      if (element.parseRequestInput === undefined) {
        throw new CodecError("unsupported", ctx.path, `codec '${element.id}' has no request input capability`, element.id);
      }
      return input.items.map((item, i) => (item.kind === "null" && d.elementNullable ? null : (element.parseRequestInput!(item, ctx.child(i)) as E)));
    },
  };
}

export interface MapCodecDescriptor {
  readonly id: string;
  readonly typeId: string;
  readonly key: CodecRef<unknown>;
  readonly value: CodecRef<unknown>;
  readonly valueNullable: boolean;
  readonly comparer: KeyComparer;
  /** The server writes `$id` before the entries, or `{"$ref"}` for a dictionary it wrote before (ReferenceHandler.Preserve). */
  readonly referenceMetadata?: boolean;
  /**
   * The server reads reference metadata here (ReferenceHandler.Preserve) and makes the dictionary before it reads the entries: a
   * dictionary the request reaches again is written once with `$id` first and then as `{"$ref"}`.
   */
  readonly requestReferenceMetadata?: boolean;
}

/** Dictionary codec: keys go through the key capabilities, collisions after encoding are rejected. */
export function mapCodec<K, V>(d: MapCodecDescriptor): Codec<TisiliaMap<K, V | null>> {
  const keyCodec = (): Codec<unknown> => resolve(d.key);
  const validate = (value: unknown, ctx: CodecContext): TisiliaMap<K, V | null> => {
    // a plain Map is accepted too: identity is decided below, by the key codec and the contract's comparer, never by the input map
    if (!(value instanceof TisiliaMap) && !(value instanceof Map)) {
      throw new CodecError("type-mismatch", ctx.path, "TisiliaMap or Map required", d.id);
    }
    const kc = keyCodec();
    if (kc.encodeKey === undefined) {
      throw new CodecError("unsupported", ctx.path, `key codec '${kc.id}' has no key capability`, kc.id);
    }
    const identity = (k: K): string => kc.keyIdentity === undefined ? kc.encodeKey!(k, ctx) : kc.keyIdentity(k, ctx);
    const graph = graphOf(ctx);
    return inGraph(graph, () => validatedCopy(graph, value, d.id, () => new TisiliaMap<K, V | null>(d.comparer, identity), (out) => {
      const vc = resolve(d.value);
      kc.validateKeySet?.([...value.keys()], ctx);
      for (const [k, v] of value.entries()) {
        const key = kc.validateDomain(k, ctx) as K;
        if (v === undefined) {
          throw new CodecError("undefined-not-allowed", ctx.path, "map values cannot be undefined", d.id);
        }
        if (v === null && !d.valueNullable) {
          throw new CodecError("null-not-allowed", ctx.path, "map value does not allow null", d.id);
        }
        const encodedKey = kc.encodeKey!(key, ctx);
        if (out.hasEncoded(identity(key))) {
          throw new CodecError("key-collision", ctx.child(encodedKey).path, "two keys collide after encoding under the map comparer", d.id);
        }
        out.set(key, v === null ? null : (vc.validateDomain(v, ctx.child(encodedKey)) as V));
      }
    }));
  };
  return {
    id: d.id,
    typeId: d.typeId,
    validateDomain: validate,
    encodeRequest: (value, ctx) => {
      ctx.checkpoint();
      const graph = graphOf(ctx);
      return inGraph(graph, (outermost) => {
        const map = validate(value, ctx);
        const reference = writeReference(graph, map, d.id, d.requestReferenceMetadata === true, ctx.path);
        if ("ref" in reference) {
          return referenceTo(reference.ref);
        }
        const kc = keyCodec();
        const vc = resolve(d.value);
        if (vc.encodeRequest === undefined) {
          throw new CodecError("unsupported", ctx.path, `codec '${vc.id}' has no request capability`, vc.id);
        }
        graph.active.add(map);
        const entries: JsonEntry[] = [];
        try {
          for (const [k, v] of map.entries()) {
            const name = kc.encodeKey!(k, ctx);
            entries.push({ name, value: v === null ? jsonNull : vc.encodeRequest(v, ctx.child(name)) });
          }
        } finally {
          graph.active.delete(map);
        }
        const node: JsonValue = reference.id === undefined ? { kind: "object", entries } : carrier(graph, reference.id, entries, false);
        return outermost ? withoutUnusedIds(graph, node) : node;
      });
    },
    decodeResponse: (wire, ctx) => {
      ctx.checkpoint();
      if (wire.kind !== "object") {
        throw new CodecError("type-mismatch", ctx.path, `object required but found ${wire.kind}`, d.id);
      }
      const kc = keyCodec();
      if (kc.decodeKey === undefined || kc.encodeKey === undefined) {
        throw new CodecError("unsupported", ctx.path, `key codec '${kc.id}' has no key capabilities`, kc.id);
      }
      const vc = resolve(d.value);
      if (vc.decodeResponse === undefined) {
        throw new CodecError("unsupported", ctx.path, `codec '${vc.id}' has no response capability`, vc.id);
      }
      const graph = graphOf(ctx);
      return inGraph(graph, () => {
        if (d.referenceMetadata === true && isReference(wire)) {
          return resolveDecoded(graph, wire, [d.id], d.id, ctx.path) as TisiliaMap<K, V | null>;
        }
        const out = new TisiliaMap<K, V | null>(d.comparer, (k) => kc.responseKeyIdentity !== undefined ? kc.responseKeyIdentity(k, ctx) : kc.keyIdentity === undefined ? kc.encodeKey!(k, ctx) : kc.keyIdentity(k, ctx));
        let entries = wire.entries;
        // a key named "$id" is data here: the metadata is the first entry only
        if (d.referenceMetadata === true) {
          registerDecoded(graph, writtenId(wire, ctx, d.id), out, d.id, ctx.path);
          entries = entries.slice(1);
        }
        for (const entry of entries) {
          const key = kc.decodeKey!(entry.name, ctx.child(entry.name)) as K;
          if (out.has(key)) {
            throw new CodecError("duplicate-property", ctx.child(entry.name).path, "duplicate map key", d.id);
          }
          if (entry.value.kind === "null" && !(vc.ownsNullToken === true && !d.valueNullable)) {
            if (!d.valueNullable) {
              throw new CodecError("null-not-allowed", ctx.child(entry.name).path, "map value is null but the public type is not nullable", d.id);
            }
            out.set(key, null);
            continue;
          }
          out.set(key, vc.decodeResponse!(entry.value, ctx.child(entry.name)) as V);
        }
        return out;
      });
    },
    // Explorer typed input: a JSON object whose names go through the key grammar and whose values through the value
    // codec's input, as a response is read; the contract declares this capability for every map codec
    parseRequestInput: (input, ctx) => {
      if (typeof input === "string") {
        throw new CodecError("unsupported", ctx.path, "map input requires a JSON value editor", d.id);
      }
      if (input.kind !== "object") {
        throw new CodecError("type-mismatch", ctx.path, `object required but found ${input.kind}`, d.id);
      }
      const kc = keyCodec();
      if (kc.decodeKey === undefined || kc.encodeKey === undefined) {
        throw new CodecError("unsupported", ctx.path, `key codec '${kc.id}' has no key capabilities`, kc.id);
      }
      const vc = resolve(d.value);
      const out = new TisiliaMap<K, V | null>(d.comparer, (k) => kc.keyIdentity === undefined ? kc.encodeKey!(k, ctx) : kc.keyIdentity(k, ctx));
      // input is a request: keys the server reads as one are refused with the key codec's own reason
      const keys = input.entries.map((entry) => kc.decodeKey!(entry.name, ctx.child(entry.name)) as K);
      kc.validateKeySet?.(keys, ctx);
      for (const [index, entry] of input.entries.entries()) {
        const key = keys[index]!;
        if (out.has(key)) {
          throw new CodecError("duplicate-property", ctx.child(entry.name).path, "duplicate map key", d.id);
        }
        if (entry.value.kind === "null" && !(vc.ownsNullToken === true && !d.valueNullable)) {
          if (!d.valueNullable) {
            throw new CodecError("null-not-allowed", ctx.child(entry.name).path, "map value does not allow null", d.id);
          }
          out.set(key, null);
          continue;
        }
        if (vc.parseRequestInput === undefined) {
          throw new CodecError("unsupported", ctx.child(entry.name).path, `codec '${vc.id}' has no request input capability`, vc.id);
        }
        out.set(key, vc.parseRequestInput(entry.value, ctx.child(entry.name)) as V);
      }
      return validate(out, ctx);
    },
  };
}

/** Nullable wrapper: null passes through (bypass) when the wire has a null branch; the inner codec never sees null. */
export function nullableCodec<T>(inner: CodecRef<T>, id?: string): Codec<T | null> {
  const get = (): Codec<T> => resolve(inner);
  return {
    get id() {
      return id ?? get().id + ".nullable";
    },
    get typeId() {
      return get().typeId;
    },
    validateDomain: (v, ctx) => (v === null ? null : get().validateDomain(v, ctx)),
    encodeRequest: (v, ctx) => {
      if (v === null) {
        return jsonNull;
      }
      const c = get();
      if (c.encodeRequest === undefined) {
        throw new CodecError("unsupported", ctx.path, `codec '${c.id}' has no request capability`, c.id);
      }
      return c.encodeRequest(v, ctx);
    },
    decodeResponse: (w, ctx) => {
      if (w.kind === "null") {
        return null;
      }
      const c = get();
      if (c.decodeResponse === undefined) {
        throw new CodecError("unsupported", ctx.path, `codec '${c.id}' has no response capability`, c.id);
      }
      return c.decodeResponse(w, ctx);
    },
    parseRequestInput: (input, ctx) => {
      if (typeof input !== "string" && input.kind === "null") {
        return null;
      }
      if (typeof input === "string" && input.trim() === "null") {
        return null;
      }
      const c = get();
      if (c.parseRequestInput === undefined) {
        throw new CodecError("unsupported", ctx.path, `codec '${c.id}' has no request input capability`, c.id);
      }
      return c.parseRequestInput(input, ctx);
    },
  };
}

export interface EnumMember {
  readonly name: string;
  readonly value: bigint;
  readonly serializedName?: string;
}

export interface EnumCodecDescriptor {
  readonly id: string;
  readonly typeId: string;
  readonly underlying: "int8" | "uint8" | "int16" | "uint16" | "int32" | "uint32" | "int64" | "uint64";
  readonly flags: boolean;
  readonly allowUndefinedInteger: boolean;
  readonly members: readonly EnumMember[];
  /** true for JsonStringEnumConverter profiles: names on the wire, integers as fallback. */
  readonly stringForm: boolean;
  /** With `stringForm`, true where the converter takes names alone (`allowIntegerValues: false`): there is no fallback. */
  readonly namesOnly?: boolean;
}

/** An enum's number in a string: a sign and digits, as System.Text.Json's enum converter reads one. */
const integerText = /^[+-]?[0-9]+$/;

/** The bits of an enum value in the 64 that System.Text.Json compares, and how many of them are set. */
const enumBits = (value: bigint): bigint => BigInt.asUintN(64, value);
const bitCount = (value: bigint): number => {
  let count = 0;
  for (let rest = enumBits(value); rest !== 0n; rest &= rest - 1n) {
    count++;
  }
  return count;
};

/**
 * Enum codec. Public value is the underlying integer (number, or bigint for 64-bit bases);
 * undefined integers are preserved when allowed. String form follows JsonStringEnumConverter as observed on .NET 11:
 * names (case-insensitive on read), integer strings, integers; Flags written as "A, B"; undefined values as numbers, or refused
 * where the converter takes names alone.
 */
export function enumCodec(d: EnumCodecDescriptor): Codec<number | bigint> {
  const [min, max] = integerRanges[d.underlying];
  const big = d.underlying === "int64" || d.underlying === "uint64";
  const toDomain = (v: bigint): number | bigint => (big ? v : Number(v));
  const byValue = new Map<bigint, EnumMember>();
  // System.Text.Json's enum converter looks a name up as written before it looks one up ignoring case (StringComparer.OrdinalIgnoreCase):
  // members Ab and AB without a naming policy read "Ab" and "AB" as themselves
  const byName = new Map<string, EnumMember>();
  const byNameIgnoringCase = new Map<string, EnumMember>();
  for (const m of d.members) {
    byValue.set(m.value, byValue.get(m.value) ?? m);
    const name = m.serializedName ?? m.name;
    byName.set(name, byName.get(name) ?? m);
    byNameIgnoringCase.set(ordinalUpper(name), byNameIgnoringCase.get(ordinalUpper(name)) ?? m);
  }
  const inRange = (value: bigint, ctx: CodecContext): bigint => {
    if (value < min || value > max) {
      throw new CodecError("range", ctx.path, `enum value outside ${d.underlying}`, d.id);
    }
    return value;
  };
  const validate = (v: unknown, ctx: CodecContext): bigint => {
    let value: bigint;
    if (typeof v === "bigint") {
      value = v;
    } else if (typeof v === "number" && Number.isInteger(v)) {
      if (big && !Number.isSafeInteger(v)) {
        throw new CodecError("precision", ctx.path, "a 64-bit enum outside the safe integer range requires a bigint", d.id);
      }
      value = BigInt(v);
    } else {
      throw new CodecError("type-mismatch", ctx.path, "enum requires an integer value", d.id);
    }
    inRange(value, ctx);
    if (d.namesOnly === true ? formatName(value) === undefined : !d.allowUndefinedInteger && !isDefined(value)) {
      throw new CodecError("domain-rule", ctx.path, "undefined enum value", d.id);
    }
    return value;
  };
  const isDefined = (value: bigint): boolean => {
    if (byValue.has(value)) {
      return true;
    }
    if (!d.flags) {
      return false;
    }
    let rest = value;
    for (const m of d.members) {
      if (m.value !== 0n && (rest & m.value) === m.value) {
        rest &= ~m.value;
      }
    }
    return rest === 0n;
  };
  // a combination of flags is taken apart as System.Text.Json does it, the members of more bits first (EnumConverter<T>, dotnet/runtime
  // v11.0.0): of A = 1, AB = 3 and C = 4, a 7 is "AB, C"
  const flags = !d.flags ? [] : [...d.members].sort((a, b) => bitCount(b.value) - bitCount(a.value) || (enumBits(a.value) < enumBits(b.value) ? -1 : enumBits(a.value) > enumBits(b.value) ? 1 : 0));
  const formatName = (value: bigint): string | undefined => {
    const exact = byValue.get(value);
    if (exact !== undefined) {
      return exact.serializedName ?? exact.name;
    }
    if (!d.flags || value === 0n) {
      return undefined;
    }
    const names: string[] = [];
    let rest = value;
    for (const m of flags) {
      if (m.value !== 0n && (rest & m.value) === m.value) {
        names.push(m.serializedName ?? m.name);
        rest &= ~m.value;
      }
    }
    return rest === 0n ? names.join(", ") : undefined;
  };
  const parseNumber = (text: string, ctx: CodecContext): number | bigint => {
    if (!isCanonicalIntegerLexeme(text, d.underlying)) {
      throw new CodecError("grammar", ctx.path, "enum requires an integer lexeme", d.id);
    }
    return toDomain(validate(BigInt(text), ctx));
  };
  const parseName = (text: string, ctx: CodecContext, names = false): bigint => {
    // the whole text as a name first: one set by [JsonStringEnumMemberName] can be digits, or hold a comma
    const whole = byName.get(text.trim());
    if (whole !== undefined) {
      return validate(whole.value, ctx);
    }
    if (integerText.test(text) && !names) {
      return validate(BigInt(text), ctx);
    }
    let total = 0n;
    for (const part of text.split(",")) {
      const name = part.trim();
      const m = byName.get(name) ?? byNameIgnoringCase.get(ordinalUpper(name));
      if (m === undefined) {
        throw new CodecError("grammar", ctx.path, "unknown enum member name", d.id);
      }
      total |= m.value;
    }
    return validate(total, ctx);
  };
  // what the server wrote in a string or as a key: its number is held to the limit of a number token, and a name is not a number
  const written = (text: string, ctx: CodecContext): string => (integerText.test(text) ? numberText(text, ctx) : text);
  return {
    id: d.id,
    typeId: d.typeId,
    validateDomain: (v, ctx) => toDomain(validate(v, ctx)),
    encodeRequest: (v, ctx) => {
      const value = validate(v, ctx);
      if (d.stringForm) {
        const name = formatName(value);
        if (name !== undefined) {
          return { kind: "string", value: name };
        }
      }
      return { kind: "number", text: value.toString() };
    },
    decodeResponse: (w, ctx) => {
      if (w.kind === "number" && d.namesOnly !== true) {
        return parseNumber(w.text, ctx);
      }
      if (w.kind === "string" && d.stringForm) {
        return toDomain(parseName(written(w.value, ctx), ctx, d.namesOnly));
      }
      throw new CodecError("type-mismatch", ctx.path, `enum requires a JSON ${d.namesOnly === true ? "string" : d.stringForm ? "string or number" : "number"} but found ${w.kind}`, d.id);
    },
    // Dictionary<TEnum,…> keys are always written as names by System.Text.Json (observed on .NET 11)
    encodeKey: (v, ctx) => {
      const value = validate(v, ctx);
      const name = formatName(value);
      if (name === undefined && byName.has(value.toString())) {
        throw new CodecError("domain-rule", ctx.path, "this value has no name, and the server reads its number as the name of another member", d.id);
      }
      return name ?? value.toString();
    },
    decodeKey: (s, ctx) => {
      const text = written(s, ctx);
      // a key that no member defines is written as its number also by a converter that writes no such value
      return toDomain(d.namesOnly === true && integerText.test(text) && !byName.has(text) ? inRange(BigInt(text), ctx) : parseName(text, ctx));
    },
    // such a key has no form in a request
    responseKeyIdentity: (v) => String(v),
    parseRequestInput: (input, ctx) => {
      if (typeof input === "string") {
        return toDomain(parseName(input.trim(), ctx));
      }
      if (input.kind === "number") {
        return parseNumber(input.text, ctx);
      }
      if (input.kind === "string") {
        return toDomain(parseName(input.value, ctx));
      }
      throw new CodecError("type-mismatch", ctx.path, "enum input must be a name or integer", d.id);
    },
  };
}

export interface EnumNameCodecDescriptor {
  readonly id: string;
  readonly typeId: string;
  /** The names the server writes for the members, which are the client's values. */
  readonly names: readonly string[];
}

/**
 * Enum codec of a name domain: an enum the server reads and writes by name alone (a JsonStringEnumConverter that refuses integers),
 * whose public value is the name the server writes. The client writes exactly those names; a response, a dictionary key or an input
 * that is not one of them is refused (the server never writes an integer for such an enum).
 */
export function enumNameCodec(d: EnumNameCodecDescriptor): Codec<string> {
  const names = new Set(d.names);
  const validate = (v: unknown, ctx: CodecContext): string => {
    if (typeof v !== "string") {
      throw new CodecError("type-mismatch", ctx.path, "enum requires one of its names", d.id);
    }
    if (!names.has(v)) {
      throw new CodecError("domain-rule", ctx.path, "unknown enum member name", d.id);
    }
    return v;
  };
  return {
    id: d.id,
    typeId: d.typeId,
    validateDomain: validate,
    encodeRequest: (v, ctx) => ({ kind: "string", value: validate(v, ctx) }),
    decodeResponse: (w, ctx) => {
      if (w.kind !== "string") {
        throw new CodecError("type-mismatch", ctx.path, `enum requires a JSON string but found ${w.kind}`, d.id);
      }
      return validate(w.value, ctx);
    },
    // System.Text.Json writes dictionary keys of these enums as the same names
    encodeKey: validate,
    decodeKey: validate,
    parseRequestInput: (input, ctx) => {
      if (typeof input === "string") {
        return validate(input.trim(), ctx);
      }
      if (input.kind === "string") {
        return validate(input.value, ctx);
      }
      throw new CodecError("type-mismatch", ctx.path, "enum input must be one of its names", d.id);
    },
  };
}

export interface TaggedUnionVariant {
  readonly tag: string | bigint;
  readonly codec: CodecRef<unknown>;
}

export interface TaggedUnionDescriptor {
  readonly id: string;
  readonly typeId: string;
  readonly discriminator: string;
  readonly variants: readonly TaggedUnionVariant[];
  /** Domain property that carries the variant tag (generated as a literal type). */
  readonly tagProperty: string;
  /** The server may write `{"$ref"}` for a value it wrote before (ReferenceHandler.Preserve); each variant reads its own `$id`. */
  readonly referenceMetadata?: boolean;
}

/** Polymorphic object dispatch on a discriminator literal: no body sniffing, unknown tags fail. */
export function taggedUnionCodec<T extends object>(d: TaggedUnionDescriptor): Codec<T> {
  const tagKey = (t: string | bigint): string => (typeof t === "bigint" ? "n:" + t.toString() : "s:" + t);
  const table = new Map(d.variants.map((v) => [tagKey(v.tag), v] as const));
  const tagOf = (value: unknown, ctx: CodecContext): TaggedUnionVariant => {
    if (typeof value !== "object" || value === null) {
      throw new CodecError("type-mismatch", ctx.path, "object required", d.id);
    }
    const raw = (value as Record<string, unknown>)[d.tagProperty];
    const key = typeof raw === "string" ? "s:" + raw : typeof raw === "bigint" ? "n:" + raw.toString() : typeof raw === "number" ? "n:" + String(raw) : undefined;
    const variant = key === undefined ? undefined : table.get(key);
    if (variant === undefined) {
      throw new CodecError("unknown-discriminator", ctx.child(d.tagProperty).path, "unknown or missing discriminator", d.id);
    }
    return variant;
  };
  // The selected object codec can match names case-insensitively and keep the last value.
  // Its result must still belong to the variant that actually read the payload.
  const checkedVariant = (value: unknown, selected: TaggedUnionVariant, ctx: CodecContext): T => {
    if (tagOf(value, ctx) !== selected) {
      throw new CodecError("duplicate-property", ctx.child(d.discriminator).path, "conflicting discriminator values", d.id);
    }
    return value as T;
  };
  return {
    id: d.id,
    typeId: d.typeId,
    validateDomain: (v, ctx) => resolve(tagOf(v, ctx).codec).validateDomain(v, ctx) as T,
    encodeRequest: (v, ctx) => {
      const variant = tagOf(v, ctx);
      const codec = resolve(variant.codec);
      if (codec.encodeRequest === undefined) {
        throw new CodecError("unsupported", ctx.path, `codec '${codec.id}' has no request capability`, codec.id);
      }
      return codec.encodeRequest(v, ctx);
    },
    decodeResponse: (w, ctx) => {
      if (w.kind !== "object") {
        throw new CodecError("type-mismatch", ctx.path, `object required but found ${w.kind}`, d.id);
      }
      if (d.referenceMetadata === true) {
        if (isReference(w)) {
          // the value the server wrote before, made by one of the variants
          return resolveDecoded(graphOf(ctx), w, d.variants.map((v) => resolve(v.codec).id), d.id, ctx.path) as T;
        }
        writtenId(w, ctx, d.id);
      }
      const entry = w.entries.find((e) => e.name === d.discriminator);
      if (entry === undefined) {
        throw new CodecError("unknown-discriminator", ctx.child(d.discriminator).path, "discriminator is missing", d.id);
      }
      const key = entry.value.kind === "string" ? "s:" + entry.value.value : entry.value.kind === "number" ? "n:" + entry.value.text : undefined;
      const variant = key === undefined ? undefined : table.get(key);
      if (variant === undefined) {
        throw new CodecError("unknown-discriminator", ctx.child(d.discriminator).path, "unrecognized discriminator value", d.id);
      }
      const codec = resolve(variant.codec);
      if (codec.decodeResponse === undefined) {
        throw new CodecError("unsupported", ctx.path, `codec '${codec.id}' has no response capability`, codec.id);
      }
      return checkedVariant(codec.decodeResponse(w, ctx), variant, ctx);
    },
    // Explorer typed input: the discriminator picks the variant as on the wire, and the variant reads the whole object
    // (the tag is one of its properties); the contract declares this capability for every union codec
    parseRequestInput: (input, ctx) => {
      if (typeof input === "string") {
        throw new CodecError("unsupported", ctx.path, "union input requires a JSON value editor", d.id);
      }
      if (input.kind !== "object") {
        throw new CodecError("type-mismatch", ctx.path, `object required but found ${input.kind}`, d.id);
      }
      const entry = input.entries.find((e) => e.name === d.discriminator);
      if (entry === undefined) {
        throw new CodecError("unknown-discriminator", ctx.child(d.discriminator).path, "discriminator is missing", d.id);
      }
      const key = entry.value.kind === "string" ? "s:" + entry.value.value : entry.value.kind === "number" ? "n:" + entry.value.text : undefined;
      const variant = key === undefined ? undefined : table.get(key);
      if (variant === undefined) {
        throw new CodecError("unknown-discriminator", ctx.child(d.discriminator).path, "unrecognized discriminator value", d.id);
      }
      const codec = resolve(variant.codec);
      if (codec.parseRequestInput === undefined) {
        throw new CodecError("unsupported", ctx.path, `codec '${codec.id}' has no request input capability`, codec.id);
      }
      return checkedVariant(codec.parseRequestInput(input, ctx), variant, ctx);
    },
  };
}

export interface TokenUnionBranch {
  readonly token: "null" | "boolean" | "number" | "string" | "array" | "object";
  readonly codec: CodecRef<unknown>;
}

/** Selects a branch by JSON token kind only: never tries branches in order. */
export function tokenUnionCodec<T>(id: string, typeId: string, branches: readonly TokenUnionBranch[], encodeWith: CodecRef<unknown>): Codec<T> {
  const byToken = new Map(branches.map((b) => [b.token, b] as const));
  return {
    id,
    typeId,
    ownsNullToken: byToken.has("null"),
    validateDomain: (v, ctx) => resolve(encodeWith).validateDomain(v, ctx) as T,
    encodeRequest: (v, ctx) => {
      const c = resolve(encodeWith);
      if (c.encodeRequest === undefined) {
        throw new CodecError("unsupported", ctx.path, `codec '${c.id}' has no request capability`, c.id);
      }
      return c.encodeRequest(v, ctx);
    },
    decodeResponse: (w, ctx) => {
      const b = byToken.get(w.kind);
      if (b === undefined) {
        throw new CodecError("type-mismatch", ctx.path, `no branch accepts a JSON ${w.kind}`, id);
      }
      const c = resolve(b.codec);
      if (c.decodeResponse === undefined) {
        throw new CodecError("unsupported", ctx.path, `codec '${c.id}' has no response capability`, c.id);
      }
      return c.decodeResponse(w, ctx) as T;
    },
  };
}

/** What a value is in the client: a JavaScript type, bytes, a map, one of the runtime's own values (`datetime` for each `Kind`), or any other object. */
export type UnionCaseValue = "number" | "string" | "boolean" | "array" | "bytes" | "map" | "decimal" | "date-only" | "time-only" | "datetime" | "datetime-offset" | "duration" | "object";

export interface UntaggedUnionCase {
  readonly value: UnionCaseValue;
  /** The kinds of JSON the case is on the wire. */
  readonly tokens: readonly TokenUnionBranch["token"][];
  readonly codec: CodecRef<unknown>;
}

export interface UntaggedUnionDescriptor {
  readonly id: string;
  readonly typeId: string;
  /** No two of them are the same kind of value, or of JSON. */
  readonly cases: readonly UntaggedUnionCase[];
}

/** What a value can be, the closest first: the runtime's own values are objects that name themselves with `kind`. */
export function valueKinds(value: unknown): readonly string[] {
  if (typeof value === "bigint") {
    return ["number"];
  }
  if (typeof value !== "object" || value === null) {
    return [value === null ? "null" : typeof value];
  }
  if (Array.isArray(value)) {
    return ["array"];
  }
  if (value instanceof Uint8Array) {
    return ["bytes"];
  }
  if (value instanceof TisiliaMap || value instanceof Map) {
    return ["map"];
  }
  const kind = (value as { readonly kind?: unknown }).kind;
  return [kind === "datetime-utc" || kind === "datetime-unspecified" || kind === "datetime-local-wire" ? "datetime" : String(kind), "object"];
}

/**
 * A union whose JSON is that of the case it holds: nothing in the JSON names the case. The kind of the JSON does when a response is
 * read, and the kind of the value when a request is written; the cases are never tried in order.
 */
export function untaggedUnionCodec<T>(d: UntaggedUnionDescriptor): Codec<T> {
  const byValue = new Map<string, UntaggedUnionCase>(d.cases.map((c) => [c.value, c]));
  const byToken = new Map<string, UntaggedUnionCase>(d.cases.flatMap((c) => c.tokens.map((token) => [token, c] as const)));
  const caseOf = (value: unknown, ctx: CodecContext): Codec<unknown> => {
    const found = valueKinds(value).map((kind) => byValue.get(kind)).find((c) => c !== undefined);
    if (found === undefined) {
      throw new CodecError("type-mismatch", ctx.path, `the value is none of the union's cases (${d.cases.map((c) => c.value).join(", ")})`, d.id);
    }
    return resolve(found.codec);
  };
  const read = (wire: JsonValue, ctx: CodecContext): Codec<unknown> => {
    const found = byToken.get(wire.kind);
    if (found === undefined) {
      throw new CodecError("type-mismatch", ctx.path, `no case of the union is a JSON ${wire.kind}`, d.id);
    }
    return resolve(found.codec);
  };
  return {
    id: d.id,
    typeId: d.typeId,
    validateDomain: (v, ctx) => caseOf(v, ctx).validateDomain(v, ctx) as T,
    encodeRequest: (v, ctx) => {
      const codec = caseOf(v, ctx);
      if (codec.encodeRequest === undefined) {
        throw new CodecError("unsupported", ctx.path, `codec '${codec.id}' has no request capability`, codec.id);
      }
      return codec.encodeRequest(v, ctx);
    },
    decodeResponse: (w, ctx) => {
      const codec = read(w, ctx);
      if (codec.decodeResponse === undefined) {
        throw new CodecError("unsupported", ctx.path, `codec '${codec.id}' has no response capability`, codec.id);
      }
      return codec.decodeResponse(w, ctx) as T;
    },
    parseRequestInput: (input, ctx) => {
      if (typeof input === "string") {
        // text does not say whether 42 is a number or a string
        throw new CodecError("unsupported", ctx.path, "union input requires a JSON value editor", d.id);
      }
      const codec = read(input, ctx);
      if (codec.parseRequestInput === undefined) {
        throw new CodecError("unsupported", ctx.path, `codec '${codec.id}' has no request input capability`, codec.id);
      }
      return codec.parseRequestInput(input, ctx) as T;
    },
  };
}

/**
 * Brand: same wire and value as the base codec; the TypeScript type is distinguished with a unique symbol. The base is resolved
 * when a capability is first read, never while the brand is built: in generated code a brand may precede its base codec, whose
 * `const` is not initialized yet at that point (reading it would throw a ReferenceError).
 */
export function brandCodec<T>(id: string, typeId: string, base: CodecRef<unknown>): Codec<T> {
  const get = (): Codec<unknown> => resolve(base);
  const codec = {
    id,
    typeId,
    validateDomain: (v: unknown, ctx: CodecContext) => get().validateDomain(v, ctx) as T,
    get ownsNullToken() {
      return get().ownsNullToken === true;
    },
    get encodeRequest() {
      const b = get();
      return b.encodeRequest === undefined ? undefined : (v: T, ctx: CodecContext): JsonValue => b.encodeRequest!(v, ctx);
    },
    get decodeResponse() {
      const b = get();
      return b.decodeResponse === undefined ? undefined : (w: JsonValue, ctx: CodecContext): T => b.decodeResponse!(w, ctx) as T;
    },
    get encodeKey() {
      const b = get();
      return b.encodeKey === undefined ? undefined : (v: T, ctx: CodecContext): string => b.encodeKey!(v, ctx);
    },
    get decodeKey() {
      const b = get();
      return b.decodeKey === undefined ? undefined : (s: string, ctx: CodecContext): T => b.decodeKey!(s, ctx) as T;
    },
    get keyIdentity() {
      const b = get();
      return b.keyIdentity === undefined ? undefined : (v: T, ctx: CodecContext): string => b.keyIdentity!(v, ctx);
    },
    get responseKeyIdentity() {
      const b = get();
      return b.responseKeyIdentity === undefined ? undefined : (v: T, ctx: CodecContext): string => b.responseKeyIdentity!(v, ctx);
    },
    get validateKeySet() {
      const b = get();
      return b.validateKeySet === undefined ? undefined : (v: readonly T[], ctx: CodecContext): void => b.validateKeySet!(v, ctx);
    },
    get parseRequestInput() {
      const b = get();
      return b.parseRequestInput === undefined ? undefined : (i: string | JsonValue, ctx: CodecContext): T => b.parseRequestInput!(i, ctx) as T;
    },
  };
  // an absent capability reads as undefined, exactly like a codec that does not declare the method
  return codec as unknown as Codec<T>;
}
