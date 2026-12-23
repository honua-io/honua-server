// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;

namespace Honua.Protocols.GeoServices.MapServer;

internal static class MapServerPublicationResolver
{
    internal static MetadataV2Layer[] ResolveLayerPublications(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        string? tenantId = null)
    {
        var publications = new List<MetadataV2Layer>();
        var seenPublicLayerIds = new HashSet<int>();

        // Rank every candidate publication for the service so that a resource exposed
        // through several protocol adapters under the same service-local numeric ID
        // (automatic publishing emits, for example, a GSR feature layer plus a STAC
        // collection) resolves to a single deterministic winner: an explicit GSR map
        // publication first, then a valid GSR feature publication, then any remaining
        // adapter. We deliberately do NOT drop a layer whose only publication is
        // non-GSR: the MapServer render/tile path (ResolveTileLayerDescriptors)
        // enumerates this same publication set unfiltered, so the legend, metadata,
        // find, identify and KML surfaces must describe every layer the service
        // actually renders — otherwise a service whose tiles draw returns an empty
        // legend. Dedupe by numeric ID keeps the handler/worker dictionary lookups
        // collision-free.
        var candidatePublications = TenantScopeHelpers.FilterVisiblePublications(
                snapshot, snapshot.Index.PublicationsByService[service.Metadata.Id], tenantId)
            .Where(publication => snapshot.IsRoutable(publication, ServiceProtocols.MapServer))
            .OrderBy(static publication => publication.PublicationType switch
            {
                MetadataV2LayerType.EsriMapLayer => 0,
                MetadataV2LayerType.EsriFeatureLayer => 1,
                _ => 2,
            })
            .ThenBy(static publication => publication.Metadata.Id, StringComparer.Ordinal);

        foreach (var publication in candidatePublications)
        {
            // Skip entries without a numeric public ID, dangling entries whose resource
            // is missing (they must never reserve an ID), and any adapter that would
            // duplicate an ID already claimed by a higher-ranked publication.
            if (publication.LayerIndex is not int publicLayerId ||
                snapshot.ResolveResource(publication) is null ||
                !seenPublicLayerIds.Add(publicLayerId))
            {
                continue;
            }

            publications.Add(publication);
        }

        return [.. publications];
    }
}
