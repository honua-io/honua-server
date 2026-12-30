// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Infrastructure.Transforms;

namespace Honua.Db.Postgres.Tests.Features.Infrastructure.Transforms;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GeographicWindowTests
{
    [Fact]
    public void Intersect_WorldWithWestAntimeridianTouchingWindow_ReturnsSingleUnexpandedPart()
    {
        var requested = new GeographicWindow((-180, -120), (50, 60));

        var parts = GeographicWindow.World.Intersect(requested).ToArray();

        parts.Should().Equal(requested);
    }

    [Fact]
    public void Intersect_WorldWithEastAntimeridianTouchingWindow_ReturnsSingleUnexpandedPart()
    {
        var requested = new GeographicWindow((120, 180), (50, 60));

        var parts = GeographicWindow.World.Intersect(requested).ToArray();

        parts.Should().Equal(requested);
    }

    [Fact]
    public void Intersect_WorldWithWorld_ReturnsSingleWorldPartWithoutSeamDuplicates()
    {
        var parts = GeographicWindow.World.Intersect(GeographicWindow.World).ToArray();

        parts.Should().Equal(GeographicWindow.World);
    }

    [Fact]
    public void Intersect_WorldWithAntimeridianCrossingWindow_SplitsIntoTwoPositiveWidthParts()
    {
        var crossing = new GeographicWindow((170, 190), (50, 60));

        var parts = GeographicWindow.World.Intersect(crossing).ToArray();

        parts.Should().Equal(
            new GeographicWindow((170, 180), (50, 60)),
            new GeographicWindow((-180, -170), (50, 60)));
    }

    [Fact]
    public void Intersect_WorldWithPointOnAntimeridian_ReturnsSinglePointWithoutOppositeSeam()
    {
        var point = new GeographicWindow((-180, -180), (50, 50));

        var parts = GeographicWindow.World.Intersect(point).ToArray();

        parts.Should().Equal(point);
    }
}
