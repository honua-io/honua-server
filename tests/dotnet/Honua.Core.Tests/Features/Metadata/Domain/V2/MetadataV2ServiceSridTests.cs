// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Metadata.Domain.V2;

public sealed class MetadataV2ServiceSridTests
{
    [UnitTest]
    public void ResolveSrid_PrefersTheService_ThenTheFirstResourceThatHasOne_ThenWgs84()
    {
        var undeclared = new MetadataV2Service();
        var declared = undeclared with { SpatialReference = Epsg(2154) };

        declared.ResolveSrid(Resource(3857)).Should().Be(2154);
        undeclared.ResolveSrid(Resource(null), Resource(3857), Resource(2193)).Should().Be(3857);
        undeclared.ResolveSrid(Resource(null)).Should().Be(4326);
        undeclared.ResolveSrid().Should().Be(4326);
        ((MetadataV2Service?)null).ResolveSrid(Resource(3857)).Should().Be(3857);
    }

    private static MetadataV2Object Resource(int? srid)
        => new() { Spatial = srid is { } code ? new MetadataV2ObjectSpatial { SpatialReference = Epsg(code) } : null };

    private static MetadataV2SpatialReference Epsg(int code) => new() { Srid = code };
}
