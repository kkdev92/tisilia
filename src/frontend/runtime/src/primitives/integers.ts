import { CodecError } from "../codec/errors.js";

/** Integer scalars. 64-bit values are branded bigints; smaller ones are validated numbers. */
export type IntegerScalarName = "int8" | "uint8" | "int16" | "uint16" | "int32" | "uint32" | "int64" | "uint64";

declare const brand: unique symbol;

/** Branded bigint for System.Int64: never passes through Number. */
export type Int64 = bigint & { readonly [brand]: "Int64" };
/** Branded bigint for System.UInt64. */
export type UInt64 = bigint & { readonly [brand]: "UInt64" };

export const integerRanges: Readonly<Record<IntegerScalarName, readonly [bigint, bigint]>> = Object.freeze({
  int8: [-128n, 127n],
  uint8: [0n, 255n],
  int16: [-32768n, 32767n],
  uint16: [0n, 65535n],
  int32: [-2147483648n, 2147483647n],
  uint32: [0n, 4294967295n],
  int64: [-9223372036854775808n, 9223372036854775807n],
  uint64: [0n, 18446744073709551615n],
});

/** Canonical integer grammar `-?(0|[1-9][0-9]*)` (unsigned scalars additionally forbid the sign). */
const canonicalInteger = /^-?(?:0|[1-9][0-9]*)$/;

export function isCanonicalIntegerLexeme(text: string, name?: IntegerScalarName): boolean {
  // Negative integers fail the unsigned range check, but BigInt would erase the sign on -0.
  return canonicalInteger.test(text) && !(text === "-0" && name !== undefined && integerRanges[name][0] === 0n);
}

/** Parses a JSON number lexeme as an integer scalar. Fractions and exponents are rejected like System.Text.Json does for integer types. */
export function parseIntegerLexeme(name: IntegerScalarName, text: string, path: string): bigint {
  if (!isCanonicalIntegerLexeme(text, name)) {
    throw new CodecError("grammar", path, `${name} requires an integer lexeme without fraction or exponent`);
  }
  const value = BigInt(text);
  return checkIntegerRange(name, value, path);
}

/**
 * Parses form text with an optional sign and leading zeros. Unsigned dictionary keys disallow both signs.
 */
export function parseIntegerString(name: IntegerScalarName, text: string, path: string): bigint {
  if (!/^[+-]?[0-9]+$/.test(text)) {
    throw new CodecError("grammar", path, `${name} string form must be [+-]?digits`);
  }
  const value = BigInt(text);
  return checkIntegerRange(name, value, path);
}

export function checkIntegerRange(name: IntegerScalarName, value: bigint, path: string): bigint {
  const [min, max] = integerRanges[name];
  if (value < min || value > max) {
    throw new CodecError("range", path, `${name} value is outside [${min}, ${max}]`);
  }
  return value === 0n ? 0n : value; // -0 normalizes to 0
}

export function formatInteger(value: bigint): string {
  return value.toString(10);
}

/**
 * A System.Int64 from a bigint, from a number that is a safe integer, or from the string form .NET reads as an integer
 * (an optional sign and digits, see {@link parseIntegerString}). Anything else is a CodecError, never a value that was
 * guessed or rounded on the way in.
 */
export function int64(value: bigint | number | string): Int64 {
  return integerFrom("int64", value) as Int64;
}

/** A System.UInt64, from what {@link int64} takes. */
export function uint64(value: bigint | number | string): UInt64 {
  return integerFrom("uint64", value) as UInt64;
}

/**
 * BigInt() is not asked to read the value: it reads "" and "  " as 0, "0x10" as 16 and true as 1, and a number beyond
 * 2^53 − 1 names its nearest double (9007199254740993 arrives as 9007199254740992), so its digits are already lost.
 */
function integerFrom(name: "int64" | "uint64", value: unknown): bigint {
  if (typeof value === "bigint") {
    return checkIntegerRange(name, value, "");
  }
  if (typeof value === "string") {
    return parseIntegerString(name, value, "");
  }
  if (typeof value !== "number" || !Number.isInteger(value)) {
    throw new CodecError("type-mismatch", "", `${name} requires a bigint, an integer number or a string of digits`);
  }
  if (!Number.isSafeInteger(value)) {
    throw new CodecError("precision", "", `${name} from a number beyond 2^53 - 1 would carry digits the number has already lost; pass a bigint or a string`);
  }
  return checkIntegerRange(name, BigInt(value), "");
}

export function isSmallInteger(name: IntegerScalarName): boolean {
  return name !== "int64" && name !== "uint64";
}

/** Validates a public-domain value for a small integer scalar (JS number). */
export function validateSmallInteger(name: IntegerScalarName, value: unknown, path: string): number {
  if (typeof value !== "number" || !Number.isInteger(value)) {
    throw new CodecError("type-mismatch", path, `${name} requires an integer number`);
  }
  const [min, max] = integerRanges[name];
  if (BigInt(value) < min || BigInt(value) > max) {
    throw new CodecError("range", path, `${name} value is outside [${min}, ${max}]`);
  }
  return Object.is(value, -0) ? 0 : value;
}

/** Validates a public-domain value for int64/uint64 (bigint only; numbers are refused to avoid silent precision loss). */
export function validateBigInteger(name: IntegerScalarName, value: unknown, path: string): bigint {
  if (typeof value !== "bigint") {
    throw new CodecError("type-mismatch", path, `${name} requires a bigint`);
  }
  return checkIntegerRange(name, value, path);
}
