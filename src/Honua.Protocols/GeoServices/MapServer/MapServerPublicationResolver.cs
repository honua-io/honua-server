// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Protocols.GeoServices.MapServer;

internal static class MapServerPublicationResolver
{
    internal static MetadataV2Layer[] ResolveLayerPublications(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        string? tenantId = null)
        => [.. snapshot.LayersServedThrough(service, (ServiceProtocols.MapServer, tenantId))];
}
