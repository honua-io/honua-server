// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Core.Tests.Raster.ZarrParser;

public class CfCoordinateAxisIndexerTests
{
    private static ZarrAxis EvenlySpaced(double start, double end, long count)
        => new("elevation", count, Coordinates: null, start, end);

    private static ZarrAxis Explicit(params double[] coordinates)
        => new("level", coordinates.Length, coordinates, coordinates[0], coordinates[^1]);

    // ---- Evenly spaced, ascending: 0, 250, 500, 750, 1000 (5 samples) ----

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(0, 0)]
    [InlineData(500, 2)]
    [InlineData(1000, 4)]
    [InlineData(240, 1)]
    [InlineData(120, 0)]
    public void Instant_EvenlySpaced_RoundsToNearest(double value, int expected)
    {
        var result = CfCoordinateAxisIndexer.ResolveIndexRange(EvenlySpaced(0, 1000, 5), value, value);

        result.Succeeded.Should().BeTrue(result.Error);
        result.LowInclusive.Should().Be(expected);
        result.HighInclusive.Should().Be(expected);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Interval_EvenlySpaced_UsesCeilForLowFloorForHigh()
    {
        var result = CfCoordinateAxisIndexer.ResolveIndexRange(EvenlySpaced(0, 1000, 5), 120, 760);

        result.Succeeded.Should().BeTrue(result.Error);
        result.LowInclusive.Should().Be(1);
        result.HighInclusive.Should().Be(3);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Interval_ExactBounds_SelectsFullRange()
    {
        var result = CfCoordinateAxisIndexer.ResolveIndexRange(EvenlySpaced(0, 1000, 5), 0, 1000);

        result.Succeeded.Should().BeTrue(result.Error);
        result.LowInclusive.Should().Be(0);
        result.HighInclusive.Should().Be(4);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void OpenEnded_Low_SelectsFromStart()
    {
        var result = CfCoordinateAxisIndexer.ResolveIndexRange(EvenlySpaced(0, 1000, 5), null, 500);

        result.Succeeded.Should().BeTrue(result.Error);
        result.LowInclusive.Should().Be(0);
        result.HighInclusive.Should().Be(2);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Instant_OutsideAxis_IsRejected()
    {
        var result = CfCoordinateAxisIndexer.ResolveIndexRange(EvenlySpaced(0, 1000, 5), 5000, 5000);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().NotBeNull();
    }

    // ---- Evenly spaced, descending: pressure 1000, 850, 700, 500 (hPa) ----

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(1000, 0)]
    [InlineData(850, 1)]
    [InlineData(500, 3)]
    public void Instant_DescendingAxis_ResolvesIndex(double value, int expected)
    {
        var axis = new ZarrAxis("pressure", 4, Coordinates: null, 1000, 500);
        var result = CfCoordinateAxisIndexer.ResolveIndexRange(axis, value, value);

        result.Succeeded.Should().BeTrue(result.Error);
        result.LowInclusive.Should().Be(expected);
        result.HighInclusive.Should().Be(expected);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Interval_DescendingAxis_SelectsContiguousIndices()
    {
        var axis = new ZarrAxis("pressure", 4, Coordinates: null, 1000, 500);
        var result = CfCoordinateAxisIndexer.ResolveIndexRange(axis, 600, 900);

        result.Succeeded.Should().BeTrue(result.Error);
        result.LowInclusive.Should().Be(1);
        result.HighInclusive.Should().Be(2);
    }

    // ---- Explicit (irregular) coordinate array ----

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(2, 0)]
    [InlineData(10, 1)]
    [InlineData(50, 2)]
    [InlineData(200, 3)]
    public void Instant_Explicit_SelectsNearest(double value, int expected)
    {
        var result = CfCoordinateAxisIndexer.ResolveIndexRange(Explicit(2, 10, 50, 200), value, value);

        result.Succeeded.Should().BeTrue(result.Error);
        result.LowInclusive.Should().Be(expected);
        result.HighInclusive.Should().Be(expected);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Interval_Explicit_SelectsCoveredSpan()
    {
        var result = CfCoordinateAxisIndexer.ResolveIndexRange(Explicit(2, 10, 50, 200), 5, 100);

        result.Succeeded.Should().BeTrue(result.Error);
        result.LowInclusive.Should().Be(1);
        result.HighInclusive.Should().Be(2);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Interval_Explicit_NoIntersection_IsRejected()
    {
        var result = CfCoordinateAxisIndexer.ResolveIndexRange(Explicit(2, 10, 50, 200), 500, 600);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().NotBeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void NonMonotonic_Explicit_IsRejected()
    {
        var result = CfCoordinateAxisIndexer.ResolveIndexRange(Explicit(2, 10, 5, 200), 5, 10);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Contain("monotonic");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void InvertedBounds_AreRejected()
    {
        var result = CfCoordinateAxisIndexer.ResolveIndexRange(EvenlySpaced(0, 1000, 5), 800, 200);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Contain("low <= high");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void SingleSampleAxis_InstantOnSample_IsAccepted()
    {
        var axis = new ZarrAxis("z", 1, Coordinates: null, 42, 42);
        var result = CfCoordinateAxisIndexer.ResolveIndexRange(axis, 42, 42);

        result.Succeeded.Should().BeTrue(result.Error);
        result.LowInclusive.Should().Be(0);
        result.HighInclusive.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void SingleSampleAxis_InstantOffSample_IsRejected()
    {
        var axis = new ZarrAxis("z", 1, Coordinates: null, 42, 42);
        var result = CfCoordinateAxisIndexer.ResolveIndexRange(axis, 99, 99);

        result.Succeeded.Should().BeFalse();
    }

    [UnitTest]
    public void Interval_LargeFiniteUpperBound_ClampsWithoutIntOverflow()
    {
        var result = CfCoordinateAxisIndexer.ResolveIndexRange(EvenlySpaced(0, 1000, 5), 250, 1e12);

        result.Succeeded.Should().BeTrue(result.Error);
        result.LowInclusive.Should().Be(1);
        result.HighInclusive.Should().Be(4);
    }

    [UnitTest]
    public void Interval_LargeFiniteLowerBoundOnDescendingAxis_ClampsWithoutIntOverflow()
    {
        var axis = new ZarrAxis("pressure", 4, Coordinates: null, 1000, 500);
        var result = CfCoordinateAxisIndexer.ResolveIndexRange(axis, -1e12, 850);

        result.Succeeded.Should().BeTrue(result.Error);
        result.LowInclusive.Should().Be(1);
        result.HighInclusive.Should().Be(3);
    }

    [UnitTest]
    public void NonFiniteBounds_AreRejected()
    {
        var nanResult = CfCoordinateAxisIndexer.ResolveIndexRange(EvenlySpaced(0, 1000, 5), double.NaN, 500);
        var infResult = CfCoordinateAxisIndexer.ResolveIndexRange(EvenlySpaced(0, 1000, 5), 0, double.PositiveInfinity);

        nanResult.Succeeded.Should().BeFalse();
        nanResult.Error.Should().Contain("finite");
        infResult.Succeeded.Should().BeFalse();
        infResult.Error.Should().Contain("finite");
    }
}
