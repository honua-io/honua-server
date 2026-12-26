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
    public void TryParse_InvalidBox_ReturnsError(string value)
    {
        OgcBboxFilter.TryParse(value, out var filter, out var error).Should().BeFalse();

        filter.Should().BeNull();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void TryParse_NoBox_ReturnsNoFilter(string? value)
    {
        OgcBboxFilter.TryParse(value, out var filter, out _).Should().BeTrue();

        filter.Should().BeNull();
    }

    [UnitTest]
    public void TryParse_SixNumbers_KeepsHeights()
    {
        OgcBboxFilter.TryParse("-10,-9,5,10,9,20", out var filter, out _).Should().BeTrue();

        filter.Should().Be(new OgcBboxFilter { MinX = -10, MinY = -9, MaxX = 10, MaxY = 9, MinZ = 5, MaxZ = 20 });
    }

    [UnitTest]
    public void IntersectsHorizontally_AntimeridianBox_MatchesBothSidesOnly()
    {
        OgcBboxFilter.TryParse("170,-10,-170,10", out var filter, out _).Should().BeTrue();

        filter!.IntersectsHorizontally(175, 0, 176, 1).Should().BeTrue();
        filter.IntersectsHorizontally(-176, 0, -175, 1).Should().BeTrue();
        filter.IntersectsHorizontally(0, 0, 1, 1).Should().BeFalse();
    }

    [UnitTest]
    public void IntersectsHorizontally_AntimeridianStoredExtent_MatchesNormalAndWrappingQueries()
    {
        OgcBboxFilter.TryParse("170,-10,178,10", out var eastOnly, out _).Should().BeTrue();
        OgcBboxFilter.TryParse("-178,-10,-170,10", out var westOnly, out _).Should().BeTrue();
        OgcBboxFilter.TryParse("-10,-10,10,10", out var primeMeridian, out _).Should().BeTrue();
        OgcBboxFilter.TryParse("160,-10,-160,10", out var alsoWrapping, out _).Should().BeTrue();

        eastOnly!.IntersectsHorizontally(175, -5, -175, 5).Should().BeTrue();
        westOnly!.IntersectsHorizontally(175, -5, -175, 5).Should().BeTrue();
        primeMeridian!.IntersectsHorizontally(175, -5, -175, 5).Should().BeFalse();
        alsoWrapping!.IntersectsHorizontally(175, -5, -175, 5).Should().BeTrue();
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
