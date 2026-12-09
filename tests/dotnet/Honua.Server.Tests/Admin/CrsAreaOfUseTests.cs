// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.TestKit.Attributes;
using AreaOfUse = Honua.Db.Postgres.Features.Admin.PostgreSqlLayerPublishingService.CrsAreaOfUse;
using LonLatBox = Honua.Db.Postgres.Features.Admin.PostgreSqlLayerPublishingService.LonLatBox;

namespace Honua.Server.Tests.Admin;

// Boxes are written "west south east north" in degrees.
public sealed class CrsAreaOfUseTests
{
    private static readonly AreaOfUse NewYorkLongIsland = new(2263, Box("-74.26 40.47 -71.8 41.3"));
    private static readonly AreaOfUse AlaskaAlbers = new(3338, Box("172.42 51.3 -129.99 71.4"));

    [UnitTheory]
    [InlineData("-74.02 40.70 -73.98 40.74")]
    [InlineData("-74.265 40.465 -71.795 41.305")]
    public void Covers_AreaWithinOneHemisphere_AcceptsDataInside(string data)
        => NewYorkLongIsland.Covers(Box(data)).Should().BeTrue();

    [UnitTheory]
    [InlineData("-157.9 21.3 -157.8 21.4")]
    [InlineData("-0.2 51.4 0.1 51.6")]
    [InlineData("-75.0 40.70 -73.98 40.74")]
    public void Covers_AreaWithinOneHemisphere_RefusesDataOutside(string data)
        => NewYorkLongIsland.Covers(Box(data)).Should().BeFalse();

    [UnitTheory]
    [InlineData("-150.0 60.0 -140.0 65.0")]
    [InlineData("173.0 52.0 179.0 53.0")]
    [InlineData("173.0 52.0 185.0 53.0")]
    public void Covers_AreaAcrossTheAntimeridian_AcceptsDataConfinedToItsLobes(string data)
        => AlaskaAlbers.Covers(Box(data)).Should().BeTrue();

    [UnitTheory]
    [InlineData("-179.9 51.4 179.9 71.0")]
    [InlineData("0.0 52.0 185.0 60.0")]
    [InlineData("-120.0 60.0 -110.0 65.0")]
    public void Covers_AreaAcrossTheAntimeridian_RefusesDataBeyondItsLobes(string data)
        => AlaskaAlbers.Covers(Box(data)).Should().BeFalse();

    private static LonLatBox Box(string westSouthEastNorth)
    {
        var bounds = westSouthEastNorth.Split(' ').Select(value => double.Parse(value, CultureInfo.InvariantCulture)).ToArray();
        return new LonLatBox { West = bounds[0], South = bounds[1], East = bounds[2], North = bounds[3] };
    }
}
