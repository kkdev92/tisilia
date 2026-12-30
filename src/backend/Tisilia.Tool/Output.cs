using System.Text.Json;
using Tisilia.Generator.Diagnostics;

namespace Tisilia.Tool;

/// <summary>Human output on stdout, or machine-readable JSON only on stdout with logs on stderr.</summary>
public static class Output
{
    /// <param name="summary">Human output for the result, line by line; without it the result is printed as JSON. `--format json` always prints the result.</param>
    /// <param name="status">The human status line when the command failed without an error diagnostic (check: OUT OF DATE); otherwise OK or FAILED.</param>
    public static void Report(DiagnosticBag bag, bool json, object? result, IReadOnlyList<string>? summary = null, string? status = null)
    {
        if (json)
        {
            var payload = new
            {
                ok = !bag.HasErrors,
                diagnostics = bag.Items.Select(d => new
                {
                    code = d.Code,
                    severity = d.Severity.ToString().ToLowerInvariant(),
                    rule = d.Rule,
                    message = d.Message,
                    path = d.Path,
                    file = d.File,
                    relatedIds = d.RelatedIds,
                    fix = d.Fix,
                }),
                result,
            };
            Console.Out.WriteLine(JsonSerializer.Serialize(payload, TisiliaJson.IndentedOptions));
            return;
        }

        // both quote what the documents say
        foreach (var line in bag.Items.Select(d => d.ToString()).Concat(summary ?? []))
        {
            Console.Out.WriteLine(ConsoleText.Line(line));
        }

        if (summary is null && result is not null)
        {
            Console.Out.WriteLine(JsonSerializer.Serialize(result, TisiliaJson.IndentedOptions));
        }

        Console.Out.WriteLine(bag.HasErrors ? $"FAILED: {bag.ErrorCount} error(s)" : status ?? "OK");
    }
}
