// What the contract says about the values inside a value: the type of a member, an item or an entry, as the generated client declares
// it. A value alone does not tell: a record of the application may have the members of a date or of a JSON value of the runtime.
import { unionCasesOf, type ContractDocument, type ContractModel, type ContractTypeUse } from "@kkdev92/tisilia-runtime";

export type ContractShape = ContractModel["shape"];
type ObjectShape = Extract<ContractShape, { readonly kind: "object" }>;

/** The type of a value: a use of a contract type, or the Map of captured extension data, with the type of each member it holds. */
export type ValueType = ContractTypeUse | { readonly captured: ContractTypeUse };

export class ContractTypes {
  private readonly models: ReadonlyMap<string, ContractModel>;
  /** The member that names the case of each polymorphic type. */
  private readonly discriminators = new Map<string, string>();

  constructor(document: ContractDocument) {
    this.models = new Map(document.types.map((t) => [t.id, t]));
    const wires = new Map(document.wires.map((w) => [w.id, w.shape]));
    for (const { typeId, capabilities } of document.codecs) {
      const wire = wires.get((capabilities.response ?? capabilities.request)?.wire.wireId ?? "");
      if (wire?.kind === "tagged-union") {
        this.discriminators.set(typeId, wire.discriminator);
      }
    }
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

  /** The type that a value is of: for a union's, that of the case it is, which its kind tells or the tag it holds names. */
  typeOf(use: ContractTypeUse, value: unknown): ContractTypeUse {
    const shape = this.shapeOf(use.typeId);
    const cases = shape?.kind === "union" ? unionCasesOf((id) => this.get(id)?.shape, shape.variants, value) : [];
    const discriminator = this.discriminators.get(use.typeId);
    const held = cases.length <= 1 ? cases[0] : cases.find((c) => discriminator !== undefined && c.tag === String((value as Readonly<Record<string, unknown>>)[discriminator]));
    return held === undefined ? use : this.typeOf(held.use, value);
  }

  /** The type of a member of a record. A name that the object does not declare is where the client holds captured extension data. */
  member(shape: ObjectShape, name: string): ValueType | undefined {
    return shape.properties.find((p) => p.name === name)?.use ?? (shape.extension.kind === "capture" ? { captured: shape.extension.value } : undefined);
  }
}
