using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Routing;
using Tisilia.Generator.Diagnostics;

namespace Tisilia.AspNetCore.Export;

public sealed partial class TisiliaContractExporter
{
    private readonly Dictionary<string, ExportResult> _groups = new(StringComparer.Ordinal);
    private Dictionary<string, string>? _groupHashes;

    /// <summary>Exports one registered group with its own API id, profiles and reachable types.</summary>
    public ExportResult ExportGroup(string group)
    {
        ArgumentNullException.ThrowIfNull(group);
        lock (_gate)
        {
            if (_groups.TryGetValue(group, out var cached)) { return cached; }
            var result = ExportCore(group: group);
            if (options.Value.ContractGroups.ContainsKey(group)) { _groups.Add(group, result); }
            return result;
        }
    }

    internal string? GroupHash(string operationId)
    {
        lock (_gate)
        {
            if (_groupHashes is null)
            {
                var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var group in options.Value.ContractGroups.Keys)
                {
                    var result = ExportGroup(group);
                    if (result.Index is not null && result.Root?["semanticHash"]?.GetValue<string>() is { } hash)
                    {
                        foreach (var id in result.Index.Operations.Keys) { hashes.Add(id, hash); }
                    }
                }
                _groupHashes = hashes;
            }
            return _groupHashes.GetValueOrDefault(operationId);
        }
    }

    // Use ApiExplorer's resolved group for both controllers and minimal APIs. Validate the whole partition before
    // filtering: selecting a group must not hide an operation that would have no hash or two possible hashes.
    private static HashSet<string>? SelectGroup(TisiliaOptions options, string? group, List<ApiDescription> descriptions,
        RouteEndpoint[] endpoints, DiagnosticBag bag)
    {
        var assigned = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        var populated = new HashSet<string>(StringComparer.Ordinal);
        var selected = group is null ? null : new HashSet<string>(StringComparer.Ordinal);
        foreach (var description in descriptions)
        {
            var operation = description.ActionDescriptor.EndpointMetadata.OfType<TisiliaOperationAttribute>().FirstOrDefault();
            if (operation is null) { continue; }
            var id = operation.OperationId;
            if (!assigned.Add(id)) { duplicates.Add(id); }
            if (description.GroupName is not { } name || !options.ContractGroups.ContainsKey(name))
            {
                bag.Error(TisiliaCodes.ConfigInvalid, "SV01", "/operations", $"operation '{id}' has no registered contract group", [id],
                    "set the ApiExplorer group name and register it in TisiliaOptions.ContractGroups");
                continue;
            }
            populated.Add(name);
            if (group == name) { selected?.Add(id); }
        }
        // A hidden route can reuse a visible id under another verb. Never give it the visible route's hash.
        var endpointIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var endpoint in endpoints)
        {
            if (endpoint.Metadata.GetMetadata<TisiliaOperationAttribute>() is not { } operation) { continue; }
            if (!endpointIds.Add(operation.OperationId)) { duplicates.Add(operation.OperationId); }
            if (!assigned.Contains(operation.OperationId))
            {
                bag.Error(TisiliaCodes.ConfigInvalid, "SV01", "/operations", "selected endpoint is absent from ApiExplorer; analysis is incomplete", [operation.OperationId]);
            }
        }
        foreach (var id in duplicates)
        {
            bag.Error(TisiliaCodes.DuplicateId, "SV02", "/operations", $"operation '{id}' occurs more than once across the contract groups", [id]);
        }
        foreach (var name in options.ContractGroups.Keys.Except(populated, StringComparer.Ordinal))
        {
            bag.Error(TisiliaCodes.ConfigInvalid, "SV01", "/operations", $"contract group '{name}' contains no operation", [],
                "check the ApiExplorer group name or remove the unused group");
        }
        return selected;
    }
}
