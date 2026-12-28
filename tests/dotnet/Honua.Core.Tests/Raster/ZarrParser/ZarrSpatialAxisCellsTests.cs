// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Raster.ZarrParser;

public sealed class ZarrSpatialAxisCellsTests
{
    [UnitTest]
    public void Overlapping_NonDyadicCellEdges_DoesNotAddExtraCell()
    {
        var metadata = new ZarrStoreMetadata(
            ZarrFormatVersion.V2,
            4326,
            new RasterExtent { XMin = 0d, YMin = 0d, XMax = 1d, YMax = 1d, Srid = 4326 },
            [],
            PrimaryVariable: null,
            SpatialXDimension: "lon",
            SpatialYDimension: "lat",
            TemporalDimension: null,
            YAxisAscending: true);

        var xCells = ZarrSpatialAxisCells.AlongX(metadata, count: 10);
        xCells.Overlapping(0.0, 0.3).Should().Be((0, 3));
        xCells.Overlapping(0.3, 0.6).Should().Be((3, 6));

        var yCells = ZarrSpatialAxisCells.AlongY(metadata, count: 10);
        yCells.Overlapping(0.3, 0.7).Should().Be((3, 7));
    }

    [UnitTest]
    public void Overlapping_DescendingYNonDyadicCellEdges_DoesNotAddExtraRow()
    {
        var metadata = new ZarrStoreMetadata(
            ZarrFormatVersion.V2,
            4326,
            new RasterExtent { XMin = 0d, YMin = 0d, XMax = 1d, YMax = 1d, Srid = 4326 },
            [],
            PrimaryVariable: null,
            SpatialXDimension: "lon",
            SpatialYDimension: "lat",
            TemporalDimension: null,
            YAxisAscending: false);

        var yCells = ZarrSpatialAxisCells.AlongY(metadata, count: 10);
        yCells.Overlapping(0.7, 1.0).Should().Be((0, 3));
        yCells.Overlapping(0.3, 0.7).Should().Be((3, 7));
    }
}
