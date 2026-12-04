// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;

namespace Honua.Protocols.GeoServices.MapServer;

internal static partial class MapServerEndpoints
{
    // A layer published from a customer's table is read live through its bound reader, as the query
    // operations read it; a layer in the server's own features table is read by the server's store.
    private static async Task<IFeatureReader> ResolveLayerReaderAsync(
        HttpContext context,
        MetadataV2ServiceLayerTriple layer,
        CancellationToken cancellationToken)
    {
        var router = context.RequestServices.GetService<FeatureProviderQueryRouter>();
        var sourceReader = router is null
            ? null
            : await router.ResolveSourceReaderAsync(layer, FeatureProviderReadOperation.Query, cancellationToken).ConfigureAwait(false);
        return sourceReader ?? context.RequestServices.GetRequiredService<IFeatureReader>();
    }

    private static MetadataV2ServiceLayerTriple ToLayerSource(
        MetadataV2Service service,
        MetadataV2GraphSnapshot snapshot,
        (MetadataV2Layer Publication, MetadataV2Object Resource, int StorageLayerId) layer)
        => new(service, layer.Publication, layer.Resource) { StorageLayerId = layer.StorageLayerId, Snapshot = snapshot };
}
