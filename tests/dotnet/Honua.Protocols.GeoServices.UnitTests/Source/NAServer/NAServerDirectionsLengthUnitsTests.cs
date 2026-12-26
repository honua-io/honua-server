// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.GeoServices.NAServer;
using Honua.Routing.Features.Routing.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.NAServer;

[Protocol(TestProtocols.NAServer)]
public sealed class NAServerDirectionsLengthUnitsTests
{
    [UnitTest]
    [Operation(Operations.Directions)]
    public void MapRoute_DirectionsLengthUnits_ConvertsStepsAndSummaryButNotRouteTotal()
    {
        var result = new RouteSolveResult(
            "{\"type\":\"LineString\",\"coordinates\":[[-157.85,21.30],[-157.86,21.31]]}",
            TotalLengthMeters: 3218.688,
            TotalTimeMinutes: 4,
            Directions: [new RouteDirectionStep("Go", 1609.344, 2, "straight"), new RouteDirectionStep("Arrive", 1609.344, 2, "arrive")]);
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["directionsLengthUnits"] = "esriNAUMiles",
        };

        var response = NAServerResultMapping.MapRoute(result, new NAServerRouteOutput
        {
            OutSrid = 4326,
            IncludeDirections = true,
            DirectionsLengthUnit = NAServerParameterTranslation.ParseDirectionsLengthUnits(parameters),
        });

        response.Routes.LengthUnits.Should().Be(NAServerLengthUnit.NetworkDistance.WireName);
        response.Routes.Features.Should().ContainSingle().Subject.Attributes.TotalLength
            .Should().BeApproximately(3.218688, 1e-12, "Total_Length is in the Kilometers distance attribute's unit");
        var direction = response.Directions.Should().ContainSingle().Subject;
        direction.Summary!.LengthUnits.Should().Be(NAServerLengthUnit.Miles.WireName);
        direction.Summary.TotalLength.Should().BeApproximately(2, 1e-12);
        direction.Features!.Should().OnlyContain(step => Math.Abs(step.Attributes.Length - 1) < 1e-12);
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void ParseDirectionsLengthUnits_DefaultsToTheAdvertisedKilometers()
    {
        var unit = NAServerParameterTranslation.ParseDirectionsLengthUnits(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

        unit.Should().Be(NAServerLengthUnit.Kilometers);
        var routeLayer = NAServerMetadata.BuildLayerResource(
            "Route", new RoutingProviderCapabilities(), NetworkDataset.Default, new RoutingConfiguration());
        routeLayer!["directionsLengthUnits"]!.GetValue<string>().Should().Be(unit.WireName);
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void ParseDirectionsLengthUnits_UnsupportedUnit_Throws()
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["directionsLengthUnits"] = "esriNAUDecimalDegrees",
        };

        var act = () => NAServerParameterTranslation.ParseDirectionsLengthUnits(parameters);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*esriNAUDecimalDegrees*");
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void MapClosestFacilityAndOdCostMatrix_NameKilometersLengthUnits()
    {
        var closestFacility = NAServerResultMapping.MapClosestFacility(
            new ClosestFacilitySolveResult(
            [
                new ClosestFacilityRoute(
                    IncidentId: 0,
                    FacilityId: 0,
                    Rank: 1,
                    RouteGeometryGeoJson: "{\"type\":\"LineString\",\"coordinates\":[[-157.85,21.30],[-157.86,21.31]]}",
                    TotalLengthMeters: 1609.344,
                    TotalTimeMinutes: 3,
                    Directions: [new RouteDirectionStep("Go", 1609.344, 3, "straight")]),
            ]),
            new NAServerRouteOutput
            {
                OutSrid = 4326,
                IncludeDirections = true,
                DirectionsLengthUnit = NAServerLengthUnit.Miles,
            });

        closestFacility.Routes!.LengthUnits.Should().Be(NAServerLengthUnit.Kilometers.WireName);
        closestFacility.Routes.Features.Should().ContainSingle().Subject.Attributes.TotalLength
            .Should().BeApproximately(1.609344, 1e-12);
        closestFacility.Directions.Should().ContainSingle().Subject.Summary!.LengthUnits
            .Should().Be(NAServerLengthUnit.Miles.WireName);

        var odMatrix = NAServerResultMapping.MapOdCostMatrix(
            new OdCostMatrixSolveResult(
                [new OdLine(OriginId: 0, DestinationId: 0, DestinationRank: 1, TotalCostMinutes: 3, TotalLengthMeters: 2500)]),
            OdLineOutputType.NoLines,
            outSrid: 4326);

        odMatrix.OdLines.LengthUnits.Should().Be(NAServerLengthUnit.Kilometers.WireName);
        odMatrix.OdLines.Features.Should().ContainSingle().Subject.Attributes.TotalDistance
            .Should().BeApproximately(2.5, 1e-12);
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void BuildRouteFields_NamesKilometersForTotalLength()
    {
        var fields = NAServerMetadata.BuildRouteFields();

        fields[1]!["name"]!.GetValue<string>().Should().Be("Total_Length");
        fields[1]!["alias"]!.GetValue<string>().Should().Contain("Kilometers");
    }
}
