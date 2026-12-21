// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Ai.Discovery;

namespace Honua.Ai.Grounding;

internal static class MetadataV2GroundingCatalog
{
    public static IReadOnlyList<GroundingCatalogLayer> BuildLayers(
        MetadataV2GraphSnapshot snapshot,
        IReadOnlyList<ReadableMetadataPublication> publications)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var layers = new List<GroundingCatalogLayer>();
        foreach (var entry in publications.DistinctBy(entry => entry.Resource.Metadata.Id))
        {
            var resource = entry.Resource;
            if (!IsDatasetResource(resource.Type))
            {
                continue;
            }

            var layerId = snapshot.ResolveStorageLayerId(entry.Publication) ?? snapshot.ResolveStorageLayerId(resource);
            if (layerId is null)
            {
                continue;
            }

            var name = string.IsNullOrWhiteSpace(resource.Metadata.Name)
                ? resource.Metadata.Id
                : resource.Metadata.Name;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            layers.Add(new GroundingCatalogLayer(layerId.Value, name, resource.Metadata.Description));
        }

        return layers
            .OrderBy(layer => layer.LayerId)
            .ThenBy(layer => layer.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool IsDatasetResource(MetadataV2ObjectType type)
        => type is MetadataV2ObjectType.FeatureDataset
            or MetadataV2ObjectType.Table
            or MetadataV2ObjectType.RasterDataset
            or MetadataV2ObjectType.TileDataset;
}

internal sealed record GroundingCatalogLayer(
    int LayerId,
    string Name,
    string? Description);
