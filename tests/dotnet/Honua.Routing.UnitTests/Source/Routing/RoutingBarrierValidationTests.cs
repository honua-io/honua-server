// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Routing.Features.Routing.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Routing;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class RoutingBarrierValidationTests
{
    [UnitTest]
    public void ValidateComplexity_PointWithNonNumericThirdOrdinate_ReturnsError()
    {
        var barrier = new RouteBarrier(RouteBarrierKind.Point, """{"type":"Point","coordinates":[10,20,"bad"]}""");

        var error = RoutingBarrierValidation.ValidateComplexity([barrier]);

        error.Should().NotBeNull();
        error.Should().Contain("non-finite or non-numeric");
    }

    [UnitTest]
    public void ValidateComplexity_PointWithOverflowingThirdOrdinate_ReturnsError()
    {
        var barrier = new RouteBarrier(RouteBarrierKind.Point, """{"type":"Point","coordinates":[10,20,1e309]}""");

        var error = RoutingBarrierValidation.ValidateComplexity([barrier]);

        error.Should().NotBeNull();
        error.Should().Contain("non-finite or non-numeric");
    }

    [UnitTest]
    public void ValidateComplexity_LineStringWithValid3DCoordinates_ReturnsNull()
    {
        var barrier = new RouteBarrier(
            RouteBarrierKind.Line,
            """{"type":"LineString","coordinates":[[10,20,15.5],[11,21,22.0]]}""");

        var error = RoutingBarrierValidation.ValidateComplexity([barrier]);

        error.Should().BeNull();
    }
}
