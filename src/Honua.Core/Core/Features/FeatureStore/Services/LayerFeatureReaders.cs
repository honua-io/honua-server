// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Core.Features.FeatureStore.Services;

// Every output reads a layer the way the query protocols do: a layer published from a customer's table goes
// through the reader bound to its storage, so it shows that table as it is now rather than the copy taken at
// publish. A layer in the server's own features table, or one resolved without its publication, snapshot or storage
// layer id, is read by the server's store.
public static class LayerFeatureReaders
{
    // Carries the snapshot the layer was resolved from, which routes its reads through its own storage.
    public static MetadataV2ServiceLayerTriple BoundTo(this MetadataV2ServiceLayerTriple layer, MetadataV2GraphSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return layer with
        {
            StorageLayerId = layer.StorageLayerId ?? snapshot.ResolveStorageLayerId(layer.Publication, layer.Resource),
            Snapshot = snapshot
        };
    }

    // Null when the layer lives in the server's own features table or was resolved without its publication.
    public static async Task<IFeatureReader?> ResolveSourceAsync(
        IServiceProvider services,
        MetadataV2ServiceLayerTriple? layer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        return layer is { Snapshot: not null, StorageLayerId: not null } serviceLayer
            && services.GetService<FeatureProviderQueryRouter>() is { } router
            ? await router.ResolveSourceReaderAsync(serviceLayer, FeatureProviderReadOperation.Query, cancellationToken).ConfigureAwait(false)
            : null;
    }

    public static async Task<IFeatureReader> ResolveAsync(
        IServiceProvider services,
        MetadataV2ServiceLayerTriple? layer,
        CancellationToken cancellationToken)
        => await ResolveSourceAsync(services, layer, cancellationToken).ConfigureAwait(false)
            ?? services.GetRequiredService<IFeatureReader>();
}
