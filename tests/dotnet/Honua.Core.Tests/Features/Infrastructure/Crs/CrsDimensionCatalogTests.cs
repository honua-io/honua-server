// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Crs;

namespace Honua.Core.Tests.Features.Infrastructure.Crs;

public sealed class CrsDimensionCatalogTests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(4326, 2)]
    [InlineData(2193, 2)]
    [InlineData(25832, 2)]
    [InlineData(102100, 2)]
    [InlineData(4978, 3)]
    [InlineData(4979, 3)]
    [InlineData(4939, 3)]
    [InlineData(6697, 3)]
    [InlineData(7423, 3)]
    [InlineData(998997, null)]
    public void GetDimension_ReturnsTheNumberOfAxes(int srid, int? expected)
        => CrsDimensionCatalog.GetDimension(srid).Should().Be(expected);

    [Trait("Tier", "Fast")]
    [Fact]
    public void GetDimension_CoversEveryCrsWithAnAxisOrderOrLinearUnit()
        => Enumerable.Range(1, 40_000)
            .Where(static srid => EpsgAxisOrderCatalog.ResolveOfficialEpsgAxisOrder(srid) is not null
                || EpsgLinearUnitCatalog.GetLinearUnitToMeters(srid) is not null)
            .Should().OnlyContain(static srid => CrsDimensionCatalog.GetDimension(srid) != null);
}
