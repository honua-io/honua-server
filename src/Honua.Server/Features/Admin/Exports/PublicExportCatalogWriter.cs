// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.Admin.Exports;

// Serializes and conditionally writes the public root catalog.json so concurrent
// promotions and revocations never overwrite each other's catalog snapshot.
internal static class PublicExportCatalogWriter
{
    private const int MaxAttempts = 5;

    public static async Task RewriteAsync(
        IPublicExportStateStore stateStore,
        IPublicPublicationDestination destination,
        string? excludePublicationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stateStore);
        ArgumentNullException.ThrowIfNull(destination);

        using var catalogTurn = await PublicExportPublicationTurn.EnterCatalogAsync(cancellationToken).ConfigureAwait(false);
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var expectedETag = await destination.ReadRootCatalogETagAsync(cancellationToken).ConfigureAwait(false);
            var promoted = await stateStore.ListPromotedAsync(cancellationToken).ConfigureAwait(false);
            var entries = string.IsNullOrEmpty(excludePublicationId)
                ? promoted
                : promoted.Where(item => !string.Equals(item.PublicationId, excludePublicationId, StringComparison.Ordinal)).ToArray();

            var bytes = PublicExportCatalogDocument.Serialize(entries);
            using var stream = new MemoryStream(bytes, writable: false);
            if (await destination.PutRootCatalogIfMatchAsync(stream, expectedETag, cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }

        throw new InvalidOperationException("Writing the public export root catalog failed after concurrent updates.");
    }
}
