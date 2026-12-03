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

        response.Routes.Features.Should().ContainSingle().Subject.Attributes.TotalLength
            .Should().BeApproximately(3.218688, 1e-12, "Total_Length is in the Kilometers distance attribute's unit");
        var direction = response.Directions.Should().ContainSingle().Subject;
        direction.Summary!.TotalLength.Should().BeApproximately(2, 1e-12);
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
        routeLayer!["directionsLengthUnits"]!.GetValue<string>().Should().Be(unit.EsriName);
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
}
