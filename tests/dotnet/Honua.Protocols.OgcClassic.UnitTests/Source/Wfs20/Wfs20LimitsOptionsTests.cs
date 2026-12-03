// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.TestKit.Attributes;

namespace Honua.Protocols.OgcClassic.UnitTests.Source.Wfs20;

public sealed class Wfs20LimitsOptionsTests
{
    [UnitTest]
    public void TryParseCount_WithLimitsOptions_HonorsConfiguredMaxAndDefaultRecordCount()
    {
        var limits = new LimitsOptions
        {
            Query = new QueryLimits
            {
                DefaultRecordCount = 150,
                MaxRecordCount = 500
            }
        };

        Wfs20Utilities.TryParseCount(null, limits, out var defaultCount).Should().BeTrue();
        defaultCount.Should().Be(150);

        Wfs20Utilities.TryParseCount("2500", limits, out var clampedCount).Should().BeTrue();
        clampedCount.Should().Be(500);

        Wfs20Utilities.TryParseCount("200", limits, out var exactCount).Should().BeTrue();
        exactCount.Should().Be(200);
    }

    [UnitTest]
    public void TryParseCount_DefaultExceedsMax_ClampsDefaultToConfiguredMax()
    {
        var limits = new LimitsOptions
        {
            Query = new QueryLimits
            {
                DefaultRecordCount = 1000,
                MaxRecordCount = 250
            }
        };

        Wfs20Utilities.TryParseCount(null, limits, out var defaultCount).Should().BeTrue();
        defaultCount.Should().Be(250);
    }
}
