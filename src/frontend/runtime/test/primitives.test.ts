import { describe, expect, it } from "vitest";
import { compareDecimal, decimalFromString, formatDecimal, parseDecimalLexeme } from "../src/primitives/decimal.js";
import { formatDotnetShortest, formatFloat32, formatFloat64, parseFloat32Lexeme, parseFloat64Lexeme } from "../src/primitives/float.js";
import { int64, parseIntegerLexeme, parseIntegerString, uint64 } from "../src/primitives/integers.js";
import { decodeBase64, encodeBase64, parseGuid } from "../src/primitives/text.js";
import {
  dateTimeOffsetFromDate,
  dateTimeOffsetToDate,
  dateTimeUtcFromDate,
  dateTimeUtcToDate,
  formatDateOnly,
  formatDateTimeOffset,
  formatDateTimeUtc,
  formatDuration,
  formatTimeOnly,
  parseDateOnly,
  parseDateTimeOffset,
  parseDateTimeUnspecified,
  parseDateTimeUtc,
  parseDuration,
  parseTimeOnly,
} from "../src/primitives/datetime.js";
import { CodecError } from "../src/codec/errors.js";

// Expected values are what .NET 11's System.Text.Json produces (tests/oracle/DotnetStjOracle prints them).

describe("decimal", () => {
  it("reads zero-padded exponents by value", () => {
    expect(formatDecimal(parseDecimalLexeme("1e+0000000001", ""))).toBe("10");
    expect(formatDecimal(parseDecimalLexeme("125e-0000000002", ""))).toBe("1.25");
    expect(formatDecimal(parseDecimalLexeme("1.50e0000000000", ""))).toBe("1.50");
  });

  it("bounds the scale of zero even for an exponent far beyond the decimal range", () => {
    for (const text of ["0e61", "-0e1000000000", "-0.0e+" + "9".repeat(400)]) {
      expect(formatDecimal(parseDecimalLexeme(text, "")), text).toBe("0");
    }
    expect(parseDecimalLexeme("0e-1000000000", "").scale).toBe(28);
    expect(() => parseDecimalLexeme("1e1000000000", "")).toThrow(CodecError);
    expect(() => parseDecimalLexeme("1e-1000000000", "")).toThrow(CodecError);
  });

  it("removes only the fractional zeros needed to fit the 96-bit coefficient", () => {
    const max = "79228162514264337593543950335";
    expect(formatDecimal(decimalFromString(max + ".0"))).toBe(max);
    expect(formatDecimal(parseDecimalLexeme("-" + max + "00e-2", ""))).toBe("-" + max);
    expect(formatDecimal(decimalFromString("8." + "0".repeat(28)))).toBe("8." + "0".repeat(27));
    expect(formatDecimal(decimalFromString("7." + "0".repeat(28)))).toBe("7." + "0".repeat(28));
    expect(() => decimalFromString(max + ".01")).toThrow(CodecError);
    expect(() => decimalFromString(max + "0.0")).toThrow(CodecError);
    expect(() => decimalFromString("79228162514264337593543950336.0")).toThrow(CodecError);
  });

  it("keeps scale like System.Text.Json (1.00 stays 1.00, 1.2300 stays 1.2300)", () => {
    expect(formatDecimal(parseDecimalLexeme("1.00", ""))).toBe("1.00");
    expect(formatDecimal(parseDecimalLexeme("1.2300", ""))).toBe("1.2300");
    expect(formatDecimal(parseDecimalLexeme("0.0000000000000000000000000001", ""))).toBe("0.0000000000000000000000000001");
  });

  it("applies the .NET scale rule for exponents: 1.0e2→100, 100e-2→1.00, 0.10e1→1.0, 1e-28 scale 28", () => {
    expect(formatDecimal(parseDecimalLexeme("1.0e2", ""))).toBe("100");
    expect(formatDecimal(parseDecimalLexeme("1.50e2", ""))).toBe("150");
    expect(formatDecimal(parseDecimalLexeme("100e-2", ""))).toBe("1.00");
    expect(formatDecimal(parseDecimalLexeme("0.10e1", ""))).toBe("1.0");
    expect(parseDecimalLexeme("1e-28", "").scale).toBe(28);
    expect(formatDecimal(parseDecimalLexeme("1e28", ""))).toBe("10000000000000000000000000000");
  });

  it("accepts the maximum coefficient and rejects overflow", () => {
    expect(formatDecimal(parseDecimalLexeme("79228162514264337593543950335", ""))).toBe("79228162514264337593543950335");
    expect(() => parseDecimalLexeme("79228162514264337593543950336", "")).toThrow(CodecError);
    expect(() => parseDecimalLexeme("1e29", "")).toThrow(CodecError);
    expect(() => parseDecimalLexeme("79228162514264337593543950335.5", "")).toThrow(CodecError);
  });

  it("drops the sign of zero on write like .NET and compares numerically", () => {
    expect(formatDecimal(parseDecimalLexeme("-0.00", ""))).toBe("0.00");
    expect(compareDecimal(decimalFromString("1.0"), decimalFromString("1.00"))).toBe(0);
    expect(compareDecimal(decimalFromString("-1.5"), decimalFromString("1.5"))).toBe(-1);
    expect(compareDecimal(decimalFromString("2"), decimalFromString("1.999"))).toBe(1);
  });

  it("builds decimals from form text: sign and leading zeros accepted, the scale is the fraction digits", () => {
    expect(formatDecimal(decimalFromString("007.10"))).toBe("7.10");
    expect(formatDecimal(decimalFromString(" +3 "))).toBe("3");
    expect(formatDecimal(decimalFromString("-00.50"))).toBe("-0.50");
    expect(formatDecimal(decimalFromString("0000"))).toBe("0");
    for (const bad of ["1e2", "1.", ".5", "1,000", "", "--1", "0x10"]) {
      expect(() => decimalFromString(bad), bad).toThrow(CodecError);
    }
  });

  it("rejects more than 28 fractional digits unless rounding is opted in (then half away from zero like .NET)", () => {
    expect(() => parseDecimalLexeme("1.00000000000000000000000000025", "")).toThrow(/28 fractional/);
    expect(formatDecimal(parseDecimalLexeme("1.00000000000000000000000000025", "", { roundOverPrecision: true }))).toBe("1.0000000000000000000000000003");
    expect(formatDecimal(parseDecimalLexeme("1.000000000000000000000000000449", "", { roundOverPrecision: true }))).toBe("1.0000000000000000000000000004");
    expect(formatDecimal(parseDecimalLexeme("1.000000000000000000000000000450", "", { roundOverPrecision: true }))).toBe("1.0000000000000000000000000005");
    // trailing zeros beyond scale 28 carry no value and are accepted
    expect(formatDecimal(parseDecimalLexeme("0.00000000000000000000000000000", ""))).toBe("0.0000000000000000000000000000");
  });

  it("drops the zeros beyond scale 28 at once, however many the lexeme has", () => {
    // taken off one at a time, 50,000 zeros took seconds, and twice as many four times as long
    const started = performance.now();
    expect(parseDecimalLexeme("1." + "0".repeat(50_000), "")).toEqual({ kind: "decimal", sign: 1, coefficient: 10n ** 28n, scale: 28 });
    expect(performance.now() - started).toBeLessThan(500);
    expect(parseDecimalLexeme("-0." + "0".repeat(50_000), "")).toEqual({ kind: "decimal", sign: 1, coefficient: 0n, scale: 28 });
    // as many zeros as the scale has to lose and no more
    expect(parseDecimalLexeme("1000e-29", "")).toEqual({ kind: "decimal", sign: 1, coefficient: 100n, scale: 28 });
    expect(parseDecimalLexeme("100e-30", "")).toEqual({ kind: "decimal", sign: 1, coefficient: 1n, scale: 28 });
    expect(() => parseDecimalLexeme("10e-30", "")).toThrow(/28 fractional/);
  });

  it("reads zero with any exponent in the time of a short lexeme", () => {
    // 0e-999999999 is twelve characters: its scale came down to 28 one step at a time, a thousand million steps
    const started = performance.now();
    expect(parseDecimalLexeme("0e-999999999", "")).toEqual({ kind: "decimal", sign: 1, coefficient: 0n, scale: 28 });
    expect(performance.now() - started).toBeLessThan(500);
    expect(parseDecimalLexeme("-0.00e-999999999", "")).toEqual({ kind: "decimal", sign: 1, coefficient: 0n, scale: 28 });
    expect(parseDecimalLexeme("0e-29", "")).toEqual({ kind: "decimal", sign: 1, coefficient: 0n, scale: 28 });
    expect(parseDecimalLexeme("0e-28", "")).toEqual({ kind: "decimal", sign: 1, coefficient: 0n, scale: 28 });
    expect(parseDecimalLexeme("0e-27", "")).toEqual({ kind: "decimal", sign: 1, coefficient: 0n, scale: 27 });
  });

  it("rounds a lexeme far below the last digit to zero without the power of ten between them", () => {
    // every power of ten up to the exponent was worked out and kept: hundreds of megabytes for 1e-40000
    const before = process.memoryUsage().heapUsed;
    expect(parseDecimalLexeme("1e-40000", "", { roundOverPrecision: true })).toEqual({ kind: "decimal", sign: 1, coefficient: 0n, scale: 28 });
    expect(process.memoryUsage().heapUsed - before).toBeLessThan(16 * 1024 * 1024);
    expect(parseDecimalLexeme("-9e-999999999", "", { roundOverPrecision: true })).toEqual({ kind: "decimal", sign: 1, coefficient: 0n, scale: 28 });
    // the digit next below the last one still decides: half away from zero
    expect(formatDecimal(parseDecimalLexeme("5e-29", "", { roundOverPrecision: true }))).toBe("0.0000000000000000000000000001");
    expect(formatDecimal(parseDecimalLexeme("50e-30", "", { roundOverPrecision: true }))).toBe("0.0000000000000000000000000001");
    expect(formatDecimal(parseDecimalLexeme("-4.9e-29", "", { roundOverPrecision: true }))).toBe("0.0000000000000000000000000000");
    expect(formatDecimal(parseDecimalLexeme("5e-30", "", { roundOverPrecision: true }))).toBe("0.0000000000000000000000000000");
  });

  it("reads generated lexemes as the rule written a digit at a time does", () => {
    // the rule: the scale is the fraction digits less the exponent; a negative scale multiplies; beyond 28, trailing zeros go, and what is
    // left is refused, or rounded half away from zero when asked
    const maxCoefficient = 79228162514264337593543950335n;
    const slowly = (text: string, round: boolean): string => {
      const m = /^(-?)(\d+)(?:\.(\d+))?(?:e([+-]?\d+))?$/.exec(text)!;
      let coefficient = BigInt(m[2]! + (m[3] ?? ""));
      let scale = (m[3] ?? "").length - Number(m[4] ?? "0");
      if (scale < 0) {
        if (-scale > 60) {
          return "range";
        }
        coefficient *= 10n ** BigInt(-scale);
        scale = 0;
      }
      while (scale > 28 && coefficient % 10n === 0n) {
        coefficient /= 10n;
        scale--;
      }
      if (scale > 28) {
        if (!round) {
          return "precision";
        }
        const divisor = 10n ** BigInt(scale - 28);
        coefficient = (coefficient % divisor) * 2n >= divisor ? coefficient / divisor + 1n : coefficient / divisor;
        scale = 28;
      }
      // Try each representable scale, requiring the result to be exact.
      for (let candidate = scale; candidate >= 0; candidate--) {
        const divisor = 10n ** BigInt(scale - candidate);
        if (coefficient % divisor !== 0n) break;
        const c = coefficient / divisor;
        if (c <= maxCoefficient) return `${m[1] === "-" && c !== 0n ? "-" : ""}${c}/${candidate}`;
      }
      return "range";
    };
    const read = (text: string, round: boolean): string => {
      try {
        const d = parseDecimalLexeme(text, "", { roundOverPrecision: round });
        return `${d.sign < 0 ? "-" : ""}${d.coefficient}/${d.scale}`;
      } catch (error) {
        return (error as CodecError).code;
      }
    };
    let seed = 0x2f6e2b1;
    const random = (): number => {
      seed = (seed + 0x6d2b79f5) | 0;
      let t = Math.imul(seed ^ (seed >>> 15), 1 | seed);
      t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
      return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
    };
    const below = (n: number): number => Math.floor(random() * n);
    const digits = (n: number): string => Array.from({ length: n }, () => String(below(10))).join("");
    for (let n = 0; n < 5_000; n++) {
      const zero = random() < 0.1;
      const integer = zero ? "0" : String(1 + below(9)) + digits(below(30));
      const fraction = random() < 0.7 ? (zero ? "" : digits(below(34))) + "0".repeat(below(40)) : "";
      const exponent = random() < 0.5 ? "e" + String(below(91) - 45) : "";
      const text = (random() < 0.3 ? "-" : "") + integer + (fraction === "" ? "" : "." + fraction) + exponent;
      expect(read(text, false), text).toBe(slowly(text, false));
      expect(read(text, true), text + " rounded").toBe(slowly(text, true));
    }
  });
});

describe.each([parseFloat32Lexeme, parseFloat64Lexeme])("floating-point exponents (%s)", (read) => {
  it("ignores padding in the exponent", () => {
    expect(read("1e+0000000001", "")).toBe(10);
    expect(read("125e-0000000002", "")).toBe(1.25);
  });

  it("preserves signed zero for large exponents and still checks nonzero magnitudes", () => {
    expect(read("-0e1000000000", "")).toBe(-0);
    expect(read("0e+" + "9".repeat(400), "")).toBe(0);
    expect(read("-1e-1000000000", "")).toBe(-0);
    expect(() => read("1e1000000000", "")).toThrow(CodecError);
  });
});

describe("float32", () => {
  it("rounds decimal lexemes directly to binary32 with ties-to-even (no double rounding)", () => {
    const bits = (v: number): string => {
      const buf = new DataView(new ArrayBuffer(4));
      buf.setFloat32(0, v);
      return buf.getUint32(0).toString(16).padStart(8, "0");
    };
    expect(bits(parseFloat32Lexeme("1.00000005960464477539062500", ""))).toBe("3f800000"); // exact halfway → even
    expect(bits(parseFloat32Lexeme("1.0000000596046448", ""))).toBe("3f800001"); // just above halfway
    expect(parseFloat32Lexeme("16777217", "")).toBe(16777216);
    expect(parseFloat32Lexeme("0.1", "")).toBe(Math.fround(0.1));
    expect(parseFloat32Lexeme("3.4028235e38", "")).toBe(3.4028234663852886e38);
    expect(parseFloat32Lexeme("1e-45", "")).toBe(1.401298464324817e-45);
    expect(Object.is(parseFloat32Lexeme("-0.0", ""), -0)).toBe(true);
    expect(() => parseFloat32Lexeme("3.4028236e38", "")).toThrow(CodecError);
    expect(() => parseFloat32Lexeme("1e39", "")).toThrow(CodecError);
  });

  it("formats the shortest lexeme that decodes back to the same float32", () => {
    expect(formatFloat32(Math.fround(0.1))).toBe("0.1");
    expect(formatFloat32(16777216)).toBe("16777216");
    expect(formatFloat32(Math.fround(3.4028235e38))).toBe("3.4028235e+38");
    expect(formatFloat32(Math.fround(1e-45))).toBe("1e-45");
    expect(formatFloat32(Math.fround(100.5))).toBe("100.5");
    expect(formatFloat32(Math.fround(1.00000006))).toBe("1.0000001");
    expect(() => formatFloat32(0.1)).toThrow(CodecError); // not a float32 value
  });

  it.each([
    [1346373.25, "1346373.2", "1346373.2"],
    [-307313.625, "-307313.62", "-307313.62"],
    [2097152.75, "2097152.8", "2097152.8"],
    [2 ** -12, "0.00024414062", "0.00024414062"],
    [2 ** -96, "1.2621775e-29", "1.2621775E-29"],
    [-(2 ** 87), "-1.5474251e+26", "-1.5474251E+26"],
  ] as const)("chooses the shortest round trip for %s, breaking decimal ties to even", (value, shortest, dotnet) => {
    expect(formatFloat32(value)).toBe(shortest);
    expect(formatDotnetShortest(value, true)).toBe(dotnet);
    expect(parseFloat32Lexeme(shortest, "")).toBe(value);
  });

  it("matches the .NET shortest 'R' formatting rules for the exact-wire equivalence", () => {
    expect(formatDotnetShortest(Math.fround(3.4028235e38), true)).toBe("3.4028235E+38");
    expect(formatDotnetShortest(Math.fround(1e-45), true)).toBe("1E-45");
    expect(formatDotnetShortest(Math.fround(1.1754944e-38), true)).toBe("1.1754944E-38");
    expect(formatDotnetShortest(Math.fround(1e14), true)).toBe("1E+14");
    expect(formatDotnetShortest(Math.fround(1e8), true)).toBe("100000000");
    expect(formatDotnetShortest(Math.fround(123456.7), true)).toBe("123456.7");
  });
});

describe("float64", () => {
  it("is correctly rounded for halfway and long inputs", () => {
    const bits = (v: number): string => {
      const buf = new DataView(new ArrayBuffer(8));
      buf.setFloat64(0, v);
      return buf.getBigUint64(0).toString(16).padStart(16, "0");
    };
    expect(bits(parseFloat64Lexeme("1.00000000000000011102230246251565404236316680908203125", ""))).toBe("3ff0000000000000");
    expect(bits(parseFloat64Lexeme("1.000000000000000111022302462515654042363166809082031251", ""))).toBe("3ff0000000000001");
    expect(bits(parseFloat64Lexeme("0.1", ""))).toBe("3fb999999999999a");
    expect(bits(parseFloat64Lexeme("2.2250738585072011e-308", ""))).toBe("000fffffffffffff");
    expect(parseFloat64Lexeme("9007199254740993", "")).toBe(9007199254740992);
    expect(parseFloat64Lexeme("1" + "0".repeat(400) + "e-400", "")).toBe(1);
    expect(parseFloat64Lexeme("1e-400", "")).toBe(0);
    expect(parseFloat64Lexeme("5e-324", "")).toBe(5e-324);
    expect(parseFloat64Lexeme("1.7976931348623157e308", "")).toBe(Number.MAX_VALUE);
    expect(() => parseFloat64Lexeme("1e400", "")).toThrow(CodecError);
    expect(() => parseFloat64Lexeme("1.7976931348623159e308", "")).toThrow(CodecError);
  });

  it("agrees with Number() on a corpus of random lexemes", () => {
    let seed = 12345;
    const rnd = (): number => {
      seed = (seed * 1103515245 + 12345) & 0x7fffffff;
      return seed / 0x7fffffff;
    };
    for (let i = 0; i < 2000; i++) {
      const digits = Math.floor(rnd() * 25) + 1;
      let s = "";
      for (let d = 0; d < digits; d++) {
        s += String(Math.floor(rnd() * 10));
      }
      s = s.replace(/^0+(?=\d)/, "");
      const frac = Math.floor(rnd() * 20);
      const text = (rnd() < 0.5 ? "-" : "") + s + (frac > 0 ? "." + String(Math.floor(rnd() * 10 ** Math.min(frac, 15))).padStart(Math.min(frac, 15), "0") : "") + (rnd() < 0.3 ? "e" + String(Math.floor(rnd() * 600) - 300) : "");
      const expected = Number(text);
      if (!Number.isFinite(expected)) {
        expect(() => parseFloat64Lexeme(text, "")).toThrow(CodecError);
      } else {
        expect(Object.is(parseFloat64Lexeme(text, ""), expected), text).toBe(true);
      }
    }
  });

  it("keeps no power of ten for a long lexeme", () => {
    // every power of ten up to the lexeme's length stayed for the life of the process: tens of megabytes for 20,000 digits
    const before = process.memoryUsage().heapUsed;
    expect(parseFloat64Lexeme("1." + "1".repeat(20_000), "")).toBe(10 / 9);
    expect(parseFloat32Lexeme("1." + "1".repeat(20_000), "")).toBe(Math.fround(10 / 9));
    expect(parseFloat64Lexeme("0." + "0".repeat(20_000) + "1e20001", "")).toBe(1);
    expect(process.memoryUsage().heapUsed - before).toBeLessThan(16 * 1024 * 1024);
  });

  it("formats -0 and finite doubles, rejecting NaN/Infinity", () => {
    expect(formatFloat64(-0)).toBe("-0");
    expect(formatFloat64(1e21)).toBe("1e+21");
    expect(formatFloat64(0.30000000000000004)).toBe("0.30000000000000004");
    expect(() => formatFloat64(Number.NaN)).toThrow(CodecError);
    expect(formatDotnetShortest(1e16, false)).toBe("10000000000000000");
    expect(formatDotnetShortest(1e17, false)).toBe("1E+17");
    expect(formatDotnetShortest(1e-5, false)).toBe("1E-05");
    expect(formatDotnetShortest(0.0001, false)).toBe("0.0001");
    expect(formatDotnetShortest(1.2345678901234568e20, false)).toBe("1.2345678901234568E+20");
  });
});

describe("integers", () => {
  it("rejects fractions, exponents and overflow like System.Text.Json", () => {
    expect(parseIntegerLexeme("int64", "9007199254740993", "")).toBe(9007199254740993n);
    expect(parseIntegerLexeme("int64", "-0", "")).toBe(0n);
    expect(() => parseIntegerLexeme("int64", "1e2", "")).toThrow(CodecError);
    expect(() => parseIntegerLexeme("int64", "1.0", "")).toThrow(CodecError);
    expect(() => parseIntegerLexeme("int64", "9223372036854775808", "")).toThrow(CodecError);
    expect(() => parseIntegerLexeme("uint64", "-1", "")).toThrow(CodecError);
    expect(parseIntegerLexeme("uint64", "18446744073709551615", "")).toBe(18446744073709551615n);
    expect(() => parseIntegerLexeme("uint8", "256", "")).toThrow(CodecError);
    expect(() => parseIntegerLexeme("int32", "01", "")).toThrow(CodecError);
  });

  it("accepts the string alias grammar observed for AllowReadingFromString (leading zeros, plus sign)", () => {
    expect(parseIntegerString("int32", "012", "")).toBe(12n);
    expect(parseIntegerString("int32", "+12", "")).toBe(12n);
    expect(() => parseIntegerString("int32", " 1", "")).toThrow(CodecError);
    expect(() => parseIntegerString("int32", "1e1", "")).toThrow(CodecError);
    expect(() => parseIntegerString("int32", "", "")).toThrow(CodecError);
  });

  const codeOf = (make: () => unknown): string => {
    try {
      make();
    } catch (error) {
      return error instanceof CodecError ? error.code : `not a CodecError: ${String(error)}`;
    }
    return "no error";
  };

  it("int64() and uint64() take a bigint, a safe integer or a string of digits", () => {
    expect(int64(9007199254740993n)).toBe(9007199254740993n);
    expect(int64("9007199254740993")).toBe(9007199254740993n);
    expect(int64("-9223372036854775808")).toBe(-9223372036854775808n);
    expect(int64("+12")).toBe(12n);
    expect(int64("012")).toBe(12n);
    expect(int64(-0)).toBe(0n);
    expect(int64(Number.MAX_SAFE_INTEGER)).toBe(9007199254740991n);
    expect(int64(Number.MIN_SAFE_INTEGER)).toBe(-9007199254740991n);
    expect(uint64("18446744073709551615")).toBe(18446744073709551615n);
    expect(uint64(7)).toBe(7n);
    expect(codeOf(() => int64("9223372036854775808"))).toBe("range");
    expect(codeOf(() => uint64("-1"))).toBe("range");
    expect(codeOf(() => uint64(-1))).toBe("range");
    expect(codeOf(() => uint64(-1n))).toBe("range");
  });

  it("int64() and uint64() refuse what they would have to guess or round", () => {
    // BigInt() reads the first six as 0, 0, 12, 16, 3 and 8, and fails the rest with a SyntaxError
    for (const text of ["", "  ", " 12 ", "0x10", "0b11", "0o10", "1e3", "12abc", "1.0", "1_000", "１２"]) {
      expect(codeOf(() => int64(text)), JSON.stringify(text)).toBe("grammar");
      expect(codeOf(() => uint64(text)), JSON.stringify(text)).toBe("grammar");
    }

    // a number beyond 2^53 - 1 names its nearest double: the literal 9007199254740993 is the number 9007199254740992
    for (const lossy of [9007199254740993, -9007199254740993, 2 ** 63, 1e21]) {
      expect(codeOf(() => int64(lossy)), String(lossy)).toBe("precision");
      expect(codeOf(() => uint64(lossy)), String(lossy)).toBe("precision");
    }

    for (const notAnInteger of [1.5, Number.NaN, Number.POSITIVE_INFINITY]) {
      expect(codeOf(() => int64(notAnInteger)), String(notAnInteger)).toBe("type-mismatch");
    }

    // what JavaScript callers can pass although the types exclude it: BigInt() reads true as 1 and [5] as 5
    for (const value of [true, false, null, undefined, {}, [], [5]]) {
      expect(codeOf(() => int64(value as never)), JSON.stringify(value)).toBe("type-mismatch");
      expect(codeOf(() => uint64(value as never)), JSON.stringify(value)).toBe("type-mismatch");
    }
  });
});

describe("guid / bytes", () => {
  it("accepts only the D format and normalizes case", () => {
    expect(parseGuid("550E8400-E29B-41D4-A716-446655440000", "")).toBe("550e8400-e29b-41d4-a716-446655440000");
    expect(() => parseGuid("{550e8400-e29b-41d4-a716-446655440000}", "")).toThrow(CodecError);
    expect(() => parseGuid("550e8400e29b41d4a716446655440000", "")).toThrow(CodecError);
  });

  it("base64 requires padding and canonical trailing bits", () => {
    expect(encodeBase64(new Uint8Array([255, 0]))).toBe("/wA=");
    expect(encodeBase64(new Uint8Array([]))).toBe("");
    expect(Array.from(decodeBase64("/wA=", ""))).toEqual([255, 0]);
    expect(Array.from(decodeBase64("", ""))).toEqual([]);
    expect(() => decodeBase64("/wA", "")).toThrow(CodecError);
    expect(() => decodeBase64("_wA=", "")).toThrow(CodecError);
    expect(() => decodeBase64("/wB=", "")).toThrow(CodecError);
    expect(() => decodeBase64("/w A=", "")).toThrow(CodecError);
    const all = new Uint8Array(256).map((_, i) => i);
    expect(Array.from(decodeBase64(encodeBase64(all), ""))).toEqual(Array.from(all));
  });
});

describe("date/time", () => {
  it("writes DateTime like System.Text.Json (fraction trimmed, Z for utc, +00:00 for offset zero)", () => {
    const utc = parseDateTimeUtc("2026-09-30T15:04:05.1010000Z", "");
    expect(formatDateTimeUtc(utc)).toBe("2026-09-30T15:04:05.101Z");
    expect(formatDateTimeUtc(parseDateTimeUtc("2026-09-30T15:04:05Z", ""))).toBe("2026-09-30T15:04:05Z");
    expect(formatDateTimeOffset(parseDateTimeOffset("2026-09-30T15:04:05Z", ""))).toBe("2026-09-30T15:04:05+00:00");
    expect(formatDateTimeOffset(parseDateTimeOffset("2026-09-30T15:04:05.1234567+09:00", ""))).toBe("2026-09-30T15:04:05.1234567+09:00");
    expect(formatDateTimeOffset(parseDateTimeOffset("2026-09-30T15:04:05-00:30", ""))).toBe("2026-09-30T15:04:05-00:30");
    expect(formatDateTimeOffset(parseDateTimeOffset("9999-12-31T23:59:59.9999999+00:00", ""))).toBe("9999-12-31T23:59:59.9999999+00:00");
  });

  it("rejects the aliases the canonical subset excludes and the values .NET rejects", () => {
    for (const bad of ["2026-09-30t15:04:05", "2026-09-30T15:04:05z", "2026-09-30 15:04:05", "2026-02-30", "2026-06-30T23:59:60Z", "2026-09-30T24:00:00Z", "2026-09-30T15:04:05.12345678Z", "2026-09-30T15:04:05.Z", "2026-09-30T15Z", "2100-02-29T00:00:00Z", "0000-01-01T00:00:00Z"]) {
      expect(() => parseDateTimeUtc(bad, ""), bad).toThrow(CodecError);
    }
    expect(() => parseDateTimeOffset("2026-09-30T15:04:05", "")).toThrow(/offset/);
    expect(() => parseDateTimeOffset("2026-09-30T15:04:05+14:01", "")).toThrow(CodecError);
    expect(() => parseDateTimeOffset("2026-09-30T15:04:05+15:00", "")).toThrow(CodecError);
    expect(() => parseDateTimeOffset("0001-01-01T00:00:00+01:00", "")).toThrow(CodecError);
    expect(() => parseDateTimeOffset("9999-12-31T23:59:59-01:00", "")).toThrow(CodecError);
    expect(formatDateTimeOffset(parseDateTimeOffset("2026-09-30T15:04:05+14:00", ""))).toBe("2026-09-30T15:04:05+14:00");
    expect(parseDateTimeUnspecified("2024-02-29", "").ticks).toBe(parseDateTimeUnspecified("2024-02-29T00:00:00", "").ticks);
    expect(() => parseDateTimeUnspecified("2026-09-30T15:04:05Z", "")).toThrow(CodecError);
  });

  it("round-trips the DateTime range through ticks", () => {
    expect(parseDateTimeUtc("0001-01-01T00:00:00Z", "").ticks).toBe(0n);
    expect(parseDateTimeUtc("9999-12-31T23:59:59.9999999Z", "").ticks).toBe(3155378975999999999n);
    expect(formatDateTimeUtc({ kind: "datetime-utc", ticks: 3155378975999999999n })).toBe("9999-12-31T23:59:59.9999999Z");
    expect(formatDateTimeUtc({ kind: "datetime-utc", ticks: 0n })).toBe("0001-01-01T00:00:00Z");
    // new DateTime(2000, 1, 1).Ticks == 630822816000000000 (day 730119); 2000-02-29 is 59 days later
    expect(parseDateTimeUtc("2000-02-29T12:00:00Z", "").ticks).toBe(730178n * 864_000_000_000n + 432_000_000_000n);
    expect(parseDateTimeUtc("2000-01-01T00:00:00Z", "").ticks).toBe(630822816000000000n);
  });

  it("handles DateOnly, TimeOnly and TimeSpan canonical forms", () => {
    expect(formatDateOnly(parseDateOnly("2026-09-30", ""))).toBe("2026-09-30");
    expect(() => parseDateOnly("2026-9-30", "")).toThrow(CodecError);
    expect(formatTimeOnly(parseTimeOnly("05:15:00", ""))).toBe("05:15:00");
    expect(formatTimeOnly(parseTimeOnly("05:15:00.0000001", ""))).toBe("05:15:00.0000001");
    expect(formatTimeOnly(parseTimeOnly("23:59:59.9999999", ""))).toBe("23:59:59.9999999");
    expect(() => parseTimeOnly("24:00:00", "")).toThrow(CodecError);
    expect(() => parseTimeOnly("05:15", "")).toThrow(CodecError); // read alias, not canonical
    expect(formatDuration(parseDuration("00:00:00.0000001", ""))).toBe("00:00:00.0000001");
    expect(formatDuration(parseDuration("-1.12:00:00", ""))).toBe("-1.12:00:00");
    expect(formatDuration(parseDuration("10675199.02:48:05.4775807", ""))).toBe("10675199.02:48:05.4775807");
    expect(formatDuration(parseDuration("-10675199.02:48:05.4775808", ""))).toBe("-10675199.02:48:05.4775808");
    expect(formatDuration(parseDuration("02:03:04.5000000", ""))).toBe("02:03:04.5000000");
    expect(formatDuration({ kind: "duration", ticks: 0n })).toBe("00:00:00");
    expect(() => parseDuration("10675200.00:00:00", "")).toThrow(CodecError);
    expect(() => parseDuration("25:00:00", "")).toThrow(CodecError);
    expect(() => parseDuration("02:03:04.5", "")).toThrow(CodecError); // canonical fraction is exactly 7 digits
  });
});

describe("ordinal casing (.NET StringComparer.OrdinalIgnoreCase)", () => {
  it("compares with .NET's simple uppercase, never JavaScript's full case mapping", async () => {
    const { ordinalEqualsIgnoreCase, ordinalUpper } = await import("../src/primitives/ordinalCasing.js");
    // full mappings that .NET does not apply, and the dotless i / long s .NET leaves alone
    expect(ordinalEqualsIgnoreCase("ß", "SS")).toBe(false);
    expect(ordinalEqualsIgnoreCase("ﬃ", "FFI")).toBe(false);
    expect(ordinalEqualsIgnoreCase("ı", "I")).toBe(false);
    expect(ordinalEqualsIgnoreCase("ſ", "S")).toBe(false);
    // simple mappings JavaScript's toUpperCase does not produce, title case and supplementary planes
    expect(ordinalEqualsIgnoreCase("ᾳ", "ᾼ")).toBe(true);
    expect(ordinalEqualsIgnoreCase("ǆ", "ǅ")).toBe(true);
    expect(ordinalEqualsIgnoreCase("𐐨", "𐐀")).toBe(true);
    expect(ordinalEqualsIgnoreCase("firstName", "FIRSTNAME")).toBe(true);
    expect(ordinalUpper("straße ǆ")).toBe("STRAßE Ǆ");
  });

  it("keeps keys .NET distinguishes apart in an ignore-case map", async () => {
    const { TisiliaMap } = await import("../src/codec/map.js");
    const map = TisiliaMap.from<string, number>("ordinal-ignore-case", (k) => k, [["ß", 1], ["SS", 2], ["Key", 3]]);
    expect(map.size).toBe(3);
    expect(map.get("ss")).toBe(2);
    expect(map.get("KEY")).toBe(3);
  });
});

describe("JS Date interop", () => {
  it("converts instants to and from Date at millisecond precision", () => {
    // ticks below a millisecond are dropped toward the past, also before 1970
    expect(dateTimeOffsetToDate(parseDateTimeOffset("2026-10-02T12:34:56.7891234+09:00")).toISOString()).toBe("2026-10-02T03:34:56.789Z");
    expect(dateTimeOffsetToDate(parseDateTimeOffset("1969-12-31T23:59:59.9999999+00:00")).toISOString()).toBe("1969-12-31T23:59:59.999Z");
    expect(dateTimeUtcToDate(parseDateTimeUtc("0001-01-01T00:00:00Z")).toISOString()).toBe("0001-01-01T00:00:00.000Z");
    const date = new Date("2026-10-02T03:34:56.789Z");
    expect(formatDateTimeOffset(dateTimeOffsetFromDate(date))).toBe("2026-10-02T03:34:56.789+00:00");
    expect(formatDateTimeOffset(dateTimeOffsetFromDate(date, 540))).toBe("2026-10-02T12:34:56.789+09:00");
    expect(formatDateTimeOffset(dateTimeOffsetFromDate(date, -330))).toBe("2026-10-01T22:04:56.789-05:30");
    expect(formatDateTimeUtc(dateTimeUtcFromDate(date))).toBe("2026-10-02T03:34:56.789Z");
    expect(dateTimeOffsetToDate(dateTimeOffsetFromDate(date, 540)).getTime()).toBe(date.getTime());
    expect(dateTimeUtcToDate(dateTimeUtcFromDate(date)).getTime()).toBe(date.getTime());
  });

  it("refuses dates .NET cannot hold and offsets it does not have", () => {
    expect(() => dateTimeUtcFromDate(new Date(Number.NaN))).toThrow(CodecError);
    expect(() => dateTimeUtcFromDate(new Date("+010000-01-01T00:00:00Z"))).toThrow(CodecError);
    expect(() => dateTimeUtcFromDate(new Date("0000-12-31T23:59:59.999Z"))).toThrow(CodecError); // one millisecond before 0001-01-01
    expect(() => dateTimeOffsetFromDate(new Date(0), 841)).toThrow(CodecError);
    expect(() => dateTimeOffsetFromDate(new Date(0), 1.5)).toThrow(CodecError);
    // the local time must stay in range too: 9999-12-31T23:00Z at +14:00 is year 10000 locally
    expect(() => dateTimeOffsetFromDate(new Date("9999-12-31T23:00:00Z"), 840)).toThrow(CodecError);
  });

  it("parses without a path, like int64() and guid()", () => {
    expect(formatDateOnly(parseDateOnly("2026-10-02"))).toBe("2026-10-02");
    expect(formatTimeOnly(parseTimeOnly("12:34:56"))).toBe("12:34:56");
    expect(formatDuration(parseDuration("1.02:03:04"))).toBe("1.02:03:04");
  });
});
