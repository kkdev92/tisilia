using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tisilia.AspNetCore.Export;

namespace Tisilia.AspNetCore;

/// <summary>
/// Every response of a Tisilia operation names the semantic
/// hash of the contract it was produced under, so a client generated from another contract reports contract-mismatch instead of decoding
/// a changed wire. The hash comes from the cached export; an export with errors emits no header.
/// </summary>
internal sealed class SemanticHashHeaderStartupFilter(IOptions<TisiliaOptions> options) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        var settings = options.Value;
        if (settings.EmitSemanticHashHeader || settings.GroupSemanticHashHeader is not null)
        {
            app.Use(async (context, nextMiddleware) =>
            {
                context.Response.OnStarting(() =>
                {
                    // Exception handling can clear or replace the endpoint before the response starts.
                    var endpoint = context.Features.Get<IExceptionHandlerFeature>()?.Endpoint ?? context.GetEndpoint();
                    if (endpoint?.Metadata.GetMetadata<TisiliaOperationAttribute>() is not { } operation)
                    {
                        return Task.CompletedTask;
                    }
                    var exporter = context.RequestServices.GetRequiredService<TisiliaContractExporter>();
                    if (settings.EmitSemanticHashHeader && exporter.Export() is { Index: { } index, Root: { } root }
                        && index.Operations.ContainsKey(operation.OperationId) && root["semanticHash"]?.GetValue<string>() is { } hash)
                    {
                        context.Response.Headers[settings.SemanticHashHeader] = hash;
                    }
                    if (settings.GroupSemanticHashHeader is { } header && exporter.GroupHash(operation.OperationId) is { } groupHash)
                    {
                        context.Response.Headers[header] = groupHash;
                    }

                    return Task.CompletedTask;
                });
                await nextMiddleware(context);
            });
        }

        next(app);
    };
}
