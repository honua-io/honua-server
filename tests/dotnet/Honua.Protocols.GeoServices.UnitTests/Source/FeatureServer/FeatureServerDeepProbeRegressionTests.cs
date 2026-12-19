// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Attributes;

namespace Honua.Protocols.GeoServices.UnitTests.Source.FeatureServer;

public sealed class FeatureServerDeepProbeRegressionTests
{
    private static readonly GeoServicesGeometry OriginPoint = new() { X = 0, Y = 0 };

    [UnitTheory]
    [InlineData(double.PositiveInfinity, "esrisrunit_meter")]
    [InlineData(double.NaN, "esrisrunit_meter")]
    [InlineData(1e308, "esrisrunit_statutemile")]
    [InlineData(1e308, "esrisrunit_nauticalmile")]
    [InlineData(1e308, "esrisrunit_usnauticalmile")]
    public void BuildSpatialFilter_NonFiniteOrOverflowingDistance_ThrowsArgumentException(
        double distance,
        string units)
    {
        var query = new QueryParameters
        {
            Distance = distance,
            Units = units,
            SpatialRel = "esriSpatialRelIntersects"
        };

        var act = () => GeoServicesSpatialFilterBuilder.BuildSpatialFilter(query, OriginPoint, inputSrid: 4326);

        act.Should().Throw<ArgumentException>();
    }

    [UnitTest]
    public void BuildSpatialFilter_OverflowingLinearUnitFactor_ThrowsArgumentException()
    {
        var query = new QueryParameters
        {
            Distance = 1e308,
            SpatialRel = "esriSpatialRelIntersects"
        };

        var act = () => GeoServicesSpatialFilterBuilder.BuildSpatialFilter(
            query,
            OriginPoint,
            inputSrid: 3857,
            linearMetersPerUnit: 1000.0);

        act.Should().Throw<ArgumentException>();
    }

    [UnitTheory]
    [InlineData("""{"tolerance":1e309,"extent":{"xmin":0,"ymin":0,"xmax":10,"ymax":10}}""")]
    [InlineData("""{"tolerance":1,"extent":{"xmin":-1e309,"ymin":0,"xmax":10,"ymax":10}}""")]
    [InlineData("""{"tolerance":1,"extent":{"xmin":0,"ymin":-1e309,"xmax":10,"ymax":10}}""")]
    [InlineData("""{"tolerance":1,"extent":{"xmin":0,"ymin":0,"xmax":10,"ymax":1e309}}""")]
    [InlineData("""{"tolerance":1,"extent":{"xmin":0,"ymin":0,"ymax":10}}""")]
    [InlineData("""{"tolerance":1e-320,"extent":{"xmin":-1e308,"ymin":-1e308,"xmax":1e308,"ymax":1e308}}""")]
    public void FeatureQuantizerTryParse_NonFiniteOrMissingExtentBounds_ReturnsFalse(string raw)
    {
        var ok = FeatureQuantizer.TryParse(raw, out var transform, out var error);

        ok.Should().BeFalse();
        transform.Should().BeNull();
        error.Should().NotBeNullOrWhiteSpace();
    }
}
