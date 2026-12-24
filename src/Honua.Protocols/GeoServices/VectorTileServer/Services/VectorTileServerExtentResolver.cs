// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.VectorTileServer.Models;

namespace Honua.Protocols.GeoServices.VectorTileServer.Services;

// Every resource bbox is projected into the Web Mercator tiling scheme, and a bbox that cannot be projected is left out, because desktop GSR clients discard an extent in any other spatial reference.
internal static class VectorTileServerExtentResolver
{
    private const int DefaultSrid = 4326;

    public static async Task<VectorTileExtent?> ResolveAsync(
        IEnumerable<MetadataV2Object> resources,
        MetadataV2SpatialReference? serviceSpatialReference,
        VectorTileSpatialReference tilingSpatialReference,
        ICoordinateTransformService transformService,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentNullException.ThrowIfNull(tilingSpatialReference);
        ArgumentNullException.ThrowIfNull(transformService);

        var tilingSrid = tilingSpatialReference.LatestWkid ?? tilingSpatialReference.Wkid;
        var fallbackSrid = serviceSpatialReference?.ResolveSrid() ?? DefaultSrid;

        var union = await GeoServicesExtentUnion.ResolveAsync(
            resources,
            new ExtentUnionTarget(tilingSrid, fallbackSrid, transformService),
            cancellationToken).ConfigureAwait(false);
        if (union.Extent is not { } extent)
        {
            return null;
        }

        return new VectorTileExtent
        {
            Xmin = extent.MinX,
            Ymin = extent.MinY,
            Xmax = extent.MaxX,
            Ymax = extent.MaxY,
            SpatialReference = new VectorTileSpatialReference
            {
                Wkid = tilingSpatialReference.Wkid,
                LatestWkid = tilingSpatialReference.LatestWkid
            }
        };
    }
}
