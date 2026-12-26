using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Routing;
using Tisilia.Generator.Diagnostics;

namespace Tisilia.AspNetCore.Export;

public sealed partial class TisiliaContractExporter
{
    private readonly Dictionary<string, ExportResult> _groups = new(StringComparer.Ordinal);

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

    /// <summary>
    /// An export of which only the semantic hash and the operations are used, of one group or of every operation (null). It reads no
    /// module file, so its artifact digests are not the files', has no text, and is not kept.
    /// </summary>
    internal ExportResult ExportForHash(string? group)
    {
        lock (_gate)
        {
            return ExportCore(group: group, readModuleFiles: false);
        }
    }

    // Use ApiExplorer's resolved group for both controllers and minimal APIs. Validate the whole partition before
    // filtering: selecting a group must not hide an operation that would have no hash or two possible hashes.
    private static HashSet<string>? SelectGroup(TisiliaOptions options, string? group, List<ApiDescription> descriptions,
        RouteEndpoint[] endpoints, DiagnosticBag bag)
    {
        var operations = SelectedEndpoints.Read(endpoints, descriptions, selection: null, bag, out _);
        // an operation refused by now may be the only one of its group
        var readEvery = !bag.HasErrors;
        var populated = new HashSet<string>(StringComparer.Ordinal);
        var selected = group is null ? null : new HashSet<string>(StringComparer.Ordinal);
        foreach (var (operation, _, description) in operations)
        {
            var id = operation.OperationId;
            if (description.GroupName is not { } name || !options.ContractGroups.ContainsKey(name))
            {
                bag.Error(TisiliaCodes.ConfigInvalid, "SV01", "/operations", $"operation '{id}' has no registered contract group", [id],
                    "set the ApiExplorer group name and register it in TisiliaOptions.ContractGroups");
                continue;
            }
            populated.Add(name);
            if (group == name) { selected?.Add(id); }
        }
        foreach (var name in readEvery ? options.ContractGroups.Keys.Except(populated, StringComparer.Ordinal) : [])
        {
            bag.Error(TisiliaCodes.ConfigInvalid, "SV01", "/operations", $"contract group '{name}' contains no operation", [],
                "check the ApiExplorer group name or remove the unused group");
        }
        return selected;
    }
}
