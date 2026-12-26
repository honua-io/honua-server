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
        foreach (var entry in publications
            .OrderByDescending(static entry => entry.Publication.LayerIndex.HasValue)
            .DistinctBy(static entry => entry.Resource.Metadata.Id))
        {
            if (TryBuildLayer(snapshot, entry) is { } layer)
            {
                layers.Add(layer);
            }
        }

        return layers
            .OrderBy(layer => layer.LayerId)
            .ThenBy(layer => layer.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static GroundingCatalogLayer? TryBuildLayer(
        MetadataV2GraphSnapshot snapshot,
        ReadableMetadataPublication entry)
    {
        var resource = entry.Resource;
        if (!IsDatasetResource(resource.Type))
        {
            return null;
        }

        var layerId = snapshot.ResolveStorageLayerId(entry.Publication) ?? snapshot.ResolveStorageLayerId(resource);
        if (layerId is null)
        {
            return null;
        }

        var name = string.IsNullOrWhiteSpace(resource.Metadata.Name)
            ? resource.Metadata.Id
            : resource.Metadata.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return new GroundingCatalogLayer(layerId.Value, name, resource.Metadata.Description)
        {
            Title = ResolveLayerTitle(entry, name),
            ServiceId = entry.Service.Metadata.Id,
            ServiceLayerIndex = entry.Publication.LayerIndex
        };
    }

    private static string ResolveLayerTitle(ReadableMetadataPublication entry, string fallbackName)
        => !string.IsNullOrWhiteSpace(entry.Publication.TitleOverride)
            ? entry.Publication.TitleOverride!
            : !string.IsNullOrWhiteSpace(entry.Resource.Metadata.Title)
                ? entry.Resource.Metadata.Title!
                : fallbackName;

    private static bool IsDatasetResource(MetadataV2ObjectType type)
        => type is MetadataV2ObjectType.FeatureDataset
            or MetadataV2ObjectType.Table
            or MetadataV2ObjectType.RasterDataset
            or MetadataV2ObjectType.TileDataset;
}

internal sealed record GroundingCatalogLayer(
    int LayerId,
    string Name,
    string? Description)
{
    public string? Title { get; init; }

    public string? ServiceId { get; init; }

    public int? ServiceLayerIndex { get; init; }
}
