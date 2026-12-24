// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.FeatureStore.Services;

public readonly record struct LayerReadSecurityTarget(
    MetadataV2Object Resource,
    MetadataV2Layer? Layer = null)
{
    private ImmutableArray<MetadataV2PermanentFilter> InheritedFilters { get; init; } = [];

    public static LayerReadSecurityTarget ForLayer(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Object resource,
        MetadataV2Layer layer)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(layer);
        return new LayerReadSecurityTarget(resource, layer)
        {
            InheritedFilters = layer.PublicationType == MetadataV2LayerType.StacCollection
                ? FiltersOfTheLayerShownInStac(snapshot, layer)
                : []
        };
    }

    // Publishing a spatial layer also lists it as a STAC collection under the same service and layer index. That entry
    // is the same layer in another catalog, so it is held to the filter set on the layer as well as to its own.
    private static ImmutableArray<MetadataV2PermanentFilter> FiltersOfTheLayerShownInStac(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer stacCollection)
        => [.. LayersShownInStac(snapshot, stacCollection)
            .Select(static candidate => candidate.PermanentFilter)
            .OfType<MetadataV2PermanentFilter>()];

    private static IEnumerable<MetadataV2Layer> LayersShownInStac(MetadataV2GraphSnapshot snapshot, MetadataV2Layer stacCollection)
        => stacCollection.LayerIndex is not { } layerIndex
            ? []
            : snapshot.Index.PublicationsByResource[stacCollection.ResourceId]
                .Where(candidate => candidate.LayerIndex == layerIndex
                    && candidate.PublicationType != MetadataV2LayerType.StacCollection
                    && string.Equals(candidate.ServiceId, stacCollection.ServiceId, StringComparison.Ordinal));

    // Only the layer itself is stored as the primary one, never its entry in the STAC catalog.
    public static bool IsPrimary(MetadataV2GraphSnapshot snapshot, MetadataV2Layer layer)
        => layer.IsPrimary
            || (layer.PublicationType == MetadataV2LayerType.StacCollection
                && LayersShownInStac(snapshot, layer).Any(static shown => shown.IsPrimary));

    [RequiresPublishedLayerScope]
    internal static async Task<LayerReadSecurityTarget> ResolveAsync(
        IMetadataV2GraphProvider? v2Provider,
        MetadataV2Object resource,
        CancellationToken cancellationToken)
        => LayerDefinitionFilterScope.CurrentFor(resource) is { PublicationType: not MetadataV2LayerType.StacCollection } layer
            ? new LayerReadSecurityTarget(resource, layer)
            : v2Provider is null
                ? new LayerReadSecurityTarget(resource, LayerDefinitionFilterScope.CurrentFor(resource))
                : Resolve(await v2Provider.GetCurrentAsync(cancellationToken).ConfigureAwait(false), resource);

    [RequiresPublishedLayerScope]
    public static LayerReadSecurityTarget Resolve(MetadataV2GraphSnapshot snapshot, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(resource);
        if (LayerDefinitionFilterScope.CurrentFor(resource) is { } layer)
        {
            return ForLayer(snapshot, resource, layer);
        }

        if (LayerDefinitionFilterScope.IsWholeResource || !HasFilteredLayer(snapshot, resource))
        {
            return new LayerReadSecurityTarget(resource);
        }

        return ForOnlyLayerOf(snapshot, resource);
    }

    // For work that knows its dataset only by storage layer number and must show no more than a published layer does.
    public static LayerReadSecurityTarget ForOnlyLayerOf(MetadataV2GraphSnapshot snapshot, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(resource);
        if (FindUnambiguousLayer(snapshot, resource) is { } onlyView)
        {
            return ForLayer(snapshot, resource, onlyView);
        }

        return snapshot.Index.PublicationsByResource[resource.Metadata.Id].Any(snapshot.IsRoutable)
            ? throw new PublishedLayerNotNamedException(resource.Metadata.Id)
            : new LayerReadSecurityTarget(resource);
    }

    // A saved query, a job or a rule can know its dataset only by storage layer number. While every layer of that
    // dataset has the same filter the number is enough; once they differ it names no layer, and the read is refused.
    internal static MetadataV2Layer? FindUnambiguousLayer(MetadataV2GraphSnapshot snapshot, MetadataV2Object resource)
    {
        var layers = LayersTheNumberCanMean(snapshot, resource);
        return layers.Select(layer => ViewOf(snapshot, resource, layer)).Distinct().Skip(1).Any()
            ? null
            : Array.Find(layers, snapshot.IsRoutable);
    }

    // A withdrawn primary layer still counts beside the published ones, so its number does not come to mean one of them.
    private static MetadataV2Layer[] LayersTheNumberCanMean(MetadataV2GraphSnapshot snapshot, MetadataV2Object resource)
    {
        var layers = snapshot.Index.PublicationsByResource[resource.Metadata.Id].ToArray();
        var published = Array.FindAll(layers, snapshot.IsRoutable);
        return published.Length == 0 || Array.Exists(published, static layer => layer.IsPrimary)
            ? published
            : Array.FindAll(layers, layer => layer.IsPrimary || snapshot.IsRoutable(layer));
    }

    // Two layers of a dataset are the same view of it when they have the same filters.
    public static (string DatasetId, string Filters) ViewOf(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Object resource,
        MetadataV2Layer layer)
        => (resource.Metadata.Id, string.Join(
            '\u001f',
            ForLayer(snapshot, resource, layer).PermanentFilters()
                .Select(static filter => $"{filter.Language}\u001e{filter.Expression}")
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)));

    private static bool HasFilteredLayer(MetadataV2GraphSnapshot snapshot, MetadataV2Object resource)
        => Array.Exists(
            LayersTheNumberCanMean(snapshot, resource),
            static layer => !string.IsNullOrWhiteSpace(layer.PermanentFilter?.Expression));

    // Tiles and other shared copies are kept only for a view that every caller of the dataset may see in full.
    public bool HasPermanentFilter => PermanentFilters().Any();

    internal IEnumerable<MetadataV2PermanentFilter> PermanentFilters()
    {
        MetadataV2PermanentFilter?[] named = [Resource.PermanentFilter, Layer?.PermanentFilter];
        return named.OfType<MetadataV2PermanentFilter>()
            .Concat(InheritedFilters.IsDefault ? [] : InheritedFilters)
            .Where(static filter => !string.IsNullOrWhiteSpace(filter.Expression));
    }

    public void ValidateOwnership()
    {
        if (Layer is not null
            && !string.Equals(Layer.ResourceId, Resource.Metadata.Id, StringComparison.Ordinal))
        {
            throw new ArgumentException("Layer publication does not belong to the supplied resource.");
        }
    }
}

// One dataset can be published as several layers, each with its own filter. A read or edit is restricted by the layer it
// is made through and by no other, so every caller enters this scope before it reaches a store. A read that enters none
// is refused when the layers of the dataset show different rows; analyzer HN0008 finds such callers at build time.
public static class LayerDefinitionFilterScope
{
    private static readonly AsyncLocal<ReadSubject?> Ambient = new();

    public static MetadataV2Layer? Current => Ambient.Value is { Layers: [var layer] } ? layer : null;

    internal static bool IsWholeResource => Ambient.Value is { Layers.Length: 0 };

    public static MetadataV2Layer? CurrentFor(MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return Ambient.Value?.Layers.SingleOrDefault(
            layer => string.Equals(layer.ResourceId, resource.Metadata.Id, StringComparison.Ordinal));
    }

    // A null layer names nothing: a read under it is treated as one that entered no scope.
    public static IDisposable Push(MetadataV2Layer? layer)
        => Enter(layer is null ? null : new ReadSubject([layer]));

    // For the second dataset of a request: when it was not named, what the request is for stays as it was. This enters no
    // scope of its own, so analyzer HN0008 does not count it as one.
    internal static IDisposable NameOrKeep(MetadataV2Layer? layer)
        => layer is null ? Enter(Ambient.Value) : Push(layer);

    // For one request over several datasets of a service, each read through one of its layers.
    public static IDisposable PushEach(IEnumerable<MetadataV2Layer> layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        var named = layers.ToImmutableArray();
        if (named.DistinctBy(static layer => layer.ResourceId, StringComparer.Ordinal).Count() != named.Length)
        {
            throw new ArgumentException("A dataset can be read through one layer at a time.", nameof(layers));
        }

        return Enter(named.IsEmpty ? null : new ReadSubject(named));
    }

    // For work on the dataset itself (administration, maintenance, migration), which no published layer narrows. Its
    // result must never be handed to a caller who reached the data through a layer.
    public static IDisposable PushWholeResource()
        => Enter(new ReadSubject([]));

    // For a caller that has a storage layer number and no published layer. A layer already in scope for the dataset wins.
    // Without a catalog no layer exists to restrict the rows.
    public static IDisposable PushOnlyLayerOf(MetadataV2GraphSnapshot? snapshot, int storageLayerId)
        => snapshot is null
            || !snapshot.Index.ResourcesByStorageLayerId.TryGetValue(storageLayerId, out var resource)
            || IsWholeResource
            || CurrentFor(resource) is not null
                ? Enter(Ambient.Value)
                : Push(LayerReadSecurityTarget.FindUnambiguousLayer(snapshot, resource));

    // For a reader bound to one layer: it reads as that layer unless its caller already said what the read is for.
    public static IDisposable PushUnlessNamed(MetadataV2Object resource, MetadataV2Layer? boundLayer)
        => boundLayer is null || IsWholeResource || CurrentFor(resource) is not null
            ? Enter(Ambient.Value)
            : Push(boundLayer);

    // An ambient value set inside an iterator is gone after its first yield, so a stream enters the scope for each step.
    public static IAsyncEnumerable<T> PushForStream<T>(MetadataV2Layer? layer, Func<IAsyncEnumerable<T>> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        return new ScopedStream<T>(() => layer is null ? null : new ReadSubject([layer]), open);
    }

    // A job reads its input through the layer recorded when it was submitted. With none recorded an administrator reads the
    // dataset itself, and for any other submitter the storage layer number must mean one set of rows.
    internal static IDisposable PushJobInput(MetadataV2GraphSnapshot? snapshot, int storageLayerId)
        => JobSecurityScope.Current switch
        {
            { } job when job.InputLayerFor(storageLayerId) is { } layerId => Push(FindJobInputLayer(snapshot, storageLayerId, layerId)),
            { SubmitterIsAdministrator: true } => PushWholeResource(),
            _ => PushOnlyLayerOf(snapshot, storageLayerId)
        };

    private static MetadataV2Layer FindJobInputLayer(MetadataV2GraphSnapshot? snapshot, int storageLayerId, string layerId)
        => snapshot is not null
            && snapshot.Index.PublicationsById.TryGetValue(layerId, out var layer)
            && snapshot.IsRoutable(layer)
            && snapshot.ResolveResource(layer) is { Type: not MetadataV2ObjectType.RasterDataset } dataset
            && snapshot.ResolveStorageLayerId(layer, dataset) == storageLayerId
                ? layer
                : throw new DagSourceSelectionException("The layer this job reads is no longer published.");

    // The dataset a job reads under this storage layer number: that of the layer recorded for the job, otherwise the feature
    // dataset with the number.
    public static MetadataV2Object? ResolveJobInputDataset(MetadataV2GraphSnapshot snapshot, int storageLayerId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return RecordedJobInputLayer(snapshot, storageLayerId) is { } layer
            ? snapshot.ResolveResource(layer)
            : snapshot.Index.ResourcesByStorageLayerId.GetValueOrDefault(storageLayerId);
    }

    // The storage layer number leads to one dataset only, and a recorded layer can belong to another one with the same number.
    public static int? ResolveJobInputSrid(MetadataV2GraphSnapshot snapshot, int storageLayerId)
        => ResolveJobInputDataset(snapshot, storageLayerId) is { } dataset
            && !ReferenceEquals(dataset, snapshot.Index.ResourcesByStorageLayerId.GetValueOrDefault(storageLayerId))
            && snapshot.Index.StorageBindingsByResource[dataset.Metadata.Id].FirstOrDefault(binding => binding.StorageLayerId == storageLayerId) is { } binding
                ? FeatureStorageMapping.FromMetadata(dataset, binding).StorageSrid
                : snapshot.ResolveStorageSrid(storageLayerId);

    public static MetadataV2Layer? RecordedJobInputLayer(MetadataV2GraphSnapshot snapshot, int storageLayerId)
        => JobSecurityScope.Current?.InputLayerFor(storageLayerId) is { } layerId
            ? FindJobInputLayer(snapshot, storageLayerId, layerId)
            : null;

    public static IAsyncEnumerable<T> PushJobInputForStream<T>(
        MetadataV2GraphSnapshot? snapshot,
        int storageLayerId,
        Func<IAsyncEnumerable<T>> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        return new ScopedStream<T>(
            () =>
            {
                using var scope = PushJobInput(snapshot, storageLayerId);
                return Ambient.Value;
            },
            open);
    }

    private static Scope Enter(ReadSubject? subject)
    {
        var previous = Ambient.Value;
        Ambient.Value = subject;
        return new Scope(previous);
    }

    private sealed class ScopedStream<T>(Func<ReadSubject?> findSubject, Func<IAsyncEnumerable<T>> open) : IAsyncEnumerable<T>
    {
        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            var subject = findSubject();
            using var scope = Enter(subject);
            return new Enumerator(subject, open().GetAsyncEnumerator(cancellationToken));
        }

        private sealed class Enumerator(ReadSubject? subject, IAsyncEnumerator<T> source) : IAsyncEnumerator<T>
        {
            public T Current => source.Current;

            public async ValueTask<bool> MoveNextAsync()
            {
                using var scope = Enter(subject);
                return await source.MoveNextAsync().ConfigureAwait(false);
            }

            public ValueTask DisposeAsync() => source.DisposeAsync();
        }
    }

    // No layers means the whole dataset.
    private sealed record ReadSubject(ImmutableArray<MetadataV2Layer> Layers);

    private sealed class Scope(ReadSubject? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Ambient.Value = previous;
        }
    }
}
