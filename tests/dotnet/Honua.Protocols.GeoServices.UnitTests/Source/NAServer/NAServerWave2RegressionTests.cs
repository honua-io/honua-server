// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.GeoServices.NAServer;
using Honua.Protocols.GeoServices.NAServer.Models;
using Honua.Routing.Features.Routing.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.NAServer;

[Protocol(TestProtocols.NAServer)]
public sealed class NAServerWave2RegressionTests
{
    [UnitTheory]
    [InlineData("102100", 3857)]
    [InlineData("{\"wkid\":102067,\"latestWkid\":5514}", 5514)]
    [InlineData("{\"wkid\":102100,\"latestWkid\":3857}", 3857)]
    public void ParseOutSr_NormalizesWebMercatorAndPrefersLatestWkid(string outSr, int expected)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["outSR"] = outSr,
        };

        NAServerParameterTranslation.ParseOutSr(parameters).Should().Be(expected);
    }

    [UnitTest]
    public void LocationAllocationMetadata_AdvertisesAcceptedProblemType()
    {
        var capabilities = new RoutingProviderCapabilities(SupportsLocationAllocation: true);
        var document = NAServerMetadata.BuildLayerResource(
            "LocationAllocation", capabilities, NetworkDataset.Default, new RoutingConfiguration());

        document.Should().NotBeNull();
        var advertised = document!["problemType"]!.GetValue<string>();
        NAServerParameterTranslation.ParseLocationAllocationProblemType(advertised)
            .Should().Be(LocationAllocationProblemType.MinimizeImpedance);
    }

    [UnitTest]
    public void ResolveAdvertisedTravelMode_ResolvesHashAndOrdinalAndExactName()
    {
        var capabilities = new RoutingProviderCapabilities
        {
            SupportedTravelModes = ["driving", "walking"],
        };
        var hash = NAServerMetadata.TravelModeId("walking");

        NAServerMetadata.ResolveAdvertisedTravelMode("DRIVING", capabilities).Should().Be("driving");
        NAServerMetadata.ResolveAdvertisedTravelMode(hash, capabilities).Should().Be("walking");
        NAServerMetadata.ResolveAdvertisedTravelMode("1", capabilities).Should().Be("driving");
        NAServerMetadata.ResolveAdvertisedTravelMode("2", capabilities).Should().Be("walking");
        NAServerMetadata.ResolveAdvertisedTravelMode("99", capabilities).Should().Be("99");
        NAServerMetadata.ResolveAdvertisedTravelMode("unknown", capabilities).Should().Be("unknown");
    }

    [UnitTest]
    public void ResolveAdvertisedTravelMode_PrefersLiteralModeNameOverOrdinalIndex()
    {
        var capabilities = new RoutingProviderCapabilities
        {
            SupportedTravelModes = ["driving", "1"],
        };

        NAServerMetadata.ResolveAdvertisedTravelMode("1", capabilities).Should().Be("1");
    }

    [UnitTest]
    public void MapOdCostMatrix_StraightLines_SetsLatestWkidAndGeometrySpatialReference()
    {
        var result = new OdCostMatrixSolveResult(
        [
            new OdLine(0, 0, 1, 1.5, 500, """{"type":"LineString","coordinates":[[0,0],[1,1]]}"""),
        ]);

        var response = NAServerResultMapping.MapOdCostMatrix(result, OdLineOutputType.StraightLines, 4326);

        response.OdLines.SpatialReference.Should().NotBeNull();
        response.OdLines.SpatialReference!.Wkid.Should().Be(4326);
        response.OdLines.SpatialReference.LatestWkid.Should().Be(4326);
        response.OdLines.Features.Should().ContainSingle();
        response.OdLines.Features[0].Geometry.Should().NotBeNull();
        response.OdLines.Features[0].Geometry!.SpatialReference.Should().NotBeNull();
        response.OdLines.Features[0].Geometry!.SpatialReference!.Wkid.Should().Be(4326);
        response.OdLines.Features[0].Geometry!.SpatialReference!.LatestWkid.Should().Be(4326);
    }

    [UnitTheory]
    [InlineData("barriers", """{"features":[{"geometry":{"x":1e400,"y":0}}]}""")]
    [InlineData("polylineBarriers", """{"features":[{"geometry":{"paths":[[[1e400,0],[1,1]]]}}]}""")]
    [InlineData("polygonBarriers", """{"features":[{"geometry":{"rings":[[[0,0],[1e400,0],[1,1],[0,0]]]}}]}""")]
    public void ParseBarriers_OverflowingNumericCoordinate_ThrowsParameterException(string parameterName, string json)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [parameterName] = json,
        };

        var act = () => NAServerParameterTranslation.ParseBarriers(parameters, NAServerInputCaps.Default);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>();
    }

    [UnitTheory]
    [InlineData("""{"features":[{"geometry":{"x":0,"y":0},"attributes":{"Weight":-5}}]}""")]
    [InlineData("""{"features":[{"geometry":{"x":0,"y":0},"attributes":{"Weight":-5,"weight":3}}]}""")]
    public void BuildLocationAllocationSolveRequest_NegativeDemandWeight_ThrowsParameterException(string demandPointsJson)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["facilities"] = "0,0",
            ["demandPoints"] = demandPointsJson,
        };

        var act = () => NAServerParameterTranslation.BuildLocationAllocationSolveRequest(parameters, NAServerInputCaps.Default);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*non-negative*");
    }
}
