using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Tisilia.AspNetCore;

/// <summary>
/// What a server needs of a contract that <c>tisilia export</c> wrote: whose it is, its hash and its operations. The rest is skipped while the file is read, so a
/// large contract takes no memory, and the serializer metadata is generated, so an application published trimmed or with Native AOT reads it too.
/// </summary>
internal sealed partial class ExportedContract
{
    private ExportedContract(string file) => File = file;

    /// <summary>The path as the application gives it.</summary>
    public string File { get; }

    /// <summary>The API of the contract, or null when the file has none: <see cref="Problem"/> says why.</summary>
    public string? ApiId { get; private init; }

    public string SemanticHash { get; private init; } = "";

    public IReadOnlyList<string> Operations { get; private init; } = [];

    public string? Problem { get; private init; }

    public static ExportedContract Read(string file, string contentRoot)
    {
        Head? head;
        try
        {
            using var stream = System.IO.File.OpenRead(Path.GetFullPath(file, contentRoot));
            head = JsonSerializer.Deserialize(stream, HeadContext.Default.Head);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or JsonException)
        {
            return new ExportedContract(file) { Problem = e.Message };
        }

        // the hash becomes a header value, so its form matters here
        return head is { Format: TisiliaJson.Formats.Contract, Version: TisiliaJson.ContractVersion, ApiId: { } apiId, SemanticHash: { } hash, Operations: { } operations } && Hash().IsMatch(hash)
            ? new ExportedContract(file) { ApiId = apiId, SemanticHash = hash, Operations = [.. operations.Select(operation => operation.Id).OfType<string>()] }
            : new ExportedContract(file) { Problem = $"it is not a contract of version {TisiliaJson.ContractVersion}" };
    }

    [GeneratedRegex(@"\Asha256:[0-9a-f]{64}\z")]
    private static partial Regex Hash();

    internal sealed record Head(string? Format, string? Version, string? ApiId, string? SemanticHash, IReadOnlyList<OperationHead>? Operations);

    internal readonly record struct OperationHead(string? Id);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(Head))]
    private sealed partial class HeadContext : JsonSerializerContext;
}
