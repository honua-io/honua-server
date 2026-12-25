// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Tests.Features.Infrastructure.Crs;

public sealed class EpsgAxisOrderCatalogTests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(3851, AxisOrder.NorthEast)]
    [InlineData(2326, AxisOrder.NorthEast)]
    [InlineData(3301, AxisOrder.NorthEast)]
    [InlineData(3346, AxisOrder.NorthEast)]
    [InlineData(3879, AxisOrder.NorthEast)]
    [InlineData(4326, AxisOrder.NorthEast)]
    [InlineData(3857, AxisOrder.EastNorth)]
    [InlineData(25832, AxisOrder.EastNorth)]
    [InlineData(998997, AxisOrder.EastNorth)]
    public void ResolveAxisOrder_FollowsTheEpsgDefinition(int srid, AxisOrder expected)
        => EpsgAxisOrderCatalog.ResolveAxisOrder(srid).Should().Be(expected);

    [Trait("Tier", "Fast")]
    [Fact]
    public void GeographicSrids_AreGeographicInTheCatalog()
        => GeographicSridClassifier.GeographicSrids.Should().OnlyContain(static srid => EpsgAxisOrderCatalog.IsGeographic(srid));
}
