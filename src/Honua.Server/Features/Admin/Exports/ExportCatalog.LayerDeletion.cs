// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Exports;

namespace Honua.Server.Features.Admin.Exports;

internal sealed partial class ExportCatalog
{
    // Unpublishes every served Export whose source is one of the deleted publications.
    public async Task<IReadOnlyList<string>> UnpublishDeletedSourcesAsync(
        IReadOnlyCollection<ExportSourceLayer> deletedSources,
        CancellationToken cancellationToken)
    {
        if (deletedSources.Count == 0)
        {
            return [];
        }

        var snapshot = await CaptureSnapshotAsync(subFolder: null, cancellationToken).ConfigureAwait(false);
        var (exportIds, _) = IndexExports(snapshot);
        var unpublished = new List<string>();
        foreach (var exportId in exportIds)
        {
            var store = ExportStore.Create(storage, options.Value, exportId);
            if (await store.ReadPointerAsync(cancellationToken).ConfigureAwait(false) is null)
            {
                continue;
            }

            if (await MatchesDeletedSourceAsync(store, exportId, deletedSources, cancellationToken)
                    .ConfigureAwait(false)
                && await UnpublishAsync(exportId, cancellationToken).ConfigureAwait(false))
            {
                unpublished.Add(exportId);
            }
        }

        return unpublished;
    }

    private async Task<bool> MatchesDeletedSourceAsync(
        ExportStore store,
        string exportId,
        IReadOnlyCollection<ExportSourceLayer> deletedSources,
        CancellationToken cancellationToken)
    {
        var version = await FindReadableVersionAsync(store, exportId, cancellationToken).ConfigureAwait(false);
        if (version is not null)
        {
            var publicationId = await store.ReadPublicationIdAsync(version, cancellationToken).ConfigureAwait(false);
            return MatchesSource(deletedSources, version.SourceLayer.Service, version.SourceLayer.Layer, publicationId);
        }

        var (serviceId, resourceId) = await ReadUnpublishedSourceAsync(store, exportId, cancellationToken)
            .ConfigureAwait(false);
        return MatchesSource(deletedSources, serviceId, resourceId, publicationId: null);
    }

    private static bool MatchesSource(
        IReadOnlyCollection<ExportSourceLayer> deletedSources,
        string serviceId,
        string resourceId,
        string? publicationId)
        => deletedSources.Any(source =>
            string.Equals(source.Service, serviceId, StringComparison.Ordinal)
            && string.Equals(source.Layer, resourceId, StringComparison.Ordinal)
            && (publicationId is null
                || source.PublicationId is null
                || string.Equals(source.PublicationId, publicationId, StringComparison.Ordinal)));
}
