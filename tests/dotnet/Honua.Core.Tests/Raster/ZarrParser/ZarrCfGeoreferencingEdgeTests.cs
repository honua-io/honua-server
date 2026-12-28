// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Multidimensional.Services;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Raster.ZarrParser;

public sealed class ZarrCfGeoreferencingEdgeTests
{
    [UnitTheory]
    [InlineData(100.0, 0.1)]
    [InlineData(-180.0, 0.05)]
    public void RegularStep_Float32DegreeGrid_IsAccepted(double origin, double step)
    {
        var coords = Enumerable.Range(0, 20)
            .Select(index => (double)(float)(origin + (index * step)))
            .ToArray();

        ZarrCfGeoreferencing.Float32RegularStep(coords).Should().NotBeNull();
    }

    [UnitTest]
    public void RegularStep_IrregularFloat32Grid_IsStillRejected()
    {
        var irregular = new double[] { 0f, 0.1f, 0.25f, 0.35f };

        ZarrCfGeoreferencing.Float32RegularStep(irregular).Should().BeNull();
    }

    [UnitTheory]
    [InlineData("days since 1-1-1", 1)]
    [InlineData("days since 0001-01-01 00:00:00", 1)]
    [InlineData("days since 2026-01-01", 2026)]
    public void TryDecodeCfTime_OneDigitYearEpoch_DoesNotRollInto2001(string units, int expectedYear)
    {
        var decoded = GdalInfoCoverageEnricher.TryDecodeCfTime(units, 0d, 1d, out var start, out var end);

        decoded.Should().BeTrue();
        start.Year.Should().Be(expectedYear);
        start.Month.Should().Be(1);
        start.Day.Should().Be(1);
        end.Should().Be(start.AddDays(1));
    }
}
