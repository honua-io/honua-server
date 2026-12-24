// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.Services;

public sealed class SpatialReferenceHelpersTests
{
    [UnitTheory]
    [InlineData("4326", 4326, AxisOrder.NorthEast)]
    [InlineData("04326", 4326, AxisOrder.NorthEast)]
    [InlineData("epsg:4326", 4326, AxisOrder.NorthEast)]
    [InlineData("[EPSG:2193]", 2193, AxisOrder.NorthEast)]
    [InlineData("urn:x-ogc:def:crs:EPSG:6.9:25831", 25831, AxisOrder.EastNorth)]
    [InlineData("https://www.opengis.net/def/crs/EPSG/9.9.1/3857", 3857, AxisOrder.EastNorth)]
    [InlineData("<CRS:84>", 4326, AxisOrder.EastNorth)]
    [InlineData("urn:ogc:def:crs:OGC:2:84", 4326, AxisOrder.EastNorth)]
    [InlineData("http://www.opengis.net/def/crs/OGC/0/CRS84", 4326, AxisOrder.EastNorth)]
    public void TryParseCrsDefinition_ReadsEachSpelling(string crs, int srid, AxisOrder axisOrder)
    {
        SpatialReferenceHelpers.TryParseCrsDefinition(crs, out var definition).Should().BeTrue();
        (definition.Srid, definition.AxisOrder).Should().Be((srid, axisOrder));
    }

    [UnitTheory]
    [InlineData(6318, AxisOrder.NorthEast)]
    [InlineData(4152, AxisOrder.NorthEast)]
    [InlineData(4322, AxisOrder.NorthEast)]
    [InlineData(4314, AxisOrder.NorthEast)]
    [InlineData(7844, AxisOrder.NorthEast)]
    [InlineData(4269, AxisOrder.NorthEast)]
    [InlineData(10673, AxisOrder.EastNorth)]
    public void TryParseCrsDefinition_GeographicCrs_UsesTheAxisOrderOfTheEpsgDefinition(int srid, AxisOrder axisOrder)
        => ReadEpsg(srid).Should().Be((axisOrder, true));

    [UnitTheory]
    [InlineData(3035, AxisOrder.NorthEast)]
    [InlineData(2036, AxisOrder.NorthEast)]
    [InlineData(5880, AxisOrder.EastNorth)]
    [InlineData(27700, AxisOrder.EastNorth)]
    public void TryParseCrsDefinition_ProjectedCrs_UsesTheAxisOrderOfTheEpsgDefinition(int srid, AxisOrder axisOrder)
        => ReadEpsg(srid).Should().Be((axisOrder, false));

    private static (AxisOrder AxisOrder, bool IsGeographic) ReadEpsg(int srid)
    {
        SpatialReferenceHelpers.TryParseCrsDefinition($"EPSG:{srid}", out var definition).Should().BeTrue();
        return (definition.AxisOrder, definition.IsGeographic);
    }

    [UnitTheory]
    [InlineData("urn:ogc:def:crs:EPSG:\u0666.\u0669:4326")]
    [InlineData("http://www.opengis.net/def/crs/EPSG/\u0660/4326")]
    [InlineData("urn:ogc:def:crs:OGC:\u0661.\u0663:CRS84")]
    [InlineData("http://www.opengis.net/def/crs/OGC/\u0661.\u0663/CRS84")]
    public void TryParseCrsDefinition_RefusesAVersionInNonAsciiDigits(string crs)
        => SpatialReferenceHelpers.TryParseCrsDefinition(crs, out _).Should().BeFalse();
}
