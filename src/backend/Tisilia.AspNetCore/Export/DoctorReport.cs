using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tisilia.Generator.Building;
using Tisilia.Generator.Diagnostics;

namespace Tisilia.AspNetCore.Export;

public sealed record DoctorOperation(string OperationId, IReadOnlyList<string> Methods, string Route, string Readiness,
    IReadOnlyList<Diagnostic> Diagnostics, string MetadataVerification = "observed", string HttpVerification = "unobserved");
public sealed record DoctorCause(string ReasonCode, string Message, string? Fix, IReadOnlyList<string> OperationIds, IReadOnlyList<string> Paths);

/// <summary>
/// A converter in effect that serializes types without a binding (SV05), once: the types, the operations they reach, and how to bind
/// them. A factory is one entry with every closed type it creates, as one <c>AddPairedFactory</c> binds them; a generic converter is
/// one entry (its definition, <c>Converter`1[T]</c>) with every type its closed forms serialize.
/// </summary>
public sealed record DoctorUnboundConverter(string Converter, bool Factory, IReadOnlyList<string> Types, IReadOnlyList<string> OperationIds, string Fix);

/// <summary>
/// The paired registrations of one converter without the delegates conformance runs need, once per converter and the delegates
/// they lack. The .NET runner projects the values the server reads with <c>Project</c> (without it those cases fail with
/// <c>projection.paired-without-project-delegate</c>), builds the values it writes from the domain AST with <c>Construct</c>
/// (without it the converter in effect reads the domain AST as though it were the wire), and compares two values built by
/// <c>Construct</c> with <c>Oracle</c> when the registration names oracle exports (without either, each comparison fails with
/// <c>compare.oracle-not-registered</c>). The export and the generated client do not need these delegates.
/// </summary>
public sealed record DoctorConformanceGap(string Converter, IReadOnlyList<string> Missing, IReadOnlyList<string> Types, IReadOnlyList<string> OperationIds, string Fix);

/// <summary>
/// The operations that ASP.NET Core answers in place of the handler when an argument breaks a validation rule, with status 400 and the
/// validation problem details, and whose responses do not have that answer: the client reads it as <c>unexpected-response</c>. One entry
/// for controllers (<c>[ApiController]</c>) and one for minimal APIs (<c>AddValidation</c>), which declare it in different ways.
/// </summary>
public sealed record DoctorValidationGap(string Api, IReadOnlyList<string> OperationIds, string Fix);

public sealed record DoctorReport(bool AnalysisComplete, int SelectedCount, int AnalyzedCount, int UnanalyzedCount,
    IReadOnlyList<DoctorOperation> Operations, IReadOnlyList<DoctorCause> Causes)
{
    /// <summary>The converters without a binding, each once with its types and operations, most operations first.</summary>
    public IReadOnlyList<DoctorUnboundConverter> UnboundConverters { get; init; } = [];
    /// <summary>The paired registrations without the delegates conformance runs need, once per converter and missing delegates.</summary>
    public IReadOnlyList<DoctorConformanceGap> ConformanceGaps { get; init; } = [];
    /// <summary>The operations whose responses do not have what ASP.NET Core answers to an argument that breaks a validation rule.</summary>
    public IReadOnlyList<DoctorValidationGap> ValidationGaps { get; init; } = [];
    public string Format => "tisilia.doctor-report";
    public string Version => TisiliaJson.DraftVersion;
    public string Overall => !AnalysisComplete ? "analysis-incomplete" : !ExportSucceeds || Operations.Any(o => o.Readiness != "supported") || BindingProbes.Any(p => p.Status != "matches") ? "blockers" : "supported";
    /// <summary>
    /// Whether the contract can be exported. An error that no operation has on its own, such as documentation for an id the contract does
    /// not have, is a cause without operations.
    /// </summary>
    public bool ExportSucceeds { get; init; } = true;
    public string ExecutionScope => BindingProbesRun ? "application-startup-and-metadata; declared custom bindings called with a recording request; no handler probing; allow flags are not a sandbox"
        : "application-startup-and-metadata; no handler probing; allow flag is not a sandbox";
    /// <summary>Whether the declared custom bindings were called (<c>--allow-execute-binders</c>).</summary>
    public bool BindingProbesRun { get; init; }
    public IReadOnlyList<DoctorBindingProbe> BindingProbes { get; init; } = [];
    public string Runtime => System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
    public string Architecture => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString();
    public string TimeZone => TimeZoneInfo.Local.Id;
    public string Culture => System.Globalization.CultureInfo.CurrentCulture.Name;
    public string? DateTimeDefault { get; init; }
    public IReadOnlyList<string> DateTimeMembers { get; init; } = [];
    /// <summary>The declared server time zone (<c>TisiliaOptions.DateTimes.ServerTimeZone</c>), or null.</summary>
    public string? DateTimeServerTimeZone { get; init; }
    /// <summary>Whether this process's own zone has the declared zone's offsets from 1900 to 2199 (null without a declaration).</summary>
    public bool? DateTimeServerTimeZoneIsLocal { get; init; }
    public string DateTimeScope => "JSON: mixed Kind supported by default; optional Kind declarations and converter bindings; route/query/header: mixed Kind supported, offsets bind as UTC; fixed Local is unsupported";
    public int ExitCode => !AnalysisComplete ? 6 : Overall == "blockers" ? 3 : 0;
}

public sealed partial class TisiliaContractExporter
{
    /// <summary>
    /// The export of the contract, then separate staging for each operation, which finds the operations an error belongs to; diagnostic
    /// results are never a partial contract. With <paramref name="probeBindings"/>, the declared custom bindings are also called with a
    /// recording request (application code), and a read outside a declaration is a blocker.
    /// </summary>
    public DoctorReport Diagnose(bool probeBindings = false)
    {
        var report = DiagnoseMetadata();
        if (!probeBindings) { return report; }
        var probes = ProbeCustomBindingsAsync().GetAwaiter().GetResult();
        var causes = probes.Where(p => p.Status != "matches").Select(p => new DoctorCause(p.Status == "failed" ? "binding-probe-failed" : "binding-declaration-mismatch",
            p.Status == "failed" ? $"parameter '{p.Parameter}' ({p.Binding}): {p.Failure} when called with a recording request"
                : $"parameter '{p.Parameter}' ({p.Binding}) reads {string.Join(", ", p.UndeclaredReads)}, which its declaration does not name",
            "declare every request value the binding reads in TisiliaOptions.CustomBinding", [p.OperationId], ["/operations"]));
        return report with { Causes = [.. report.Causes, .. causes], BindingProbesRun = true, BindingProbes = probes };
    }

    private DoctorReport DiagnoseMetadata()
    {
        lock (_gate)
        {
            var operations = new List<DoctorOperation>();
            RouteEndpoint[] endpoints;
            try { endpoints = services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().Where(e => e.Metadata.GetMetadata<TisiliaOperationAttribute>() is not null).ToArray(); }
            catch (Exception) { return new DoctorReport(false, 0, 0, 0, [], [new DoctorCause("metadata-unavailable", "Endpoint metadata could not be enumerated; the selected set is unknown", "inspect application startup privately", [], [])]) { ExportSucceeds = false }; }
            var routes = endpoints.Select(SelectedEndpoints.Route).ToHashSet(StringComparer.Ordinal);
            Diagnostic SafeDiagnostic(Diagnostic d) => d with { File = null, Message = Scrub(d.Message, routes), Fix = d.Fix is null ? null : Scrub(d.Fix, routes) };
            var groups = endpoints.GroupBy(e => e.Metadata.GetMetadata<TisiliaOperationAttribute>()!.OperationId, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).ToArray();
            var complete = true;
            var analyzed = 0;
            var unbound = new List<(string OperationId, Type Converter, Type ClrType)>();
            var paired = new List<(string OperationId, Bindings.PairedCodecRegistration Registration, Type ClrType)>();
            var validated = new List<(string OperationId, bool Controller)>();
            try { _ = services.GetRequiredService<IApiDescriptionGroupCollectionProvider>().ApiDescriptionGroups; }
            catch (Exception)
            {
                return new DoctorReport(false, groups.Length, 0, groups.Length,
                    groups.Select(g => Identity(g, "analysis-incomplete", [new Diagnostic { Code = "TIS1020", Severity = DiagnosticSeverity.Error, Rule = "SV01", Path = "/operations", Message = "ApiExplorer enumeration failed; application exception text is withheld", Fix = "inspect startup / metadata configuration using isolated settings; no handler was probed" }])).ToArray(),
                    [new DoctorCause("metadata-unavailable", "ApiExplorer enumeration failed", "inspect metadata provider configuration privately", groups.Select(g => g.Key).ToArray(), ["/operations"])])
                { ExportSucceeds = false };
            }
            // before the operations: the export asks the paired factories for every closed type, whichever operation uses it
            ExportResult? export = null;
            try { export = Export(); }
            catch (Exception) { complete = false; }
            foreach (var group in groups)
            {
                try
                {
                    var result = ExportCore(new HashSet<string>([group.Key], StringComparer.Ordinal), diagnose: true);
                    complete &= !result.Incomplete;
                    if (!result.Incomplete) { analyzed++; }
                    var readiness = result.Incomplete ? "analysis-incomplete" : !result.Diagnostics.HasErrors ? "supported"
                        : result.UndeclaredResponse ? "requires-declaration"
                        : result.Diagnostics.Items.Any(d => d is { Severity: DiagnosticSeverity.Error, Code: TisiliaCodes.SchemaViolation or TisiliaCodes.DuplicateId }) ? "invalid-contract" : "unsupported-feature";
                    operations.Add(Identity(group, readiness, result.Diagnostics.Items.Select(SafeDiagnostic).ToArray()));
                    unbound.AddRange(result.Unbound.Select(u => (group.Key, u.Converter, u.ClrType)));
                    paired.AddRange(result.PairedBound.Select(p => (group.Key, p.Registration, p.ClrType)));
                    if (result.UndeclaredValidation) { validated.Add((group.Key, group.First().Metadata.GetMetadata<ControllerActionDescriptor>() is not null)); }
                }
                catch (Exception)
                {
                    complete = false;
                    operations.Add(Identity(group, "analysis-incomplete", [AnalysisFailed("Operation analysis")]));
                }
            }
            // an error only the export as a whole has: it belongs to the operations it names, or to none
            var found = operations.SelectMany(o => o.Diagnostics).Select(d => (d.Code, d.Rule, d.Message)).ToHashSet();
            var exportErrors = export is not null ? export.Diagnostics.Items.Where(d => d.Severity == DiagnosticSeverity.Error).Select(SafeDiagnostic)
                : operations.Any(o => o.Readiness == "analysis-incomplete") ? [] : [AnalysisFailed("The export of the operations together")];
            var causes = operations.SelectMany(o => o.Diagnostics.Select(d => (OperationIds: (IEnumerable<string>)[o.OperationId], Diagnostic: d)))
                .Concat(exportErrors.Where(d => !found.Contains((d.Code, d.Rule, d.Message))).Select(d => (OperationIds: d.RelatedIds.Where(id => groups.Any(g => g.Key == id)), Diagnostic: d)))
                .GroupBy(x => (x.Diagnostic.Code, x.Diagnostic.Rule, Message: x.Diagnostic.Message))
                .Select(g => new DoctorCause(g.Key.Code + "/" + g.Key.Rule, g.Key.Message, g.First().Diagnostic.Fix,
                    g.SelectMany(x => x.OperationIds).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(), g.Select(x => x.Diagnostic.Path).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray())).ToArray();
            // the unit of a fix: a factory once for every closed type it creates (one AddPairedFactory), and a generic converter once for
            // every type its closed forms serialize (one AddPaired each, written once for all of them)
            var unboundConverters = unbound.GroupBy(u => FixUnit(u.Converter))
                .Select(g => new DoctorUnboundConverter(g.Key.ToString(), typeof(JsonConverterFactory).IsAssignableFrom(g.Key),
                    g.Select(u => u.ClrType.ToString()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                    g.Select(u => u.OperationId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(), UnboundFix(g.Key)))
                .OrderByDescending(c => c.OperationIds.Count).ThenBy(c => c.Converter, StringComparer.Ordinal).ToArray();
            var conformanceGaps = paired.Select(p => (p.OperationId, p.Registration, p.ClrType, Missing: MissingForConformance(p.Registration)))
                .Where(p => p.Missing.Count > 0)
                .GroupBy(p => (Converter: FixUnit(p.Registration.ConverterType).ToString(), Missing: string.Join(",", p.Missing)))
                .Select(g => new DoctorConformanceGap(g.Key.Converter, g.First().Missing,
                    g.Select(p => p.ClrType.ToString()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                    g.Select(p => p.OperationId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                    $"give the paired registration{(g.Select(p => p.ClrType).Distinct().Count() > 1 ? "s" : "")} of '{g.Key.Converter}' {string.Join(", ", g.First().Missing)}: conformance runs need them"))
                .OrderByDescending(c => c.OperationIds.Count).ThenBy(c => c.Converter, StringComparer.Ordinal).ToArray();
            var serverTimeZone = options.Value.DateTimes.ServerTimeZone;
            return new DoctorReport(complete, groups.Length, analyzed, groups.Length - analyzed, operations, causes)
            {
                ExportSucceeds = export is { Diagnostics.HasErrors: false },
                UnboundConverters = unboundConverters,
                ConformanceGaps = conformanceGaps,
                ValidationGaps = [.. validated.GroupBy(v => v.Controller).OrderByDescending(g => g.Key)
                    .Select(g => new DoctorValidationGap(g.Key ? "controllers" : "minimal APIs", g.Select(v => v.OperationId).ToArray(), ValidationFix(g.Key)))],
                DateTimeDefault = options.Value.DateTimes.Default?.ToString(),
                DateTimeMembers = options.Value.DateTimes.DescribeMembers(),
                DateTimeServerTimeZone = serverTimeZone?.Id,
                DateTimeServerTimeZoneIsLocal = serverTimeZone is null ? null : ServerTimeZoneTable.Of(serverTimeZone).HasSameOffsets(ServerTimeZoneTable.Of(TimeZoneInfo.Local)),
            };
        }
    }

    private static Diagnostic AnalysisFailed(string what) => new() { Code = "TIS1020", Severity = DiagnosticSeverity.Error, Message = what + " failed; application exception text is withheld", Fix = "inspect application metadata / resolver privately using isolated settings" };

    private static DoctorOperation Identity(IGrouping<string, RouteEndpoint> group, string readiness, IReadOnlyList<Diagnostic> diagnostics) => new(group.Key,
        group.SelectMany(e => e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
        string.Join(" | ", group.Select(e => e.RoutePattern.RawText ?? "<resolved route>").Distinct(StringComparer.Ordinal)), readiness, diagnostics);

    private static Type FixUnit(Type converter)
        => converter.IsConstructedGenericType && !typeof(JsonConverterFactory).IsAssignableFrom(converter) ? converter.GetGenericTypeDefinition() : converter;

    /// <summary>
    /// The delegates conformance runs need that the registration lacks: <c>Project</c> and <c>Construct</c> always, and <c>Oracle</c>
    /// when the registration names oracle exports (builtin oracles compare the projected domain).
    /// </summary>
    private static IReadOnlyList<string> MissingForConformance(Bindings.PairedCodecRegistration registration)
    {
        var missing = new List<string>();
        if (registration.Project is null) { missing.Add(nameof(Bindings.PairedCodecRegistration.Project)); }
        if (registration.Construct is null) { missing.Add(nameof(Bindings.PairedCodecRegistration.Construct)); }
        if (registration.Oracle is null && !registration.BuiltinOracles) { missing.Add(nameof(Bindings.PairedCodecRegistration.Oracle)); }

        return missing;
    }

    // without a problem details service, a minimal API answers with application/json, which ProducesValidationProblem does not declare
    private string ValidationFix(bool controllers) => controllers
        ? "declare it with [ProducesResponseType<ValidationProblemDetails>(400)] on each action or its controller, or once for every controller: MvcOptions.Filters.Add(new ProducesResponseTypeAttribute(typeof(ValidationProblemDetails), 400)). An action that declares a 400 of its own needs both on the action, because ASP.NET Core then ignores those of a wider scope"
        : "declare it with ProducesValidationProblem() on each endpoint or its group" + (services.GetService<IProblemDetailsService>() is null ? ", and call services.AddProblemDetails(), which gives the answer the media type that this declares" : "");

    // what binds every type a converter serializes: a factory's registration (or, once one is registered, its callback) or each type's
    private string UnboundFix(Type converter) => !typeof(JsonConverterFactory).IsAssignableFrom(converter)
        ? converter.IsGenericTypeDefinition
            ? $"register each type with TisiliaOptions.Codecs.AddPaired (ConverterType = the closed {converter.Name} that serializes it)"
            : $"register each type with TisiliaOptions.Codecs.AddPaired (ConverterType = typeof({converter.Name}))"
        : options.Value.Codecs.HasPairedFactory(converter)
            ? $"return each type's registration from the callback given to TisiliaOptions.Codecs.AddPairedFactory for {converter.Name}"
            : $"register the factory once with TisiliaOptions.Codecs.AddPairedFactory(typeof({converter.Name}), type => /* the closed type's PairedCodecRegistration */)";

    /// <summary>A text without local paths, URLs and secrets. A route of the application may begin like a local path (/users/{id}), and stays.</summary>
    private static string Scrub(string value, HashSet<string> routes)
    {
        var text = Regex.Replace(value, @"(?i)(?:[a-z]:[\\/]|\\\\)[^\s'\""<>]+", "[local-path]");
        text = Regex.Replace(text, @"(?i)(?:https?://)[^\s'\""<>]+", "[url]");
        text = Regex.Replace(text, @"(?<![\w/])/(?:home|Users|private|tmp|etc|var)/[^\s'\""<>]+", path => routes.Contains(path.Value.TrimEnd(')', ',', ':', ';')) ? path.Value : "[local-path]");
        return Regex.Replace(text, @"(?i)(password|pwd|token|secret|connectionstring|api[-_]?key)\s*[:=]\s*[^\s;,]+", "$1=[redacted]");
    }
}
