// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FeatureServerQueryHandlerExtentFallbackTests
{
    [Theory]
    [InlineData("geometry")]
    [InlineData("geometryType")]
    [InlineData("spatialRel")]
    [InlineData("distance")]
    [InlineData("units")]
    [InlineData("nearestCount")]
    [InlineData("returnDistance")]
    public void ShouldBypassQueryResponseCache_WithSpatialParameter_ReturnsTrue(string parameterName)
    {
        var queryParams = parameterName switch
        {
            "geometry" => new QueryParameters { Geometry = "-122,37,-121,38" },
            "geometryType" => new QueryParameters { GeometryType = "esriGeometryEnvelope" },
            "spatialRel" => new QueryParameters { SpatialRel = "esriSpatialRelIntersects" },
            "distance" => new QueryParameters { Distance = 100 },
            "units" => new QueryParameters { Units = "esriSRUnit_Meter" },
            "nearestCount" => new QueryParameters { NearestCount = 5 },
            "returnDistance" => new QueryParameters { ReturnDistance = true },
            _ => new QueryParameters()
        };

        FeatureServerQueryHandler.ShouldBypassQueryResponseCache(queryParams).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("sde.default", false)]
    [InlineData("SDE.DEFAULT", false)]
    [InlineData("DEFAULT", true)]
    [InlineData("owner.branch", true)]
    public void ShouldBypassQueryResponseCache_WithGdbVersion_MatchesDefaultVersion(string? gdbVersion, bool expected)
    {
        FeatureServerQueryHandler.ShouldBypassQueryResponseCache(new QueryParameters { GdbVersion = gdbVersion })
            .Should().Be(expected);
    }
}
