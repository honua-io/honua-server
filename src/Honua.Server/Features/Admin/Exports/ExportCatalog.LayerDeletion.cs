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

            var probe = new DeletedExportProbe
            {
                Store = store,
                ExportId = exportId,
                DeletedSources = deletedSources
            };
            if (await MatchesDeletedSourceAsync(probe, cancellationToken)
                    .ConfigureAwait(false)
                && await UnpublishAsync(exportId, cancellationToken).ConfigureAwait(false))
            {
                unpublished.Add(exportId);
            }
        }

        return unpublished;
    }

    private async Task<bool> MatchesDeletedSourceAsync(
        DeletedExportProbe probe,
        CancellationToken cancellationToken)
    {
        var version = await FindReadableVersionAsync(probe.Store, probe.ExportId, cancellationToken).ConfigureAwait(false);
        if (version is not null)
        {
            var publicationId = await probe.Store.ReadPublicationIdAsync(version, cancellationToken).ConfigureAwait(false);
            return MatchesSource(probe.DeletedSources, new ExportSourceCandidate
            {
                ServiceId = version.SourceLayer.Service,
                ResourceId = version.SourceLayer.Layer,
                PublicationId = publicationId
            });
        }

        var (serviceId, resourceId) = await ReadUnpublishedSourceAsync(probe.Store, probe.ExportId, cancellationToken)
            .ConfigureAwait(false);
        return MatchesSource(probe.DeletedSources, new ExportSourceCandidate
        {
            ServiceId = serviceId,
            ResourceId = resourceId
        });
    }

    private static bool MatchesSource(
        IReadOnlyCollection<ExportSourceLayer> deletedSources,
        ExportSourceCandidate candidate)
        => deletedSources.Any(source =>
            string.Equals(source.Service, candidate.ServiceId, StringComparison.Ordinal)
            && string.Equals(source.Layer, candidate.ResourceId, StringComparison.Ordinal)
            && (candidate.PublicationId is null
                || source.PublicationId is null
                || string.Equals(source.PublicationId, candidate.PublicationId, StringComparison.Ordinal)));

    private sealed class DeletedExportProbe
    {
        public required ExportStore Store { get; init; }
        public required string ExportId { get; init; }
        public required IReadOnlyCollection<ExportSourceLayer> DeletedSources { get; init; }
    }

    private sealed class ExportSourceCandidate
    {
        public required string ServiceId { get; init; }
        public required string ResourceId { get; init; }
        public string? PublicationId { get; init; }
    }
}
