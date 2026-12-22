// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.Admin.Exports;

internal sealed record PublicExportCatalogRewriteRequest
{
    public required IPublicExportStateStore StateStore { get; init; }

    public required IPublicPublicationDestination Destination { get; init; }

    public string? ExcludePublicationId { get; init; }
}

// Serializes and conditionally writes the public root catalog.json so concurrent
// promotions and revocations never overwrite each other's catalog snapshot.
internal static class PublicExportCatalogWriter
{
    private const int MaxAttempts = 5;

    public static async Task RewriteAsync(
        PublicExportCatalogRewriteRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.StateStore);
        ArgumentNullException.ThrowIfNull(request.Destination);

        using var catalogTurn = await PublicExportPublicationTurn.EnterCatalogAsync(cancellationToken).ConfigureAwait(false);
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var expectedETag = await request.Destination.ReadRootCatalogETagAsync(cancellationToken).ConfigureAwait(false);
            var promoted = await request.StateStore.ListPromotedAsync(cancellationToken).ConfigureAwait(false);
            var entries = string.IsNullOrEmpty(request.ExcludePublicationId)
                ? promoted
                : promoted.Where(item => !string.Equals(item.PublicationId, request.ExcludePublicationId, StringComparison.Ordinal)).ToArray();

            var bytes = PublicExportCatalogDocument.Serialize(entries);
            using var stream = new MemoryStream(bytes, writable: false);
            if (await request.Destination.PutRootCatalogIfMatchAsync(stream, expectedETag, cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }

        throw new InvalidOperationException("Writing the public export root catalog failed after concurrent updates.");
    }
}
