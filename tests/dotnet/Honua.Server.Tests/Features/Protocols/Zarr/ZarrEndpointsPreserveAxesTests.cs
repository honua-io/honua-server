// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Server.Features.Protocols.Zarr;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Zarr;

public sealed class ZarrEndpointsPreserveAxesTests
{
    [UnitTest]
    public void PreserveDerivedAxes_KeepsMatchingLevelAxisAndDropsMismatchedOne()
    {
        var levelAxis = new ZarrAxis("level", 3, [100d, 500d, 1000d], 100d, 1000d, "hPa");
        var previous = Metadata(shape: [3, 2, 2], axes: [levelAxis]);
        var refreshedSame = Metadata(shape: [3, 2, 2], axes: []);
        var refreshedShrunk = Metadata(shape: [2, 2, 2], axes: []);

        var preserved = ZarrEndpoints.PreserveDerivedAxes(previous, refreshedSame);
        preserved.Axes.Should().ContainSingle().Which.Should().Be(levelAxis);

        var dropped = ZarrEndpoints.PreserveDerivedAxes(previous, refreshedShrunk);
        dropped.Axes.Should().BeNullOrEmpty();
    }

    private static ZarrStoreMetadata Metadata(int[] shape, ZarrAxis[] axes)
    {
        var array = new ZarrArrayMetadata(
            "temp",
            ZarrFormatVersion.V2,
            "temp",
            shape,
            shape,
            "<f4",
            "C",
            null,
            null,
            ["level", "lat", "lon"],
            ZarrChunkKeyEncoding.V2);
        return new ZarrStoreMetadata(
            ZarrFormatVersion.V2,
            4326,
            new RasterExtent { XMin = 0d, YMin = 0d, XMax = 2d, YMax = 2d, Srid = 4326 },
            [array],
            PrimaryVariable: "temp",
            SpatialXDimension: "lon",
            SpatialYDimension: "lat",
            TemporalDimension: null,
            Axes: axes);
    }
}
