// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Exports;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Protocols.Tiles.PMTilesProxy;

namespace Honua.Server.Features.Admin.Exports;

// An Export id belongs to the Layer its Versions were made from. A Version records only the Service and the Dataset,
// which several Layers can share, so the stamp on its archive tells those Layers apart.
internal sealed record ExportLayerOwnership(PMTilesPublishedSource Source, MetadataV2GraphSnapshot Snapshot)
{
    public bool IsFromAnotherDataset(string serviceId, string datasetId)
        => serviceId != Source.Service.Metadata.Id || datasetId != Source.Resource.Metadata.Id;

    // A deleted Layer cannot keep the id from the Layer that replaced it.
    public async Task<bool> IsFromAnotherLayerAsync(ExportStore store, ExportVersion version, CancellationToken cancellationToken)
    {
        if (IsFromAnotherDataset(version.SourceLayer.Service, version.SourceLayer.Layer))
        {
            return true;
        }

        var publicationId = await store.ReadPublicationIdAsync(version, cancellationToken).ConfigureAwait(false);
        return publicationId is not null
            && publicationId != Source.Publication.Metadata.Id
            && Snapshot.Graph.Publications.Any(publication => publication.Metadata.Id == publicationId);
    }
}
