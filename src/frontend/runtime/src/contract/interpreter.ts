// Contract interpreter: builds the same codec registry and operation descriptors the generator emits, directly from a
// tisilia.contract 0.1 document (the Explorer runs the client's registry/codecs;
// modules are locally installed code bound by id and export name, never fetched from the contract).
import { createCodecContext, withContext, type Codec, type CodecContext } from "../codec/abi.js";
import { CodecError } from "../codec/errors.js";
import { CodecRegistry } from "../codec/registry.js";
import { scalarCodec, type NumberProfile, type ScalarName } from "../codec/scalars.js";
import { arrayCodec, brandCodec, enumCodec, enumNameCodec, extensionPropertyOf, mapCodec, nullableCodec, objectCodec, taggedUnionCodec, untaggedUnionCodec, type AdditionalPolicy, type DuplicatePolicy, type EnumMember, type NameMatching, type Presence, type PropertyDescriptor, type UntaggedUnionCase } from "../codec/structural.js";
import { xmlElementCodec, xmlEnumCodec, xmlItemsCodec, xmlTextCodec, type XmlMemberDescriptor } from "../codec/xml.js";
import type { XmlScalarGrammar } from "../xml/lexical.js";
import type { KeyComparer } from "../codec/map.js";
import { clientValueOf } from "./cases.js";
import { codecBinder, enumBinder, standardBinder, type EmptyPolicy, type NullPolicy, type ParameterLocation } from "../http/binders.js";
import type { HttpMethod, OperationDescriptor, ParameterDescriptor, ResponseBodyDescriptor, ResponseCaseDescriptor } from "../http/client.js";
import { decodeFileResponse } from "../http/filename.js";
import { encodeFormRequest, type FormFieldDescriptor } from "../http/forms.js";
import { decodeEventsResponse } from "../http/sse.js";
import { decodeXmlResponse, encodeXmlRequest } from "../http/xmlBody.js";
import type { JsonValue } from "../json/ast.js";
import { validateRoutePlan } from "../http/routes.js";

// ---------------------------------------------------------------- contract document (the subset the runtime reads)

export interface ContractTypeUse {
  readonly typeId: string;
  readonly codecId: string;
  readonly semanticNullable: boolean;
}

export interface ContractWireRef {
  readonly wireId: string;
  readonly direction: "server-read" | "server-write";
}

export interface ContractImpl {
  readonly kind: "builtin" | "module";
  readonly id?: string;
  readonly moduleId?: string;
  readonly exportName?: string;
}

export interface ContractDomainProperty {
  readonly name: string;
  readonly use: ContractTypeUse;
  readonly presence: Presence;
}

export type ContractShape =
  | { readonly kind: "primitive"; readonly primitiveId: string }
  | { readonly kind: "enum"; readonly underlyingPrimitiveId: string; readonly flags: boolean; readonly allowUndefinedInteger: boolean; readonly members: readonly { readonly name: string; readonly value: string; readonly serializedName?: string }[]; readonly nameDomain?: true }
  | { readonly kind: "object"; readonly properties: readonly ContractDomainProperty[]; readonly extension: { readonly kind: "none" } | { readonly kind: "capture"; readonly value: ContractTypeUse; readonly collision: string } }
  | { readonly kind: "array"; readonly element: ContractTypeUse }
  | { readonly kind: "map"; readonly key: ContractTypeUse; readonly value: ContractTypeUse; readonly comparerId: string }
  | { readonly kind: "brand"; readonly brandId: string; readonly base: ContractTypeUse }
  | { readonly kind: "union"; readonly variants: readonly { readonly tag: string; readonly use: ContractTypeUse }[] };

export interface ContractModel {
  readonly id: string;
  readonly tsName: string;
  readonly clrIdentity: string;
  readonly shape: ContractShape;
}

export interface ContractWireProperty {
  readonly name: string;
  readonly wire: ContractWireRef;
  readonly presence: Presence;
}

export type ContractWireShape =
  | { readonly kind: "literal"; readonly value: JsonValue }
  | { readonly kind: "null" }
  | { readonly kind: "boolean" }
  | { readonly kind: "string"; readonly grammarId: string; readonly minUtf16Length?: number; readonly maxUtf16Length?: number }
  | { readonly kind: "number"; readonly grammarId: string }
  | { readonly kind: "array"; readonly element: ContractWireRef; readonly referenceMetadata?: true }
  | { readonly kind: "object"; readonly properties: readonly ContractWireProperty[]; readonly additional: { readonly kind: AdditionalPolicy; readonly wire?: ContractWireRef }; readonly duplicatePolicyId: string; readonly nameMatchingId: string; readonly referenceMetadata?: true }
  | { readonly kind: "token-union"; readonly branches: readonly { readonly token: string; readonly wire: ContractWireRef }[] }
  | { readonly kind: "tagged-union"; readonly discriminator: string; readonly variants: readonly { readonly tag: { readonly kind: "string"; readonly value: string } | { readonly kind: "number"; readonly text: string }; readonly wire: ContractWireRef }[]; readonly referenceMetadata?: true }
  | { readonly kind: "lossless-json"; readonly grammarId: string }
  | { readonly kind: "xml-text"; readonly grammarId: string; readonly names?: readonly { readonly value: string; readonly name: string }[] }
  | { readonly kind: "xml-element"; readonly attributes: readonly ContractXmlMember[]; readonly elements: readonly ContractXmlMember[]; readonly text?: ContractXmlMember }
  | { readonly kind: "xml-items"; readonly item: { readonly name: string; readonly namespace?: string; readonly wire: ContractWireRef; readonly nillable?: true } };

export interface ContractXmlMember {
  readonly property: string;
  readonly name?: string;
  readonly namespace?: string;
  readonly wire: ContractWireRef;
  readonly presence: Presence;
  readonly nillable?: true;
  readonly repeated?: true;
  readonly default?: string;
}

export interface ContractXmlName {
  readonly name: string;
  readonly namespace?: string;
}

export interface ContractWire {
  readonly id: string;
  readonly direction: "server-read" | "server-write";
  readonly shape: ContractWireShape;
}

export interface ContractValueCapability {
  readonly wire: ContractWireRef;
  readonly implementation: ContractImpl;
  readonly nullBehavior: string;
  readonly equivalenceId: string;
  readonly domainRuleId: string;
}

export interface ContractKeyCapability {
  readonly implementation: ContractImpl;
  readonly grammarId: string;
  readonly equivalenceId: string;
  readonly collision: string;
}

export interface ContractInputCapability {
  readonly implementation: ContractImpl;
  readonly inputKind: "text" | "json-value";
  readonly editorId: string;
}

export interface ContractCodec {
  readonly id: string;
  readonly typeId: string;
  readonly origin: "builtin" | "portable" | "paired";
  readonly bindingId: string;
  readonly validateDomain: ContractImpl;
  readonly capabilities: {
    readonly request?: ContractValueCapability;
    readonly response?: ContractValueCapability;
    readonly requestKey?: ContractKeyCapability;
    readonly responseKey?: ContractKeyCapability;
    readonly requestInput?: ContractInputCapability;
  };
  readonly dependencies: readonly string[];
  readonly profileIds: readonly string[];
}

export interface ContractBinding {
  readonly id: string;
  readonly kind: string;
  readonly implementation: ContractImpl;
  /** Declared non-secret context of the binding (converter instance settings such as a scale); confidential entries are never shipped. */
  readonly context?: readonly { readonly name: string; readonly value: string; readonly confidential: boolean }[];
}

export interface ContractProjection {
  readonly id: string;
  readonly sourceTypeId: string;
  readonly targetTypeId: string;
  readonly dotnetImplementation: ContractImpl;
  readonly typescriptImplementation: ContractImpl;
}

export interface ContractComparer {
  readonly id: string;
  readonly bindingId: string;
}

export interface ContractBinder {
  readonly id: string;
  readonly location: ParameterLocation;
  readonly typeId: string;
  /** The binder grammar: for an enum, `tisilia.grammar.enum-name@0.1` when the server binds defined values only (MVC). */
  readonly grammarId?: string;
  readonly cardinality: "single" | "repeated";
  readonly nullPolicy: NullPolicy;
  readonly nullLiteral?: string;
  readonly emptyPolicy: EmptyPolicy;
}

export interface ContractParameter {
  readonly id: string;
  readonly name: string;
  readonly location: ParameterLocation;
  readonly binderId: string;
  readonly use: ContractTypeUse;
  readonly presence: Presence;
  readonly serverDefault?: JsonValue;
}

export interface ContractFormField {
  readonly name: string;
  readonly kind: "value" | "file" | "object" | "map";
  readonly use?: ContractTypeUse;
  /** The key of a map field: a builtin string, integer or Guid scalar. */
  readonly keyUse?: ContractTypeUse;
  readonly repeated: boolean;
  readonly rejectBlank?: boolean;
  readonly indexed?: boolean;
  readonly wireName?: "";
  readonly fields?: readonly ContractFormField[];
  readonly enumDefinedOnly?: boolean;
  /** The parameter grammar of a module type's value: written as its request codec's canonical text. */
  readonly grammarId?: string;
  /** The server reads the value with the request culture (MVC): written so that every culture reads it the same way. */
  readonly requestCulture?: boolean;
  /** A string the server reads with the CLR type's own parser: the contract does not say which texts it accepts. */
  readonly serverParsed?: boolean;
  readonly presence: Presence;
}

export type ContractRequestBody = { readonly kind: "none" } | { readonly kind: "json"; readonly mediaType: string; readonly profileId: string; readonly use: ContractTypeUse; readonly presence: Presence }
  | { readonly kind: "form"; readonly mediaType: string; readonly presence: Presence; readonly fields: readonly ContractFormField[] }
  | { readonly kind: "binary"; readonly mediaType: string; readonly presence: Presence }
  | { readonly kind: "xml"; readonly mediaType: string; readonly root: ContractXmlName; readonly use: ContractTypeUse; readonly presence: Presence; readonly maxDepth: number };

export type ContractResponseBody =
  | { readonly kind: "sse"; readonly mediaType: string; readonly dataFormat: "text" | "json"; readonly profileId?: string; readonly use: ContractTypeUse; readonly resume?: "last-event-id" }
  | { readonly kind: "none" }
  | { readonly kind: "json"; readonly mediaType: string; readonly profileId: string; readonly use: ContractTypeUse }
  | { readonly kind: "text"; readonly mediaType: string; readonly use: ContractTypeUse }
  | { readonly kind: "binary"; readonly mediaType: string }
  | { readonly kind: "xml"; readonly mediaType: string; readonly root: ContractXmlName; readonly use: ContractTypeUse };

export interface ContractResponse {
  readonly id: string;
  readonly status: number;
  readonly body: ContractResponseBody;
  readonly resultAdapterId: string;
  readonly hydration: "server-only" | "browser-safe";
  readonly exposedHeaders: readonly string[];
}

export interface ContractOperation {
  readonly id: string;
  readonly method: HttpMethod;
  readonly route: string;
  readonly routePlan: import("../http/routes.js").RoutePlan;
  readonly tags: readonly string[];
  readonly parameters: readonly ContractParameter[];
  readonly requestBody: ContractRequestBody;
  readonly responses: readonly ContractResponse[];
  readonly pipelineBindingIds: readonly string[];
  readonly security: {
    readonly authPolicyId: string;
    readonly requestExecution: "browser-allowed" | "server-only";
    readonly requestHeaderAllowlist: readonly string[];
    readonly csrfPolicyId: string;
    readonly redaction?: { readonly default: "mask"; readonly rules: readonly { readonly direction: "request" | "response"; readonly selector: { readonly kind: "header" | "query" | "path"; readonly name: string } | { readonly kind: "body-path"; readonly segments: readonly ({ readonly property: string } | { readonly index: number } | { readonly each: true })[] }; readonly action: "mask" | "omit" | "show" }[] };
  };
}

export interface ContractModule {
  readonly id: string;
  readonly version: string;
  readonly artifacts: readonly { readonly target: "dotnet" | "node" | "browser"; readonly path: string; readonly digest: string }[];
  readonly exports: readonly { readonly name: string; readonly role: string; readonly targets: readonly string[] }[];
}

export interface ContractDocument {
  readonly format: "tisilia.contract";
  readonly version: "0.1";
  readonly apiId: string;
  readonly semanticHash: string;
  readonly profiles: readonly { readonly id: string; readonly options?: { readonly maxDepthEffective?: number } }[];
  readonly types: readonly ContractModel[];
  readonly wires: readonly ContractWire[];
  readonly codecs: readonly ContractCodec[];
  readonly bindings: readonly ContractBinding[];
  readonly comparers: readonly ContractComparer[];
  readonly binders: readonly ContractBinder[];
  readonly operations: readonly ContractOperation[];
  readonly modules: readonly ContractModule[];
  readonly projections?: readonly ContractProjection[];
}

// ---------------------------------------------------------------- interpreter

export interface ContractRegistryOptions {
  /** Exports of locally installed modules by module id; a paired codec without its module fails on use. */
  readonly modules?: ReadonlyMap<string, Readonly<Record<string, unknown>>>;
}

export interface ContractRegistry {
  readonly apiId: string;
  readonly semanticHash: string;
  readonly registry: CodecRegistry;
  readonly operations: ReadonlyMap<string, OperationDescriptor>;
  readonly document: ContractDocument;
}

/** An enum's members as its binder reads them: the C# name and the value, and in a name domain also the name the client holds. */
function binderMembers(shape: Extract<ContractShape, { readonly kind: "enum" }>): readonly (readonly [string, bigint] | readonly [string, bigint, string])[] {
  return shape.members.map((m) => (shape.nameDomain === true ? ([m.name, BigInt(m.value), m.serializedName ?? m.name] as const) : ([m.name, BigInt(m.value)] as const)));
}

function scalarNameOf(primitiveId: string): ScalarName {
  const name = primitiveId.startsWith("tisilia.") && primitiveId.endsWith("@0.1") ? primitiveId.slice("tisilia.".length, -"@0.1".length) : primitiveId;
  return name as ScalarName;
}

/** Mirror of the generator's number-profile suffix (`.codec[.r][w][n][.nullable]`). */
export function numbersOf(codecId: string): NumberProfile {
  const marker = codecId.indexOf(".codec.");
  const suffix = marker < 0 ? "" : codecId.slice(marker + ".codec.".length).split(".")[0]!;
  return { readFromString: suffix.includes("r"), writeAsString: suffix.includes("w"), namedLiterals: suffix.includes("n") };
}

/** The server profile's effective MaxDepth for a request body (absent when the contract does not record it). */
function maxDepthOf(document: ContractDocument, profileId: string | undefined): { maxDepth?: number } {
  const depth = document.profiles.find((p) => p.id === profileId)?.options?.maxDepthEffective;
  return depth === undefined ? {} : { maxDepth: depth };
}

function builtinName(id: string): string | undefined {
  const m = /^tisilia\.[a-z-]+\.([a-z0-9-]+)@0\.1$/.exec(id);
  return m === null ? undefined : m[1];
}

/**
 * Builds the registry lazily: every codec id resolves on first use, so recursive types and module codecs work the
 * same way as in generated code. Structural rules (presence per wire, name matching, duplicates, comparers, enum
 * string form, union discriminators) are read from the contract exactly as the generator reads them.
 */
export function createContractRegistry(document: ContractDocument, options: ContractRegistryOptions = {}): ContractRegistry {
  if (document.format !== "tisilia.contract" || document.version !== "0.1") {
    throw new Error("expected tisilia.contract 0.1: re-export with matching Tisilia tooling; other contract versions are not supported");
  }
  const lookup = lookupOf(document, options);
  const { registry } = lookup;
  for (const codec of document.codecs) {
    registry.registerLazy(codec.id, () => build(lookup, codec));
  }

  const operations = new Map<string, OperationDescriptor>();
  for (const op of document.operations) {
    operations.set(op.id, operationDescriptor(lookup, op));
  }

  return { apiId: document.apiId, semanticHash: document.semanticHash, registry, operations, document };
}

/** What the builders below look things up in: the contract's entries by id, the installed modules, and the registry the codecs resolve each other through. */
function lookupOf(document: ContractDocument, options: ContractRegistryOptions) {
  const types = new Map(document.types.map((t) => [t.id, t] as const));
  const wires = new Map(document.wires.map((w) => [w.id, w] as const));
  const codecs = new Map(document.codecs.map((c) => [c.id, c] as const));
  const bindings = new Map(document.bindings.map((b) => [b.id, b] as const));
  const comparers = new Map(document.comparers.map((c) => [c.id, c] as const));
  const binders = new Map(document.binders.map((b) => [b.id, b] as const));
  const modules = options.modules ?? new Map<string, Readonly<Record<string, unknown>>>();
  const registry = new CodecRegistry();
  return { document, types, wires, codecs, bindings, comparers, binders, modules, registry };
}

type ContractLookup = ReturnType<typeof lookupOf>;

function moduleExport({ modules }: ContractLookup, impl: ContractImpl, role: string): unknown {
  if (impl.kind !== "module" || impl.moduleId === undefined || impl.exportName === undefined) {
    throw new CodecError("unsupported", "", `a ${role} capability of a module codec must name a module export`);
  }
  const exports = modules.get(impl.moduleId);
  if (exports === undefined) {
    throw new CodecError("unsupported", "", `Tisilia module '${impl.moduleId}' is not installed`, impl.moduleId);
  }
  const value = exports[impl.exportName];
  if (value === undefined) {
    throw new CodecError("unsupported", "", `Tisilia module '${impl.moduleId}' has no export '${impl.exportName}'`, impl.moduleId);
  }
  return value;
}

function nameMatchingOf({ bindings }: ContractLookup, id: string | undefined): NameMatching {
  if (id === undefined) {
    return "ordinal";
  }
  const direct = builtinName(id);
  const viaBinding = direct ?? (bindings.get(id)?.implementation.kind === "builtin" ? builtinName(bindings.get(id)!.implementation.id ?? "") : undefined);
  return viaBinding === "ordinal-ignore-case" ? "ordinal-ignore-case" : "ordinal";
}

function duplicatesOf({ bindings }: ContractLookup, id: string | undefined): DuplicatePolicy {
  if (id === undefined) {
    return "reject";
  }
  const direct = builtinName(id);
  const viaBinding = direct ?? (bindings.get(id)?.implementation.kind === "builtin" ? builtinName(bindings.get(id)!.implementation.id ?? "") : undefined);
  return viaBinding === "last-wins" ? "last-wins" : "reject";
}

function comparerOf({ comparers }: ContractLookup, comparerId: string): KeyComparer {
  const comparer = comparers.get(comparerId);
  if (comparer?.bindingId === "tisilia.comparer.ordinal-ignore-case@0.1") {
    return "ordinal-ignore-case";
  }
  if (comparer?.bindingId === "tisilia.comparer.structural@0.1") {
    return "structural";
  }
  return "ordinal";
}

function wireShape({ wires }: ContractLookup, ref: ContractWireRef | undefined): ContractWireShape | undefined {
  return ref === undefined ? undefined : wires.get(ref.wireId)?.shape;
}

// the binding's declared non-secret context (the converter instance's settings) reaches the module through
// the codec context, exactly as the generated client and the conformance runner pass it
function boundContext({ bindings }: ContractLookup, codec: ContractCodec): (context: CodecContext) => CodecContext {
  const entries = (bindings.get(codec.bindingId)?.context ?? []).filter((e) => !e.confidential);
  if (entries.length === 0) {
    return (context) => context;
  }
  const record = Object.fromEntries(entries.map(entry => [entry.name, entry.value]));
  return (context) => withContext(context, record);
}

function buildPaired(lookup: ContractLookup, codec: ContractCodec): Codec<unknown> {
  const caps = codec.capabilities;
  const bound = boundContext(lookup, codec);
  const validator = moduleExport(lookup, codec.validateDomain, "validator") as { validateDomain(value: unknown, context: CodecContext): unknown };
  const built: { -readonly [K in keyof Codec<unknown>]: Codec<unknown>[K] } = {
    id: codec.id,
    typeId: codec.typeId,
    validateDomain: (value, context) => validator.validateDomain(value, bound(context)),
  };
  if (caps.request !== undefined) {
    const impl = moduleExport(lookup, caps.request.implementation, "codec") as { encodeRequest(value: unknown, context: CodecContext): JsonValue };
    built.encodeRequest = (value, context) => impl.encodeRequest(value, bound(context));
  }
  if (caps.response !== undefined) {
    const impl = moduleExport(lookup, caps.response.implementation, "codec") as { decodeResponse(wire: JsonValue, context: CodecContext): unknown };
    built.decodeResponse = (wire, context) => impl.decodeResponse(wire, bound(context));
  }
  if (caps.requestKey !== undefined) {
    const impl = moduleExport(lookup, caps.requestKey.implementation, "key-codec") as { encodeKey(value: unknown, context: CodecContext): string };
    built.encodeKey = (value, context) => impl.encodeKey(value, bound(context));
  }
  if (caps.responseKey !== undefined) {
    const impl = moduleExport(lookup, caps.responseKey.implementation, "key-codec") as { decodeKey(value: string, context: CodecContext): unknown };
    built.decodeKey = (value, context) => impl.decodeKey(value, bound(context));
  }
  if (caps.requestInput !== undefined) {
    const impl = moduleExport(lookup, caps.requestInput.implementation, "request-input") as { parseRequestInput(value: string | JsonValue, context: CodecContext): unknown };
    built.parseRequestInput = (value, context) => impl.parseRequestInput(value, bound(context));
  }
  return built;
}

// an XML codec (MVC's XmlSerializer formatters) is read from its XML wire, as the generated client does
function buildXml(lookup: ContractLookup, codec: ContractCodec, model: ContractModel): Codec<unknown> {
  const { types, registry } = lookup;
  const caps = codec.capabilities;
  const wire = wireShape(lookup, (caps.response ?? caps.request)?.wire);
  const directions = { request: caps.request !== undefined, response: caps.response !== undefined };
  const shape = model.shape;
  if (wire?.kind === "xml-text" && shape.kind === "primitive") {
    const grammar = builtinName(wire.grammarId) as XmlScalarGrammar;
    return xmlTextCodec({ id: codec.id, typeId: codec.typeId, scalar: scalarNameOf(shape.primitiveId), grammar });
  }
  if (wire?.kind === "xml-text" && shape.kind === "enum") {
    return xmlEnumCodec({
      id: codec.id,
      typeId: codec.typeId,
      underlying: scalarNameOf(shape.underlyingPrimitiveId) as "int8" | "uint8" | "int16" | "uint16" | "int32" | "uint32" | "int64" | "uint64",
      flags: shape.flags,
      members: shape.members.map((m) => ({ name: m.name, value: BigInt(m.value) })),
      names: (wire.names ?? []).map((n) => ({ value: BigInt(n.value), name: n.name })),
    }) as Codec<unknown>;
  }
  if (wire?.kind === "xml-element" && shape.kind === "object") {
    const member = (m: ContractXmlMember): XmlMemberDescriptor => {
      const property = shape.properties.find((p) => p.name === m.property);
      if (property === undefined) {
        throw new CodecError("unsupported", "", `XML codec '${codec.id}' has no domain property '${m.property}'`, codec.id);
      }
      const collection = m.repeated === true ? types.get(property.use.typeId)?.shape : undefined;
      if (m.repeated === true && collection?.kind !== "array") {
        throw new CodecError("unsupported", "", `XML codec '${codec.id}': repeated member '${m.property}' is not a collection`, codec.id);
      }
      const value = collection?.kind === "array" ? collection.element : property.use;
      return {
        property: m.property,
        ...(m.name !== undefined ? { name: m.name } : {}),
        ...(m.namespace !== undefined ? { ns: m.namespace } : {}),
        codec: () => registry.get(value.codecId),
        presence: property.presence,
        wirePresence: m.presence,
        nullable: value.semanticNullable,
        ...(m.nillable === true ? { nillable: true } : {}),
        ...(m.repeated === true ? { repeated: true } : {}),
        ...(m.default !== undefined ? { default: m.default } : {}),
      };
    };
    return xmlElementCodec({ id: codec.id, typeId: codec.typeId, attributes: wire.attributes.map(member), elements: wire.elements.map(member), ...(wire.text !== undefined ? { text: member(wire.text) } : {}), ...directions }) as Codec<unknown>;
  }
  if (wire?.kind === "xml-items" && shape.kind === "array") {
    return xmlItemsCodec({
      id: codec.id,
      typeId: codec.typeId,
      item: { name: wire.item.name, ...(wire.item.namespace !== undefined ? { ns: wire.item.namespace } : {}), ...(wire.item.nillable === true ? { nillable: true } : {}) },
      element: () => registry.get(shape.element.codecId),
      elementNullable: shape.element.semanticNullable,
      ...directions,
    }) as Codec<unknown>;
  }
  throw new CodecError("unsupported", "", `XML codec '${codec.id}' does not convert a ${shape.kind} model through a ${wire?.kind ?? "missing"} wire`, codec.id);
}

/** The codec of one entry of the contract: an XML codec, the nullable wrapper of another codec, a module's codec, or a builtin one. */
function build(lookup: ContractLookup, codec: ContractCodec): Codec<unknown> {
  const { types, codecs, registry } = lookup;
  if (codec.bindingId === "tisilia.binding.xml-serializer@0.1") {
    const model = types.get(codec.typeId);
    if (model === undefined) {
      throw new CodecError("unsupported", "", `codec '${codec.id}' references unknown type '${codec.typeId}'`, codec.id);
    }
    return buildXml(lookup, codec, model);
  }
  // the nullable wrapper of any codec — a module codec's too, which keeps the module's origin — passes null by itself (null behavior
  // bypass) and hands every other value to the codec it wraps, as the generated client does
  if (codec.id.endsWith(".nullable")) {
    const inner = codec.id.slice(0, -".nullable".length);
    if (codecs.has(inner)) {
      return nullableCodec(() => registry.get(inner), codec.id) as Codec<unknown>;
    }
  }
  if (codec.origin !== "builtin") {
    return buildPaired(lookup, codec);
  }
  return buildBuiltin(lookup, codec);
}

/** A builtin codec, by the shape of its type. */
function buildBuiltin(lookup: ContractLookup, codec: ContractCodec): Codec<unknown> {
  const { types, bindings, registry } = lookup;
  const model = types.get(codec.typeId);
  if (model === undefined) {
    throw new CodecError("unsupported", "", `codec '${codec.id}' references unknown type '${codec.typeId}'`, codec.id);
  }
  const caps = codec.capabilities;
  const shape = model.shape;
  switch (shape.kind) {
    case "primitive": {
      const wire = wireShape(lookup, (caps.response ?? caps.request)?.wire);
      const lengths = wire?.kind === "string" ? { ...(wire.minUtf16Length !== undefined ? { minUtf16Length: wire.minUtf16Length } : {}), ...(wire.maxUtf16Length !== undefined ? { maxUtf16Length: wire.maxUtf16Length } : {}) } : {};
      // a builtin codec bound to a contract binding (the DateTime codecs to the server's time zone) reads the binding's context
      const entries = (bindings.get(codec.bindingId)?.context ?? []).filter((e) => !e.confidential);
      const context = entries.length === 0 ? {} : { context: Object.fromEntries(entries.map((e) => [e.name, e.value])) };
      return scalarCodec(scalarNameOf(shape.primitiveId), { id: codec.id, typeId: codec.typeId, numbers: numbersOf(codec.id), ...lengths, ...context });
    }
    case "object": {
      const readWire = wireShape(lookup, caps.request?.wire);
      const writeWire = wireShape(lookup, caps.response?.wire);
      const readObject = readWire?.kind === "object" ? readWire : undefined;
      const writeObject = writeWire?.kind === "object" ? writeWire : undefined;
      const properties: PropertyDescriptor[] = shape.properties.map((p) => ({
        name: p.name,
        codec: () => registry.get(p.use.codecId),
        presence: p.presence,
        readPresence: readObject?.properties.find((x) => x.name === p.name)?.presence ?? p.presence,
        writePresence: writeObject?.properties.find((x) => x.name === p.name)?.presence ?? p.presence,
        nullable: p.use.semanticNullable,
      }));
      const any = readObject ?? writeObject;
      const extension = shape.extension.kind === "capture" ? shape.extension.value.codecId : undefined;
      return objectCodec({
        id: codec.id,
        typeId: codec.typeId,
        properties,
        nameMatching: nameMatchingOf(lookup, any?.nameMatchingId),
        duplicates: duplicatesOf(lookup, any?.duplicatePolicyId),
        readAdditional: readObject?.additional.kind ?? "ignore",
        writeAdditional: writeObject?.additional.kind ?? "ignore",
        ...(extension !== undefined ? { extension: () => registry.get(extension), extensionProperty: extensionPropertyOf(shape.properties) } : {}),
        request: caps.request !== undefined,
        response: caps.response !== undefined,
        ...(writeObject?.referenceMetadata === true ? { referenceMetadata: true } : {}),
        ...(readObject?.referenceMetadata === true ? { requestReferenceMetadata: true } : {}),
      });
    }
    case "array": {
      const written = wireShape(lookup, caps.response?.wire);
      const read = wireShape(lookup, caps.request?.wire);
      return arrayCodec({ id: codec.id, typeId: codec.typeId, element: () => registry.get(shape.element.codecId), elementNullable: shape.element.semanticNullable,
        ...(written?.kind === "array" && written.referenceMetadata === true ? { referenceMetadata: true } : {}),
        ...(read?.kind === "array" && read.referenceMetadata === true ? { requestReferenceMetadata: true } : {}) }) as Codec<unknown>;
    }
    case "map": {
      const written = wireShape(lookup, caps.response?.wire);
      const read = wireShape(lookup, caps.request?.wire);
      return mapCodec({ id: codec.id, typeId: codec.typeId, key: () => registry.get(shape.key.codecId), value: () => registry.get(shape.value.codecId), valueNullable: shape.value.semanticNullable, comparer: comparerOf(lookup, shape.comparerId),
        ...(written?.kind === "object" && written.referenceMetadata === true ? { referenceMetadata: true } : {}),
        ...(read?.kind === "object" && read.referenceMetadata === true ? { requestReferenceMetadata: true } : {}) }) as Codec<unknown>;
    }
    case "enum": {
      if (shape.nameDomain === true) {
        // the client holds the names the server writes
        return enumNameCodec({ id: codec.id, typeId: codec.typeId, names: [...new Set(shape.members.map((m) => m.serializedName ?? m.name))] }) as Codec<unknown>;
      }
      const written = wireShape(lookup, caps.response?.wire)?.kind;
      const members: EnumMember[] = shape.members.map((m) => ({ name: m.name, value: BigInt(m.value), ...(m.serializedName !== undefined ? { serializedName: m.serializedName } : {}) }));
      return enumCodec({
        id: codec.id,
        typeId: codec.typeId,
        underlying: scalarNameOf(shape.underlyingPrimitiveId) as EnumMember extends never ? never : "int8" | "uint8" | "int16" | "uint16" | "int32" | "uint32" | "int64" | "uint64",
        flags: shape.flags,
        allowUndefinedInteger: shape.allowUndefinedInteger,
        stringForm: written === "token-union" || written === "string",
        ...(written === "string" ? { namesOnly: true } : {}),
        members,
      }) as Codec<unknown>;
    }
    case "union": {
      const wire = wireShape(lookup, (caps.response ?? caps.request)?.wire);
      if (wire?.kind !== "tagged-union") {
        return untaggedUnionCodec({ id: codec.id, typeId: codec.typeId, cases: shape.variants.map((v) => untaggedCase(lookup, codec, v.use)) }) as Codec<unknown>;
      }
      return taggedUnionCodec({
        id: codec.id,
        typeId: codec.typeId,
        discriminator: wire.discriminator,
        tagProperty: wire.discriminator,
        variants: shape.variants.map((v, i) => {
          const wireTag = wire.variants[i]?.tag;
          const tag: string | bigint = wireTag?.kind === "number" ? BigInt(wireTag.text) : wireTag?.kind === "string" ? wireTag.value : v.tag;
          return { tag, codec: () => registry.get(v.use.codecId) };
        }),
        ...(wireShape(lookup, caps.response?.wire)?.kind === "tagged-union" && wire.referenceMetadata === true ? { referenceMetadata: true } : {}),
      }) as Codec<unknown>;
    }
    case "brand":
      return brandCodec(codec.id, codec.typeId, () => registry.get(shape.base.codecId));
  }
}

/** A case of a union without a discriminator: the kind of its value, and of its JSON in the direction the union is used in. */
function untaggedCase(lookup: ContractLookup, union: ContractCodec, use: ContractTypeUse): UntaggedUnionCase {
  const caps = lookup.codecs.get(use.codecId)?.capabilities;
  const value = clientValueOf((id) => lookup.types.get(id)?.shape, use.typeId);
  const tokens = wireTokens(wireShape(lookup, (union.capabilities.response !== undefined ? caps?.response : caps?.request)?.wire));
  if (value === undefined || tokens === undefined) {
    throw new CodecError("unsupported", "", `union codec '${union.id}' does not tell its case '${use.typeId}' apart: it has no discriminator, and the case is any JSON value`, union.id);
  }
  return { value, tokens, codec: () => lookup.registry.get(use.codecId) };
}

function wireTokens(shape: ContractWireShape | undefined): UntaggedUnionCase["tokens"] | undefined {
  switch (shape?.kind) {
    case "null":
    case "boolean":
    case "string":
    case "number":
    case "array":
    case "object":
      return [shape.kind];
    case "tagged-union":
      return ["object"];
    case "literal":
      return [shape.value.kind];
    case "token-union":
      return shape.branches.map((b) => b.token as UntaggedUnionCase["tokens"][number]);
    default:
      return undefined;
  }
}

function profileOf(op: ContractOperation): string {
  if (op.requestBody.kind === "json") {
    return op.requestBody.profileId;
  }
  for (const r of op.responses) {
    if (r.body.kind === "sse" && r.body.profileId !== undefined) { return r.body.profileId; }
    if (r.body.kind === "json") {
      return r.body.profileId;
    }
  }
  return "";
}

function parameterDescriptor({ types, binders, registry }: ContractLookup, op: ContractOperation, p: ContractParameter): ParameterDescriptor {
  const binder = binders.get(p.binderId);
  if (binder === undefined) {
    throw new Error(`operation '${op.id}': unknown binder '${p.binderId}'`);
  }
  const model = types.get(binder.typeId);
  const binderOptions = { id: binder.id, cardinality: binder.cardinality, nullPolicy: binder.nullPolicy, emptyPolicy: binder.emptyPolicy, ...(binder.nullLiteral !== undefined ? { nullLiteral: binder.nullLiteral } : {}) };
  // a module type's parameter is written with its request codec's canonical text
  const valueCodec = p.use.codecId.endsWith(".nullable") ? p.use.codecId.slice(0, -".nullable".length) : p.use.codecId;
  return {
    id: p.id,
    name: p.name,
    location: p.location,
    binder:
      model?.shape.kind === "primitive"
        ? standardBinder(scalarNameOf(model.shape.primitiveId), p.location, binderOptions)
        : model?.shape.kind === "enum"
          ? enumBinder(() => registry.get(valueCodec), binderMembers(model.shape), p.location, { ...binderOptions, flags: model.shape.flags, definedOnly: binder.grammarId === "tisilia.grammar.enum-name@0.1" })
          : codecBinder(() => registry.get(valueCodec), p.location, binderOptions),
    presence: p.presence,
    nullable: p.use.semanticNullable,
    get: (args) => p.name in (args as object) && Object.hasOwn(args as object, p.name) ? (args as Readonly<Record<string, unknown>>)[p.name] : undefined,
  };
}

function responseDescriptor({ registry }: ContractLookup, r: ContractResponse): ResponseCaseDescriptor {
  let body: ResponseBodyDescriptor;
  if (r.body.kind === "none") {
    body = { kind: "none" };
  } else if (r.body.kind === "text") {
    body = { kind: "text", mediaType: r.body.mediaType };
  } else if (r.body.kind === "binary") {
    body = { kind: "binary", mediaType: r.body.mediaType, decode: decodeFileResponse };
  } else if (r.body.kind === "sse") {
    const codecId = r.body.use.codecId;
    body = { kind: "sse", mediaType: r.body.mediaType, dataFormat: r.body.dataFormat, codec: () => registry.get(codecId), nullable: r.body.use.semanticNullable, ...(r.body.profileId === undefined ? {} : { profileId: r.body.profileId }),
      ...(r.body.resume === "last-event-id" ? { resume: "last-event-id" as const } : {}), decode: decodeEventsResponse };
  } else if (r.body.kind === "json") {
    const codecId = r.body.use.codecId;
    body = { kind: "json", profileId: r.body.profileId, mediaType: r.body.mediaType, codec: () => registry.get(codecId), nullable: r.body.use.semanticNullable };
  } else if (r.body.kind === "xml") {
    const codecId = r.body.use.codecId;
    body = { kind: "xml", mediaType: r.body.mediaType, codec: () => registry.get(codecId), root: { name: r.body.root.name, ...(r.body.root.namespace !== undefined ? { ns: r.body.root.namespace } : {}) }, nullable: r.body.use.semanticNullable, decode: decodeXmlResponse };
  } else {
    throw new Error("unknown response body kind; re-export with matching Tisilia tooling");
  }
  return { caseId: r.id, status: r.status, body, hydration: r.hydration, exposedHeaders: r.exposedHeaders };
}

function formDescriptor(lookup: ContractLookup, f: ContractFormField): FormFieldDescriptor {
  const { types, registry } = lookup;
  const shape = f.use === undefined ? undefined : types.get(f.use.typeId)?.shape;
  if ((f.kind === "value" || f.kind === "map") && f.grammarId === undefined && shape?.kind !== "primitive" && shape?.kind !== "enum") { throw new Error("form field requires a builtin scalar, an enum or a module type with a parameter grammar"); }
  const keyShape = f.keyUse === undefined ? undefined : types.get(f.keyUse.typeId)?.shape;
  if ((f.kind === "map") !== (keyShape?.kind === "primitive")) { throw new Error("only map form fields have a key, and it is a builtin scalar"); }
  // a module type's value is its request codec's canonical text, as its parameter binder writes it
  const value = f.kind !== "value" && f.kind !== "map" ? {} : f.grammarId !== undefined ? { format: codecBinder(() => registry.get(f.use!.codecId), "query").format }
    : shape?.kind === "primitive" ? { scalar: scalarNameOf(shape.primitiveId) }
    : shape?.kind === "enum" ? { format: enumBinder(() => registry.get(f.use!.codecId), binderMembers(shape), "query", { flags: shape.flags, definedOnly: f.enumDefinedOnly === true }).format } : {};
  return { name: f.name, kind: f.kind, repeated: f.repeated, ...(f.rejectBlank === true ? { rejectBlank: true } : {}), ...(f.requestCulture === true ? { requestCulture: true } : {}), presence: f.presence, ...(f.indexed === true ? { indexed: true } : {}), ...(f.wireName === undefined ? {} : { wireName: f.wireName }), ...(f.fields === undefined ? {} : { fields: f.fields.map((field) => formDescriptor(lookup, field)) }), ...(keyShape?.kind === "primitive" ? { key: scalarNameOf(keyShape.primitiveId) } : {}), ...value };
}

function operationDescriptor(lookup: ContractLookup, op: ContractOperation): OperationDescriptor {
  const { document, registry } = lookup;
  validateRoutePlan(op.routePlan, op.route, op.parameters);
  const parameters: ParameterDescriptor[] = op.parameters.map((p) => parameterDescriptor(lookup, op, p));
  const responses: ResponseCaseDescriptor[] = op.responses.map((r) => responseDescriptor(lookup, r));
  const requestBody = op.requestBody;
  return {
    id: op.id,
    method: op.method,
    route: op.route,
    routePlan: op.routePlan,
    ...(profileOf(op) === "" ? {} : { profileId: profileOf(op) }),
    parameters,
    ...(requestBody.kind === "form" ? { requestBody: { kind: "form" as const, mediaType: requestBody.mediaType, presence: requestBody.presence, fields: requestBody.fields.map((field) => formDescriptor(lookup, field)), get: (args: unknown) => (args as { body?: unknown }).body, encode: encodeFormRequest } } : {}),
    ...(requestBody.kind === "binary" ? { requestBody: { kind: "binary" as const, mediaType: requestBody.mediaType, presence: requestBody.presence, get: (args: unknown) => (args as { body?: unknown }).body } } : {}),
    ...(requestBody.kind === "xml"
      ? { requestBody: { kind: "xml" as const, mediaType: requestBody.mediaType, codec: () => registry.get(requestBody.use.codecId), root: { name: requestBody.root.name, ...(requestBody.root.namespace !== undefined ? { ns: requestBody.root.namespace } : {}) }, presence: requestBody.presence, maxDepth: requestBody.maxDepth, get: (args: unknown) => (args as { body?: unknown }).body, encode: encodeXmlRequest } }
      : {}),
    ...(requestBody.kind === "json"
      ? { requestBody: { mediaType: requestBody.mediaType, codec: () => registry.get(requestBody.use.codecId), presence: requestBody.presence, nullable: requestBody.use.semanticNullable, get: (args: unknown) => (args as { body?: unknown }).body, ...maxDepthOf(document, requestBody.profileId) } }
      : {}),
    responses,
    requestExecution: op.security.requestExecution,
    requestHeaderAllowlist: op.security.requestHeaderAllowlist,
  };
}

/** A codec context for interpreter callers (Explorer, runner) that carries the operation's profile id. */
export function contextFor(operation: OperationDescriptor, options: { readonly context?: Record<string, string>; readonly signal?: AbortSignal } = {}): CodecContext {
  return createCodecContext({ ...(operation.profileId === undefined ? {} : { profileId: operation.profileId }), ...(options.context !== undefined ? { context: options.context } : {}), ...(options.signal !== undefined ? { signal: options.signal } : {}) });
}
