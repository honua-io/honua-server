// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;
using AreaOfUse = Honua.Db.Postgres.Features.Admin.PostgreSqlLayerPublishingService.CrsAreaOfUse;

namespace Honua.Server.Tests.Admin;

public sealed class CrsAreaOfUseTests
{
    private static readonly AreaOfUse NewYorkLongIsland = new(-74.26, 40.47, -71.8, 41.3);
    private static readonly AreaOfUse AlaskaAlbers = new(172.42, 51.3, -129.99, 71.4);

    [UnitTheory]
    [InlineData(-74.02, 40.70, -73.98, 40.74, true)]
    [InlineData(-74.265, 40.465, -71.795, 41.305, true)]
    [InlineData(-157.9, 21.3, -157.8, 21.4, false)]
    [InlineData(-0.2, 51.4, 0.1, 51.6, false)]
    [InlineData(-75.0, 40.70, -73.98, 40.74, false)]
    public void Covers_AreaWithinOneHemisphere_AcceptsOnlyDataInside(
        double west, double south, double east, double north, bool expected)
        => NewYorkLongIsland.Covers(west, south, east, north).Should().Be(expected);

    [UnitTheory]
    [InlineData(-150.0, 60.0, -140.0, 65.0, true)]
    [InlineData(173.0, 52.0, 179.0, 53.0, true)]
    [InlineData(173.0, 52.0, 185.0, 53.0, true)]
    [InlineData(-179.9, 51.4, 179.9, 71.0, false)]
    [InlineData(0.0, 52.0, 185.0, 60.0, false)]
    [InlineData(-120.0, 60.0, -110.0, 65.0, false)]
    public void Covers_AreaAcrossTheAntimeridian_AcceptsOnlyDataConfinedToItsLobes(
        double west, double south, double east, double north, bool expected)
        => AlaskaAlbers.Covers(west, south, east, north).Should().Be(expected);
}
