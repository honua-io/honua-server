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
