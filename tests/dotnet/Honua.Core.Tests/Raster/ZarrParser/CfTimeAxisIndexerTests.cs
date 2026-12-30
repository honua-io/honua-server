// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Raster.Multidimensional.Services;
using Honua.Core.Features.Raster.ZarrParser;
using Xunit;

namespace Honua.Core.Tests.Raster.ZarrParser;

public class CfTimeAxisIndexerTests
{
    // Axis: 5 daily samples, 2026-01-01 .. 2026-01-05 (step = 1 day).
    private static readonly DateTimeOffset AxisStart = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset AxisEnd = new(2026, 1, 5, 0, 0, 0, TimeSpan.Zero);
    private const long FiveSamples = 5;

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("2026-01-01T00:00:00Z", 0)]
    [InlineData("2026-01-03T00:00:00Z", 2)]
    [InlineData("2026-01-05T00:00:00Z", 4)]
    [InlineData("2026-01-02T10:00:00Z", 1)] // rounds down to nearest (10h < 12h)
    [InlineData("2026-01-02T14:00:00Z", 2)] // rounds up to nearest (14h > 12h)
    public void Instant_RoundsToNearestIndex(string instant, int expectedIndex)
    {
        var t = DateTimeOffset.Parse(instant, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

        var ok = CfTimeAxisIndexer.TryResolveTimeIndexRange(
            AxisStart, AxisEnd, FiveSamples, t, t, out var low, out var high, out var error);

        ok.Should().BeTrue(error);
        low.Should().Be(expectedIndex);
        high.Should().Be(expectedIndex);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Interval_UsesCeilForLowAndFloorForHigh()
    {
        // [2026-01-01T12:00Z, 2026-01-04T12:00Z] -> low=ceil(0.5)=1, high=floor(3.5)=3
        var t0 = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var t1 = new DateTimeOffset(2026, 1, 4, 12, 0, 0, TimeSpan.Zero);

        var ok = CfTimeAxisIndexer.TryResolveTimeIndexRange(
            AxisStart, AxisEnd, FiveSamples, t0, t1, out var low, out var high, out var error);

        ok.Should().BeTrue(error);
        low.Should().Be(1);
        high.Should().Be(3);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Interval_ExactBoundsSelectFullRange()
    {
        var ok = CfTimeAxisIndexer.TryResolveTimeIndexRange(
            AxisStart, AxisEnd, FiveSamples, AxisStart, AxisEnd, out var low, out var high, out var error);

        ok.Should().BeTrue(error);
        low.Should().Be(0);
        high.Should().Be(4);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void OpenEndedStart_SelectsFromIndexZero()
    {
        // ../2026-01-03 -> low=0, high=floor(2)=2
        var t1 = new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero);

        var ok = CfTimeAxisIndexer.TryResolveTimeIndexRange(
            AxisStart, AxisEnd, FiveSamples, null, t1, out var low, out var high, out var error);

        ok.Should().BeTrue(error);
        low.Should().Be(0);
        high.Should().Be(2);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void OpenEndedEnd_SelectsToLastIndex()
    {
        // 2026-01-03/.. -> low=2, high=lastIndex=4
        var t0 = new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero);

        var ok = CfTimeAxisIndexer.TryResolveTimeIndexRange(
            AxisStart, AxisEnd, FiveSamples, t0, null, out var low, out var high, out var error);

        ok.Should().BeTrue(error);
        low.Should().Be(2);
        high.Should().Be(4);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Instant_OutOfRange_ReturnsError()
    {
        var t = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);

        var ok = CfTimeAxisIndexer.TryResolveTimeIndexRange(
            AxisStart, AxisEnd, FiveSamples, t, t, out _, out _, out var error);

        ok.Should().BeFalse();
        error.Should().NotBeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Interval_BeforeAxis_ReturnsError()
    {
        var t0 = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var t1 = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);

        var ok = CfTimeAxisIndexer.TryResolveTimeIndexRange(
            AxisStart, AxisEnd, FiveSamples, t0, t1, out _, out _, out var error);

        ok.Should().BeFalse();
        error.Should().NotBeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Interval_AfterAxis_ReturnsError()
    {
        var t0 = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var t1 = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero);

        var ok = CfTimeAxisIndexer.TryResolveTimeIndexRange(
            AxisStart, AxisEnd, FiveSamples, t0, t1, out _, out _, out var error);

        ok.Should().BeFalse();
        error.Should().NotBeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Interval_SpanningAxis_ClampsToFullRange()
    {
        var t0 = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var t1 = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var ok = CfTimeAxisIndexer.TryResolveTimeIndexRange(
            AxisStart, AxisEnd, FiveSamples, t0, t1, out var low, out var high, out var error);

        ok.Should().BeTrue(error);
        low.Should().Be(0);
        high.Should().Be(4);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void SingleSample_BracketingRequest_SelectsIndexZero()
    {
        var t0 = new DateTimeOffset(2025, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var t1 = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);

        var ok = CfTimeAxisIndexer.TryResolveTimeIndexRange(
            AxisStart, AxisStart, stepCount: 1, t0, t1, out var low, out var high, out var error);

        ok.Should().BeTrue(error);
        low.Should().Be(0);
        high.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void SingleSample_ExactInstant_SelectsIndexZero()
    {
        var ok = CfTimeAxisIndexer.TryResolveTimeIndexRange(
            AxisStart, AxisStart, stepCount: 1, AxisStart, AxisStart, out var low, out var high, out var error);

        ok.Should().BeTrue(error);
        low.Should().Be(0);
        high.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void SingleSample_NonIntersectingInterval_ReturnsError()
    {
        var t0 = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var t1 = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero);

        var ok = CfTimeAxisIndexer.TryResolveTimeIndexRange(
            AxisStart, AxisStart, stepCount: 1, t0, t1, out _, out _, out var error);

        ok.Should().BeFalse();
        error.Should().NotBeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ZeroStepCount_ReturnsError()
    {
        var ok = CfTimeAxisIndexer.TryResolveTimeIndexRange(
            AxisStart, AxisEnd, stepCount: 0, AxisStart, AxisEnd, out _, out _, out var error);

        ok.Should().BeFalse();
        error.Should().NotBeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void NonPositiveSpacing_ReturnsError()
    {
        // start == end with more than one declared sample -> spacing is zero/unknown.
        var ok = CfTimeAxisIndexer.TryResolveTimeIndexRange(
            AxisStart, AxisStart, stepCount: 5, AxisStart, AxisStart, out _, out _, out var error);

        ok.Should().BeFalse();
        error.Should().NotBeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Interval_StartFarBeforeHighFrequencyAxis_ClampsWithoutWrappingPositive()
    {
        // Step = 1 second; query starts 100 years before AxisStart so raw index < int.MinValue.
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var end = start.AddSeconds(10);
        var reqStart = start.AddYears(-100);
        var reqEnd = start.AddSeconds(5);

        var ok = CfTimeAxisIndexer.TryResolveTimeIndexRange(
            start, end, stepCount: 11, reqStart, reqEnd, out var low, out var high, out var error);

        ok.Should().BeTrue(error);
        low.Should().Be(0);
        high.Should().Be(5);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Instant_NearDateTimeOffsetBoundaries_DoesNotThrow()
    {
        var minStart = DateTimeOffset.MinValue;
        var minEnd = minStart.AddDays(4);
        var maxEnd = DateTimeOffset.MaxValue;
        var maxStart = maxEnd.AddDays(-4);

        var minOk = CfTimeAxisIndexer.TryResolveTimeIndexRange(
            minStart, minEnd, stepCount: 5, minStart, minStart, out var minLow, out var minHigh, out _);
        var maxOk = CfTimeAxisIndexer.TryResolveTimeIndexRange(
            maxStart, maxEnd, stepCount: 5, maxEnd, maxEnd, out var maxLow, out var maxHigh, out _);

        minOk.Should().BeTrue();
        minLow.Should().Be(0);
        minHigh.Should().Be(0);
        maxOk.Should().BeTrue();
        maxLow.Should().Be(4);
        maxHigh.Should().Be(4);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Interval_CfHoursSince1900TenMinuteSamples_IncludesEveryExactSample()
    {
        const int sampleCount = 24;
        const double startHour = 1_080_000d;
        var decoded = GdalInfoCoverageEnricher.TryDecodeCfTime(
            "hours since 1900-01-01",
            startHour,
            startHour + ((sampleCount - 1) / 6d),
            out var start,
            out var end);

        decoded.Should().BeTrue();
        var queryEnd = start.AddMinutes(sampleCount * 10);
        for (var i = 0; i < sampleCount; i++)
        {
            var sampleTime = start.AddMinutes(i * 10);
            var ok = CfTimeAxisIndexer.TryResolveTimeIndexRange(
                start, end, sampleCount, sampleTime, queryEnd, out var low, out var high, out var error);

            ok.Should().BeTrue($"sample {i} at {sampleTime:O} should intersect: {error}");
            low.Should().Be(i, $"closed interval starting at exact sample {i} must not skip it");
            high.Should().Be(sampleCount - 1);
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Interval_CfHoursSince1900OneMinuteSamples_IncludesEveryExactSample()
    {
        const int sampleCount = 60;
        const double startHour = 1_080_000d;
        var decoded = GdalInfoCoverageEnricher.TryDecodeCfTime(
            "hours since 1900-01-01",
            startHour,
            startHour + ((sampleCount - 1) / 60d),
            out var start,
            out var end);

        decoded.Should().BeTrue();
        var queryEnd = start.AddMinutes(sampleCount);
        for (var i = 0; i < sampleCount; i++)
        {
            var sampleTime = start.AddMinutes(i);
            var ok = CfTimeAxisIndexer.TryResolveTimeIndexRange(
                start, end, sampleCount, sampleTime, queryEnd, out var low, out var high, out var error);

            ok.Should().BeTrue($"sample {i} at {sampleTime:O} should intersect: {error}");
            low.Should().Be(i, $"closed interval starting at exact sample {i} must not skip it");
            high.Should().Be(sampleCount - 1);
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Interval_ReversedBounds_ReturnsError()
    {
        var reqStart = AxisStart.AddTicks(1);
        var reqEnd = AxisStart;

        var ok = CfTimeAxisIndexer.TryResolveTimeIndexRange(
            AxisStart, AxisEnd, FiveSamples, reqStart, reqEnd, out _, out _, out var error);

        ok.Should().BeFalse();
        error.Should().NotBeNull();
    }
}
