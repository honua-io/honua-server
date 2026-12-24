// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.Core.Features.Metadata.Domain.V2;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Infrastructure.Validation;

// A raster and a feature dataset can have the same number. What the request reads decides which one the number means, so the
// dataset that is authorized is the one that is read. A number that only datasets of the other kind have is a missing layer.
internal static partial class LayerValidationHelpers
{
    private static readonly FrozenSet<string> FeatureProtocols = new[]
    {
        MetadataV2ServiceProtocols.FeatureServer,
        MetadataV2ServiceProtocols.OData,
        MetadataV2ServiceProtocols.OgcFeatures,
        MetadataV2ServiceProtocols.Wfs20,
        MetadataV2ServiceProtocols.Grpc,
        MetadataV2ServiceProtocols.SensorThings,
        MetadataV2ServiceProtocols.VectorTileServer,
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> RasterProtocols = new[]
    {
        MetadataV2ServiceProtocols.Elevation,
        MetadataV2ServiceProtocols.Terrain,
        MetadataV2ServiceProtocols.ImageServer,
        MetadataV2ServiceProtocols.OgcApiCoverages,
        MetadataV2ServiceProtocols.Wcs,
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // A request that names no protocol reads features. A raster can be registered on a dataset of another type, so a raster
    // protocol accepts such a dataset while no raster dataset has its number.
    private static bool IsReadBy(MetadataV2GraphSnapshot snapshot, MetadataV2Layer layer, string? protocol)
    {
        var dataset = snapshot.ResolveResource(layer);
        if (string.IsNullOrWhiteSpace(protocol) || FeatureProtocols.Contains(protocol))
        {
            return !IsRaster(dataset);
        }

        return !RasterProtocols.Contains(protocol)
            || IsRaster(dataset)
            || snapshot.ResolveStorageLayerId(layer, dataset) is not { } storageLayerId
            || !snapshot.Index.RastersByStorageLayerId.ContainsKey(storageLayerId);
    }

    // For the protocols that show both kinds (maps, tiles, catalogs) the number means the features. Of several datasets of one
    // kind it means the one that a read by the number leads to. OData reads through the storage binding of the layer it was given,
    // so there the number can also mean another dataset, when no layer of the first one is served.
    private static List<MetadataV2Layer> OfTheNumberedDataset(StorageCandidateLookup lookup, List<MetadataV2Layer> layers)
    {
        var (snapshot, storageLayerId) = (lookup.Snapshot, lookup.LayerId);
        var featureLayers = layers.FindAll(layer => !IsRaster(snapshot.ResolveResource(layer)));
        var ofOneKind = featureLayers.Count > 0 ? featureLayers : layers;
        var numbered = (featureLayers.Count > 0 ? snapshot.Index.ResourcesByStorageLayerId : snapshot.Index.RastersByStorageLayerId)
            .GetValueOrDefault(storageLayerId);
        var ofTheNumbered = ofOneKind.FindAll(layer => layer.ResourceId == numbered?.Metadata.Id);
        return ofTheNumbered.Count > 0 || !string.Equals(lookup.RequiredProtocol, MetadataV2ServiceProtocols.OData, StringComparison.OrdinalIgnoreCase)
            ? ofTheNumbered
            : ofOneKind.FindAll(layer => layer.ResourceId == ofOneKind[0].ResourceId);
    }

    private static string? NumberedDatasetId(MetadataV2GraphSnapshot snapshot, int storageLayerId, string? protocol)
        => (protocol is not null && RasterProtocols.Contains(protocol)
            ? snapshot.ResolveRasterDataset(storageLayerId)
            : snapshot.Index.ResourcesByStorageLayerId.GetValueOrDefault(storageLayerId))?.Metadata.Id;

    private static bool IsRaster(MetadataV2Object? dataset) => dataset?.Type == MetadataV2ObjectType.RasterDataset;
}
