// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.GeoServices.NAServer;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.NAServer;

[Protocol(TestProtocols.NAServer)]
public sealed class NAServerInputFidelityTests
{
    private const string TwoStops = "-157.85,21.30;-157.86,21.31";

    [UnitTest]
    [Operation(Operations.OdCostMatrix)]
    public void BuildOdCostMatrixSolveRequest_DestinationWithoutGeometry_RejectsNamingTheEntry()
    {
        var parameters = Parameters(
            ("origins", "-157.85,21.30"),
            ("destinations", """
                {"features":[
                  {"geometry":{"x":-157.85,"y":21.30}},
                  {"geometry":null},
                  {"geometry":{"x":-157.86,"y":21.31}}
                ]}
                """));

        var act = () => NAServerParameterTranslation.BuildOdCostMatrixSolveRequest(parameters);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*'destinations' entry 1*");
    }

    [UnitTheory]
    [Operation(Operations.Directions)]
    [InlineData("""{"geometries":[{"x":-157.85,"y":21.30},{"x":"a","y":21.31},{"x":-157.86,"y":21.31}]}""")]
    [InlineData("""{"points":[[-157.85,21.30],[-157.86],[-157.86,21.31]]}""")]
    [InlineData("""[[-157.85,21.30],"-157.86,21.31",[-157.86,21.31]]""")]
    public void ParsePoints_EntryWithoutUsableCoordinates_RejectsNamingTheEntry(string stops)
    {
        var act = () => NAServerParameterTranslation.ParsePoints(stops, "stops");

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*'stops' entry 1*");
    }

    [UnitTest]
    [Operation(Operations.LocationAllocation)]
    public void ParseDemandPoints_FeatureWithoutGeometry_RejectsNamingTheEntry()
    {
        const string demand = """
            {"features":[
              {"geometry":{"x":-157.85,"y":21.30},"attributes":{"Weight":2}},
              {"attributes":{"Weight":3}}
            ]}
            """;

        var act = () => NAServerParameterTranslation.ParseDemandPoints(demand);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*'demandPoints' entry 1*");
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void BuildRouteSolveRequest_BarrierFeatureWithoutGeometry_Rejects()
    {
        var parameters = Parameters(
            ("stops", TwoStops),
            ("barriers", """{"features":[{"attributes":{"Name":"closure"}}]}"""));

        var act = () => NAServerParameterTranslation.BuildRouteSolveRequest(parameters);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*'barriers' feature 0 has no geometry*");
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void ParseBarriers_PolygonWithTwoDisjointOuterRingsAndAHole_KeepsBothAreasClosed()
    {
        var parameters = Parameters(("polygonBarriers", """
            {"features":[{"geometry":{"rings":[
              [[0,0],[0,4],[4,4],[4,0],[0,0]],
              [[1,1],[3,1],[3,3],[1,3],[1,1]],
              [[10,10],[10,12],[12,12],[12,10],[10,10]]
            ]}}]}
            """));

        var barrier = NAServerParameterTranslation.ParseBarriers(parameters, NAServerInputCaps.Default).Should().ContainSingle().Subject;

        var areas = new GeoJsonReader().Read<Geometry>(barrier.GeometryGeoJson);
        areas.Should().BeOfType<MultiPolygon>();
        areas.IsValid.Should().BeTrue();
        areas.Intersects(new LineString([new Coordinate(11, 9), new Coordinate(11, 13)])).Should().BeTrue();
        areas.Covers(new Point(2, 2)).Should().BeFalse("the counter-clockwise ring is a hole");
        areas.Area.Should().BeApproximately(16 - 4 + 4, 1e-9);
    }

    [UnitTheory]
    [Operation(Operations.Directions)]
    [InlineData("barriers", """{"x":-157.855,"y":21.305}""", """{"BarrierType":2,"Attr_TravelTime":5}""", "BarrierType")]
    [InlineData("polygonBarriers", """{"rings":[[[0,0],[0,1],[1,1],[1,0],[0,0]]]}""", """{"BarrierType":1,"Attr_TravelTime":2}""", "BarrierType")]
    [InlineData("polylineBarriers", """{"paths":[[[0,0],[1,1]]]}""", """{"BarrierType":0,"Attr_TravelTime":2}""", "Attr_TravelTime")]
    [InlineData("polylineBarriers", """{"paths":[[[0,0],[1,1]]]}""", """{"BarrierType":"scaled"}""", "BarrierType")]
    public void BuildRouteSolveRequest_BarrierThatAdjustsCostInsteadOfClosing_Rejects(
        string parameterName, string geometry, string attributes, string namedInError)
    {
        var parameters = Parameters(
            ("stops", TwoStops),
            (parameterName, $$"""{"features":[{"geometry":{{geometry}},"attributes":{{attributes}}}]}"""));

        var act = () => NAServerParameterTranslation.BuildRouteSolveRequest(parameters);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage($"*{namedInError}*");
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void BuildRouteSolveRequest_RestrictionBarrierWithAdvertisedDefaults_IsAccepted()
    {
        var parameters = Parameters(
            ("stops", TwoStops),
            ("polygonBarriers", """
                {"features":[{"geometry":{"rings":[[[0,0],[0,1],[1,1],[1,0],[0,0]]]},
                  "attributes":{"Name":"flood","BarrierType":0,"Attr_TravelTime":1,"Attr_Kilometers":0}}]}
                """));

        var request = NAServerParameterTranslation.BuildRouteSolveRequest(parameters);

        request.Barriers.Should().ContainSingle();
    }

    private static Dictionary<string, string> Parameters(params (string Key, string Value)[] entries)
        => entries.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase);
}
