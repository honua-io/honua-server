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

        var sources = deletedSources.ToHashSet();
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

            var (serviceId, resourceId) = await ResolveSourceIdentityAsync(store, exportId, cancellationToken)
                .ConfigureAwait(false);
            if (sources.Contains(new ExportSourceLayer(serviceId, resourceId))
                && await UnpublishAsync(exportId, cancellationToken).ConfigureAwait(false))
            {
                unpublished.Add(exportId);
            }
        }

        return unpublished;
    }
}
