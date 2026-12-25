using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tisilia.AspNetCore.Conformance;
using Tisilia.AspNetCore.Export;

namespace Tisilia.AspNetCore;

/// <summary>
/// Every response of a Tisilia operation names the semantic hash of the contract it was produced under, so a client generated from
/// another contract reports contract-mismatch instead of decoding a changed wire. The hashes are read from the contracts the application
/// names (<see cref="TisiliaOptions.ExportedContracts"/>) or computed, once, in the background as soon as the application has started; a
/// response that is ready sooner waits for them. A contract that cannot be exported has no hash to send: its operations answer without the
/// header, and the log says why, once.
/// </summary>
internal sealed class SemanticHashHeaderStartupFilter(IOptions<TisiliaOptions> options, TisiliaContractExporter exporter, IHostEnvironment environment, IHostApplicationLifetime lifetime, ILogger<SemanticHashHeaderStartupFilter> logger) : IStartupFilter
{
    private const int Reported = 3;

    // what the operations answer once Development has compared the exported contracts with the application
    private volatile ILookup<string, (string Header, string Hash)>? _compared;

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        var settings = options.Value;
        if (settings.EmitSemanticHashHeader || settings.GroupSemanticHashHeader is not null)
        {
            var hashes = new Lazy<Task<ILookup<string, (string Header, string Hash)>>>(() =>
            {
                // the computation belongs to no request, also when one is the first to need it
                using (ExecutionContext.SuppressFlow())
                {
                    return Task.Run(() => Find(settings, app.ApplicationServices));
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

                    foreach (var (header, hash) in (_compared ?? await hashes.Value)[operation.OperationId])
                    {
                        context.Response.Headers[header] = hash;
                    }
                });
                return nextMiddleware(context);
            });
        }

        next(app);
    };

    /// <summary>A contract whose hash a header carries: the default export, or the one of a group.</summary>
    private sealed record HeaderContract(string ApiId, string? Group, string Header);

    /// <summary>The hash of a contract and the operations that answer with it, from the file of an exported contract or (null) from the application itself.</summary>
    private sealed record Answer(HeaderContract Contract, string Hash, IEnumerable<string> Operations, ExportedContract? File);

    private static IEnumerable<HeaderContract> Contracts(TisiliaOptions settings)
    {
        if (settings.EmitSemanticHashHeader)
        {
            yield return new HeaderContract(settings.ContractGroup is { } only ? settings.ContractGroups.GetValueOrDefault(only, only) : settings.ApiId, settings.ContractGroup, settings.SemanticHashHeader);
        }

        if (settings.GroupSemanticHashHeader is { } header)
        {
            foreach (var (group, apiId) in settings.ContractGroups)
            {
                yield return new HeaderContract(apiId, group, header);
            }
        }
    }

    /// <summary>What each operation answers with: all that is kept of the contracts.</summary>
    private static ILookup<string, (string Header, string Hash)> ByOperation(IEnumerable<Answer> answers)
        => answers.SelectMany(answer => answer.Operations.Select(id => (Id: id, answer.Contract.Header, answer.Hash))).ToLookup(o => o.Id, o => (o.Header, o.Hash), StringComparer.Ordinal);

    private ILookup<string, (string Header, string Hash)> Find(TisiliaOptions settings, IServiceProvider services)
    {
        var files = settings.ExportedContracts.Select(file => ExportedContract.Read(file, environment.ContentRootPath)).ToList();
        var contracts = Contracts(settings).ToList();
        List<Answer> answers = [.. contracts.Select(contract => Read(contract, files) ?? Compute(contract, null)).OfType<Answer>()];
        if (answers.Any(answer => answer.File is not null))
        {
            if (environment.IsDevelopment())
            {
                _ = Task.Run(() => Compare(answers));
            }
            else
            {
                // a header of one group alone says nothing about the operations of the others
                CompareOperations(answers, answers.Count == contracts.Count && contracts.Any(contract => contract.Group is null || contract.Header == settings.GroupSemanticHashHeader), services);
            }
        }

        return ByOperation(answers);
    }

    private Answer? Read(HeaderContract contract, List<ExportedContract> files)
    {
        if (files.Where(file => file.ApiId == contract.ApiId).ToList() is [var file])
        {
            return new Answer(contract, file.SemanticHash, file.Operations, file);
        }

        if (files.Count > 0)
        {
            logger.LogWarning("tisilia: the application exports the contract of '{ApiId}' itself for its hash, because there is not one exported contract of it: {Files}",
                contract.ApiId, string.Join("; ", files.Select(file => $"'{file.File}': " + (file.Problem ?? $"the contract of '{file.ApiId}'"))));
        }

        return null;
    }

    /// <summary>
    /// An application changes while it is worked on, and an exported contract is as old as its export. In Development the hashes are computed as well, while the
    /// responses carry those of the files, and the ones that differ take their place.
    /// </summary>
    private void Compare(List<Answer> answers)
    {
        List<Answer> own = [.. answers.Select(answer => answer.File is null ? answer : Compute(answer.Contract, answer.File) ?? answer)];
        _compared = ByOperation(own);
        foreach (var (given, computed) in answers.Zip(own).Where(pair => pair.First.Hash != pair.Second.Hash))
        {
            logger.LogWarning("tisilia: '{File}' is not the contract of this application: its hash is {Exported}, and '{Header}' carries that of the application from now on, {Computed}. Export the contract again",
                given.File!.File, given.Hash, given.Contract.Header, computed.Hash);
        }
    }

    /// <summary>Elsewhere an exported contract is taken at its word. That the application has other operations costs nothing to see.</summary>
    private void CompareOperations(List<Answer> answers, bool whole, IServiceProvider services)
    {
        var served = services.GetRequiredService<EndpointDataSource>().Endpoints.Select(endpoint => endpoint.Metadata.GetMetadata<TisiliaOperationAttribute>()?.OperationId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var exported = answers.SelectMany(answer => answer.Operations).ToHashSet(StringComparer.Ordinal);
        List<string> differences = [.. Difference("the application does not have", exported.Except(served)), .. Difference("the responses carry no hash for", whole ? served.Except(exported) : [])];
        if (differences.Count > 0)
        {
            logger.LogWarning("tisilia: {Files} is not the contract of this application: {Differences}. Export the contract again",
                string.Join(", ", answers.Where(answer => answer.File is not null).Select(answer => $"'{answer.File!.File}'").Distinct()), string.Join("; ", differences));
        }

        static IEnumerable<string> Difference(string what, IEnumerable<string> operations)
        {
            var ids = operations.Order(StringComparer.Ordinal).ToList();
            return ids.Count == 0 ? [] : [$"{what} {string.Join(", ", ids.Take(Reported).Select(id => $"'{id}'"))}" + (ids.Count > Reported ? $" and {ids.Count - Reported} more" : "")];
        }
    }

    /// <summary>Exports a contract for its hash. When that fails, the log says why and what comes of it: no header, or the hash of a file that nothing was compared with.</summary>
    private Answer? Compute(HeaderContract contract, ExportedContract? file)
    {
        string Outcome() => file is null ? $"the responses of '{contract.ApiId}' do not carry '{contract.Header}'" : $"'{file.File}' is not compared with the application";
        ExportResult export;
        try
        {
            export = exporter.ExportForHash(contract.Group);
        }
        catch (Exception e)
        {
            if (!Stopping)
            {
                logger.LogError(e, "tisilia: {Outcome}, because the export of its contract failed", Outcome());
            }

            return null;
        }

        if (export is { Index: { } index, Root: { } root } && root["semanticHash"]?.GetValue<string>() is { } hash)
        {
            return new Answer(contract, hash, [.. index.Operations.Keys], null);
        }

        if (!Stopping)
        {
            var errors = export.Diagnostics.Items.Where(d => d.Severity == Generator.Diagnostics.DiagnosticSeverity.Error).ToList();
            logger.LogWarning("tisilia: {Outcome}, because its contract cannot be exported ({Errors} errors, `tisilia doctor` lists them all): {Diagnostics}",
                Outcome(), errors.Count, string.Join(" | ", errors.Take(Reported)));
        }

        return null;
    }

    /// <summary>An application that stops takes its services with it: an export that fails then says nothing about the contract.</summary>
    private bool Stopping => lifetime.ApplicationStopping.IsCancellationRequested;
}
