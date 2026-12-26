using System.Text.Json;
using System.Text.Json.Nodes;
using Tisilia.Contract;
using Tisilia.Generator.Diagnostics;

namespace Tisilia.Generator.Validation;

/// <summary>A contract that passed JSON parsing, SV01 control-number checks and structural schema validation.</summary>
public sealed record LoadedContract(JsonObject Root, ContractDocument Document, string? File);

/// <summary>The first validation stages: JSON syntax, JSON Schema, then typed materialization.</summary>
public static class ContractLoader
{
    public static LoadedContract? Load(string text, DiagnosticBag diagnostics, string? file = null)
    {
        var node = TisiliaSchemas.ParseStrict(text, diagnostics);
        if (node is null || diagnostics.HasErrors)
        {
            return null;
        }

        if (node is not JsonObject root)
        {
            diagnostics.Error(TisiliaCodes.SchemaViolation, "SV01", "", "contract root must be an object");
            return null;
        }

        return Load(root, diagnostics, file);
    }

    /// <summary>The stages after the JSON syntax: for a contract that has been parsed, or was built and never was a text.</summary>
    public static LoadedContract? Load(JsonObject root, DiagnosticBag diagnostics, string? file = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(diagnostics);
        // Format/version first so that an old draft is reported as such rather than as a pile of schema errors. The schema has
        // not been applied yet, so neither is known to be a string: a number or an object there is another format, not a crash.
        root.TryGetPropertyValue("format", out var format);
        root.TryGetPropertyValue("version", out var version);
        if (Text(format) != TisiliaJson.Formats.Contract || Text(version) != TisiliaJson.ContractVersion)
        {
            diagnostics.Error(TisiliaCodes.FormatOrVersion, "SV01", "/format",
                $"expected format '{TisiliaJson.Formats.Contract}' version '{TisiliaJson.ContractVersion}' but found {Found(root, "format")} / {Found(root, "version")}",
                fix: "re-export with matching Tisilia tooling and regenerate using its runtime; other contract versions are not supported. Documents are not silently converted");
            return null;
        }

        if (!TisiliaSchemas.Instance.ValidateStructure(DocumentKind.Contract, root, diagnostics))
        {
            return null;
        }

        ContractDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<ContractDocument>(root, TisiliaJson.Options);
        }
        catch (JsonException e)
        {
            diagnostics.Error(TisiliaCodes.SchemaViolation, "SV01", e.Path ?? "", "contract could not be materialized: " + e.Message);
            return null;
        }

        if (document is null)
        {
            diagnostics.Error(TisiliaCodes.SchemaViolation, "SV01", "", "contract could not be materialized");
            return null;
        }

        return new LoadedContract(root, document, file);
    }

    /// <summary>The text of a JSON string, and null for a value of any other kind or none.</summary>
    private static string? Text(JsonNode? node) => node is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>What a member holds, for a message: the string in quotes, the kind of another value, or "nothing".</summary>
    private static string Found(JsonObject root, string member)
        => !root.TryGetPropertyValue(member, out var node) ? "nothing"
            : Text(node) is { } text ? $"'{text}'"
            : node is null ? "null"
            : node.GetValueKind() switch
            {
                JsonValueKind.Number => "a number",
                JsonValueKind.True or JsonValueKind.False => "a boolean",
                JsonValueKind.Array => "an array",
                _ => "an object",
            };

    public static LoadedContract? LoadFile(string path, DiagnosticBag diagnostics)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(new Diagnostic { Code = TisiliaCodes.ConfigInvalid, Severity = DiagnosticSeverity.Error, Message = "cannot read contract: " + e.Message, File = path });
            return null;
        }

        return Load(text, diagnostics, path);
    }
}
