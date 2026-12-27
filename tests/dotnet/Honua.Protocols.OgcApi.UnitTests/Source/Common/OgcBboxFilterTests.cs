// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;

namespace Honua.Protocols.OgcApi.UnitTests.Source.Common;

public sealed class OgcBboxFilterTests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("1,2,3")]
    [InlineData("1,2,3,4,5")]
    [InlineData("-10,-10,bad,10,10,20")]
    [InlineData("NaN,-10,10,10")]
    [InlineData("-10,-10,30,10,10,20")]
    [InlineData("-190,-10,10,10")]
    [InlineData("-10,-95,10,10")]
    [InlineData("-10,20,10,10")]
    public void Parse_InvalidBox_ReturnsError(string value)
    {
        var result = OgcBboxFilter.Parse(value);

        result.Filter.Should().BeNull();
        result.Error.Should().NotBeNullOrWhiteSpace();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Parse_NoBox_ReturnsNoFilter(string? value)
    {
        var result = OgcBboxFilter.Parse(value);

        result.Error.Should().BeNull();
        result.Filter.Should().BeNull();
    }

    [UnitTest]
    public void Parse_SixNumbers_KeepsHeights()
    {
        var result = OgcBboxFilter.Parse("-10,-9,5,10,9,20");

        result.Error.Should().BeNull();
        result.Filter.Should().Be(new OgcBboxFilter { MinX = -10, MinY = -9, MaxX = 10, MaxY = 9, MinZ = 5, MaxZ = 20 });
    }

    [UnitTest]
    public void IntersectsHorizontally_AntimeridianBox_MatchesBothSidesOnly()
    {
        var filter = OgcBboxFilter.Parse("170,-10,-170,10").Filter!;

        filter.IntersectsHorizontally(175, 0, 176, 1).Should().BeTrue();
        filter.IntersectsHorizontally(-176, 0, -175, 1).Should().BeTrue();
        filter.IntersectsHorizontally(0, 0, 1, 1).Should().BeFalse();
    }

    [UnitTest]
    public void IntersectsHorizontally_AntimeridianStoredExtent_MatchesNormalAndWrappingQueries()
    {
        var eastOnly = OgcBboxFilter.Parse("170,-10,178,10").Filter!;
        var westOnly = OgcBboxFilter.Parse("-178,-10,-170,10").Filter!;
        var primeMeridian = OgcBboxFilter.Parse("-10,-10,10,10").Filter!;
        var alsoWrapping = OgcBboxFilter.Parse("160,-10,-160,10").Filter!;

        eastOnly.IntersectsHorizontally(175, -5, -175, 5).Should().BeTrue();
        westOnly.IntersectsHorizontally(175, -5, -175, 5).Should().BeTrue();
        primeMeridian.IntersectsHorizontally(175, -5, -175, 5).Should().BeFalse();
        alsoWrapping.IntersectsHorizontally(175, -5, -175, 5).Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("10,20,30,40", "http://www.opengis.net/def/crs/OGC/1.3/CRS84")]
    [InlineData("10,20,30,40", "http://www.opengis.net/def/crs/OGC/0/CRS84h")]
    [InlineData("10,20,0,30,40,100", "http://www.opengis.net/def/crs/OGC/0/CRS84h")]
    public void Parse_WithSupportedBboxCrs_ReturnsFilter(string bbox, string crs)
    {
        var result = OgcBboxFilter.Parse(bbox, crs);

        result.Filter.Should().NotBeNull();
        result.Error.Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("10,20,0,30,40,100", "http://www.opengis.net/def/crs/OGC/1.3/CRS84")]
    [InlineData("10,20,30,40", "http://www.opengis.net/def/crs/EPSG/0/3857")]
    public void Parse_WithUnsupportedBboxCrsOrDimensionality_ReturnsError(string bbox, string crs)
    {
        var result = OgcBboxFilter.Parse(bbox, crs);

        result.Filter.Should().BeNull();
        result.Error.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public void Intersects_TouchingEdges_AreInside()
    {
        var filter = new OgcBboxFilter { MinX = 0, MinY = 0, MaxX = 10, MaxY = 10, MinZ = 0, MaxZ = 100 };

        filter.IntersectsHorizontally(10, 10, 20, 20).Should().BeTrue();
        filter.IntersectsVertically(100, 200).Should().BeTrue();
        filter.IntersectsVertically(100.5, 200).Should().BeFalse();
    }

    [UnitTest]
    public void IntersectsVertically_BoxWithoutHeights_MatchesEveryHeight()
        => new OgcBboxFilter { MinX = 0, MinY = 0, MaxX = 10, MaxY = 10 }.IntersectsVertically(-500, -400).Should().BeTrue();
}
