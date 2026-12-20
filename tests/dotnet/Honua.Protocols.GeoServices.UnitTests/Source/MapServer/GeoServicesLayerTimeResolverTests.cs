// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Protocols.GeoServices.MapServer;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

public sealed class GeoServicesLayerTimeResolverTests
{
    private const string Instant = "1700000000000";

    [UnitTheory]
    [InlineData(1e9, "days")]
    [InlineData(1e300, "weeks")]
    [InlineData(double.PositiveInfinity, "hours")]
    [InlineData(double.NaN, "seconds")]
    [InlineData(5_000_000d, "days")]
    [InlineData(1e12, "years")]
    [InlineData(-200_000d, "months")]
    public void ResolveEffectiveTimeParameters_OutOfRangeTimeOffset_ReturnsInvalidInsteadOfThrowing(
        double offset, string units)
    {
        var request = RequestWithOffset(offset, units);

        var resolve = () => GeoServicesLayerTimeResolver.ResolveEffectiveTimeParameters(request);

        var resolution = resolve.Should().NotThrow().Subject;
        resolution.IsValid.Should().BeFalse();
        resolution.Error.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public void ResolveEffectiveTimeParameters_InRangeTimeOffset_ShiftsTheInstant()
    {
        var request = RequestWithOffset(1, "days");

        var resolution = GeoServicesLayerTimeResolver.ResolveEffectiveTimeParameters(request);

        resolution.IsValid.Should().BeTrue();
        var shifted = (1700000000000L - 86_400_000L).ToString(CultureInfo.InvariantCulture);
        resolution.EffectiveTime.Should().Be($"{shifted},{shifted}");
    }

    private static EffectiveTimeRequest RequestWithOffset(double offset, string units)
        => new()
        {
            GlobalTime = Instant,
            Target = new LayerTimeTarget(0, 0),
            LayerTimeOptions = new Dictionary<int, LayerTimeOptions>
            {
                [0] = new LayerTimeOptions { TimeOffset = offset, TimeOffsetUnits = units },
            },
        };
}
