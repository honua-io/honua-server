// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;

namespace Honua.Protocols.GeoServices.MapServer;

internal static partial class MapServerEndpoints
{
    private static MetadataV2ServiceLayerTriple ToLayerSource(
        MetadataV2Service service,
        MetadataV2GraphSnapshot snapshot,
        (MetadataV2Layer Publication, MetadataV2Object Resource, int StorageLayerId) layer)
        => new(service, layer.Publication, layer.Resource) { StorageLayerId = layer.StorageLayerId, Snapshot = snapshot };
}
