// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Raster.CogParser;

public static class CogPublicationBinding
{
    // Resolve by storage layer id first; fall back to layer index only when no storage binding matches.
    // Within each pass prefer the single image publication, else the single publication of any type, failing closed on ambiguity.
    public static MetadataV2Layer? Resolve(MetadataV2GraphSnapshot snapshot, int layerId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Index.RoutablePublicationsByStorageLayerId.TryGetValue(layerId, out var byStorage)
            && !byStorage.IsEmpty)
        {
            return SelectPublication(byStorage);
        }

        return snapshot.Index.RoutablePublicationsByLayerIndex.TryGetValue(layerId, out var byIndex)
            ? SelectPublication(byIndex)
            : null;
    }

    public static MetadataV2Layer? Resolve(MetadataV2GraphSnapshot snapshot, int layerId, string? tenantId)
    {
        var match = Resolve(snapshot, layerId);
        if (match is null)
        {
            return null;
        }

        return IsVisibleToTenant(snapshot, match, tenantId) ? match : null;
    }

    private static MetadataV2Layer? SelectPublication(ImmutableArray<MetadataV2Layer> publications)
    {
        MetadataV2Layer? imageMatch = null;
        MetadataV2Layer? anyMatch = null;
        var imageCount = 0;
        var anyCount = 0;
        for (var i = 0; i < publications.Length; i++)
        {
            var publication = publications[i];
            anyCount++;
            anyMatch = publication;
            if (publication.PublicationType == MetadataV2LayerType.EsriImageLayer)
            {
                imageCount++;
                imageMatch = publication;
            }
        }

        return imageCount > 0
            ? (imageCount == 1 ? imageMatch : null)
            : (anyCount == 1 ? anyMatch : null);
    }

    private static bool IsVisibleToTenant(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        string? tenantId)
    {
        var service = snapshot.Index.ServicesById.GetValueOrDefault(publication.ServiceId);
        var resource = snapshot.ResolveResource(publication);
        return MetadataV2TenantVisibility.IsVisibleToTenant(publication, resource, service, tenantId);
    }
}
