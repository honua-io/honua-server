// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.FeatureStore.Services;

// For reads that carry only a storage layer id: a layer published from a customer's table is read from that table
// as it is now, and any other layer from the server's own features table.
public sealed class StorageLayerFeatureReaders(IFeatureReader featureReader, FeatureProviderQueryRouter? router = null)
{
    public async Task<IFeatureReader> ResolveAsync(
        MetadataV2GraphSnapshot snapshot,
        int storageLayerId,
        CancellationToken cancellationToken)
        => router is null
            ? featureReader
            : await router.ResolveSourceReaderAsync(snapshot, storageLayerId, cancellationToken).ConfigureAwait(false)
                ?? featureReader;

    private static readonly ConditionalWeakTable<MetadataV2GraphSnapshot, FrozenSet<int>> SourceBackedLayerIds = new();

    // Storage layer ids are allocated per connection, so one id can name a server-managed and a source table.
    public static bool HasSourceBackedBinding(MetadataV2GraphSnapshot snapshot, int storageLayerId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return SourceBackedLayerIds.GetValue(snapshot, FindSourceBackedLayerIds).Contains(storageLayerId);
    }

    private static FrozenSet<int> FindSourceBackedLayerIds(MetadataV2GraphSnapshot snapshot)
        => snapshot.Graph.StorageBindings
            .Where(binding => binding.StorageLayerId is not null
                && snapshot.Index.ResourcesById.TryGetValue(binding.ResourceId, out var resource)
                && !FeatureStorageMapping.IsServerManagedTable(resource, binding))
            .Select(static binding => binding.StorageLayerId!.Value)
            .ToFrozenSet();

    // Decides from the resolved publication's binding when it matches this storage layer id;
    // otherwise fails closed if any binding for the storage layer id is source-backed.
    public static bool IsPublicationSourceBacked(
        MetadataV2GraphSnapshot snapshot,
        int storageLayerId,
        MetadataV2Layer? publication)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (publication is not null
            && snapshot.ResolveResource(publication) is { } resource
            && snapshot.ResolveStorageLayerId(publication, resource) == storageLayerId
            && snapshot.ResolveStorageBinding(publication) is { } binding)
        {
            return !FeatureStorageMapping.IsServerManagedTable(resource, binding);
        }

        return HasSourceBackedBinding(snapshot, storageLayerId);
    }
}
