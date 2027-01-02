// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal readonly record struct McpCatalogConnectionResolution
{
    public string? ConnectionId { get; init; }

    public bool Ambiguous { get; init; }

    public Exception? LookupError { get; init; }

    public bool HasLookupError => LookupError is not null;

    public static McpCatalogConnectionResolution Resolved(string connectionId)
        => new() { ConnectionId = connectionId };

    public static McpCatalogConnectionResolution AmbiguousMatch()
        => new() { Ambiguous = true };

    public static McpCatalogConnectionResolution Unresolved(Exception? lookupError = null)
        => new() { LookupError = lookupError };
}

internal static class McpCatalogConnectionResolver
{
    public static async Task<McpCatalogConnectionResolution> ResolveAsync(
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var (builtIn, ensureError) = await TryEnsureImportedDataConnectionAsync(services, cancellationToken)
            .ConfigureAwait(false);
        if (builtIn is { } id)
        {
            return McpCatalogConnectionResolution.Resolved(id.ToString("D"));
        }

        var configuration = services.GetService<IConfiguration>();
        var match = await CatalogConnectionDiscovery.FindUniqueAsync(
            services, configuration?["ConnectionStrings:DefaultConnection"], cancellationToken).ConfigureAwait(false);
        if (match.Connection is not null)
        {
            return McpCatalogConnectionResolution.Resolved(match.Connection.ConnectionId.ToString("D"));
        }

        return match.Ambiguous
            ? McpCatalogConnectionResolution.AmbiguousMatch()
            : McpCatalogConnectionResolution.Unresolved(match.LookupError ?? ensureError);
    }

    private static async Task<(Guid? ConnectionId, Exception? Error)> TryEnsureImportedDataConnectionAsync(
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        try
        {
            var id = services.GetService<IImportedDataConnection>() is { } importedData
                ? await importedData.EnsureConnectionIdAsync(cancellationToken).ConfigureAwait(false)
                : null;
            return (id, null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            return (null, exception);
        }
    }
}
