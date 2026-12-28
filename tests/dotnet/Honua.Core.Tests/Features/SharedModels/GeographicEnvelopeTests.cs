// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Shared.Models;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Core.Tests.Features.SharedModels;

public sealed class GeographicEnvelopeTests
{
    [UnitTest]
    public void TryNormalize_ReversedPacificSpan_CrossesAntimeridian()
    {
        var ok = GeographicEnvelope.TryNormalize(170d, -10d, -170d, 10d, out var normalized, out var error);

        ok.Should().BeTrue();
        error.Should().BeNull();
        normalized.CrossesAntimeridian.Should().BeTrue();
        normalized.West.Should().Be(170d);
        normalized.East.Should().Be(-170d);
    }

    [UnitTest]
    public void TryNormalize_UnwrappedPacificSpan_FoldsAcrossAntimeridian()
    {
        var ok = GeographicEnvelope.TryNormalize(170d, -10d, 190d, 10d, out var normalized, out var error);

        ok.Should().BeTrue();
        error.Should().BeNull();
        normalized.CrossesAntimeridian.Should().BeTrue();
        normalized.West.Should().Be(170d);
        normalized.East.Should().Be(-170d);
    }

    [UnitTest]
    public void TryNormalize_OrdinarySpan_StaysOneEnvelope()
    {
        var ok = GeographicEnvelope.TryNormalize(-10d, 40d, 10d, 50d, out var normalized, out _);

        ok.Should().BeTrue();
        normalized.CrossesAntimeridian.Should().BeFalse();
        normalized.West.Should().Be(-10d);
        normalized.East.Should().Be(10d);
    }

    [UnitTheory]
    [InlineData(new[] { -230d, -125d, 230d, 125d }, new[] { -180d, -90d, 180d, 90d })]
    [InlineData(new[] { -170d, -95d, 170d, 95d }, new[] { -170d, -90d, 170d, 90d })]
    [InlineData(new[] { -10d, 40d, 10d, 95d }, new[] { -10d, 40d, 10d, 90d })]
    public void TryNormalize_EnvelopeLargerThanTheWorld_IsClampedToTheWorld(double[] envelope, double[] expected)
    {
        var ok = GeographicEnvelope.TryNormalize(envelope[0], envelope[1], envelope[2], envelope[3], out var normalized, out _);

        ok.Should().BeTrue();
        normalized.Should().Be(new GeographicEnvelope.Normalized(expected[0], expected[1], expected[2], expected[3], false));
    }

    [UnitTheory]
    [InlineData(new[] { double.NaN, -10d, 10d, 10d })]
    [InlineData(new[] { -10d, double.NegativeInfinity, 10d, 10d })]
    [InlineData(new[] { -10d, 10d, 10d, -10d })]
    [InlineData(new[] { 37d, -123d, 38d, -122d })]
    [InlineData(new[] { -10d, 91d, 10d, 95d })]
    [InlineData(new[] { 200d, -10d, 190d, 10d })]
    public void TryNormalize_InvalidEnvelope_IsRejected(double[] envelope)
    {
        GeographicEnvelope.TryNormalize(envelope[0], envelope[1], envelope[2], envelope[3], out _, out var error).Should().BeFalse();

        error.Should().NotBeNullOrEmpty();
    }

    [UnitTheory]
    [InlineData(-200d, 200d)]
    [InlineData(-180d, 180d)]
    [InlineData(0d, 360d)]
    [InlineData(180d, 540d)]
    public void TryNormalize_FullWorldSpan_UsesCanonicalBounds(double west, double east)
    {
        var ok = GeographicEnvelope.TryNormalize(west, -10d, east, 10d, out var normalized, out var error);

        ok.Should().BeTrue();
        error.Should().BeNull();
        normalized.Should().Be(new GeographicEnvelope.Normalized(-180d, -10d, 180d, 10d, false));
    }

    [UnitTest]
    public void TryNormalize_ImmediatelyBelowFullWorld_PreservesPartialSpan()
    {
        var ok = GeographicEnvelope.TryNormalize(0d, -10d, Math.BitDecrement(360d), 10d, out var normalized, out _);

        ok.Should().BeTrue();
        normalized.CrossesAntimeridian.Should().BeTrue();
        normalized.West.Should().Be(0d);
        normalized.East.Should().BeLessThan(0d);
    }

    [UnitTheory]
    [InlineData(new[] { -179.6d, 180.0d }, new[] { -179.6d, 180.0d })]
    [InlineData(new[] { -180.0d, 179.9d }, new[] { -180.0d, 179.9d })]
    [InlineData(new[] { 180.4d, 540.0d }, new[] { -179.6d, 180.0d })]
    public void TryNormalize_EnvelopeNarrowerThanWorld_KeepsRequestedEastBound(double[] input, double[] expected)
    {
        var ok = GeographicEnvelope.TryNormalize(input[0], -10d, input[1], 10d, out var normalized, out _);

        ok.Should().BeTrue();
        normalized.CrossesAntimeridian.Should().BeFalse();
        normalized.West.Should().Be(expected[0]);
        normalized.East.Should().Be(expected[1]);
    }

    [UnitTheory]
    [InlineData(-10.1, 20.3, 20.3)]
    [InlineData(-122.7, -122.3, -122.3)]
    [InlineData(349.9, 380.3, 20.3)]
    public void TryNormalize_EastBound_IsNotRoundedBelowTheRequestedOne(double minX, double maxX, double expectedEast)
    {
        GeographicEnvelope.TryNormalize(minX, 0d, maxX, 1d, out var normalized, out _).Should().BeTrue();

        normalized.East.Should().BeGreaterThanOrEqualTo(expectedEast).And.BeApproximately(expectedEast, 1e-9);
    }
}
