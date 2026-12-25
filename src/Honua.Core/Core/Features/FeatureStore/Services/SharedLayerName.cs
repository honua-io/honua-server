// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.FeatureStore.Services;

// Which layer is meant by a number or name that several layers of one dataset share. It means the primary layer when those
// layers show different rows. Only the published catalog decides, never the caller or the protocol, so that one address
// leads to the same rows for everybody and a response kept for one caller is never the answer to another question.
public sealed class SharedLayerName
{
    private readonly HashSet<string> _meantLayerIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _undecidedDatasetIds = new(StringComparer.Ordinal);

    private SharedLayerName()
    {
    }

    public static SharedLayerName ForStorageNumber(MetadataV2GraphSnapshot snapshot, int storageLayerId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var routable = snapshot.PublicationsForStorageLayer(storageLayerId).ToArray();
        var withdrawnPrimaries = routable.Select(static layer => layer.ResourceId).Distinct(StringComparer.Ordinal)
            .SelectMany(resourceId => snapshot.Index.PublicationsByResource[resourceId])
            .Where(layer => layer.IsPrimary && !snapshot.IsRoutable(layer) && snapshot.ResolveStorageLayerId(layer) == storageLayerId);
        return SharedBy(snapshot, routable.Concat(withdrawnPrimaries));
    }

    // The number that a response states for a layer: the storage number while it leads back to this layer, and otherwise
    // the number that led here.
    public static int PublicNumber(MetadataV2GraphSnapshot? snapshot, MetadataV2Layer layer, int addressedNumber)
    {
        ArgumentNullException.ThrowIfNull(layer);
        if (snapshot?.ResolveStorageLayerId(layer) is not { } storageLayerId)
        {
            return layer.LayerIndex ?? addressedNumber;
        }

        return ForStorageNumber(snapshot, storageLayerId).Means(layer) ? storageLayerId : addressedNumber;
    }

    public static SharedLayerName ForDataset(MetadataV2GraphSnapshot snapshot, string resourceId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return SharedBy(snapshot, snapshot.Index.PublicationsByResource[resourceId]);
    }

    // Pass withdrawn layers too: a number does not move to another layer because the primary one is withdrawn.
    public static SharedLayerName SharedBy(MetadataV2GraphSnapshot snapshot, IEnumerable<MetadataV2Layer> layers)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(layers);
        var name = new SharedLayerName();
        foreach (var layersOfDataset in layers.GroupBy(static layer => layer.ResourceId, StringComparer.Ordinal))
        {
            name.Decide(snapshot, [.. layersOfDataset]);
        }

        return name;
    }

    public bool Means(MetadataV2Layer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        return _meantLayerIds.Contains(layer.Metadata.Id);
    }

    // The layers of an undecided dataset stay in the answer: they are the ones the caller has to choose from.
    public List<MetadataV2Layer> MeantAmong(IEnumerable<MetadataV2Layer> layers)
        => [.. layers.Where(layer => Means(layer) || _undecidedDatasetIds.Contains(layer.ResourceId))];

    public bool IsUndecidedFor(IEnumerable<MetadataV2Layer> layers)
        => layers.Any(layer => _undecidedDatasetIds.Contains(layer.ResourceId));

    // Called with the layers that the caller may read, so that a caller who may read none is told only that.
    public void EnsureDecidedFor(IEnumerable<MetadataV2Layer> readableLayers)
    {
        ArgumentNullException.ThrowIfNull(readableLayers);
        if (readableLayers.FirstOrDefault(layer => _undecidedDatasetIds.Contains(layer.ResourceId)) is { } undecided)
        {
            throw new PublishedLayerNotNamedException(undecided.ResourceId);
        }
    }

    private void Decide(MetadataV2GraphSnapshot snapshot, MetadataV2Layer[] sameName)
    {
        var layers = Array.FindAll(sameName, snapshot.IsRoutable);
        if (!Array.Exists(layers, static layer => layer.IsPrimary))
        {
            layers = Array.FindAll(sameName, layer => layer.IsPrimary || snapshot.IsRoutable(layer));
        }

        if (layers.Length < 2)
        {
            _meantLayerIds.UnionWith(layers.Select(static layer => layer.Metadata.Id));
            return;
        }

        if (snapshot.ResolveResource(layers[0]) is not { } resource)
        {
            return;
        }

        (string, string) RowsOf(MetadataV2Layer layer) => LayerReadSecurityTarget.ViewOf(snapshot, resource, layer);

        var differ = layers.Select(RowsOf).Distinct().Skip(1).Any();
        var primaries = differ ? PrimaryAmong(snapshot, layers) : layers;
        var rowsShown = primaries.Select(RowsOf).Distinct().ToArray();
        if (rowsShown is not [var rows])
        {
            _undecidedDatasetIds.Add(resource.Metadata.Id);
            return;
        }

        // A STAC entry of the primary layer can narrow it further and is still that layer's entry.
        _meantLayerIds.UnionWith(layers
            .Where(layer => RowsOf(layer) == rows || LayerReadSecurityTarget.IsPrimary(snapshot, layer))
            .Select(static layer => layer.Metadata.Id));
    }

    private static MetadataV2Layer[] PrimaryAmong(MetadataV2GraphSnapshot snapshot, MetadataV2Layer[] layers)
    {
        var stored = Array.FindAll(layers, static layer => layer.IsPrimary);
        return stored.Length > 0 ? stored : Array.FindAll(layers, layer => LayerReadSecurityTarget.IsPrimary(snapshot, layer));
    }
}
