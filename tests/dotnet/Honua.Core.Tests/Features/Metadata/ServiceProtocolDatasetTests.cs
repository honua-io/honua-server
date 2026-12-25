// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Tests.Features.Metadata;

[Trait("Tier", "Fast")]
public sealed class ServiceProtocolDatasetTests
{
    // Protocols a raster-only service may be given. A new protocol belongs here or in ServingOnlyFeatures.
    private static readonly string[] _allowedForRasters =
    [
        ServiceProtocols.MapServer,
        ServiceProtocols.ImageServer,
        ServiceProtocols.GPServer,
        ServiceProtocols.OgcApiMaps,
        ServiceProtocols.OgcApiCoverages,
        ServiceProtocols.OgcApiTiles,
        ServiceProtocols.Wms,
        ServiceProtocols.Wmts,
        ServiceProtocols.Wcs,
        ServiceProtocols.Stac,
        ServiceProtocols.Terrain,
        ServiceProtocols.Elevation,
    ];

    [Fact]
    public void EveryProtocol_IsEitherAllowedForRastersOrServesOnlyFeatures()
    {
        ServiceProtocols.All.Should().BeEquivalentTo([.. _allowedForRasters, .. ServiceProtocols.ServingOnlyFeatures]);
        _allowedForRasters.Should().NotIntersectWith(ServiceProtocols.ServingOnlyFeatures);
    }
}
