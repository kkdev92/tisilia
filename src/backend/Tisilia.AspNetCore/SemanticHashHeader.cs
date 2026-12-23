using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tisilia.AspNetCore.Conformance;
using Tisilia.AspNetCore.Export;

namespace Tisilia.AspNetCore;

/// <summary>
/// Every response of a Tisilia operation names the semantic hash of the contract it was produced under, so a client generated from
/// another contract reports contract-mismatch instead of decoding a changed wire. The hashes are computed once, in the background as
/// soon as the application has started; a response that is ready sooner waits for them. A contract that cannot be exported has no
/// hash to send: its operations answer without the header, and the log says why, once.
/// </summary>
internal sealed class SemanticHashHeaderStartupFilter(IOptions<TisiliaOptions> options, TisiliaContractExporter exporter, IHostApplicationLifetime lifetime, ILogger<SemanticHashHeaderStartupFilter> logger) : IStartupFilter
{
    private const int ReportedDiagnostics = 3;

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        var settings = options.Value;
        if (settings.EmitSemanticHashHeader || settings.GroupSemanticHashHeader is not null)
        {
            var hashes = new Lazy<Task<OperationHashes>>(() =>
            {
                // the computation belongs to no request, also when one is the first to need it
                using (ExecutionContext.SuppressFlow())
                {
                    return Task.Run(() => Compute(settings));
                }
            });
            if (!TisiliaExportHostedService.IsExportMode && !TisiliaRunnerHostedService.IsRunnerMode)
            {
                lifetime.ApplicationStarted.Register(() => _ = hashes.Value);
            }

            app.Use((context, nextMiddleware) =>
            {
                context.Response.OnStarting(async () =>
                {
                    // Exception handling can clear or replace the endpoint before the response starts.
                    var endpoint = context.Features.Get<IExceptionHandlerFeature>()?.Endpoint ?? context.GetEndpoint();
                    if (endpoint?.Metadata.GetMetadata<TisiliaOperationAttribute>() is not { } operation)
                    {
                        return;
                    }

                    var (contract, group) = await hashes.Value;
                    if (contract.TryGetValue(operation.OperationId, out var hash))
                    {
                        context.Response.Headers[settings.SemanticHashHeader] = hash;
                    }

                    if (group.TryGetValue(operation.OperationId, out var groupHash))
                    {
                        context.Response.Headers[settings.GroupSemanticHashHeader!] = groupHash;
                    }
                });
                return nextMiddleware(context);
            });
        }

        next(app);
    };

    /// <summary>The hash each operation answers with, of the default export and of the operation's group: all that is kept of the exports.</summary>
    private sealed record OperationHashes(Dictionary<string, string> Contract, Dictionary<string, string> Group);

    private OperationHashes Compute(TisiliaOptions settings)
    {
        var hashes = new OperationHashes(new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        if (settings.EmitSemanticHashHeader)
        {
            Add(hashes.Contract, settings.SemanticHashHeader, settings.ContractGroup, settings);
        }

        if (settings.GroupSemanticHashHeader is { } header)
        {
            foreach (var group in settings.ContractGroups.Keys)
            {
                Add(hashes.Group, header, group, settings);
            }
        }

        return hashes;
    }

    private void Add(Dictionary<string, string> hashes, string header, string? group, TisiliaOptions settings)
    {
        var apiId = group is null ? settings.ApiId : settings.ContractGroups.GetValueOrDefault(group, group);
        ExportResult export;
        try
        {
            export = exporter.ExportForHash(group);
        }
        catch (Exception e)
        {
            if (!Stopping)
            {
                logger.LogError(e, "tisilia: the responses of '{ApiId}' do not carry '{Header}', because the export of its contract failed", apiId, header);
            }

            return;
        }

        if (export is { Index: { } index, Root: { } root } && root["semanticHash"]?.GetValue<string>() is { } hash)
        {
            foreach (var operationId in index.Operations.Keys)
            {
                hashes[operationId] = hash;
            }
        }
        else if (!Stopping)
        {
            var errors = export.Diagnostics.Items.Where(d => d.Severity == Generator.Diagnostics.DiagnosticSeverity.Error).ToList();
            logger.LogWarning("tisilia: the responses of '{ApiId}' do not carry '{Header}', because its contract cannot be exported ({Errors} errors, `tisilia doctor` lists them all): {Diagnostics}",
                apiId, header, errors.Count, string.Join(" | ", errors.Take(ReportedDiagnostics)));
        }
    }

    /// <summary>An application that stops takes its services with it: an export that fails then says nothing about the contract.</summary>
    private bool Stopping => lifetime.ApplicationStopping.IsCancellationRequested;
}
