// What the contract says about the values inside a value: the type of a member, an item or an entry, as the generated client declares
// it. A value alone does not tell: a record of the application may have the members of a date or of a JSON value of the runtime.
import type { ContractDocument, ContractModel, ContractTypeUse } from "@kkdev92/tisilia-runtime";

export type ContractShape = ContractModel["shape"];
type ObjectShape = Extract<ContractShape, { readonly kind: "object" }>;
type UnionShape = Extract<ContractShape, { readonly kind: "union" }>;

/** The type of a value: a use of a contract type, or the Map of captured extension data, with the type of each member it holds. */
export type ValueType = ContractTypeUse | { readonly captured: ContractTypeUse };

export class ContractTypes {
  private readonly models: ReadonlyMap<string, ContractModel>;

  constructor(private readonly document: ContractDocument) {
    this.models = new Map(document.types.map((t) => [t.id, t]));
  }

  get(typeId: string): ContractModel | undefined {
    return this.models.get(typeId);
  }

  /** The shape of a type: for a brand, that of the type it gives a name to. */
  shapeOf(typeId: string | undefined): Exclude<ContractShape, { readonly kind: "brand" }> | undefined {
    let shape = this.models.get(typeId ?? "")?.shape;
    for (let i = 0; i < 8 && shape?.kind === "brand"; i++) {
      shape = this.models.get(shape.base.typeId)?.shape;
    }
    return shape?.kind === "brand" ? undefined : shape;
  }

  /** The members that a record of this type has: those of the object, or of the union's variant whose tag the record holds. */
  objectOf(use: ContractTypeUse, record: Readonly<Record<string, unknown>>): ObjectShape | undefined {
    const shape = this.shapeOf(use.typeId);
    const own = shape?.kind === "union" ? this.shapeOf(this.variantOf(use, shape, record)?.typeId) : shape;
    return own?.kind === "object" ? own : undefined;
  }

  /** The type of a member of a record. A name that the object does not declare is where the client holds captured extension data. */
  member(shape: ObjectShape, name: string): ValueType | undefined {
    return shape.properties.find((p) => p.name === name)?.use ?? (shape.extension.kind === "capture" ? { captured: shape.extension.value } : undefined);
  }

  private variantOf(use: ContractTypeUse, shape: UnionShape, record: Readonly<Record<string, unknown>>): ContractTypeUse | undefined {
    const capabilities = this.document.codecs.find((c) => c.id === use.codecId)?.capabilities;
    const wireId = (capabilities?.response ?? capabilities?.request)?.wire.wireId;
    const wire = this.document.wires.find((w) => w.id === wireId)?.shape;
    if (wire?.kind !== "tagged-union") {
      return undefined;
    }
    const tag = record[wire.discriminator];
    return shape.variants[wire.variants.findIndex((v) => (v.tag.kind === "string" ? v.tag.value : v.tag.text) === String(tag))]?.use;
  }
}
