// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Models;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GeoServicesFeatureJsonConverterTests
{
    [Fact]
    public void Read_ExplicitNullGeometry_SetsIncludeAndClearGeometry()
    {
        const string json = """{"attributes":{"objectid":1,"name":"cleared"},"geometry":null}""";

        var feature = JsonSerializer.Deserialize(json, FeatureServerJsonContext.Default.GeoServicesFeature);

        feature.Should().NotBeNull();
        feature!.IncludeGeometry.Should().BeTrue();
        feature.Geometry.Should().BeNull();
        feature.ClearGeometry.Should().BeTrue();
    }

    [Fact]
    public void Read_OmittedGeometry_LeavesIncludeAndClearGeometryFalse()
    {
        const string json = """{"attributes":{"objectid":1,"name":"kept"}}""";

        var feature = JsonSerializer.Deserialize(json, FeatureServerJsonContext.Default.GeoServicesFeature);

        feature.Should().NotBeNull();
        feature!.IncludeGeometry.Should().BeFalse();
        feature.Geometry.Should().BeNull();
        feature.ClearGeometry.Should().BeFalse();
    }

    [Fact]
    public void Read_NonNullGeometry_SetsIncludeGeometryWithoutClearGeometry()
    {
        const string json = """{"attributes":{"objectid":1,"name":"moved"},"geometry":{"x":-122.4,"y":37.7}}""";

        var feature = JsonSerializer.Deserialize(json, FeatureServerJsonContext.Default.GeoServicesFeature);

        feature.Should().NotBeNull();
        feature!.IncludeGeometry.Should().BeTrue();
        feature.Geometry.Should().NotBeNull();
        feature.ClearGeometry.Should().BeFalse();
    }
}
