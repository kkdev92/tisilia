using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis.CSharp;
using Tisilia.Generator.Canonical;
using Tisilia.Generator.Diagnostics;
using Tisilia.Generator.Portable;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>
/// Portable project loading and generation (SV40–SV42) on the frozen sample portable project (tests/fixtures/portable) and mutated copies of
/// it: token unions, writer uniqueness, imports and refs, tagged-union rules, productive recursion, ownership.
/// </summary>
public class PortableTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tisilia-portable-" + Guid.NewGuid().ToString("N"));

    public PortableTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "portable"));
        var fixtures = Path.Combine(FixtureTests.RepoRoot(), "tests", "fixtures", "portable");
        File.Copy(Path.Combine(fixtures, "tisilia.portable.json"), Path.Combine(_dir, "tisilia.portable.json"));
        foreach (var file in Directory.GetFiles(fixtures, "*.definition.json"))
        {
            File.Copy(file, Path.Combine(_dir, "portable", Path.GetFileName(file)));
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string ProjectPath => Path.Combine(_dir, "tisilia.portable.json");

    private JsonObject Definition(string name) => JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "portable", name + ".definition.json")))!.AsObject();

    private void SaveDefinition(string name, JsonObject node) => File.WriteAllText(Path.Combine(_dir, "portable", name + ".definition.json"), node.ToJsonString(TisiliaJson.IndentedOptions));

    private JsonObject Project() => JsonNode.Parse(File.ReadAllText(ProjectPath))!.AsObject();

    private void SaveProject(JsonObject node) => File.WriteAllText(ProjectPath, node.ToJsonString(TisiliaJson.IndentedOptions));

    private static string Messages(DiagnosticBag bag) => string.Join("; ", bag.Items.Select(d => d.Rule + " " + d.Message));

    [Fact]
    public void Distinct_definition_ids_must_not_generate_the_same_converter_and_exports()
    {
        var tree = Definition("tree").ToJsonString().Replace("demo.portable.tree", "other.pmoney", StringComparison.Ordinal);
        SaveDefinition("tree", JsonNode.Parse(tree)!.AsObject());
        var bag = new DiagnosticBag();
        Assert.Null(PortableCodegen.Plan(ProjectPath, _dir, bag));
        Assert.Contains(bag.Items, d => d.Rule == "SV40" && d.Message.Contains("other.pmoney", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Mixed_DateTime_portable_program_runs_all_Kinds_in_the_generated_module()
    {
        var definition = Definition("invoice");
        const string program = """{"op":"object","unknownMembers":"reject","members":[{"name":"stamp","presence":"required","node":{"op":"scalar","scalarId":"tisilia.datetime@0.1","representation":"native"}}]}""";
        definition["request"]!["program"] = JsonNode.Parse(program);
        definition["response"]!["program"] = JsonNode.Parse(program);
        SaveDefinition("invoice", definition);
        var project = Project();
        var invoice = project["models"]!.AsArray().Single(m => m!["id"]!.GetValue<string>() == "demo.portable.Invoice")!;
        invoice["shape"]!["properties"] = JsonNode.Parse("""[{"name":"stamp","use":{"typeId":"std.datetime","codecId":"std.datetime.codec","semanticNullable":false},"presence":"required"}]""");
        SaveProject(project);
        var bag = new DiagnosticBag();
        var plan = PortableCodegen.Plan(ProjectPath, null, bag);
        Assert.True(plan is not null, Messages(bag)); Assert.NotNull(plan); Assert.Empty(bag.Items);
        Assert.Contains("readonly \"stamp\": PortableDateTime;", plan.TypescriptFiles.Single(f => f.Path.EndsWith(".d.ts", StringComparison.Ordinal)).Content, StringComparison.Ordinal);
        Assert.Contains("System.DateTime Stamp", plan.CsharpFiles.Single(f => f.Path == "Domain.g.cs").Content, StringComparison.Ordinal);
        var module = Path.Combine(_dir, "mixed.mjs");
        await File.WriteAllTextAsync(module, plan.TypescriptFiles.Single(f => f.Path.EndsWith(".js", StringComparison.Ordinal)).Content);
        var script = "import * as p from " + System.Text.Json.JsonSerializer.Serialize(new Uri(module).AbsoluteUri) + ";\n" + """
            import assert from 'node:assert/strict';
            const ctx = { path: '' };
            for (const [text, kind] of [['2026-09-30T06:04:05.1234567Z','datetime-utc'], ['2026-09-30T06:04:05.1234567','datetime-unspecified'], ['2026-09-30T15:04:05.1234567+09:00','datetime-local-wire']]) {
              const wire = { kind: 'object', entries: [{ name: 'stamp', value: { kind: 'string', value: text } }] };
              const value = p.invoiceResponseDecode.decodeResponse(wire, ctx);
              assert.equal(value.stamp.kind, kind);
              assert.equal(typeof value.stamp.ticks, 'bigint');
              assert.deepEqual(p.invoiceRequestEncode.encodeRequest(value, ctx), wire);
            }
            assert.throws(() => p.invoiceRequestEncode.encodeRequest({ stamp: { kind: 'datetime-offset', ticks: 0n, offsetMinutes: 0 } }, ctx));
            assert.throws(() => p.invoiceRequestEncode.encodeRequest({ stamp: { kind: 'datetime-local-wire', ticks: 0n, offsetMinutes: 840 } }, ctx));
            console.log('checked');
            """;
        // A script file, not `node -e`: a version-manager shim may drop a multi-line -e argument and exit 0 without running it.
        var check = Path.Combine(_dir, "check.mjs");
        await File.WriteAllTextAsync(check, script);
        var start = new System.Diagnostics.ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(check);
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await output + await error);
        Assert.Equal("checked", (await output).Trim());
    }

    /// <summary>The sample project's TypeScript module as this build generates it, written into the test's folder.</summary>
    private async Task<string> GenerateSampleModuleAsync()
    {
        var bag = new DiagnosticBag();
        var plan = PortableCodegen.Plan(ProjectPath, null, bag);
        Assert.True(plan is not null, Messages(bag)); Assert.NotNull(plan); Assert.Empty(bag.Items);
        var module = Path.Combine(_dir, "current.mjs");
        await File.WriteAllTextAsync(module, plan.TypescriptFiles.Single(f => f.Path.EndsWith(".js", StringComparison.Ordinal)).Content);
        return module;
    }

    /// <summary>
    /// The module an earlier version generated from the same project (tests/fixtures/modules, as the first release wrote it), copied into the
    /// test's folder: what its readers make of a lexeme is what a lexeme has been read to so far.
    /// </summary>
    private string EarlierSampleModule()
    {
        var module = Path.Combine(_dir, "earlier.mjs");
        File.Copy(Path.Combine(FixtureTests.RepoRoot(), "tests", "fixtures", "modules", "demo.portable", "demo.portable.portable.js"), module);
        return module;
    }

    /// <summary>
    /// Runs a script with node and returns what it printed. A script that does not end is stopped and fails the test: a reader that does
    /// not come back is what some of these tests are about, and it must not hold the test run.
    /// </summary>
    internal static async Task<string> RunNodeAsync(string directory, string script, TimeSpan limit, string[] arguments, string[]? nodeOptions = null)
    {
        // A script file, not `node -e`: a version-manager shim may drop a multi-line -e argument and exit 0 without running it.
        var file = Path.Combine(directory, "script-" + Guid.NewGuid().ToString("N") + ".mjs");
        await File.WriteAllTextAsync(file, script);
        var start = new System.Diagnostics.ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in (nodeOptions ?? []).Append(file).Concat(arguments))
        {
            start.ArgumentList.Add(argument);
        }

        using var process = System.Diagnostics.Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(limit);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            Assert.Fail($"the script did not end within {limit.TotalSeconds} s: " + await output + await error);
        }

        Assert.True(process.ExitCode == 0, await output + await error);
        return (await output).Trim();
    }

    private Task<string> RunNodeAsync(string script, TimeSpan limit, string[] arguments, string[]? nodeOptions = null) => RunNodeAsync(_dir, script, limit, arguments, nodeOptions);

    /// <summary>
    /// The start of the scripts below: one reader per number scalar and representation the sample project has (a decimal in a string and as a
    /// number token, a double in a string, a float, an int and a long as number tokens), each through a codec the module exports, and what a
    /// reader makes of a lexeme as one line of text.
    /// </summary>
    private const string NumberReaders = """
        import assert from 'node:assert/strict';
        import { pathToFileURL } from 'node:url';
        const load = (path) => import(pathToFileURL(path).href);
        const ctx = { path: '' };
        const str = (value) => ({ kind: 'string', value });
        const num = (text) => ({ kind: 'number', text });
        const obj = (members) => ({ kind: 'object', entries: Object.entries(members).map(([name, value]) => ({ name, value })) });
        const invoice = {
          id: '550e8400-e29b-41d4-a716-446655440000',
          customer: { name: 'Ada', email: null, since: { kind: 'date-only', year: 2026, month: 9, day: 30 } },
          total: { amount: { kind: 'decimal', sign: 1, coefficient: 125n, scale: 1 }, currency: 'JPY' },
          issued: { kind: 'datetime-offset', ticks: 639263774451234567n, offsetMinutes: 540 },
          due: { kind: 'date-only', year: 9999, month: 12, day: 31 },
          at: { kind: 'time-only', ticks: 863999999999n },
          stamp: { kind: 'datetime-utc', ticks: 0n },
          local: { kind: 'datetime-unspecified', ticks: 3155378975999999999n },
          localWire: { kind: 'datetime-local-wire', ticks: 639263774451234567n, offsetMinutes: 540 },
          period: { kind: 'duration', ticks: -9223372036854775808n },
          ratio: 0.1,
          weight: Math.fround(3.4028235e38),
          payload: new Uint8Array([0, 1, 2, 255]),
          initial: 'A',
          shape: { kind: 'rect', width: -2147483648, height: 2147483647, tags: ['a', 'b'] },
          payment: { method: 'cash' },
          lines: [{ sku: 'x', qty: 9223372036854775807n, price: { kind: 'decimal', sign: -1, coefficient: 79228162514264337593543950335n, scale: 28 } }],
        };
        const readersOf = (module) => {
          const wire = module.invoiceRequestEncode.encodeRequest(invoice, ctx);
          const withMember = (name, value) => ({ kind: 'object', entries: wire.entries.map((e) => (e.name === name ? { name, value } : e)) });
          return {
            decimalString: (text) => module.pmoneyResponseDecode.decodeResponse(obj({ amount: str(text), currency: str('JPY') }), ctx).amount,
            decimalToken: (text) => module.pmoneyRequestInput.parseRequestInput(obj({ amount: num(text), currency: str('JPY') }), ctx).amount,
            float64String: (text) => module.invoiceResponseDecode.decodeResponse(withMember('ratio', str(text)), ctx).ratio,
            float32Token: (text) => module.invoiceResponseDecode.decodeResponse(withMember('weight', num(text)), ctx).weight,
            int32Token: (text) => module.treeResponseDecode.decodeResponse(obj({ value: num(text), left: { kind: 'null' }, children: { kind: 'array', items: [] } }), ctx).value,
            int64Token: (text) => module.invoiceResponseDecode.decodeResponse(withMember('lines', { kind: 'array', items: [obj({ sku: str('x'), qty: num(text), price: num('1') })] }), ctx).lines[0].qty,
          };
        };
        const outcome = (read, text) => {
          try {
            const value = read(text);
            if (typeof value === 'object') return 'decimal ' + value.sign + ' ' + value.coefficient + ' ' + value.scale;
            return typeof value + ' ' + (Object.is(value, -0) ? '-0' : String(value));
          } catch (e) {
            return 'error ' + e.name + ' ' + e.code + ' ' + e.path + ' ' + e.message;
          }
        };
        // the outcome of one reading, which has to come back within the limit: nothing checks a call's time limit inside the reading of one number
        const within = (limitMs, read, text) => {
          const start = performance.now();
          const result = outcome(read, text);
          const elapsed = performance.now() - start;
          assert.ok(elapsed < limitMs, (text.length > 40 ? text.slice(0, 40) + '... (' + text.length + ' characters)' : text) + ' took ' + Math.round(elapsed) + ' ms');
          return result;
        };

        """;

    private const string OutOfRange = "error CodecError range /amount decimal out of the System.Decimal range";

    [Fact]
    public async Task The_exponent_of_a_decimal_does_not_set_how_long_the_generated_module_reads_it()
    {
        // counted up to a power of ten at a time, each of these took as many steps as the exponent names: seconds for a dozen characters
        var script = NumberReaders + $$"""
            const read = readersOf(await load(process.argv[2]));
            assert.equal(within(1000, read.decimalString, '0e-999999999'), 'decimal 1 0 28');
            assert.equal(within(1000, read.decimalToken, '0e-999999999'), 'decimal 1 0 28');
            assert.equal(within(1000, read.decimalToken, '0e999999999'), 'decimal 1 0 0');
            assert.equal(within(1000, read.decimalToken, '1e400000'), '{{OutOfRange}}');
            assert.equal(within(1000, read.decimalString, '-1e-400000'), 'decimal 1 0 28');
            console.log('checked');
            """;
        Assert.Equal("checked", await RunNodeAsync(script, TimeSpan.FromSeconds(120), [await GenerateSampleModuleAsync()]));
    }

    [Fact]
    public async Task An_exponent_beyond_any_number_of_digits_is_read_without_counting_up_to_it()
    {
        // counted up to, the first of these builds a number of a thousand million digits and the others never end: the script is stopped
        var script = NumberReaders + $$"""
            const read = readersOf(await load(process.argv[2]));
            const nines = '9'.repeat(400);
            assert.equal(within(1000, read.decimalToken, '1e999999999'), '{{OutOfRange}}');
            assert.equal(within(1000, read.decimalString, '-7e+' + nines), '{{OutOfRange}}');
            assert.equal(within(1000, read.decimalToken, '0e' + nines), 'decimal 1 0 0');
            assert.equal(within(1000, read.decimalString, '-7e-' + nines), 'decimal 1 0 28');
            assert.equal(within(1000, read.decimalToken, '0.0e-' + nines), 'decimal 1 0 28');
            // beyond the integers a double counts one at a time
            assert.equal(within(1000, read.decimalToken, '5e-9007199254740993'), 'decimal 1 0 28');
            assert.equal(within(1000, read.decimalToken, '5E9007199254740993'), '{{OutOfRange}}');
            // an exponent written with zeros in front is the exponent without them
            assert.equal(within(1000, read.decimalToken, '1e00000000000000000001'), 'decimal 1 10 0');
            assert.equal(within(1000, read.decimalString, '25e-00000000000000000029'), 'decimal 1 3 28');
            console.log('checked');
            """;
        Assert.Equal("checked", await RunNodeAsync(script, TimeSpan.FromSeconds(20), [await GenerateSampleModuleAsync()]));
    }

    [Fact]
    public async Task The_generated_module_holds_a_number_written_as_text_to_the_length_of_a_number_token()
    {
        // 4,096 characters is the most a number token the runtime reads can have (maxNumberCharacters); a number in a string had no bound
        var script = NumberReaders + """
            const read = readersOf(await load(process.argv[2]));
            const tooLong = (path) => 'error CodecError number-length-limit ' + path + ' a number written as text exceeds 4096 characters';
            const one = '1.' + '0'.repeat(4094);
            assert.equal(outcome(read.decimalString, one), 'decimal 1 10000000000000000000000000000 28');
            assert.equal(outcome(read.decimalString, one + '0'), tooLong('/amount'));
            const minusOne = '-1.' + '0'.repeat(4093);
            assert.equal(outcome(read.decimalToken, minusOne), 'decimal -1 10000000000000000000000000000 28');
            assert.equal(outcome(read.decimalToken, minusOne + '0'), tooLong('/amount'));
            const ninth = '0.' + '1'.repeat(4094);
            assert.equal(outcome(read.float64String, ninth), 'number ' + String(1 / 9));
            assert.equal(outcome(read.float64String, ninth + '1'), tooLong('/ratio'));
            assert.equal(outcome(read.float32Token, ninth), 'number ' + String(Math.fround(1 / 9)));
            assert.equal(outcome(read.float32Token, ninth + '1'), tooLong('/weight'));
            // the length is looked at before the text is: text that long is refused for its length whatever it holds, and shorter text that is no number is the grammar failure it was
            assert.equal(outcome(read.decimalString, 'x'.repeat(4097)), tooLong('/amount'));
            assert.equal(outcome(read.decimalString, 'x'.repeat(4096)), 'error CodecError grammar /amount decimal requires a number lexeme');

            // an integer is bound by its type: a lexeme longer than the longest in any range is outside the range without being converted
            const convert = globalThis.BigInt;
            let longest = 0;
            globalThis.BigInt = Object.assign(function (value) { if (typeof value === 'string') longest = Math.max(longest, value.length); return convert(value); }, { asIntN: convert.asIntN, asUintN: convert.asUintN });
            try {
              assert.equal(outcome(read.int64Token, '9'.repeat(5000)), 'error CodecError range /lines/0/qty int64 out of range');
              assert.equal(outcome(read.int32Token, '-' + '9'.repeat(5000)), 'error CodecError range /value int32 out of range');
              assert.equal(outcome(read.int64Token, '-9223372036854775808'), 'bigint -9223372036854775808');
              assert.equal(outcome(read.int64Token, '-9223372036854775809'), 'error CodecError range /lines/0/qty int64 out of range');
              assert.equal(outcome(read.int64Token, '18446744073709551615'), 'error CodecError range /lines/0/qty int64 out of range');
            } finally {
              globalThis.BigInt = convert;
            }
            assert.ok(longest > 0 && longest <= 20, 'the longest text converted to an integer had ' + longest + ' characters');
            console.log('checked');
            """;
        Assert.Equal("checked", await RunNodeAsync(script, TimeSpan.FromSeconds(120), [await GenerateSampleModuleAsync()]));
    }

    [Fact]
    public async Task The_generated_module_keeps_no_power_of_ten_that_only_a_long_number_asks_for()
    {
        // every power of ten up to the length of the longest number read so far stayed in the module for the life of the page or the process
        var script = NumberReaders + """
            assert.equal(typeof globalThis.gc, 'function', 'run with --expose-gc');
            const read = readersOf(await load(process.argv[2]));
            const settled = () => { globalThis.gc(); globalThis.gc(); return process.memoryUsage().heapUsed; };
            const ninth = '0.' + '1'.repeat(4094);
            assert.equal(outcome(read.float64String, '0.5'), 'number 0.5');
            const before = settled();
            assert.equal(outcome(read.float64String, ninth), 'number ' + String(1 / 9));
            const kept = settled() - before;
            assert.ok(kept < 1_000_000, 'reading one number of 4,096 characters left ' + kept + ' bytes behind');
            console.log('checked');
            """;
        Assert.Equal("checked", await RunNodeAsync(script, TimeSpan.FromSeconds(120), [await GenerateSampleModuleAsync()], ["--expose-gc"]));
    }

    [Fact]
    public async Task The_generated_module_reads_numbers_to_what_the_module_of_an_earlier_version_reads_them_to()
    {
        // not a regression test: it passes before the change too. It holds the readers to the values, and the failures, they had
        var script = NumberReaders + """
            const current = readersOf(await load(process.argv[2]));
            const earlier = readersOf(await load(process.argv[3]));
            let compared = 0;
            const same = (reader, text) => { assert.equal(outcome(current[reader], text), outcome(earlier[reader], text), reader + ' ' + text); compared++; };

            let seed = 20261210;
            const random = () => { seed = (seed + 0x6d2b79f5) | 0; let t = Math.imul(seed ^ (seed >>> 15), 1 | seed); t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t; return ((t ^ (t >>> 14)) >>> 0) / 4294967296; };
            const below = (n) => Math.floor(random() * n);
            const pick = (...choices) => choices[below(choices.length)];
            const digits = (count) => Array.from({ length: count }, () => below(10)).join('');
            const sign = () => pick('', '', '-');
            const exponent = (span) => pick('e', 'E') + pick('', '+', '-') + pick('', '', '0', '00') + String(below(span));

            // decimals: up to 36 digits before the point and 50 after it, zeros at the end, a 4, a 5 or a 9 where the 29th digit decides the rounding
            const decimalLexeme = () => sign() + pick('0', String(1 + below(9)) + digits(below(35)))
              + pick('', '', '.' + digits(1 + below(40)), '.' + digits(below(30)) + '0'.repeat(1 + below(20)), '.' + '0'.repeat(below(35)) + pick('4', '5', '49', '50', '51', '9', '99'))
              + pick('', '', exponent(71));
            const decimals = [
              '0', '-0', '0.0', '-0.0', '0e5', '-0e5', '0e-30', '0.0e3', '0.000e-40', '1', '-1', '1.0e2', '100e-2', '0.10e1', '1e28', '1e29', '-1e29', '7e28', '8e28',
              '79228162514264337593543950335', '79228162514264337593543950336', '-79228162514264337593543950335', '79228162514264337593543950335.0',
              '79228162514264337593543950335.00000', '7.9228162514264337593543950335e28', '7.9228162514264337593543950336e28', '79228162514264337593543950335e0',
              '792281625142643375935439503350e-1', '7922816251426433759354395033500000000000000000000000000000e-28', '792281625142643375935439503351e-1',
              '0.0000000000000000000000000001', '0.00000000000000000000000000005', '0.00000000000000000000000000004', '-0.00000000000000000000000000005',
              '0.000000000000000000000000000049', '0.000000000000000000000000000050', '0.99999999999999999999999999995', '0.99999999999999999999999999994',
              '7.92281625142643375935439503355', '1e-28', '1e-29', '5e-29', '4.9e-29', '9.99e-29', '25e-30', '123456789012345678901234567890.123456789e-10',
              '1e0000000001', '1e-0000000001', '1E+0', '1e-0', '', ' ', '+1', '01', '00', '1.', '.5', '-.5', '1e', '1e+', '1e-', 'e5', '0x10', ' 1', '1 ', '1,5', 'NaN', 'Infinity',
              '-Infinity', '1_000', '--1', '1.5.5', '1e5e5', '1e5.5', String.fromCharCode(0xff11), '1' + String.fromCharCode(0x0a),
            ];
            for (let i = 0; i < 4000; i++) decimals.push(decimalLexeme());
            for (const text of decimals) { same('decimalString', text); same('decimalToken', text); }

            // floating-point numbers: short ones, and long ones whose size the count of their digits decides (the reader looks at it before it rounds)
            const floatLexeme = (span) => pick('', '', '-', '+') + pick('0', String(1 + below(9)) + digits(below(24)), digits(1 + below(3)), String(1 + below(9)) + digits(40 + below(360)))
              + pick('', '.' + digits(1 + below(25)), '.' + digits(1 + below(400)), '.' + '0'.repeat(below(400)) + digits(1 + below(20)))
              + pick('', exponent(span), exponent(span));
            const floats = [
              '0', '-0', '0.0', '-0.0', '+0', '0e999999999', '-0e-999999999', '1', '-1', '+1.5', '007', '1e39', '-1e39', '3.4028235e38', '3.4028236e38', '3.4028235677973366e38',
              '3.40282356779733661637539395458142568448e38', '3.40282356779733661637539395458142568447e38', '1.401298464324817e-45', '7.006492321624085e-46',
              '7.006492321624086e-46', '7e-46', '1.1754943508222875e-38', '1.7976931348623157e308', '1.7976931348623158e308', '1.7976931348623159e308', '2e308',
              '4.9e-324', '5e-324', '2.4703282292062327e-324', '2.4703282292062328e-324', '2.47032822920623272e-324', '5e-325', '1e400', '1e401', '1e-400', '1e-401',
              '1e1234567890', '-1e1234567890', '1e-1234567890', '-1e-1234567890', '9007199254740993', '9007199254740992.5', '0.1', '0.30000000000000004',
              '1' + '0'.repeat(399), '1' + '0'.repeat(400), '1' + '0'.repeat(401), '0.' + '0'.repeat(399) + '1', '0.' + '0'.repeat(400) + '1', '0.' + '0'.repeat(401) + '1',
              '1' + '0'.repeat(400) + 'e-400', '0.' + '0'.repeat(400) + '1e400', '', ' ', '1.', '.5', '1e', 'NaN', 'Infinity', '-Infinity', '0x10', '1_0', ' 1', '1 ',
            ];
            for (let i = 0; i < 1500; i++) floats.push(floatLexeme(40), floatLexeme(420));
            for (const text of floats) { same('float64String', text); same('float32Token', text); }

            const integerLexeme = () => sign() + pick('0', String(1 + below(9)) + digits(below(24)), String(1 + below(9)) + digits(below(9)), '0' + digits(1 + below(3)));
            const integers = [
              '0', '-0', '1', '-1', '2147483647', '2147483648', '-2147483648', '-2147483649', '9223372036854775807', '9223372036854775808', '-9223372036854775808',
              '-9223372036854775809', '18446744073709551615', '18446744073709551616', '99999999999999999999', '-99999999999999999999', '100000000000000000000',
              '-10000000000000000000', '', ' ', '+1', '01', '00', '-00', '1.0', '1e3', '1.', '0x10', ' 1', '1 ', '--1', '1_000', String.fromCharCode(0xff11),
            ];
            for (let i = 0; i < 1500; i++) integers.push(integerLexeme());
            for (const text of integers) { same('int32Token', text); same('int64Token', text); }

            // a few of them by their values, so that what both modules agree on is also what is meant
            assert.equal(outcome(current.decimalString, '1.0e2'), 'decimal 1 100 0');
            assert.equal(outcome(current.decimalString, '100e-2'), 'decimal 1 100 2');
            assert.equal(outcome(current.decimalString, '0.10e1'), 'decimal 1 10 1');
            assert.equal(outcome(current.decimalString, '-0.0'), 'decimal 1 0 1');
            assert.equal(outcome(current.decimalString, '-0.00000000000000000000000000005'), 'decimal -1 1 28');
            assert.equal(outcome(current.decimalString, '0.00000000000000000000000000004'), 'decimal 1 0 28');
            assert.equal(outcome(current.decimalString, '79228162514264337593543950335.0'), 'decimal 1 79228162514264337593543950335 0');
            assert.equal(outcome(current.decimalString, '79228162514264337593543950336'), 'error CodecError range /amount decimal out of the System.Decimal range');
            assert.equal(outcome(current.decimalString, '01'), 'error CodecError grammar /amount decimal requires a number lexeme');
            assert.equal(outcome(current.float32Token, '1e39'), 'error CodecError range /weight float32 value overflows its binary format');
            assert.equal(outcome(current.float32Token, '7.006492321624086e-46'), 'number ' + String(Math.fround(1.401298464324817e-45)));
            assert.equal(outcome(current.float64String, '2.4703282292062328e-324'), 'number 5e-324');
            assert.equal(outcome(current.float64String, '-1e-1234567890'), 'number -0');
            assert.equal(outcome(current.int32Token, '2147483648'), 'error CodecError range /value int32 out of range');
            assert.equal(outcome(current.int64Token, '9223372036854775807'), 'bigint 9223372036854775807');
            console.log('compared ' + compared);
            """;
        Assert.Equal("compared 17348", await RunNodeAsync(script, TimeSpan.FromSeconds(120), [await GenerateSampleModuleAsync(), EarlierSampleModule()]));
    }

    [Fact]
    public async Task The_generated_module_reads_the_exponent_of_a_floating_point_number_by_its_value()
    {
        // an exponent of ten digits or more was taken for one beyond every number: 1e0000000001 and 0e1234567890 were out of range, and 5e-0000000001 was zero
        var script = NumberReaders + """
            const read = readersOf(await load(process.argv[2]));
            const overflow = (path, type) => 'error CodecError range ' + path + ' ' + type + ' value overflows its binary format';
            assert.equal(outcome(read.float64String, '1e0000000001'), 'number 10');
            assert.equal(outcome(read.float64String, '-25E-0000000001'), 'number -2.5');
            assert.equal(outcome(read.float64String, '1e+' + '0'.repeat(400) + '308'), 'number 1e+308');
            assert.equal(outcome(read.float64String, '1e+' + '0'.repeat(400) + '309'), overflow('/ratio', 'float64'));
            assert.equal(outcome(read.float64String, '5e-0000000324'), 'number 5e-324');
            assert.equal(outcome(read.float32Token, '1e0000000001'), 'number 10');
            assert.equal(outcome(read.float32Token, '1e0000000039'), overflow('/weight', 'float32'));
            // zero is zero at any exponent
            assert.equal(outcome(read.float64String, '0e1234567890'), 'number 0');
            assert.equal(outcome(read.float32Token, '-0.0e+1234567890'), 'number -0');
            // and an exponent that no number has digits for is beyond every other
            assert.equal(outcome(read.float64String, '-1e' + '9'.repeat(400)), overflow('/ratio', 'float64'));
            assert.equal(outcome(read.float64String, '-1e-' + '9'.repeat(400)), 'number -0');
            console.log('checked');
            """;
        Assert.Equal("checked", await RunNodeAsync(script, TimeSpan.FromSeconds(120), [await GenerateSampleModuleAsync()]));
    }

    /// <summary>
    /// tests/fixtures/portable/generated holds the module of the sample project, which the tests of the runtime compare with the runtime's own readers and writers.
    /// When the generator writes something else, this writes the files again and fails: a second run passes, and the difference is there to read and to commit.
    /// </summary>
    [Fact]
    public void The_module_that_the_runtime_is_compared_with_is_the_one_the_generator_writes()
    {
        var bag = new DiagnosticBag();
        var plan = PortableCodegen.Plan(ProjectPath, null, bag);
        Assert.True(plan is not null, Messages(bag));
        var written = new List<string>();
        foreach (var file in plan!.TypescriptFiles)
        {
            var path = Path.Combine(FixtureTests.RepoRoot(), "tests", "fixtures", "portable", "generated", file.Path);
            if (!File.Exists(path) || BelowTheHeader(File.ReadAllText(path)) != BelowTheHeader(file.Content))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, file.Content);
                written.Add(path);
            }
        }

        Assert.True(plan.TypescriptFiles.Count == 2 && written.Count == 0, "written again from the generator of this build: " + string.Join(", ", written));

        // the first line names the version of the generator
        static string BelowTheHeader(string content) => content[(content.IndexOf('\n', StringComparison.Ordinal) + 1)..];
    }

    [Fact]
    public async Task The_runtime_ends_a_call_as_a_limit_failure_when_the_generated_module_refuses_a_number_by_its_length()
    {
        var runtime = Path.Combine(FixtureTests.RepoRoot(), "src", "frontend", "runtime", "dist", "index.js");
        Assert.True(File.Exists(runtime), "build the runtime first (npm run build): " + runtime);
        var contract = Path.Combine(FixtureTests.RepoRoot(), "tests", "fixtures", "minimal-api.contract.json");
        // the sample contract's portable.money answers with a PMoney, whose amount the server writes as a string
        const string script = """
            import assert from 'node:assert/strict';
            import { readFileSync } from 'node:fs';
            import { pathToFileURL } from 'node:url';
            const [runtime, contract, module] = process.argv.slice(2);
            const { createContractRegistry, execute } = await import(pathToFileURL(runtime).href);
            const { operations } = createContractRegistry(JSON.parse(readFileSync(contract, 'utf8')), { modules: new Map([['demo.portable', await import(pathToFileURL(module).href)]]) });
            const body = { amount: { kind: 'decimal', sign: 1, coefficient: 15n, scale: 1 }, currency: 'JPY' };
            const answer = async (amount, timeoutMs = 1000) => {
              const fetch = async () => new Response(JSON.stringify({ amount, currency: 'JPY' }), { status: 200, headers: { 'content-type': 'application/json' } });
              const start = performance.now();
              const result = await execute(operations.get('portable.money'), { body }, { baseUrl: 'http://api.test/', limits: { timeoutMs }, transport: { fetch } });
              return { result, elapsed: performance.now() - start };
            };
            const show = (value) => JSON.stringify(value, (_, v) => (typeof v === 'bigint' ? String(v) : v));
            const one = '1.' + '0'.repeat(4094);
            // the first call also loads and compiles what every call uses, which takes a busy machine longer than the limit that the others are measured by
            await answer('1', 60000);
            const read = await answer(one);
            assert.equal(read.result.kind, 'response', show(read.result));
            assert.equal(show(read.result.data), '{"amount":{"kind":"decimal","sign":1,"coefficient":"10000000000000000000000000000","scale":28},"currency":"JPY"}');
            const refused = await answer(one + '0');
            assert.equal(refused.result.kind, 'limit-failure', show(refused.result));
            assert.equal(refused.result.limit, 'maxNumberCharacters');
            // twelve characters that used to outlast the call's time limit
            const zero = await answer('0e-999999999');
            assert.equal(zero.result.kind, 'response', show(zero.result));
            assert.equal(show(zero.result.data.amount), '{"kind":"decimal","sign":1,"coefficient":"0","scale":28}');
            assert.ok(zero.elapsed < 1000, 'the call took ' + Math.round(zero.elapsed) + ' ms');
            console.log('checked');
            """;
        Assert.Equal("checked", await RunNodeAsync(script, TimeSpan.FromSeconds(120), [runtime, contract, await GenerateSampleModuleAsync()]));
    }

    [Fact]
    public void Sample_project_loads_and_generates_deterministically()
    {
        var bag = new DiagnosticBag();
        var plan = PortableCodegen.Plan(ProjectPath, null, bag);
        Assert.NotNull(plan);
        Assert.Empty(bag.Items);

        // 4 declared definitions + one synthesized per inline object/union model (Card, Cash, Circle, Customer, Line, Payment, Rect)
        var declared = plan!.Project.Definitions.Where(d => !d.Synthesized).Select(d => d.Definition.Id).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var synthesized = plan.Project.Definitions.Where(d => d.Synthesized).Select(d => d.Definition.Id).OrderBy(x => x, StringComparer.Ordinal).ToList();
        Assert.Equal(["demo.portable.invoice", "demo.portable.pmoney", "demo.portable.shape", "demo.portable.tree"], declared);
        Assert.Equal(["demo.portable.Card", "demo.portable.Cash", "demo.portable.Circle", "demo.portable.Customer", "demo.portable.Line", "demo.portable.Payment", "demo.portable.Rect"], synthesized);

        // the request of PMoney reads its amount as a number or a string: a client writes the one that the response writes, and the rest as the request reads it
        var pmoney = plan.Project.DefinitionsById["demo.portable.pmoney"];
        var writer = Assert.IsType<ObjectOp>(pmoney.CanonicalWriter);
        var (request, response) = (Assert.IsType<ObjectOp>(pmoney.Definition.Request!.Program), Assert.IsType<ObjectOp>(pmoney.Definition.Response!.Program));
        Assert.Equal(["amount", "currency", "note"], writer.Members.Select(m => m.Name));
        Assert.Same(response.Members[0].Node, writer.Members[0].Node);
        Assert.Same(request.Members[1].Node, writer.Members[1].Node);
        Assert.Same(request.Members[2].Node, writer.Members[2].Node);
        Assert.Equal("kind", plan.Project.Discriminators["demo.portable.Shape"]);
        Assert.Equal("method", plan.Project.Discriminators["demo.portable.Payment"]);

        var files = plan.CsharpFiles.Select(f => f.Path).ToList();
        Assert.Contains("Domain.g.cs", files);
        Assert.Contains("Registrations.g.cs", files);
        foreach (var converter in new[] { "Pmoney", "Shape", "Invoice", "Tree", "Circle", "Rect", "Customer", "Payment", "Card", "Cash", "Line" })
        {
            Assert.Contains(converter + "PortableConverter.g.cs", files);
        }

        var domain = plan.CsharpFiles.First(f => f.Path == "Domain.g.cs").Content;
        Assert.Contains("public abstract record Shape;", domain);
        Assert.Contains("public sealed record Circle(decimal Radius, string? Label = null) : global::Demo.Portable.Shape;", domain);
        Assert.Contains("public sealed record Cash() : global::Demo.Portable.Payment;", domain);
        Assert.Contains("public sealed record Tree(int Value, global::Demo.Portable.Tree? Left, global::System.Collections.Generic.IReadOnlyList<global::Demo.Portable.Tree> Children);", domain);
        // every record carries its converter so System.Text.Json applies it wherever the type is serialized (type attribute precedence)
        Assert.Contains("[global::System.Text.Json.Serialization.JsonConverter(typeof(global::Demo.Portable.PmoneyPortableConverter))]", domain);
        Assert.Contains("[global::System.Text.Json.Serialization.JsonConverter(typeof(global::Demo.Portable.ShapePortableConverter))]", domain);
        Assert.Contains("[global::System.Text.Json.Serialization.JsonConverter(typeof(global::Demo.Portable.CirclePortableConverter))]", domain);

        var shape = plan.CsharpFiles.First(f => f.Path == "ShapePortableConverter.g.cs").Content;
        Assert.Contains("var probe = reader;", shape); // discriminator lookahead on a copy of the reader
        Assert.Contains("global::Demo.Portable.CirclePortableConverter.ReadRequest(ref reader, options)", shape);
        Assert.Contains("case global::Demo.Portable.Rect v1:", shape);
        Assert.Contains("global::Demo.Portable.RectPortableConverter.WriteResponse(writer, value, options)", shape);
        var circle = plan.CsharpFiles.First(f => f.Path == "CirclePortableConverter.g.cs").Content;
        Assert.Contains("writer.WriteString(\"kind\", \"circle\");", circle);
        Assert.Contains("discriminator 'kind' must be 'circle'", circle);

        var pmoneyConverter = plan.CsharpFiles.First(f => f.Path == "PmoneyPortableConverter.g.cs").Content;
        // a nullable optional member is always written (null as null) because the C# record cannot distinguish absence from null
        Assert.DoesNotContain("if (value.Note is not null)", pmoneyConverter);
        Assert.Contains("writer.WritePropertyName(\"note\");", pmoneyConverter);

        var registrations = plan.CsharpFiles.First(f => f.Path == "Registrations.g.cs").Content;
        Assert.Contains("Origin = global::Tisilia.Contract.CodecOrigin.Portable", registrations);
        // ordinal order of the referenced definition ids (synthesized model ids keep their casing, declared ids are lowercase): the contract lists the converters in the order that
        // they are registered in, so another order would change its semantic hash
        Assert.Contains("Dependencies = [typeof(global::Demo.Portable.Card), typeof(global::Demo.Portable.Cash), typeof(global::Demo.Portable.Customer), typeof(global::Demo.Portable.Line), typeof(global::Demo.Portable.Payment), typeof(global::Demo.Portable.PMoney), typeof(global::Demo.Portable.Shape)],", registrations);
        Assert.Contains("new global::Tisilia.Contract.TaggedUnionWire { Discriminator = \"kind\"", registrations);
        Assert.Contains("Shape = new global::Tisilia.Contract.LiteralWire { Value = new global::Tisilia.Contract.JsonStringValue { Value = \"circle\" } }", registrations);

        var js = plan.TypescriptFiles.First(f => f.Path.EndsWith(".js", StringComparison.Ordinal)).Content;
        Assert.DoesNotContain("import ", js);
        foreach (var export in new[] { "export const invoiceResponseDecode", "export const shapeRequestEncode", "export function treeDomainRule", "export const circleValidate", "export const paymentRequestInput", "export const customerResponseDecode" })
        {
            Assert.Contains(export, js);
        }

        foreach (var helper in new[] { "function parseFloatLexeme(", "function parseDateTimeOffset(", "function parseDuration(", "function decodeBase64(", "function validateChar(" })
        {
            Assert.Contains(helper, js);
        }

        var dts = plan.TypescriptFiles.First(f => f.Path.EndsWith(".d.ts", StringComparison.Ordinal)).Content;
        Assert.Contains("export type Shape = Circle | Rect;", dts);
        Assert.Contains("readonly \"kind\": \"circle\";", dts);
        Assert.Contains("readonly \"issued\": PortableDateTimeOffset;", dts);
        Assert.Contains("readonly \"payload\": Uint8Array;", dts);

        Assert.Equal("tisilia.codec-manifest", plan.CodecManifest["format"]!.GetValue<string>());
        var manifestEquivalences = plan.CodecManifest["equivalences"]!.AsArray().Select(e => e!["id"]!.GetValue<string>()).ToList();
        Assert.Contains("demo.portable.Customer.request", manifestEquivalences);
        Assert.Contains("demo.portable.Shape.response", manifestEquivalences);

        var again = PortableCodegen.Plan(ProjectPath, null, new DiagnosticBag())!;
        Assert.Equal(plan.CsharpFiles.Select(f => f.Content), again.CsharpFiles.Select(f => f.Content));
        Assert.Equal(plan.TypescriptFiles.Select(f => f.Content), again.TypescriptFiles.Select(f => f.Content));
    }

    [Theory]
    [InlineData(null, "MIT")]
    [InlineData("LicenseRef-Example", "LicenseRef-Example")]
    public void The_generated_module_has_the_license_of_the_project(string? license, string expected)
    {
        if (license is not null)
        {
            var project = Project();
            project["license"] = license;
            SaveProject(project);
        }

        var bag = new DiagnosticBag();
        var plan = PortableCodegen.Plan(ProjectPath, null, bag);
        Assert.True(plan is not null, Messages(bag));
        Assert.Equal(expected, plan.CodecManifest["module"]!["license"]!.GetValue<string>());
        // one registration for each definition: the four of the project and the seven of its inline models
        var registrations = plan.CsharpFiles.Single(f => f.Path == "Registrations.g.cs").Content;
        Assert.Equal((11, 11), (registrations.Split("License = ").Length - 1, registrations.Split($"License = \"{expected}\",").Length - 1));
    }

    [Fact]
    public void Response_program_with_a_token_union_is_rejected_SV42()
    {
        var def = Definition("pmoney");
        def["response"]!["program"]!["members"]![0]!["node"] = JsonNode.Parse("""{"op":"token-union","branches":[{"token":"number","node":{"op":"scalar","scalarId":"tisilia.decimal@0.1","representation":"native"}},{"token":"string","node":{"op":"scalar","scalarId":"tisilia.decimal@0.1","representation":"string"}}]}""");
        SaveDefinition("pmoney", def);
        var bag = new DiagnosticBag();
        Assert.Null(PortableCodegen.Plan(ProjectPath, null, bag));
        Assert.Contains(bag.Items, d => d.Rule == "SV42" && d.Message.Contains("token unions are not allowed in response programs", StringComparison.Ordinal));
    }

    [Fact]
    public void Token_union_read_without_a_response_writer_is_rejected_SV41()
    {
        var def = Definition("pmoney");
        def.Remove("response");
        SaveDefinition("pmoney", def);
        var bag = new DiagnosticBag();
        Assert.Null(PortableCodegen.Plan(ProjectPath, null, bag));
        Assert.Contains(bag.Items, d => d.Rule == "SV41" && d.Message.Contains("no response program", StringComparison.Ordinal));
    }

    [Fact]
    public void Overlapping_token_branches_and_unknown_scalars_are_rejected()
    {
        var def = Definition("pmoney");
        var union = def["request"]!["program"]!["members"]![0]!["node"]!.AsObject();
        union["branches"]![1]!["token"] = "number";
        SaveDefinition("pmoney", def);
        var bag = new DiagnosticBag();
        Assert.Null(PortableCodegen.Plan(ProjectPath, null, bag));
        Assert.Contains(bag.Items, d => d.Rule == "SV41" && d.Message.Contains("more than one read branch", StringComparison.Ordinal));

        def = Definition("pmoney");
        def["response"]!["program"]!["members"]![1]!["node"]!["scalarId"] = "tisilia.text@0.1";
        SaveDefinition("pmoney", def);
        bag = new DiagnosticBag();
        Assert.Null(PortableCodegen.Plan(ProjectPath, null, bag));
        Assert.Contains(bag.Items, d => d.Rule == "SV42" && d.Message.Contains("is not a builtin scalar", StringComparison.Ordinal));
    }

    [Fact]
    public void Unresolved_ref_and_different_domain_ref_are_rejected_SV40_SV42()
    {
        var def = Definition("invoice");
        def["request"]!["program"]!["members"]![2]!["node"]!["definitionId"] = "demo.portable.nope";
        SaveDefinition("invoice", def);
        var bag = new DiagnosticBag();
        Assert.Null(PortableCodegen.Plan(ProjectPath, null, bag));
        Assert.Contains(bag.Items, d => d.Rule == "SV40" && d.Message.Contains("ref to unknown definition 'demo.portable.nope'", StringComparison.Ordinal));

        // the 'total' position expects PMoney but the ref produces Tree (differing-domain branches/refs are rejected)
        def = Definition("invoice");
        def["request"]!["program"]!["members"]![2]!["node"]!["definitionId"] = "demo.portable.tree";
        SaveDefinition("invoice", def);
        bag = new DiagnosticBag();
        Assert.Null(PortableCodegen.Plan(ProjectPath, null, bag));
        Assert.Contains(bag.Items, d => d.Rule == "SV42" && d.Message.Contains("produces domain 'demo.portable.Tree' but this position expects 'demo.portable.PMoney'", StringComparison.Ordinal));
    }

    [Fact]
    public void Non_productive_recursion_is_rejected_SV40()
    {
        // left: nullable(ref tree) → ref tree (a required direct self reference has no finite value)
        var def = Definition("tree");
        foreach (var direction in new[] { "request", "response" })
        {
            def[direction]!["program"]!["members"]![1]!["node"] = JsonNode.Parse("""{"op":"ref","definitionId":"demo.portable.tree"}""");
        }

        SaveDefinition("tree", def);
        var bag = new DiagnosticBag();
        Assert.Null(PortableCodegen.Plan(ProjectPath, null, bag));
        Assert.Contains(bag.Items, d => d.Rule == "SV40" && d.Message.Contains("non-productive recursion", StringComparison.Ordinal));
    }

    [Fact]
    public void Tagged_union_rules_are_enforced_SV42()
    {
        // a branch must not declare the discriminator: the union writes it
        var def = Definition("shape");
        var circle = def["request"]!["program"]!["branches"]![0]!["node"]!["members"]!.AsArray();
        circle.Insert(0, JsonNode.Parse("""{"name":"kind","presence":"required","node":{"op":"scalar","scalarId":"tisilia.string@0.1","representation":"native"}}"""));
        SaveDefinition("shape", def);
        var bag = new DiagnosticBag();
        Assert.Null(PortableCodegen.Plan(ProjectPath, null, bag));
        Assert.Contains(bag.Items, d => d.Rule == "SV42" && d.Message.Contains("is the discriminator of the enclosing tagged union", StringComparison.Ordinal));

        // every variant of the union model needs a branch
        def = Definition("shape");
        def["response"]!["program"]!["branches"]!.AsArray().RemoveAt(1);
        SaveDefinition("shape", def);
        bag = new DiagnosticBag();
        Assert.Null(PortableCodegen.Plan(ProjectPath, null, bag));
        Assert.Contains(bag.Items, d => d.Rule == "SV42" && d.Message.Contains("variant 'rect' of union model 'demo.portable.Shape' has no branch", StringComparison.Ordinal));

        // the variant model must declare the discriminator as its first property (a required std.string)
        var project = Project();
        var rect = project["models"]!.AsArray().First(m => m!["id"]!.GetValue<string>() == "demo.portable.Rect")!;
        rect["shape"]!["properties"]!.AsArray().RemoveAt(0);
        SaveProject(project);
        bag = new DiagnosticBag();
        Assert.Null(PortableCodegen.Plan(ProjectPath, null, bag));
        Assert.Contains(bag.Items, d => d.Rule == "SV42" && d.Message.Contains("must declare the discriminator 'kind' as its first property", StringComparison.Ordinal));
    }

    [Fact]
    public void One_model_has_one_program_per_direction_SV42()
    {
        // Invoice.customer is read by the inline Customer program; a second, different inline program for the same model is a conflict
        var def = Definition("invoice");
        var members = def["request"]!["program"]!["members"]!.AsArray();
        var customer = JsonNode.Parse(members[1]!["node"]!.ToJsonString())!.AsObject();
        customer["unknownMembers"] = "reject";
        var lines = members.First(m => m!["name"]!.GetValue<string>() == "lines")!;
        lines["node"]!["element"] = customer; // an array element that is a Customer program with a different policy
        var project = Project();
        var lineList = project["models"]!.AsArray().First(m => m!["id"]!.GetValue<string>() == "demo.portable.LineList")!;
        lineList["shape"]!["element"] = JsonNode.Parse("""{"typeId":"demo.portable.Customer","codecId":"demo.portable.Customer.codec","semanticNullable":false}""");
        SaveDefinition("invoice", def);
        SaveProject(project);
        var bag = new DiagnosticBag();
        Assert.Null(PortableCodegen.Plan(ProjectPath, null, bag));
        Assert.Contains(bag.Items, d => d.Rule == "SV42" && d.Message.Contains("is read by different programs", StringComparison.Ordinal));
    }

    [Fact]
    public void Import_digest_mismatch_duplicate_ids_and_bad_output_paths_are_rejected_SV40_SV38()
    {
        var project = Project();
        File.WriteAllText(Path.Combine(_dir, "other.json"), "{}");
        project["imports"] = new JsonArray(new JsonObject { ["path"] = "other.json", ["digest"] = "sha256:" + new string('0', 64) });
        SaveProject(project);
        var bag = new DiagnosticBag();
        Assert.Null(PortableCodegen.Plan(ProjectPath, null, bag));
        Assert.Contains(bag.Items, d => d.Rule == "SV40" && d.Message.Contains("digest", StringComparison.Ordinal));

        // an import that declares a definition id of this project collides (an import conflict)
        var importDir = Path.Combine(_dir, "import");
        Directory.CreateDirectory(Path.Combine(importDir, "portable"));
        File.Copy(Path.Combine(_dir, "portable", "pmoney.definition.json"), Path.Combine(importDir, "portable", "pmoney.definition.json"));
        var imported = Project();
        imported["projectId"] = "demo.imported";
        imported["definitions"] = new JsonArray("portable/pmoney.definition.json");
        imported["models"] = new JsonArray(JsonNode.Parse(imported["models"]!.AsArray().First(m => m!["id"]!.GetValue<string>() == "demo.portable.PMoney")!.ToJsonString()));
        imported["equivalences"] = new JsonArray(imported["equivalences"]!.AsArray().Where(e => e!["domainTypeId"]!.GetValue<string>() == "demo.portable.PMoney").Select(e => JsonNode.Parse(e!.ToJsonString())!).ToArray());
        var importPath = Path.Combine(importDir, "tisilia.portable.json");
        File.WriteAllText(importPath, imported.ToJsonString(TisiliaJson.IndentedOptions));
        project = Project();
        project["imports"] = new JsonArray(new JsonObject { ["path"] = "import/tisilia.portable.json", ["digest"] = TisiliaHash.Sha256OfBytes(File.ReadAllBytes(importPath)) });
        SaveProject(project);
        bag = new DiagnosticBag();
        Assert.Null(PortableCodegen.Plan(ProjectPath, null, bag));
        Assert.Contains(bag.Items, d => d.Rule == "SV40" && d.Message.Contains("declared more than once in the import closure", StringComparison.Ordinal));

        project = JsonNode.Parse(File.ReadAllText(Path.Combine(FixtureTests.RepoRoot(), "tests", "fixtures", "portable", "tisilia.portable.json")))!.AsObject();
        project["output"]!["typescript"] = "../outside";
        SaveProject(project);
        bag = new DiagnosticBag();
        Assert.Null(PortableCodegen.Plan(ProjectPath, null, bag));
        Assert.Contains(bag.Items, d => d.Code == TisiliaCodes.SchemaViolation);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("null")]
    [InlineData("entry")]
    [InlineData("path")]
    [InlineData("digest")]
    public void Portable_refuses_unreadable_ownership_even_with_force(string problem)
    {
        var bag = new DiagnosticBag();
        var plan = PortableCodegen.Plan(ProjectPath, null, bag)!;
        Assert.True(PortableCodegen.Write(plan, false, bag), Messages(bag));
        var path = Path.Combine(plan.Project.CsharpOutput, PortableOwnership.FileName);
        var record = JsonNode.Parse(File.ReadAllText(path))!;
        var files = record["files"]!.AsArray();
        switch (problem)
        {
            case "duplicate": files.Add(files[0]!.DeepClone()); break;
            case "null": record["files"] = null; break;
            case "entry": files.Add(null); break;
            default: files[0]![problem] = null; break;
        }

        var text = record.ToJsonString();
        File.WriteAllText(path, text);
        foreach (var force in new[] { false, true })
        {
            bag = new DiagnosticBag();
            Assert.False(PortableCodegen.Write(plan, force, bag));
            Assert.Contains(bag.Items, d => d.Code == TisiliaCodes.OwnershipConflict);
            Assert.Equal(text, File.ReadAllText(path));
        }
    }

    [Fact]
    public void Writing_refuses_to_overwrite_files_it_does_not_own()
    {
        var bag = new DiagnosticBag();
        var plan = PortableCodegen.Plan(ProjectPath, null, bag);
        Assert.NotNull(plan);
        var csharp = plan!.Project.CsharpOutput;
        Directory.CreateDirectory(csharp);
        File.WriteAllText(Path.Combine(csharp, "Domain.g.cs"), "// hand written");
        Assert.False(PortableCodegen.Write(plan, force: false, bag));
        Assert.Contains(bag.Items, d => d.Code == TisiliaCodes.OwnershipConflict && d.Message.Contains("not owned", StringComparison.Ordinal));
        Assert.Equal("// hand written", File.ReadAllText(Path.Combine(csharp, "Domain.g.cs")));

        File.Delete(Path.Combine(csharp, "Domain.g.cs"));
        bag = new DiagnosticBag();
        Assert.True(PortableCodegen.Write(plan, force: false, bag), Messages(bag));
        Assert.True(File.Exists(Path.Combine(csharp, PortableOwnership.FileName)));
        // a second generation replaces its own unchanged files; an edited owned file needs --force
        Assert.True(PortableCodegen.Write(plan, force: false, new DiagnosticBag()));
        File.AppendAllText(Path.Combine(csharp, "Domain.g.cs"), "// edited");
        bag = new DiagnosticBag();
        Assert.False(PortableCodegen.Write(plan, force: false, bag));
        Assert.Contains(bag.Items, d => d.Message.Contains("edited after generation", StringComparison.Ordinal));
        Assert.True(PortableCodegen.Write(plan, force: true, new DiagnosticBag()));
    }

    [Fact]
    public void Files_of_what_the_project_no_longer_has_are_removed()
    {
        // they stayed: the converter of a definition that is gone was compiled with the application, against a record that is not declared, and a new definition of its name was
        // refused because the file is not owned
        var original = Written();
        var (csharp, typescript) = (original.Project.CsharpOutput, original.Project.TypescriptOutput);
        File.WriteAllText(Path.Combine(csharp, "Mine.cs"), "// hand written");
        File.WriteAllText(Path.Combine(typescript, "mine.js"), "// hand written");
        LineEndingsTests.CheckOutWithCrLf(Path.Combine(csharp, "TreePortableConverter.g.cs"));
        var before = Project();
        var project = Project();
        project["projectId"] = "demo.renamed";
        Assert.Equal(1, project["definitions"]!.AsArray().RemoveAll(d => d!.GetValue<string>() == "portable/tree.definition.json"));
        Assert.Equal(2, project["models"]!.AsArray().RemoveAll(m => m!["id"]!.GetValue<string>() is "demo.portable.Tree" or "demo.portable.TreeList"));
        SaveProject(project);
        var renamed = Written();
        Assert.Contains("TreePortableConverter.g.cs", original.CsharpFiles.Select(f => f.Path));
        Assert.Equal(Names(renamed.CsharpFiles.Select(f => f.Path), "demo.renamed.codec-manifest.json", PortableOwnership.FileName, "Mine.cs"), Names(Directory.GetFiles(csharp)));
        Assert.Equal(["demo.renamed.portable.d.ts", "demo.renamed.portable.js"], Names(renamed.TypescriptFiles.Select(f => f.Path)));
        Assert.Equal(Names(renamed.TypescriptFiles.Select(f => f.Path), ".gitattributes", "mine.js"), Names(Directory.GetFiles(typescript)));

        // a file that was edited stays, and so does one that is generated again as it was
        File.AppendAllText(Path.Combine(typescript, "demo.renamed.portable.js"), "// edited");
        SaveProject(before);
        Written();
        Written();
        Assert.Equal(Names(original.CsharpFiles.Select(f => f.Path), "demo.portable.codec-manifest.json", PortableOwnership.FileName, "Mine.cs"), Names(Directory.GetFiles(csharp)));
        Assert.Equal(Names(original.TypescriptFiles.Select(f => f.Path), ".gitattributes", "demo.renamed.portable.js", "mine.js"), Names(Directory.GetFiles(typescript)));

        PortablePlan Written()
        {
            var bag = new DiagnosticBag();
            var plan = PortableCodegen.Plan(ProjectPath, null, bag);
            Assert.True(plan is not null && PortableCodegen.Write(plan, force: false, bag), Messages(bag));
            return plan;
        }

        static List<string> Names(IEnumerable<string> paths, params string[] more) => [.. paths.Select(p => Path.GetFileName(p)).Concat(more).Order(StringComparer.Ordinal)];
    }

    [Fact]
    public void A_crlf_checkout_of_the_generated_files_is_not_an_edit_and_the_module_is_pinned()
    {
        var bag = new DiagnosticBag();
        var plan = PortableCodegen.Plan(ProjectPath, null, bag);
        Assert.NotNull(plan);
        Assert.True(PortableCodegen.Write(plan!, force: false, bag), Messages(bag));
        // the module script is hashed into the contract byte for byte: its folder gets a .gitattributes naming the generated files
        var attributes = File.ReadAllText(Path.Combine(plan!.Project.TypescriptOutput, ".gitattributes"));
        Assert.All(plan.TypescriptFiles, f => Assert.Contains("/" + f.Path + " -text\n", attributes, StringComparison.Ordinal));
        foreach (var file in Directory.GetFiles(plan.Project.CsharpOutput).Concat(plan.TypescriptFiles.Select(f => Path.Combine(plan.Project.TypescriptOutput, f.Path))))
        {
            LineEndingsTests.CheckOutWithCrLf(file);
        }

        var domain = Path.Combine(plan.Project.CsharpOutput, "Domain.g.cs");
        var checkedOut = File.ReadAllBytes(domain);
        bag = new DiagnosticBag();
        Assert.True(PortableCodegen.Write(plan, force: false, bag), Messages(bag));
        // C# with the same text is left as git wrote it; the module script is restored byte for byte (the contract records its bytes)
        Assert.Equal(checkedOut, File.ReadAllBytes(domain));
        Assert.All(plan.TypescriptFiles, f => Assert.Equal(System.Text.Encoding.UTF8.GetBytes(f.Content), File.ReadAllBytes(Path.Combine(plan.Project.TypescriptOutput, f.Path))));
        // a .gitattributes of the user's own is left alone
        File.WriteAllText(Path.Combine(plan.Project.TypescriptOutput, ".gitattributes"), "* text eol=lf\n");
        Assert.True(PortableCodegen.Write(plan, force: false, new DiagnosticBag()));
        Assert.Equal("* text eol=lf\n", File.ReadAllText(Path.Combine(plan.Project.TypescriptOutput, ".gitattributes")));
    }

    private static IEnumerable<JsonNode> Strings(JsonNode? node) => node switch
    {
        JsonObject o => o.SelectMany(member => Strings(member.Value)),
        JsonArray a => a.SelectMany(Strings),
        { } v when v.GetValueKind() == System.Text.Json.JsonValueKind.String => [v],
        _ => [],
    };

    /// <summary>
    /// What a portable project says is text: in the generated sources it stays inside strings and comments. Each string of the project
    /// and of its definitions is followed, everywhere its value appears, by the characters that end a string or a line (C# ends a line
    /// at NEL, LS and PS too), each with a word after it. Either the project is refused, or the word is no token of the C# and appears
    /// in the module script and its types only as a quoted string writes it.
    /// </summary>
    [Fact]
    public void Text_of_a_portable_project_never_becomes_generated_code()
    {
        const string word = "out_of_place";
        var project = Project();
        project["license"] = "LicenseRef-Example";
        SaveProject(project);
        char[] ends = ['"', '\n', '\r', (char)0x85, (char)0x2028, (char)0x2029];
        var tail = string.Concat(ends.Select(end => end + word));
        var quoted = PortableModel.Quote(tail)[1..^1];
        var files = Directory.GetFiles(Path.Combine(_dir, "portable")).Append(ProjectPath).ToDictionary(file => file, File.ReadAllText);
        var generated = 0;
        var leaks = new List<string>();
        foreach (var value in files.Values.SelectMany(text => Strings(JsonNode.Parse(text))).Select(v => v.GetValue<string>()).Distinct(StringComparer.Ordinal).ToList())
        {
            foreach (var (file, text) in files)
            {
                var document = JsonNode.Parse(text)!;
                foreach (var found in Strings(document).Where(v => v.GetValue<string>() == value).ToList())
                {
                    found.ReplaceWith(value + tail);
                }

                File.WriteAllText(file, document.ToJsonString());
            }

            var bag = new DiagnosticBag();
            if (PortableCodegen.Plan(ProjectPath, null, bag) is not { } plan)
            {
                Assert.True(bag.HasErrors, value);
                continue;
            }

            generated++;
            leaks.AddRange(plan.TypescriptFiles.Where(f => f.Content.Replace(quoted, "", StringComparison.Ordinal).Contains(word, StringComparison.Ordinal)).Select(f => $"'{value}' is code in {f.Path}"));
            foreach (var source in plan.CsharpFiles)
            {
                var tree = CSharpSyntaxTree.ParseText(source.Content);
                if (tree.GetRoot().DescendantTokens().FirstOrDefault(t => t.RawKind == (int)SyntaxKind.IdentifierToken && t.ValueText.Contains(word, StringComparison.Ordinal)) is { RawKind: not 0 } token)
                {
                    leaks.Add($"'{value}' is code in {source.Path}: {token.Parent}");
                }
                else if (tree.GetDiagnostics().FirstOrDefault() is { } error)
                {
                    leaks.Add($"'{value}' breaks {source.Path}: {error}");
                }
            }
        }

        Assert.True(leaks.Count == 0, string.Join("\n", leaks));
        // the names that may hold any text did reach the generator
        Assert.True(generated >= 20, $"{generated} of the values were generated");
    }

    [Theory]
    [InlineData("Demo.Portable.PMoney>{}//")]
    [InlineData("Demo.Portable.PMoney; //")]
    [InlineData("Demo.Portable.PMoney>, System.IEquatable<int")]
    [InlineData("Demo.Portable.PMoney), System.Console.Beep(")]
    [InlineData("Demo.Portable.PMoney\nclass Extra")]
    [InlineData("System.Collections.Generic.List<int[>]")]
    [InlineData("System.Collections.Generic.List<int")]
    [InlineData("\"Demo\"")]
    public void A_clr_type_that_is_not_a_type_name_is_refused_SV40(string clrType)
    {
        var definition = Definition("pmoney");
        definition["clrType"] = clrType;
        SaveDefinition("pmoney", definition);
        var bag = new DiagnosticBag();
        Assert.Null(PortableCodegen.Plan(ProjectPath, null, bag));
        Assert.Contains(bag.Items, d => d.Rule == "SV40" && d.Message.Contains("is not a type name", StringComparison.Ordinal));

        // the model of a definition written for it (one its programs describe inline) names its type the same way
        SaveDefinition("pmoney", JsonNode.Parse(File.ReadAllText(Path.Combine(FixtureTests.RepoRoot(), "tests", "fixtures", "portable", "pmoney.definition.json")))!.AsObject());
        var project = Project();
        project["models"]!.AsArray().Single(m => m!["id"]!.GetValue<string>() == "demo.portable.Customer")!["clrIdentity"] = clrType;
        SaveProject(project);
        bag = new DiagnosticBag();
        Assert.Null(PortableCodegen.Plan(ProjectPath, null, bag));
        Assert.Contains(bag.Items, d => d.Rule == "SV40" && d.Message.Contains("is not a type name", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("decimal")]
    [InlineData("Demo.Portable.PMoney", "global::Demo.Portable.PMoney")]
    [InlineData("global::Demo.Portable.PMoney")]
    [InlineData("Demo.Page<Demo.Item, int[]>.Row")]
    [InlineData("System.Collections.Generic.Dictionary<string, (int Id, string? Name)>[,][]")]
    [InlineData("Demo.@class?")]
    public void A_clr_type_is_any_type_name_of_CSharp(string clrType, string? written = null)
    {
        var definition = Definition("pmoney");
        definition["clrType"] = clrType;
        SaveDefinition("pmoney", definition);
        var bag = new DiagnosticBag();
        var plan = PortableCodegen.Plan(ProjectPath, null, bag);
        Assert.True(plan is not null, Messages(bag));
        Assert.Contains(plan!.CsharpFiles, f => f.Content.Contains($"JsonConverter<{written ?? clrType}>", StringComparison.Ordinal));
        Assert.All(plan.CsharpFiles, f => Assert.Empty(CSharpSyntaxTree.ParseText(f.Content).GetDiagnostics()));
    }

    [Theory]
    [InlineData("demo/../../../outside")]
    [InlineData("demo/../../generated-elsewhere")]
    public void A_project_id_that_leaves_an_output_directory_is_refused_SV38(string projectId)
    {
        var project = Project();
        project["projectId"] = projectId;
        SaveProject(project);
        var before = Directory.GetFileSystemEntries(_dir, "*", SearchOption.AllDirectories);
        var bag = new DiagnosticBag();
        // the content root is far enough above for the module to stay under it: the output directory is the bound
        Assert.Null(PortableCodegen.Plan(ProjectPath, Path.GetPathRoot(_dir), bag));
        Assert.Contains(bag.Items, d => d.Rule == "SV38" && d.Path == "/projectId" && d.Message.Contains(projectId, StringComparison.Ordinal));
        Assert.Equal(before, Directory.GetFileSystemEntries(_dir, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void A_project_id_with_a_slash_is_a_folder_of_the_output_directories()
    {
        var project = Project();
        project["projectId"] = "demo/portable";
        SaveProject(project);
        var bag = new DiagnosticBag();
        var plan = PortableCodegen.Plan(ProjectPath, null, bag);
        Assert.True(plan is not null, Messages(bag));
        Assert.True(PortableCodegen.Write(plan!, force: false, bag), Messages(bag));
        Assert.True(File.Exists(Path.Combine(plan!.Project.TypescriptOutput, "demo", "portable.portable.js")));
        Assert.True(File.Exists(Path.Combine(plan.Project.CsharpOutput, "demo", "portable.codec-manifest.json")));
    }

    [Fact]
    public void Writing_refuses_a_folder_of_an_output_directory_that_is_a_link_SV38()
    {
        var project = Project();
        project["projectId"] = "demo/portable";
        SaveProject(project);
        var bag = new DiagnosticBag();
        var plan = PortableCodegen.Plan(ProjectPath, null, bag);
        Assert.True(plan is not null, Messages(bag));
        var elsewhere = Path.Combine(_dir, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateDirectory(plan!.Project.TypescriptOutput);
        PipelineTests.LinkDirectory(Path.Combine(plan.Project.TypescriptOutput, "demo"), elsewhere);
        Assert.False(PortableCodegen.Write(plan, force: true, bag));
        Assert.Contains(bag.Items, d => d.Rule == "SV38" && d.Message.Contains("symlink or reparse point", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
        Assert.False(Directory.Exists(plan.Project.CsharpOutput));
    }

    [Fact]
    public void Writing_replaces_a_link_under_a_name_it_uses_and_leaves_the_file_it_names()
    {
        var bag = new DiagnosticBag();
        var plan = PortableCodegen.Plan(ProjectPath, null, bag)!;
        Assert.True(PortableCodegen.Write(plan, force: false, bag), Messages(bag));
        var csharp = plan.Project.CsharpOutput;

        // a hard link is another name of a file outside the output directory: one where a file is staged, one in the place of the record
        var staged = Path.Combine(_dir, "staged.txt");
        File.WriteAllText(staged, "mine\n");
        File.CreateHardLink(Path.Combine(csharp, "Domain.g.cs.tmp"), staged);
        var record = Path.Combine(csharp, PortableOwnership.FileName);
        var recorded = Path.Combine(_dir, "recorded.json");
        File.Move(record, recorded);
        File.CreateHardLink(record, recorded);
        var before = File.ReadAllText(recorded);

        var definition = Definition("pmoney");
        definition["definitionVersion"] = "9.9.9";
        SaveDefinition("pmoney", definition);
        File.AppendAllText(Path.Combine(csharp, "Domain.g.cs"), "// edited");
        bag = new DiagnosticBag();
        plan = PortableCodegen.Plan(ProjectPath, null, bag)!;
        Assert.True(PortableCodegen.Write(plan, force: true, bag), Messages(bag));
        Assert.NotEqual(before, File.ReadAllText(record));
        Assert.Equal(before, File.ReadAllText(recorded));
        Assert.Equal("mine\n", File.ReadAllText(staged));
        Assert.Empty(Directory.GetFiles(csharp, "*.tmp"));
    }
}
