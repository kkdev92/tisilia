import { describe, expect, it } from "vitest";
import { createCodecContext, type Codec } from "../src/codec/abi.js";
import { CodecError } from "../src/codec/errors.js";
import { TisiliaMap } from "../src/codec/map.js";
import { scalarCodec, webNumbers } from "../src/codec/scalars.js";
import { arrayCodec, brandCodec, enumCodec, enumNameCodec, extensionPropertyOf, mapCodec, nullableCodec, objectCodec, taggedUnionCodec, untaggedUnionCodec } from "../src/codec/structural.js";
import { parseJson } from "../src/json/parser.js";
import { writeJson } from "../src/json/writer.js";
import { decimalFromString } from "../src/primitives/decimal.js";

const ctx = createCodecContext({ profileId: "test" });

describe("scalar codecs", () => {
  it("validates every nested JSON node without losing duplicate entries or rejecting shared values", () => {
    const codec = scalarCodec("json-value");
    const child = parseJson('{"a":9007199254740993,"a":-0}');
    const wrap = (value: unknown) => ({ kind: "object", entries: [{ name: "x/y", value: { kind: "array", items: [child, value] } }] });
    expect(writeJson(codec.encodeRequest!(wrap(child), ctx))).toBe('{"x/y":[{"a":9007199254740993,"a":-0},{"a":9007199254740993,"a":-0}]}');
    for (const invalid of [undefined, { kind: "array" }, { kind: "string", value: 0 }, { kind: "number", text: "01" },
      { kind: "boolean", value: 1 }, { kind: "object", entries: [{ name: 1, value: child }] }]) {
      expect.soft(() => codec.validateDomain(wrap(invalid), ctx)).toThrow(expect.objectContaining({ code: "type-mismatch", path: "/x~1y/1" }));
      expect.soft(() => codec.encodeRequest!(wrap(invalid), ctx)).toThrow(CodecError);
    }
    const cycle: { kind: "array"; items: unknown[] } = { kind: "array", items: [] };
    cycle.items.push(cycle);
    expect(() => codec.validateDomain(cycle, ctx)).toThrow(CodecError);
  });

  it.each(["uint8", "uint16", "uint32", "uint64"] as const)("%s rejects signed wire values and keys, including negative zero", (name) => {
    const c = scalarCodec(name);
    expect(() => c.decodeResponse!(parseJson("-0"), ctx)).toThrow(CodecError);
    expect(() => c.decodeKey!("-0", ctx)).toThrow(CodecError);
    expect(() => c.decodeKey!("+1", ctx)).toThrow(CodecError);
    expect(c.decodeKey!("01", ctx)).toBe(name === "uint64" ? 1n : 1);
    expect(c.parseRequestInput!("+1", ctx)).toBe(name === "uint64" ? 1n : 1);
  });

  it("accepts signs on signed integer keys", () => {
    const c = scalarCodec("int32");
    expect(c.decodeKey!("+1", ctx)).toBe(1);
    expect(c.decodeKey!("-0", ctx)).toBe(0);
  });

  it("int64 never passes through Number", () => {
    const c = scalarCodec<bigint>("int64", { numbers: webNumbers });
    expect(c.decodeResponse!(parseJson("9007199254740993"), ctx)).toBe(9007199254740993n);
    expect(writeJson(c.encodeRequest!(9007199254740993n, ctx))).toBe("9007199254740993");
    expect(() => c.encodeRequest!(1 as unknown as bigint, ctx)).toThrow(CodecError);
    expect(() => c.decodeResponse!(parseJson('"1"'), ctx)).toThrow(CodecError); // WriteAsString is not part of the web profile
    expect(c.decodeKey!("012", ctx)).toBe(12n);
  });

  it("decimal keeps scale and emits fixed-point", () => {
    const c = scalarCodec("decimal");
    const v = c.decodeResponse!(parseJson("123.4500"), ctx);
    expect(v).toEqual({ kind: "decimal", sign: 1, coefficient: 1234500n, scale: 4 });
    expect(writeJson(c.encodeRequest!(v, ctx))).toBe("123.4500");
    expect(writeJson(c.encodeRequest!(decimalFromString("-0.5"), ctx))).toBe("-0.5");
    expect(c.decodeKey!("1.50", ctx)).toEqual({ kind: "decimal", sign: 1, coefficient: 150n, scale: 2 });
  });

  it("float profiles: named literals only when enabled", () => {
    const strict = scalarCodec<number>("float64");
    const named = scalarCodec<number>("float64", { numbers: { readFromString: false, writeAsString: false, namedLiterals: true } });
    expect(() => strict.decodeResponse!(parseJson('"NaN"'), ctx)).toThrow(CodecError);
    expect(Number.isNaN(named.decodeResponse!(parseJson('"NaN"'), ctx))).toBe(true);
    expect(writeJson(named.encodeRequest!(Number.POSITIVE_INFINITY, ctx))).toBe('"Infinity"');
    expect(() => strict.encodeRequest!(Number.POSITIVE_INFINITY, ctx)).toThrow(CodecError);
    expect(writeJson(strict.encodeRequest!(-0, ctx))).toBe("-0");
    expect(Object.is(strict.decodeResponse!(parseJson("-0.0"), ctx), -0)).toBe(true);
  });

  it.each(["float32", "float64"] as const)("%s takes a named literal as it is typed: a text in a field of its own, a JSON string in a JSON editor", (name) => {
    const strict = scalarCodec<number>(name);
    const named = scalarCodec<number>(name, { numbers: { readFromString: false, writeAsString: false, namedLiterals: true } });
    for (const [text, value] of [["NaN", Number.NaN], ["Infinity", Number.POSITIVE_INFINITY], ["-Infinity", Number.NEGATIVE_INFINITY]] as const) {
      for (const input of [text, parseJson(`"${text}"`)]) {
        expect(named.parseRequestInput!(input, ctx)).toBe(value);
        expect(() => strict.parseRequestInput!(input, ctx)).toThrow(CodecError);
      }
    }
    expect(named.parseRequestInput!(parseJson('"1.5"'), ctx)).toBe(1.5);
    expect(() => named.parseRequestInput!(parseJson('"nan"'), ctx)).toThrow(CodecError);
  });

  it("string rejects lone surrogates and enforces UTF-16 length", () => {
    const c = scalarCodec<string>("string", { maxUtf16Length: 3 });
    expect(c.decodeResponse!(parseJson('"😀"'), ctx)).toBe("😀");
    expect(() => c.decodeResponse!(parseJson('"\\ud83d"'), ctx)).toThrow(/surrogate/);
    expect(() => c.decodeResponse!(parseJson('"abcd"'), ctx)).toThrow(/longer/);
  });

  it("boolean keys use True/False like System.Text.Json", () => {
    const c = scalarCodec<boolean>("boolean");
    expect(c.encodeKey!(true, ctx)).toBe("True");
    expect(c.decodeKey!("False", ctx)).toBe(false);
  });
});

describe("object codec", () => {
  const int64 = scalarCodec<bigint>("int64", { numbers: webNumbers });
  const str = scalarCodec<string>("string");
  const user = objectCodec<{ revision: bigint; nickname?: string | null }>({
    id: "demo.User.codec",
    typeId: "demo.User",
    properties: [
      { name: "revision", codec: int64, presence: "required", nullable: false },
      { name: "nickname", codec: str, presence: "optional", nullable: true },
    ],
    nameMatching: "ordinal-ignore-case",
    duplicates: "last-wins",
    readAdditional: "ignore",
    writeAdditional: "ignore",
    request: true,
    response: true,
  });

  it("distinguishes missing, null and undefined", () => {
    expect(user.decodeResponse!(parseJson('{"revision":1}'), ctx)).toEqual({ revision: 1n });
    expect(Object.prototype.hasOwnProperty.call(user.decodeResponse!(parseJson('{"revision":1}'), ctx), "nickname")).toBe(false);
    expect(user.decodeResponse!(parseJson('{"revision":1,"nickname":null}'), ctx)).toEqual({ revision: 1n, nickname: null });
    expect(() => user.encodeRequest!({ revision: 1n, nickname: undefined } as never, ctx)).toThrow(/undefined/);
    expect(() => user.decodeResponse!(parseJson('{"nickname":"x"}'), ctx)).toThrow(/required/);
    expect(writeJson(user.encodeRequest!({ revision: 9007199254740993n }, ctx))).toBe('{"revision":9007199254740993}');
    expect(writeJson(user.encodeRequest!({ revision: 1n, nickname: null }, ctx))).toBe('{"revision":1,"nickname":null}');
  });

  it("applies name matching, duplicate and unknown-member policies", () => {
    expect(user.decodeResponse!(parseJson('{"Revision":1,"REVISION":2}'), ctx)).toEqual({ revision: 2n });
    expect(user.decodeResponse!(parseJson('{"revision":1,"zzz":true}'), ctx)).toEqual({ revision: 1n });
    const strict = objectCodec<{ revision: bigint }>({
      id: "demo.Strict.codec",
      typeId: "demo.Strict",
      properties: [{ name: "revision", codec: int64, presence: "required", nullable: false }],
      nameMatching: "ordinal",
      duplicates: "reject",
      readAdditional: "reject",
      writeAdditional: "reject",
      request: true,
      response: true,
    });
    expect(() => strict.decodeResponse!(parseJson('{"revision":1,"revision":2}'), ctx)).toThrow(/duplicate/);
    expect(() => strict.decodeResponse!(parseJson('{"Revision":1}'), ctx)).toThrow(/unexpected/);
    expect(() => strict.decodeResponse!(parseJson('{"revision":1,"zzz":true}'), ctx)).toThrow(/unexpected/);
  });

  it("applies the duplicate policy to matched names in typed request input", () => {
    const strict = objectCodec({
      id: "strict", typeId: "strict",
      properties: [{ name: "revision", codec: int64, presence: "required", nullable: false }],
      nameMatching: "ordinal-ignore-case", duplicates: "reject",
      readAdditional: "reject", writeAdditional: "reject", request: true, response: true,
    });
    for (const name of ["revision", "Revision", "REVISION"]) {
      const input = parseJson('{"revision":1,"' + name + '":2}');
      expect(() => strict.parseRequestInput!(input, ctx)).toThrow(expect.objectContaining({ code: "duplicate-property", path: "/" + name }));
      expect(user.parseRequestInput!(input, ctx)).toEqual({ revision: 2n });
    }
  });

  it("keeps a JSON null token distinct from semantic null in typed object input", () => {
    const json = scalarCodec("json-value");
    const model = objectCodec({
      id: "model", typeId: "model",
      properties: [
        { name: "element", codec: json, presence: "required", nullable: false },
        { name: "optional", codec: json, presence: "required", nullable: true },
      ],
      nameMatching: "ordinal", duplicates: "reject",
      readAdditional: "reject", writeAdditional: "reject", request: true, response: true,
    });
    const text = '{"element":null,"optional":null}';
    const input = model.parseRequestInput!(parseJson(text), ctx);
    expect(input).toEqual({ element: { kind: "null" }, optional: null });
    expect(writeJson(model.encodeRequest!(input, ctx))).toBe(text);
    expect(() => user.parseRequestInput!(parseJson('{"revision":null}'), ctx)).toThrow(expect.objectContaining({ code: "null-not-allowed", path: "/revision" }));
  });

  it("captures typed request extensions through their codec and preserves the duplicate policy", () => {
    const model = (duplicates: "reject" | "last-wins") => objectCodec<{ title: string; extensions?: Map<string, unknown> }>({
      id: "extra", typeId: "extra",
      properties: [{ name: "title", codec: str, presence: "required", nullable: false }],
      nameMatching: "ordinal-ignore-case", duplicates,
      readAdditional: "capture", writeAdditional: "ignore", request: true, response: false,
      extension: scalarCodec("json-value"), extensionProperty: "extensions",
    });
    const strict = model("reject");
    const text = '{"title":"x","n":9007199254740993.0000,"N":null,"extensions":[true]}';
    const input = strict.parseRequestInput!(parseJson(text), ctx);
    expect(input.extensions?.size).toBe(3);
    expect(writeJson(strict.encodeRequest!(input, ctx))).toBe(text);
    const repeated = parseJson('{"title":"x","a/b":1,"a/b":2}');
    expect(() => strict.parseRequestInput!(repeated, ctx)).toThrow(expect.objectContaining({ code: "duplicate-property", path: "/a~1b" }));
    expect(model("last-wins").parseRequestInput!(repeated, ctx).extensions?.get("a/b")).toEqual({ kind: "number", text: "2" });
  });

  it("never creates prototype-bearing keys", () => {
    const out = user.decodeResponse!(parseJson('{"revision":1,"__proto__":{"polluted":true},"constructor":1}'), ctx) as Record<string, unknown>;
    expect(Object.getPrototypeOf(out)).toBeNull();
    expect((({}) as Record<string, unknown>)["polluted"]).toBeUndefined();
  });

  it("captures extension data with a value codec and reports the failing path", () => {
    const jsonValue = scalarCodec("json-value");
    const problem = objectCodec<{ title?: string; extensions?: Map<string, unknown> }>({
      id: "demo.Problem.codec",
      typeId: "demo.Problem",
      properties: [{ name: "title", codec: str, presence: "optional", nullable: false }],
      nameMatching: "ordinal",
      duplicates: "reject",
      readAdditional: "capture",
      writeAdditional: "capture",
      extension: jsonValue,
      extensionProperty: "extensions",
      request: false,
      response: true,
    });
    const decoded = problem.decodeResponse!(parseJson('{"title":"x","traceId":"abc","n":9007199254740993.0000}'), ctx);
    expect(() => problem.validateDomain({ extensions: new Map([[1, parseJson("null")]]) }, ctx)).toThrow(CodecError);
    expect(decoded.extensions?.get("n")).toEqual({ kind: "number", text: "9007199254740993.0000" });
    expect(problem.encodeRequest).toBeUndefined();
    try {
      user.decodeResponse!(parseJson('{"revision":"x"}'), ctx);
      throw new Error("unreachable");
    } catch (e) {
      expect(e).toBeInstanceOf(CodecError);
      expect((e as CodecError).path).toBe("/revision");
    }
  });
});

describe("collections", () => {
  it("arrays keep order, reject holes and honour element nullability", () => {
    const arr = arrayCodec<bigint>({ id: "a", typeId: "a", element: scalarCodec("int64"), elementNullable: false });
    expect(arr.decodeResponse!(parseJson("[1,2,3]"), ctx)).toEqual([1n, 2n, 3n]);
    expect(() => arr.decodeResponse!(parseJson("[1,null]"), ctx)).toThrow(/null/);
    expect(() => arr.encodeRequest!([1n, , 3n] as never, ctx)).toThrow(/holes/);
    const inherited = Object.setPrototypeOf(new Array<bigint>(1), [1n]);
    expect(() => arr.encodeRequest!(inherited, ctx)).toThrow(/holes/);
    const nullable = arrayCodec<bigint>({ id: "b", typeId: "b", element: scalarCodec("int64"), elementNullable: true });
    expect(writeJson(nullable.encodeRequest!([1n, null], ctx))).toBe("[1,null]");
  });

  it("maps use the key codec and comparer, rejecting collisions after encoding", () => {
    const map = mapCodec<string, bigint>({ id: "m", typeId: "m", key: scalarCodec("string"), value: scalarCodec("int64"), valueNullable: false, comparer: "ordinal-ignore-case" });
    const decoded = map.decodeResponse!(parseJson('{"a":1,"B":2}'), ctx);
    expect(decoded.get("A")).toBe(1n);
    expect(decoded.size).toBe(2);
    expect(() => map.decodeResponse!(parseJson('{"a":1,"A":2}'), ctx)).toThrow(/duplicate/);
    const value = TisiliaMap.from<string, bigint>("ordinal-ignore-case", (k) => k, [["x", 1n]]);
    expect(writeJson(map.encodeRequest!(value, ctx))).toBe('{"x":1}');
    const intKeys = mapCodec<number, string>({ id: "m2", typeId: "m2", key: scalarCodec("int32"), value: scalarCodec("string"), valueNullable: false, comparer: "structural" });
    expect([...intKeys.decodeResponse!(parseJson('{"01":"a"}'), ctx).entries()]).toEqual([[1, "a"]]);
  });

  it("maps take Explorer input like a response: keys through the key grammar, values through the value codec's input", () => {
    const map = mapCodec<string, bigint>({ id: "m", typeId: "m", key: scalarCodec("string"), value: scalarCodec("int64"), valueNullable: false, comparer: "ordinal-ignore-case" });
    const input = map.parseRequestInput!(parseJson('{"a":"9007199254740993","B":2}'), ctx);
    expect(input.get("A")).toBe(9007199254740993n);
    expect(writeJson(map.encodeRequest!(input, ctx))).toBe('{"a":9007199254740993,"B":2}');
    expect(() => map.parseRequestInput!(parseJson('{"a":1,"A":2}'), ctx)).toThrow(/duplicate/);
    expect(() => map.parseRequestInput!(parseJson('{"a":null}'), ctx)).toThrow(/null/);
    expect(() => map.parseRequestInput!(parseJson("[1]"), ctx)).toThrow(/object required/);
    expect(() => map.parseRequestInput!("{}", ctx)).toThrow(/JSON value editor/);
    const nullableValues = mapCodec<number, string>({ id: "m3", typeId: "m3", key: scalarCodec("int32"), value: scalarCodec("string"), valueNullable: true, comparer: "structural" });
    expect([...nullableValues.parseRequestInput!(parseJson('{"01":null,"2":"b"}'), ctx).entries()]).toEqual([[1, null], [2, "b"]]);
    expect(() => nullableValues.parseRequestInput!(parseJson('{"x":"a"}'), ctx)).toThrow(CodecError);
  });

  it("nullable wrapper passes null through without calling the inner codec", () => {
    const c = nullableCodec(scalarCodec<bigint>("int64"));
    expect(c.decodeResponse!(parseJson("null"), ctx)).toBeNull();
    expect(writeJson(c.encodeRequest!(null, ctx))).toBe("null");
    expect(c.decodeResponse!(parseJson("5"), ctx)).toBe(5n);
  });
});

describe("extension data", () => {
  it("is held under the first name that no declared property has", () => {
    const named = (...names: string[]) => extensionPropertyOf(names.map((name) => ({ name })));
    expect([named(), named("a", "Extensions"), named("extensions"), named("extensions2", "extensions"), named("extensions2")]).toEqual(["extensions", "extensions", "extensions2", "extensions3", "extensions"]);
  });
});

describe("enum codec", () => {
  const color = enumCodec({
    id: "e",
    typeId: "e",
    underlying: "int32",
    flags: false,
    allowUndefinedInteger: true,
    stringForm: true,
    members: [
      { name: "Red", value: 1n },
      { name: "Green", value: 2n },
    ],
  });
  it("follows JsonStringEnumConverter behaviour observed on .NET 11", () => {
    expect(color.decodeResponse!(parseJson('"Red"'), ctx)).toBe(1);
    expect(color.decodeResponse!(parseJson('"red"'), ctx)).toBe(1);
    expect(color.decodeResponse!(parseJson('"999"'), ctx)).toBe(999);
    expect(color.decodeResponse!(parseJson("2"), ctx)).toBe(2);
    expect(writeJson(color.encodeRequest!(1, ctx))).toBe('"Red"');
    expect(writeJson(color.encodeRequest!(999, ctx))).toBe("999");
    expect(color.encodeKey!(1, ctx)).toBe("Red");
  });
  it("flags compose and undefined bits fall back to numbers", () => {
    const perm = enumCodec({
      id: "p",
      typeId: "p",
      underlying: "int32",
      flags: true,
      allowUndefinedInteger: true,
      stringForm: true,
      members: [
        { name: "None", value: 0n },
        { name: "Read", value: 1n },
        { name: "Write", value: 2n },
      ],
    });
    expect(writeJson(perm.encodeRequest!(3, ctx))).toBe('"Read, Write"');
    expect(perm.decodeResponse!(parseJson('"Read,Write"'), ctx)).toBe(3);
    expect(writeJson(perm.encodeRequest!(9, ctx))).toBe("9");
    expect(writeJson(perm.encodeRequest!(0, ctx))).toBe('"None"');
  });
  it("reads and writes names alone where the converter takes no integers", () => {
    // .NET 11, new JsonStringEnumConverter(null, allowIntegerValues: false): an integer is refused in both directions, in a string too
    const strict = enumCodec({
      id: "s",
      typeId: "s",
      underlying: "int32",
      flags: false,
      allowUndefinedInteger: false,
      stringForm: true,
      namesOnly: true,
      members: [
        { name: "Red", value: 1n },
        { name: "Green", value: 2n },
      ],
    });
    expect(writeJson(strict.encodeRequest!(2, ctx))).toBe('"Green"');
    expect(strict.decodeResponse!(parseJson('"green"'), ctx)).toBe(2);
    expect(() => strict.encodeRequest!(9, ctx)).toThrow("undefined enum value");
    for (const text of ["2", '"2"', '"9"']) {
      expect(() => strict.decodeResponse!(parseJson(text), ctx), text).toThrow(CodecError);
    }
    // the key of a dictionary is the number of a value without a name, which the server does not read back
    const counts = mapCodec<number | bigint, number>({ id: "m", typeId: "m", key: strict, value: scalarCodec("int32", { numbers: webNumbers }), valueNullable: false, comparer: "structural" });
    const read = counts.decodeResponse!(parseJson('{"Red":1,"9":2}'), ctx);
    expect([...read.entries()]).toEqual([[1, 1], [9, 2]]);
    expect([read.get(1), read.get(9), read.get(7)]).toEqual([1, 2, undefined]);
    expect(() => counts.encodeRequest!(read, ctx)).toThrow("undefined enum value");
    expect(() => counts.decodeResponse!(parseJson('{"9":1,"+9":2}'), ctx)).toThrow("duplicate map key");
    expect(() => strict.decodeKey!("3000000000", ctx)).toThrow("enum value outside int32");
  });
  it("takes a combination of flags apart from the members of more bits", () => {
    const options = { id: "f", typeId: "f", underlying: "int32", flags: true, stringForm: true, members: [
      { name: "A", value: 1n },
      { name: "C", value: 4n },
      { name: "AB", value: 3n },
    ] } as const;
    // .NET 11 writes 7 as "AB, C"; 2 and 6 have no name, which only a converter that takes integers writes
    const open = enumCodec({ ...options, allowUndefinedInteger: true });
    expect([1, 2, 3, 4, 5, 6, 7].map((v) => writeJson(open.encodeRequest!(v, ctx)))).toEqual(['"A"', "2", '"AB"', '"C"', '"A, C"', "6", '"AB, C"']);
    const strict = enumCodec({ ...options, allowUndefinedInteger: false, namesOnly: true });
    expect([1, 3, 5, 7].map((v) => writeJson(strict.encodeRequest!(v, ctx)))).toEqual(['"A"', '"AB"', '"A, C"', '"AB, C"']);
    for (const value of [0, 2, 6, 8]) {
      expect(() => strict.encodeRequest!(value, ctx), String(value)).toThrow("undefined enum value");
    }
  });
  it("reads a name as written before reading it in another case", () => {
    // .NET 11, members Ab = 1 and AB = 2 without a naming policy: the server writes "Ab" and "AB", and reads "ab" as Ab
    const clash = enumCodec({
      id: "x",
      typeId: "x",
      underlying: "int32",
      flags: false,
      allowUndefinedInteger: true,
      stringForm: true,
      members: [
        { name: "Ab", value: 1n },
        { name: "AB", value: 2n },
      ],
    });
    expect(clash.decodeResponse!(parseJson('"Ab"'), ctx)).toBe(1);
    expect(clash.decodeResponse!(parseJson('"AB"'), ctx)).toBe(2);
    expect(clash.decodeResponse!(parseJson('"ab"'), ctx)).toBe(1);
    expect(clash.decodeKey!("AB", ctx)).toBe(2);
    expect(writeJson(clash.encodeRequest!(2, ctx))).toBe('"AB"');
  });
  it("reads a whole text as a name before reading it as a number or a list of names", () => {
    // .NET 11: [JsonStringEnumMemberName("2")] One = 1, Two = 2 and [JsonStringEnumMemberName("a, b")] Pair = 3
    const named = enumCodec({
      id: "n",
      typeId: "n",
      underlying: "int32",
      flags: false,
      allowUndefinedInteger: true,
      stringForm: true,
      members: [
        { name: "2", value: 1n },
        { name: "Two", value: 2n },
        { name: "a, b", value: 3n },
      ],
    });
    for (const [text, value] of [["2", 1], [" 2 ", 1], ["Two", 2], ["a, b", 3], ["3", 3], ["7", 7]] as const) {
      expect(named.decodeResponse!(parseJson(JSON.stringify(text)), ctx), text).toBe(value);
      expect(named.decodeKey!(text, ctx), text).toBe(value);
    }
    expect([1, 2, 3, 7].map((v) => named.encodeKey!(v, ctx))).toEqual(["2", "Two", "a, b", "7"]);
    // a value without a name is written as its number, which would be read as the member that is named so
    const taken = enumCodec({ id: "t", typeId: "t", underlying: "int32", flags: false, allowUndefinedInteger: true, stringForm: true, members: [{ name: "2", value: 1n }] });
    expect(() => taken.encodeKey!(2, ctx)).toThrow(expect.objectContaining({ code: "domain-rule" }));
    expect(writeJson(taken.encodeRequest!(2, ctx))).toBe("2");
  });
  it.each(["int64", "uint64"] as const)("rejects unsafe numbers for %s enums before encoding them as a different value", (underlying) => {
    const c = enumCodec({ id: "e", typeId: "e", underlying, flags: false, allowUndefinedInteger: true, stringForm: false, members: [] });
    const exact = 9007199254740993n;
    expect(writeJson(c.encodeRequest!(exact, ctx))).toBe("9007199254740993");
    expect(c.decodeResponse!(parseJson("9007199254740993"), ctx)).toBe(exact);
    expect(() => c.encodeRequest!(Number(exact), ctx)).toThrow(CodecError);
    expect(() => c.encodeKey!(Number(exact), ctx)).toThrow(CodecError);
  });

  it("reports malformed enum input through the codec instead of the native bigint parser", () => {
    for (const text of ["1.5", "1e2"]) {
      expect(() => color.parseRequestInput!(parseJson(text), ctx)).toThrow(CodecError);
    }
  });

  it("uses the underlying unsigned grammar for enum numbers", () => {
    const c = enumCodec({ id: "e", typeId: "e", underlying: "uint32", flags: false, allowUndefinedInteger: true, stringForm: true, members: [] });
    expect(() => c.decodeResponse!(parseJson("-0"), ctx)).toThrow(CodecError);
    expect(() => c.parseRequestInput!(parseJson("-0"), ctx)).toThrow(CodecError);
    expect(c.decodeResponse!(parseJson("0"), ctx)).toBe(0);
    // Enum keys go through Enum.TryParse, unlike unsigned integer keys.
    expect(c.decodeKey!("-0", ctx)).toBe(0);
    expect(c.decodeKey!("+1", ctx)).toBe(1);
    expect(color.decodeResponse!(parseJson("-0"), ctx)).toBe(0);
  });

  it("numeric enums keep undefined integers and 64-bit bases as bigint", () => {
    const big = enumCodec({ id: "b", typeId: "b", underlying: "uint64", flags: false, allowUndefinedInteger: true, stringForm: false, members: [{ name: "Max", value: 18446744073709551615n }] });
    expect(big.decodeResponse!(parseJson("18446744073709551615"), ctx)).toBe(18446744073709551615n);
    expect(() => big.decodeResponse!(parseJson('"Max"'), ctx)).toThrow(CodecError);
    const closed = enumCodec({ id: "c", typeId: "c", underlying: "int32", flags: false, allowUndefinedInteger: false, stringForm: false, members: [{ name: "A", value: 1n }] });
    expect(() => closed.decodeResponse!(parseJson("2"), ctx)).toThrow(/undefined/);
  });
});

describe("enum name codec", () => {
  // JsonStringEnumConverter(allowIntegerValues: false) on .NET 11 refuses numbers and integer strings, and refuses to write a value no
  // member defines; it writes each member's serialized name
  const kind = enumNameCodec({ id: "k", typeId: "k", names: ["usage", "stock"] });
  it("holds the names the server writes and writes exactly those names", () => {
    expect(kind.decodeResponse!(parseJson('"stock"'), ctx)).toBe("stock");
    expect(writeJson(kind.encodeRequest!("usage", ctx))).toBe('"usage"');
    expect(kind.validateDomain("stock", ctx)).toBe("stock");
    expect(kind.encodeKey!("stock", ctx)).toBe("stock");
    expect(kind.decodeKey!("usage", ctx)).toBe("usage");
    expect(kind.parseRequestInput!(" stock ", ctx)).toBe("stock");
  });
  it("refuses an integer, a name it does not hold and a name in another case", () => {
    expect(() => kind.decodeResponse!(parseJson("1"), ctx)).toThrow(CodecError);
    expect(() => kind.decodeResponse!(parseJson('"1"'), ctx)).toThrow(/unknown enum member name/);
    expect(() => kind.decodeResponse!(parseJson('"Stock"'), ctx)).toThrow(/unknown enum member name/);
    expect(() => kind.encodeRequest!(1 as unknown as string, ctx)).toThrow(CodecError);
    expect(() => kind.decodeKey!("7", ctx)).toThrow(CodecError);
  });
});

describe("tagged union", () => {
  it("a variant cannot change its discriminator while reading the selected shape", () => {
    const variant = (id: string) => objectCodec<{ kind: string; n: number }>({
      id, typeId: id, properties: [
        { name: "kind", codec: scalarCodec("string"), presence: "required", nullable: false },
        { name: "n", codec: scalarCodec("int32"), presence: "required", nullable: false },
      ],
      nameMatching: "ordinal-ignore-case", duplicates: "last-wins", readAdditional: "reject",
      writeAdditional: "reject", request: true, response: true,
    });
    const shape = taggedUnionCodec<{ kind: string; n: number }>({
      id: "shape", typeId: "shape", discriminator: "kind", tagProperty: "kind",
      variants: ["a", "b"].map(tag => ({ tag, codec: variant(tag) })),
    });
    for (const read of [shape.decodeResponse!, shape.parseRequestInput!]) {
      for (const name of ["kind", "Kind", "KIND"]) {
        expect(() => read(parseJson(`{"kind":"a","n":1,"${name}":"b"}`), ctx)).toThrow(/discriminator/);
      }
      expect(read(parseJson('{"kind":"a","n":1,"N":2}'), ctx)).toEqual({ kind: "a", n: 2 });
    }
  });

  it("dispatches on the discriminator literal only", () => {
    const circle = objectCodec<{ $type: "circle"; r: number }>({
      id: "circle",
      typeId: "circle",
      properties: [
        { name: "$type", codec: scalarCodec("string"), presence: "required", nullable: false },
        { name: "r", codec: scalarCodec("float64"), presence: "required", nullable: false },
      ],
      nameMatching: "ordinal",
      duplicates: "reject",
      readAdditional: "ignore",
      writeAdditional: "ignore",
      request: true,
      response: true,
    });
    const shape = taggedUnionCodec<{ $type: "circle"; r: number }>({ id: "shape", typeId: "shape", discriminator: "$type", tagProperty: "$type", variants: [{ tag: "circle", codec: circle }] });
    expect(shape.decodeResponse!(parseJson('{"r":1,"$type":"circle"}'), ctx)).toEqual({ $type: "circle", r: 1 });
    expect(() => shape.decodeResponse!(parseJson('{"$type":"nope","r":1}'), ctx)).toThrow(/discriminator/);
    expect(() => shape.decodeResponse!(parseJson('{"r":1}'), ctx)).toThrow(/discriminator/);
    expect(writeJson(shape.encodeRequest!({ $type: "circle", r: 1.5 }, ctx))).toBe('{"$type":"circle","r":1.5}');
    // Explorer input: the discriminator picks the variant, which reads the whole object
    const input = shape.parseRequestInput!(parseJson('{"r":2.5,"$type":"circle"}'), ctx);
    expect(input).toEqual({ $type: "circle", r: 2.5 });
    expect(writeJson(shape.encodeRequest!(input, ctx))).toBe('{"$type":"circle","r":2.5}');
    expect(() => shape.parseRequestInput!(parseJson('{"$type":"nope","r":1}'), ctx)).toThrow(/discriminator/);
    expect(() => shape.parseRequestInput!(parseJson('{"r":1}'), ctx)).toThrow(/discriminator/);
    expect(() => shape.parseRequestInput!(parseJson('"circle"'), ctx)).toThrow(/object required/);
  });
});

describe("union without a discriminator", () => {
  const point = (directions: { readonly request: boolean; readonly response: boolean }) => objectCodec<{ x: number }>({
    id: "point", typeId: "point", properties: [{ name: "x", codec: scalarCodec("int32"), presence: "required", nullable: false }],
    nameMatching: "ordinal", duplicates: "reject", readAdditional: "ignore", writeAdditional: "ignore", ...directions,
  });
  const both = point({ request: true, response: true });
  const any = untaggedUnionCodec<unknown>({
    id: "any", typeId: "any", cases: [
      { value: "number", tokens: ["number"], codec: scalarCodec("int64") },
      { value: "boolean", tokens: ["boolean"], codec: scalarCodec("boolean") },
      { value: "bytes", tokens: ["string"], codec: scalarCodec("bytes") },
      { value: "array", tokens: ["array"], codec: arrayCodec<number>({ id: "list", typeId: "list", element: scalarCodec("int32"), elementNullable: false }) },
      { value: "object", tokens: ["object"], codec: () => both },
    ],
  });
  const own = untaggedUnionCodec<unknown>({
    id: "own", typeId: "own", cases: [
      // a decimal that the server reads from a string as well
      { value: "decimal", tokens: ["number", "string"], codec: scalarCodec("decimal", { numbers: webNumbers }) },
      { value: "map", tokens: ["object"], codec: mapCodec<string, number>({ id: "map", typeId: "map", key: scalarCodec("string"), value: scalarCodec("int32"), valueNullable: false, comparer: "ordinal" }) },
    ],
  });
  const zoned = untaggedUnionCodec<unknown>({
    id: "zoned", typeId: "zoned", cases: [
      { value: "datetime", tokens: ["string"], codec: scalarCodec("datetime") },
      { value: "object", tokens: ["object"], codec: both },
    ],
  });

  it.each([
    ["any", "5", 5n], ["any", "true", true], ["any", '"AAE="', new Uint8Array([0, 1])], ["any", "[1,2]", [1, 2]], ["any", '{"x":1}', { x: 1 }],
    ["own", "1.50", decimalFromString("1.50")], ["zoned", '{"x":2}', { x: 2 }],
  ] as const)("reads and writes the case of %s that is %s", (name, json, value) => {
    const union = { any, own, zoned }[name];
    expect(union.decodeResponse!(parseJson(json), ctx)).toEqual(value);
    expect(union.parseRequestInput!(parseJson(json), ctx)).toEqual(value);
    expect(union.validateDomain(value, ctx)).toEqual(value);
    expect(writeJson(union.encodeRequest!(value, ctx))).toBe(json);
  });

  it("takes a case that is of two kinds of JSON from both", () => {
    expect([own.parseRequestInput!(parseJson('"1.50"'), ctx), own.parseRequestInput!(parseJson("1.50"), ctx)]).toEqual([decimalFromString("1.50"), decimalFromString("1.50")]);
  });

  it("knows every kind of a DateTime as the one case", () => {
    for (const [json, kind] of [["2026-12-26T09:00:00Z", "datetime-utc"], ["2026-12-26T09:00:00", "datetime-unspecified"]]) {
      const value = zoned.decodeResponse!(parseJson(JSON.stringify(json)), ctx);
      expect(value).toMatchObject({ kind });
      expect(writeJson(zoned.encodeRequest!(value, ctx))).toBe(JSON.stringify(json));
    }
  });

  it("takes a map, and an object that has a kind of its own, for what they are", () => {
    const map = own.decodeResponse!(parseJson('{"a":1}'), ctx);
    expect(map).toBeInstanceOf(TisiliaMap);
    for (const value of [map, new Map([["a", 1]])]) {
      expect(writeJson(own.encodeRequest!(value, ctx))).toBe('{"a":1}');
    }
    // an object of the application with a member called kind is an object, unless a case is the runtime's value of that kind
    expect(any.validateDomain({ x: 1, kind: "decimal" }, ctx)).toEqual({ x: 1 });
    expect(() => own.validateDomain({ x: 1, kind: "other" }, ctx)).toThrow("the value is none of the union's cases (decimal, map)");
  });

  it("names a value and a JSON kind that no case has, and tries no case in order", () => {
    for (const value of [null, undefined, "text", Symbol("a"), () => 1]) {
      expect(() => any.encodeRequest!(value, ctx)).toThrow(expect.objectContaining({ code: "type-mismatch" }));
      expect(() => any.validateDomain(value, ctx)).toThrow("the value is none of the union's cases (number, boolean, bytes, array, object)");
    }
    for (const read of [any.decodeResponse!, any.parseRequestInput!]) {
      expect(() => read(parseJson("null"), ctx)).toThrow("no case of the union is a JSON null");
    }
    // the case of the kind says what is wrong with the value, and where
    expect(() => any.decodeResponse!(parseJson('{"x":"1"}'), ctx)).toThrow(expect.objectContaining({ path: "/x" }));
    expect(() => any.encodeRequest!(1.5, ctx)).toThrow(CodecError);
    // text alone does not say whether 42 is a number or a string
    expect(() => any.parseRequestInput!("42", ctx)).toThrow("union input requires a JSON value editor");
  });

  it("names a case whose codec does not go the way that is asked", () => {
    const oneWay = (directions: { readonly request: boolean; readonly response: boolean }) => untaggedUnionCodec<unknown>({ id: "u", typeId: "u", cases: [{ value: "object", tokens: ["object"], codec: point(directions) }] });
    expect(() => oneWay({ request: false, response: true }).encodeRequest!({ x: 1 }, ctx)).toThrow("codec 'point' has no request capability");
    expect(() => oneWay({ request: true, response: false }).decodeResponse!(parseJson('{"x":1}'), ctx)).toThrow("codec 'point' has no response capability");
    const { parseRequestInput: _, ...noInput } = both;
    expect(() => untaggedUnionCodec<unknown>({ id: "u", typeId: "u", cases: [{ value: "object", tokens: ["object"], codec: noInput }] }).parseRequestInput!(parseJson('{"x":1}'), ctx)).toThrow("codec 'point' has no request input capability");
  });
});

describe("JSON null as a value (lossless json-value)", () => {
  const json = scalarCodec("json-value");
  const holder = objectCodec<{ element: unknown; maybe?: unknown; text: string }>({
    id: "demo.Holder.codec",
    typeId: "demo.Holder",
    properties: [
      { name: "element", codec: json, presence: "required", nullable: false },
      { name: "maybe", codec: nullableCodec(json), presence: "optional", nullable: true },
      { name: "text", codec: scalarCodec("string"), presence: "required", nullable: false },
    ],
    nameMatching: "ordinal",
    duplicates: "last-wins",
    readAdditional: "ignore",
    writeAdditional: "ignore",
    request: true,
    response: true,
  });

  it("decodes null of a non-nullable json-value member as the JSON value null, and of a nullable one as semantic null", () => {
    expect(holder.decodeResponse!(parseJson('{"element":null,"maybe":null,"text":"t"}'), ctx)).toEqual({ element: { kind: "null" }, maybe: null, text: "t" });
    expect(writeJson(holder.encodeRequest!({ element: { kind: "null" }, text: "t" }, ctx))).toBe('{"element":null,"text":"t"}');
    // any other non-nullable type still rejects the token
    expect(() => holder.decodeResponse!(parseJson('{"element":1,"text":null}'), ctx)).toThrow(/text/);
  });

  it("keeps JSON null items and values of json-value arrays and maps", () => {
    const items = arrayCodec<unknown>({ id: "demo.Items.codec", typeId: "demo.Items", element: json, elementNullable: false });
    expect(items.decodeResponse!(parseJson("[null,1]"), ctx)).toEqual([{ kind: "null" }, { kind: "number", text: "1" }]);
    const values = mapCodec<string, unknown>({ id: "demo.Values.codec", typeId: "demo.Values", key: scalarCodec("string"), value: json, valueNullable: false, comparer: "ordinal" });
    expect(values.decodeResponse!(parseJson('{"a":null}'), ctx).get("a")).toEqual({ kind: "null" });
  });
});

describe("reference metadata (ReferenceHandler.Preserve)", () => {
  const item = (referenceMetadata?: boolean) => objectCodec<{ name: string }>({
    id: "item", typeId: "item",
    properties: [{ name: "name", codec: scalarCodec("string"), presence: "required", nullable: false }],
    nameMatching: "ordinal", duplicates: "reject", readAdditional: "ignore", writeAdditional: "reject", request: true, response: true,
    ...(referenceMetadata === true ? { referenceMetadata } : {}),
  });

  type Node = { name: string; next?: Node | null; other?: Node | null };
  const node = (marks: { readonly response?: boolean; readonly request?: boolean } = {}): Codec<Node> => {
    const self: Codec<Node> = objectCodec<Node>({
      id: "node", typeId: "node",
      properties: [
        { name: "name", codec: scalarCodec("string"), presence: "required", nullable: false },
        { name: "next", codec: () => self, presence: "optional", nullable: true },
        { name: "other", codec: () => self, presence: "optional", nullable: true },
      ],
      nameMatching: "ordinal", duplicates: "reject", readAdditional: "ignore", writeAdditional: "reject", request: true, response: true,
      ...(marks.response === true ? { referenceMetadata: true } : {}),
      ...(marks.request === true ? { requestReferenceMetadata: true } : {}),
    });
    return self;
  };
  const decode = <T>(codec: Codec<T>, text: string): T => codec.decodeResponse!(parseJson(text), createCodecContext());
  const encode = <T>(codec: Codec<T>, value: T): string => writeJson(codec.encodeRequest!(value, createCodecContext()));

  it("objects drop their leading $id, and a $ref is the value written before: shared or an ancestor", () => {
    expect(decode(item(true), '{"$id":"1","name":"a"}')).toEqual({ name: "a" });
    const shared = decode(node({ response: true }), '{"$id":"1","name":"a","next":{"$id":"2","name":"b"},"other":{"$ref":"2"}}');
    expect(shared.next).toBe(shared.other);
    const cyclic = decode(node({ response: true }), '{"$id":"1","name":"a","next":{"$id":"2","name":"b","next":{"$ref":"1"}}}');
    expect(cyclic.next!.next).toBe(cyclic);
    expect(() => decode(node({ response: true }), '{"$id":"1","name":"a","next":{"$ref":"2"}}')).toThrow(/had not written/);
    expect(() => decode(node({ response: true }), '{"$id":"1","name":"a","next":{"$ref":"1","name":"x"}}')).toThrow(/no other property/);
    expect(() => decode(node({ response: true }), '{"$id":"1","name":"a","next":{"$id":"1","name":"b"}}')).toThrow(/twice/);
    expect(() => decode(item(true), '{"name":"a"}')).toThrow(/"\$id" first/);
    expect(() => decode(item(true), '{"$id":1,"name":"a"}')).toThrow(/"\$id" first/);
    // a value type carries no metadata: its first property named $id is data, never stripped
    expect(() => decode(item(), '{"$id":"1","name":"a"}')).toThrow(/unexpected property '\$id'/);
    // ids are per call: a second response numbers its values from "1" again
    const codec = node({ response: true });
    decode(codec, '{"$id":"1","name":"a"}');
    expect(decode(codec, '{"$id":"1","name":"b"}')).toEqual({ name: "b" });
  });

  it("requests write $id and $ref only for a value reached again where the server reads them", () => {
    const b: Node = { name: "b" };
    const cyclic: Node = { name: "a" };
    cyclic.next = cyclic;
    expect(encode(node({ request: true }), { name: "a", next: { name: "b" } })).toBe('{"name":"a","next":{"name":"b"}}');
    expect(encode(node({ request: true }), { name: "a", next: b, other: b })).toBe('{"name":"a","next":{"$id":"2","name":"b"},"other":{"$ref":"2"}}');
    expect(encode(node({ request: true }), cyclic)).toBe('{"$id":"1","name":"a","next":{"$ref":"1"}}');
    // where the server reads no reference, a shared value is written twice and a value inside itself is refused
    expect(encode(node(), { name: "a", next: b, other: b })).toBe('{"name":"a","next":{"name":"b"},"other":{"name":"b"}}');
    expect(() => encode(node(), cyclic)).toThrow(/contains itself/);
    // validation keeps the graph: the copy is a cycle too
    const copy = node().validateDomain(cyclic, createCodecContext());
    expect(copy).not.toBe(cyclic);
    expect(copy.next).toBe(copy);
  });

  it("collections read {$id, $values}, and a $ref is the collection or element written before", () => {
    const list = arrayCodec<Node>({ id: "list", typeId: "list", element: node({ response: true, request: true }), elementNullable: false, referenceMetadata: true, requestReferenceMetadata: true });
    expect(decode(list, '{"$id":"1","$values":[{"$id":"2","name":"a"}]}')).toEqual([{ name: "a" }]);
    const items = decode(list, '{"$id":"1","$values":[{"$id":"2","name":"a"},{"$ref":"2"}]}');
    expect(items[0]).toBe(items[1]);
    expect(() => decode(list, '[{"$id":"2","name":"a"}]')).toThrow(/"\$values"/);
    expect(() => decode(list, '{"$id":"1","$values":[],"x":1}')).toThrow(/"\$values"/);
    expect(() => decode(list, '{"$ref":"1"}')).toThrow(/had not written/);
    const holder = objectCodec<{ a: readonly (Node | null)[]; b: readonly (Node | null)[] }>({
      id: "holder", typeId: "holder",
      properties: [{ name: "a", codec: list, presence: "required", nullable: false }, { name: "b", codec: list, presence: "required", nullable: false }],
      nameMatching: "ordinal", duplicates: "reject", readAdditional: "ignore", writeAdditional: "reject", request: true, response: true, referenceMetadata: true, requestReferenceMetadata: true,
    });
    const lists = decode(holder, '{"$id":"1","a":{"$id":"2","$values":[]},"b":{"$ref":"2"}}');
    expect(lists.a).toBe(lists.b);
    const x: Node = { name: "x" };
    const shared = [x, x];
    expect(encode(list, shared)).toBe('[{"$id":"2","name":"x"},{"$ref":"2"}]');
    expect(encode(holder, { a: shared, b: shared })).toBe('{"a":{"$id":"2","$values":[{"$id":"3","name":"x"},{"$ref":"3"}]},"b":{"$ref":"2"}}');
    const array = arrayCodec<bigint>({ id: "array", typeId: "array", element: scalarCodec("int64"), elementNullable: false });
    expect(decode(array, "[1,2]")).toEqual([1n, 2n]);
    expect(encode(list, [{ name: "a" }])).toBe('[{"name":"a"}]');
  });

  it("dictionaries drop only their first $id: a later \"$id\" key is data", () => {
    const map = mapCodec<string, string>({ id: "m", typeId: "m", key: scalarCodec("string"), value: scalarCodec("string"), valueNullable: false, comparer: "ordinal", referenceMetadata: true });
    expect([...map.decodeResponse!(parseJson('{"$id":"5","$id":"1","x":"y"}'), ctx).entries()]).toEqual([["$id", "1"], ["x", "y"]]);
    const immutable = mapCodec<string, string>({ id: "i", typeId: "i", key: scalarCodec("string"), value: scalarCodec("string"), valueNullable: false, comparer: "ordinal" });
    expect([...immutable.decodeResponse!(parseJson('{"$id":"1","a":"b"}'), ctx).entries()]).toEqual([["$id", "1"], ["a", "b"]]);
  });

  it("unions find the discriminator after $id, and a $ref is a value of one of their variants", () => {
    const circle = objectCodec<{ $type: "circle"; r: number }>({
      id: "circle", typeId: "circle",
      properties: [
        { name: "$type", codec: scalarCodec("string"), presence: "required", nullable: false },
        { name: "r", codec: scalarCodec("float64"), presence: "required", nullable: false },
      ],
      nameMatching: "ordinal", duplicates: "reject", readAdditional: "ignore", writeAdditional: "ignore", request: true, response: true, referenceMetadata: true,
    });
    const shape = taggedUnionCodec<{ $type: "circle"; r: number }>({ id: "shape", typeId: "shape", discriminator: "$type", tagProperty: "$type", variants: [{ tag: "circle", codec: circle }], referenceMetadata: true });
    expect(shape.decodeResponse!(parseJson('{"$id":"1","$type":"circle","r":2.5}'), ctx)).toEqual({ $type: "circle", r: 2.5 });
    const shapes = arrayCodec<{ $type: "circle"; r: number }>({ id: "shapes", typeId: "shapes", element: shape, elementNullable: false });
    const read = decode(shapes, '[{"$id":"1","$type":"circle","r":2.5},{"$ref":"1"}]');
    expect(read[0]).toBe(read[1]);
    // the value first written at a position of another type has another shape here
    const mixed = objectCodec<{ item: { name: string }; shape: { $type: "circle"; r: number } }>({
      id: "mixed", typeId: "mixed",
      properties: [{ name: "item", codec: item(true), presence: "required", nullable: false }, { name: "shape", codec: shape, presence: "required", nullable: false }],
      nameMatching: "ordinal", duplicates: "reject", readAdditional: "ignore", writeAdditional: "reject", request: true, response: true, referenceMetadata: true,
    });
    expect(() => decode(mixed, '{"$id":"1","item":{"$id":"2","name":"a"},"shape":{"$ref":"2"}}')).toThrow(/another type/);
  });
});

describe("request maps", () => {
  // DotnetStjOracle: the CLR dictionary keeps the first spelling of a key even when a later entry replaces its value.
  it.each([
    ["decimal", "1.20", "1.2", "12"],
    ["decimal", "-0.00", "0", "0.01"],
    ["datetime-offset", "2026-01-02T00:00:00+09:00", "2026-01-01T15:00:00Z", "2026-01-01T15:00:00.0000001Z"],
    ["float32", "-0", "0", "1e-45"],
    ["float64", "-0", "0", "5e-324"],
  ] as const)("%s keys compare by CLR value while retaining the wire spelling of %s", (name, first, same, different) => {
    const key = scalarCodec(name);
    const codec = mapCodec<unknown, number>({ id: "map", typeId: "Map", key, value: scalarCodec("int32"), valueNullable: false, comparer: "structural" });
    const a = key.decodeKey!(first, ctx);
    const b = key.decodeKey!(same, ctx);
    const c = key.decodeKey!(different, ctx);
    const wire = parseJson(`{"${first}":1,"${different}":3}`);
    const received = codec.decodeResponse!(wire, ctx);
    expect(received.get(b)).toBe(1);
    expect(received.get(c)).toBe(3);
    received.set(b, 2);
    expect(received.size).toBe(2);
    expect(received.get(a)).toBe(2);
    const spelling = key.encodeKey!(a, ctx);
    expect(writeJson(codec.encodeRequest!(received, ctx))).toBe(`{"${spelling}":2,"${key.encodeKey!(c, ctx)}":3}`);
    expect(received.delete(b)).toBe(true);
    expect(received.has(a)).toBe(false);
    const duplicate = parseJson(`{"${first}":1,"${same}":2}`);
    expect(() => codec.decodeResponse!(duplicate, ctx)).toThrow(/duplicate map key/);
    expect(() => codec.parseRequestInput!(duplicate, ctx)).toThrow(/duplicate map key/);
    const input = TisiliaMap.from<unknown, number>("ordinal", (v) => Object.is(v, a) ? "a" : "b", [[a, 1], [b, 2]]);
    expect(() => codec.encodeRequest!(input, ctx)).toThrow(/collide/);
  });

  it.each(["decimal", "float32", "float64"] as const)("reads %s dictionary aliases with a missing integer or fractional part", (name) => {
    const key = scalarCodec(name);
    for (const [text, canonical] of [[".5", "0.5"], ["-.5", "-0.5"], ["1.", "1"], ["1.e+2", "100"], ["+.5e1", "5"]] as const) {
      expect(key.decodeKey!(text, ctx), text).toEqual(key.decodeKey!(canonical, ctx));
    }
    for (const text of [".", "-.", ".e1", "1.2.3", "1..", "1.e", " 1"]) {
      expect(() => key.decodeKey!(text, ctx), text).toThrow(CodecError);
    }
  });

  it.each(["decimal", "float32", "float64"] as const)("rejects two signs in %s keys and editor input", (name) => {
    const key = scalarCodec(name);
    for (const sign of ["++", "+-", "--", "-+"]) {
      for (const digits of ["1", "00", "12.5", "1e2"]) {
        const text = sign + digits;
        expect(() => key.decodeKey!(text, ctx), text).toThrow(CodecError);
        expect(() => key.parseRequestInput!(text, ctx), text).toThrow(CodecError);
      }
    }
    expect(key.parseRequestInput!(" +1 ", ctx)).toEqual(key.decodeKey!("1", ctx));
  });

  const byName = mapCodec<string, number>({ id: "demo.ByName.codec", typeId: "demo.ByName", key: scalarCodec("string"), value: scalarCodec("int32", { numbers: webNumbers }), valueNullable: false, comparer: "ordinal-ignore-case" });

  it("accepts TisiliaMap.of and a plain Map, and still rejects keys that collide under the contract's comparer", () => {
    expect(writeJson(byName.encodeRequest!(TisiliaMap.of([["a", 1], ["b", 2]]), ctx))).toBe('{"a":1,"b":2}');
    expect(writeJson(byName.encodeRequest!(new Map([["x", 3]]) as never, ctx))).toBe('{"x":3}');
    // "A" and "a" are distinct JavaScript keys but one key under OrdinalIgnoreCase
    expect(() => byName.encodeRequest!(TisiliaMap.of([["A", 1], ["a", 2]]), ctx)).toThrow(/collide/);
    expect(() => byName.encodeRequest!(new Map([["A", 1], ["a", 2]]) as never, ctx)).toThrow(/collide/);
  });

  it("keys TisiliaMap.of structurally", () => {
    const dates = TisiliaMap.of<{ kind: string; year: number }, number>([[{ kind: "date-only", year: 2026 }, 1]]);
    expect(dates.get({ kind: "date-only", year: 2026 })).toBe(1);
    expect(TisiliaMap.of<bigint, string>([[9007199254740993n, "x"]]).get(9007199254740993n)).toBe("x");
    // JSON.stringify writes NaN, Infinity and -Infinity all as null: they must stay three keys; -0 and 0 are one, as in .NET
    const doubles = TisiliaMap.of<number, string>([[Number.NaN, "nan"], [Number.POSITIVE_INFINITY, "inf"], [Number.NEGATIVE_INFINITY, "-inf"], [-0, "zero"], [0, "zero again"], [1, "one"]]);
    expect([...doubles.values()]).toEqual(["nan", "inf", "-inf", "zero again", "one"]);
    expect(doubles.get(Number.NaN)).toBe("nan");
    expect(TisiliaMap.of<string | number, string>([["1", "text"], [1, "number"]]).size).toBe(2);
  });
});

describe("numbers written as text", () => {
  // a dictionary key and a number in a string are numbers the server wrote: as long as a number token may be, and no longer
  const short = createCodecContext({ profileId: "test", limits: { maxNumberCharacters: 8 } });
  const asString = { readFromString: true, writeAsString: true, namedLiterals: true };
  const codeOf = (run: () => unknown): string => {
    try {
      run();
    } catch (error) {
      return (error as CodecError).code;
    }
    return "decoded";
  };
  const permissions = enumCodec({
    id: "p",
    typeId: "p",
    underlying: "int32",
    flags: true,
    allowUndefinedInteger: true,
    stringForm: true,
    members: [
      { name: "Read", value: 1n },
      { name: "Write", value: 2n },
      { name: "Execute", value: 4n },
    ],
  });

  it("holds dictionary keys and numbers in strings to maxNumberCharacters", () => {
    const int32 = scalarCodec<number>("int32");
    expect(int32.decodeKey!("00000012", short)).toBe(12);
    expect(codeOf(() => int32.decodeKey!("000000012", short))).toBe("number-length-limit");
    const int64 = scalarCodec<bigint>("int64", { numbers: asString });
    expect(int64.decodeResponse!(parseJson('"12345678"'), short)).toBe(12345678n);
    expect(codeOf(() => int64.decodeResponse!(parseJson('"123456789"'), short))).toBe("number-length-limit");
    const money = scalarCodec("decimal", { numbers: asString });
    expect(money.decodeKey!("1.500000", short)).toEqual(decimalFromString("1.500000"));
    expect(codeOf(() => money.decodeKey!("1.5000000", short))).toBe("number-length-limit");
    expect(money.decodeResponse!(parseJson('"1.500000"'), short)).toEqual(decimalFromString("1.500000"));
    expect(codeOf(() => money.decodeResponse!(parseJson('"1.5000000"'), short))).toBe("number-length-limit");
    const double = scalarCodec<number>("float64", { numbers: asString });
    expect(double.decodeKey!("1.234567", short)).toBe(1.234567);
    expect(codeOf(() => double.decodeKey!("1.2345678", short))).toBe("number-length-limit");
    expect(double.decodeResponse!(parseJson('"1.234567"'), short)).toBe(1.234567);
    expect(codeOf(() => double.decodeResponse!(parseJson('"1.2345678"'), short))).toBe("number-length-limit");
    expect(permissions.decodeResponse!(parseJson('"00000008"'), short)).toBe(8);
    expect(codeOf(() => permissions.decodeResponse!(parseJson('"000000008"'), short))).toBe("number-length-limit");
    expect(permissions.decodeKey!("00000008", short)).toBe(8);
    expect(codeOf(() => permissions.decodeKey!("000000008", short))).toBe("number-length-limit");
  });

  it("names the key or the value that is too long", () => {
    const counts = mapCodec<number, bigint>({ id: "m", typeId: "m", key: scalarCodec("int32"), value: scalarCodec("int64", { numbers: asString }), valueNullable: false, comparer: "structural" });
    expect([...counts.decodeResponse!(parseJson('{"00000012":"12345678"}'), short).entries()]).toEqual([[12, 12345678n]]);
    for (const [body, path] of [['{"1":"2","000000012":"3"}', "/000000012"], ['{"1":"2","3":"123456789"}', "/3"]] as const) {
      let failure: unknown;
      try {
        counts.decodeResponse!(parseJson(body), short);
      } catch (error) {
        failure = error;
      }
      expect(failure, body).toBeInstanceOf(CodecError);
      expect(failure, body).toMatchObject({ code: "number-length-limit", path });
    }
  });

  it("holds a dictionary key in a request input to the limit, and nothing else typed there", () => {
    // a map reads a key the same way in both directions; what is typed as a value or into a field is the caller's own
    const counts = mapCodec<number, bigint>({ id: "m", typeId: "m", key: scalarCodec("int32"), value: scalarCodec("int64", { numbers: asString }), valueNullable: false, comparer: "structural" });
    expect(codeOf(() => counts.parseRequestInput!(parseJson('{"000000012":"3"}'), short))).toBe("number-length-limit");
    expect([...counts.parseRequestInput!(parseJson('{"00000012":"000000003"}'), short).entries()]).toEqual([[12, 3n]]);
    expect(scalarCodec<number>("int32").parseRequestInput!("000000012", short)).toBe(12);
    expect(scalarCodec("decimal").parseRequestInput!("1.5000000", short)).toEqual(decimalFromString("1.5000000"));
    expect(permissions.parseRequestInput!("000000008", short)).toBe(8);
  });

  it("counts neither names nor named literals as numbers", () => {
    const double = scalarCodec<number>("float64", { numbers: asString });
    expect(double.decodeResponse!(parseJson('"-Infinity"'), short)).toBe(-Infinity);
    expect(permissions.decodeResponse!(parseJson('"Read, Write, Execute"'), short)).toBe(7);
    expect(permissions.decodeKey!("Read, Write, Execute", short)).toBe(7);
  });
});

describe("codec construction and boundaries", () => {
  it("string length limits apply when a root body is encoded, not only through validateDomain", () => {
    const c = scalarCodec<string>("string", { minUtf16Length: 2, maxUtf16Length: 3 });
    expect(writeJson(c.encodeRequest!("ab", ctx))).toBe('"ab"');
    expect(() => c.encodeRequest!("abcd", ctx)).toThrow(/longer/);
    expect(() => c.encodeRequest!("a", ctx)).toThrow(/shorter/);
  });

  it("brandCodec reads its base when a capability is used, so a brand may be built before its base exists", () => {
    let base: ReturnType<typeof scalarCodec<string>> | undefined;
    // generated code: `export const emailCodec = brandCodec(…, () => stringCodec)` may run while `stringCodec` is still in its TDZ
    const brand = brandCodec<string>("demo.Email.codec", "demo.Email", () => {
      if (base === undefined) {
        throw new ReferenceError("Cannot access 'stringCodec' before initialization");
      }
      return base;
    });
    base = scalarCodec<string>("string");
    expect(writeJson(brand.encodeRequest!("a@b", ctx))).toBe('"a@b"');
    expect(brand.decodeResponse!(parseJson('"x"'), ctx)).toBe("x");
    expect(brand.encodeKey!("k", ctx)).toBe("k");
    // a capability the base lacks reads as absent
    const bytes = brandCodec<Uint8Array>("demo.Blob.codec", "demo.Blob", () => scalarCodec("bytes") as never);
    expect(bytes.encodeKey).toBeUndefined();
    expect(bytes.decodeResponse).toBeDefined();
  });
});
