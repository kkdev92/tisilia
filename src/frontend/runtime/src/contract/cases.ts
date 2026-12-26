// What the values of a contract type are in the client, by which the cases of a union without a discriminator are told apart: for the
// contract interpreter, the conformance runner and the Explorer, which each have a view of the contract of their own.
import { valueKinds, type UnionCaseValue } from "../codec/structural.js";

/** What a model's shape says about its values. */
export type ValueShape =
  | { readonly kind: "primitive"; readonly primitiveId: string }
  | { readonly kind: "enum"; readonly nameDomain?: true }
  | { readonly kind: "array" | "map" | "object" }
  | { readonly kind: "brand"; readonly base: { readonly typeId: string } }
  | { readonly kind: "union"; readonly variants: readonly { readonly use: { readonly typeId: string } }[] };

/** What the values of a type are in the client; undefined for a type of any JSON value, or of values of several forms. */
export function clientValueOf(shapeOf: (typeId: string) => ValueShape | undefined, typeId: string): UnionCaseValue | undefined {
  const shape = shapeOf(typeId);
  switch (shape?.kind) {
    case "primitive": {
      const name = shape.primitiveId.replace(/^tisilia\./, "").replace(/@0\.1$/, "");
      switch (name) {
        case "string":
        case "char":
        case "guid":
          return "string";
        case "datetime":
        case "datetime-utc":
        case "datetime-unspecified":
        case "datetime-local-wire":
          return "datetime";
        case "boolean":
        case "decimal":
        case "bytes":
        case "date-only":
        case "time-only":
        case "datetime-offset":
        case "duration":
          return name;
        case "json-value":
          return undefined;
        default:
          return "number";
      }
    }
    case "enum":
      return shape.nameDomain === true ? "string" : "number";
    case "array":
    case "map":
    case "object":
      return shape.kind;
    case "brand":
      return clientValueOf(shapeOf, shape.base.typeId);
    case "union":
      // a polymorphic type, whose cases are all objects
      return shape.variants.every((v) => clientValueOf(shapeOf, v.use.typeId) === "object") ? "object" : undefined;
    default:
      return undefined;
  }
}

/** The cases of a union that a value of the client can be of: one, or those of a polymorphic type, which its discriminator tells apart. */
export function unionCasesOf<C extends { readonly use: { readonly typeId: string } }>(shapeOf: (typeId: string) => ValueShape | undefined, cases: readonly C[], value: unknown): readonly C[] {
  const forms = cases.map((c) => clientValueOf(shapeOf, c.use.typeId));
  const form = valueKinds(value).find((kind) => (forms as readonly unknown[]).includes(kind));
  return form === undefined ? [] : cases.filter((_, i) => forms[i] === form);
}
