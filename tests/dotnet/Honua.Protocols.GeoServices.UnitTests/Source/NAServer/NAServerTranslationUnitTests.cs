// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.GeoServices.NAServer;
using Honua.Protocols.GeoServices.NAServer.Models;
using Honua.Routing.Features.Routing.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.NAServer;

[Protocol(TestProtocols.NAServer)]
public sealed class NAServerTranslationUnitTests
{
    [UnitTest]
    [Operation(Operations.ServiceArea)]
    public void ParseBreaks_CommaDelimited_ReturnsAscendingDistinctPositiveValues()
    {
        var breaks = NAServerParameterTranslation.ParseBreaks("10,5,5,0,-3,15");

        breaks.Should().Equal(5d, 10d, 15d);
    }

    [UnitTest]
    [Operation(Operations.ServiceArea)]
    public void ParseTravelDirection_EsriTokensAndNumbers_MapToEnum()
    {
        NAServerParameterTranslation.ParseTravelDirection("esriNATravelDirectionToFacility")
            .Should().Be(ServiceAreaTravelDirection.ToFacility);
        NAServerParameterTranslation.ParseTravelDirection("1")
            .Should().Be(ServiceAreaTravelDirection.ToFacility);
        NAServerParameterTranslation.ParseTravelDirection("esriNATravelDirectionFromFacility")
            .Should().Be(ServiceAreaTravelDirection.FromFacility);
        NAServerParameterTranslation.ParseTravelDirection(null)
            .Should().Be(ServiceAreaTravelDirection.FromFacility);
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void ParsePoints_DelimitedList_ReturnsOrderedRoutePoints()
    {
        var points = NAServerParameterTranslation.ParsePoints("-157.85,21.3; -157.86,21.31", "stops");

        points.Should().HaveCount(2);
        points[0].Lon.Should().BeApproximately(-157.85, 1e-9);
        points[0].Lat.Should().BeApproximately(21.3, 1e-9);
        points[1].Lon.Should().BeApproximately(-157.86, 1e-9);
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void ParsePoints_EsriFeatureSet_ReadsGeometryXy()
    {
        const string featureSet = """
        {
          "spatialReference": { "wkid": 4326 },
          "features": [
            { "geometry": { "x": -157.85, "y": 21.30 } },
            { "geometry": { "x": -157.86, "y": 21.31 } }
          ]
        }
        """;

        var points = NAServerParameterTranslation.ParsePoints(featureSet, "stops");

        points.Should().HaveCount(2);
        points[0].Lon.Should().BeApproximately(-157.85, 1e-9);
        points[1].Lat.Should().BeApproximately(21.31, 1e-9);
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void BuildRouteSolveRequest_SingleStop_Throws()
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["stops"] = "-157.85,21.30",
        };

        var act = () => NAServerParameterTranslation.BuildRouteSolveRequest(parameters);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>();
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void MapRoute_LineStringResult_ProducesEsriPathsAndAttributesInAdvertisedKilometers()
    {
        var result = new RouteSolveResult(
            "{\"type\":\"LineString\",\"coordinates\":[[-157.85,21.30],[-157.86,21.31]]}",
            TotalLengthMeters: 1234.5,
            TotalTimeMinutes: 6.7,
            Directions: [new RouteDirectionStep("Go", 1234.5, 6.7, "straight")]);

        var response = NAServerResultMapping.MapRoute(result, new NAServerRouteOutput { OutSrid = 4326, IncludeDirections = true });

        var feature = response.Routes.Features.Should().ContainSingle().Subject;
        feature.Geometry!.Paths.Should().HaveCount(1);
        feature.Geometry.Paths[0].Should().HaveCount(2);
        feature.Geometry.Paths[0][0].Should().Equal(-157.85, 21.30);
        feature.Attributes.TotalLength.Should().BeApproximately(1.2345, 1e-12);
        feature.Attributes.TotalTravelTime.Should().Be(6.7);
        feature.Geometry.SpatialReference!.Wkid.Should().Be(4326);
        response.Directions.Should().ContainSingle();
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void MapRoute_Directions_NameTheirRouteAndSummarizeIt()
    {
        // A three-vertex route whose extent is xmin -157.86, ymin 21.29, xmax -157.84,
        // ymax 21.31 (read off the coordinates below), with totals 2500 m / 9.5 min, reported in kilometres.
        var result = new RouteSolveResult(
            "{\"type\":\"LineString\",\"coordinates\":[[-157.85,21.30],[-157.86,21.31],[-157.84,21.29]]}",
            TotalLengthMeters: 2500,
            TotalTimeMinutes: 9.5,
            Directions:
            [
                new RouteDirectionStep("Depart", 0, 0, "depart"),
                new RouteDirectionStep("Travel", 2500, 9.5, "straight"),
            ]);

        var response = NAServerResultMapping.MapRoute(result, new NAServerRouteOutput { OutSrid = 4326, IncludeDirections = true });
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(
            response, NAServerJsonContext.Default.NAServerRouteSolveResponse));
        var root = document.RootElement;

        var direction = root.GetProperty("directions").EnumerateArray().Should().ContainSingle().Subject;
        direction.GetProperty("routeId").GetInt32().Should().Be(1);
        direction.GetProperty("routeName").GetString().Should().Be("Route 1");
        var summary = direction.GetProperty("summary");
        summary.GetProperty("totalLength").GetDouble().Should().Be(2.5);
        summary.GetProperty("totalTime").GetDouble().Should().Be(9.5);
        summary.GetProperty("totalDriveTime").GetDouble().Should().Be(9.5);
        var envelope = summary.GetProperty("envelope");
        envelope.GetProperty("xmin").GetDouble().Should().Be(-157.86);
        envelope.GetProperty("ymin").GetDouble().Should().Be(21.29);
        envelope.GetProperty("xmax").GetDouble().Should().Be(-157.84);
        envelope.GetProperty("ymax").GetDouble().Should().Be(21.31);
        envelope.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(4326);
        direction.GetProperty("features").EnumerateArray()
            .Select(static step => step.GetProperty("attributes").GetProperty("text").GetString())
            .Should().Equal("Depart", "Travel");

        // Pair routes and directions the way the ArcGIS Maps SDK for JavaScript does
        // (rest/route: route results keyed by the route feature's attributes.Name, each
        // directions entry attached by its routeName). One solved route must yield exactly
        // one route result carrying both the route and its directions.
        var routeResults = PairLikeJsSdk(
            root.GetProperty("routes").GetProperty("features"),
            root.GetProperty("directions"));
        var paired = routeResults.Should().ContainSingle().Subject;
        paired.HasRoute.Should().BeTrue();
        paired.HasDirections.Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void MapClosestFacility_Directions_OneNamedSetPerRoute()
    {
        // Two ranked routes with distinct steps must produce two direction sets, each
        // named after its own route, not one unnamed set holding both routes' steps.
        var result = new ClosestFacilitySolveResult(
        [
            new ClosestFacilityRoute(0, 1, 1, "{\"type\":\"LineString\",\"coordinates\":[[0,0],[1,2]]}", 100, 2,
                [new RouteDirectionStep("to facility 2", 100, 2, "straight")]),
            new ClosestFacilityRoute(0, 0, 2, "{\"type\":\"LineString\",\"coordinates\":[[0,0],[-3,4]]}", 300, 6,
                [new RouteDirectionStep("to facility 1 a", 150, 3, "straight"), new RouteDirectionStep("to facility 1 b", 150, 3, "arrive")]),
        ]);

        var response = NAServerResultMapping.MapClosestFacility(result, new NAServerRouteOutput { OutSrid = 4326, IncludeDirections = true });
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(
            response, NAServerJsonContext.Default.NAServerClosestFacilityResponse));
        var root = document.RootElement;

        var directions = root.GetProperty("directions").EnumerateArray().ToArray();
        directions.Should().HaveCount(2);

        directions[0].GetProperty("routeId").GetInt32().Should().Be(1);
        directions[0].GetProperty("routeName").GetString().Should().Be("Incident 1 - Facility 2");
        directions[0].GetProperty("summary").GetProperty("totalLength").GetDouble().Should().Be(0.1);
        directions[0].GetProperty("summary").GetProperty("totalTime").GetDouble().Should().Be(2);
        directions[0].GetProperty("summary").GetProperty("envelope").GetProperty("xmax").GetDouble().Should().Be(1);
        directions[0].GetProperty("summary").GetProperty("envelope").GetProperty("ymax").GetDouble().Should().Be(2);
        directions[0].GetProperty("features").GetArrayLength().Should().Be(1);

        directions[1].GetProperty("routeId").GetInt32().Should().Be(2);
        directions[1].GetProperty("routeName").GetString().Should().Be("Incident 1 - Facility 1");
        directions[1].GetProperty("summary").GetProperty("totalLength").GetDouble().Should().Be(0.3);
        directions[1].GetProperty("summary").GetProperty("totalTime").GetDouble().Should().Be(6);
        directions[1].GetProperty("summary").GetProperty("envelope").GetProperty("xmin").GetDouble().Should().Be(-3);
        directions[1].GetProperty("summary").GetProperty("envelope").GetProperty("ymax").GetDouble().Should().Be(4);
        directions[1].GetProperty("features").GetArrayLength().Should().Be(2);

        var routeNames = root.GetProperty("routes").GetProperty("features").EnumerateArray()
            .Select(static feature => feature.GetProperty("attributes").GetProperty("Name").GetString())
            .ToArray();
        directions.Select(static direction => direction.GetProperty("routeName").GetString())
            .Should().Equal(routeNames);
    }

    private static List<(string? Name, bool HasRoute, bool HasDirections)> PairLikeJsSdk(
        JsonElement routeFeatures,
        JsonElement directions)
    {
        var results = new List<(string? Name, bool HasRoute, bool HasDirections)>();
        foreach (var feature in routeFeatures.EnumerateArray())
        {
            results.Add((feature.GetProperty("attributes").GetProperty("Name").GetString(), true, false));
        }

        foreach (var direction in directions.EnumerateArray())
        {
            var routeName = direction.TryGetProperty("routeName", out var name) ? name.GetString() : null;
            var index = results.FindIndex(result => result.Name == routeName);
            if (index < 0)
            {
                results.Add((routeName, false, true));
            }
            else
            {
                results[index] = results[index] with { HasDirections = true };
            }
        }

        return results;
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void MapRoute_UnsolvedResult_EmitsNoSolveMessageAndEmptyRoutes()
    {
        // An empty geometry => Solved=false. The mapper must surface the no-solve
        // path: empty route features plus an informational message (not a route).
        var unsolved = new RouteSolveResult(string.Empty, 0, 0, []);

        var response = NAServerResultMapping.MapRoute(
            unsolved, new NAServerRouteOutput { OutSrid = 4326, IncludeDirections = true });

        response.Routes.Features.Should().BeEmpty();
        response.Messages.Should().NotBeNull();
        response.Messages.Should().ContainSingle();
        response.Messages![0].Description.Should().Contain("No route");
        response.Directions.Should().BeEmpty();
    }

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

    [UnitTest]
    [Operation(Operations.Directions)]
    public void BuildRouteSolveRequest_TooManyStops_Throws()
    {
        // Two stops over a cap of 1 must be rejected (DoS guard).
        var caps = new NAServerInputCaps(MaxStops: 1, MaxFacilities: 10, MaxBreaks: 10, MaxBarriers: 10);
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["stops"] = "-157.85,21.30;-157.86,21.31;-157.87,21.32",
        };

        var act = () => NAServerParameterTranslation.BuildRouteSolveRequest(parameters, caps);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*exceeds the maximum*");
    }

    [UnitTest]
    [Operation(Operations.ServiceArea)]
    public void BuildServiceAreaSolveRequest_TooManyBreaks_Throws()
    {
        var caps = new NAServerInputCaps(MaxStops: 10, MaxFacilities: 10, MaxBreaks: 2, MaxBarriers: 10);
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["facilities"] = "-157.85,21.30",
            ["defaultBreaks"] = "5,10,15",
        };

        var act = () => NAServerParameterTranslation.BuildServiceAreaSolveRequest(parameters, caps);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*exceeds the maximum*");
    }

    [UnitTest]
    [Operation(Operations.ServiceArea)]
    public void BuildServiceAreaSolveRequest_TooManyFacilities_Throws()
    {
        var caps = new NAServerInputCaps(MaxStops: 10, MaxFacilities: 1, MaxBreaks: 10, MaxBarriers: 10);
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["facilities"] = "-157.85,21.30;-157.86,21.31",
            ["defaultBreaks"] = "5",
        };

        var act = () => NAServerParameterTranslation.BuildServiceAreaSolveRequest(parameters, caps);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*exceeds the maximum*");
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void BuildRouteSolveRequest_InSrFallsBackToOutSr()
    {
        // outSR=3857, no inSR => InSrid mirrors OutSrid (3857).
        var parametersNoInSr = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["stops"] = "0,0;100,100",
            ["outSR"] = "3857",
        };
        var requestNoInSr = NAServerParameterTranslation.BuildRouteSolveRequest(parametersNoInSr);
        requestNoInSr.OutSrid.Should().Be(3857);
        requestNoInSr.InSrid.Should().Be(3857);

        // Explicit inSR overrides the fallback.
        var parametersWithInSr = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["stops"] = "0,0;1,1",
            ["outSR"] = "3857",
            ["inSR"] = "4326",
        };
        var requestWithInSr = NAServerParameterTranslation.BuildRouteSolveRequest(parametersWithInSr);
        requestWithInSr.OutSrid.Should().Be(3857);
        requestWithInSr.InSrid.Should().Be(4326);
    }

    // Lon/lat (0,0) and (0.01,0.01) projected to EPSG:3857 with the spherical Mercator
    // formulas x = R*lon, y = R*ln(tan(pi/4 + lat/2)), R = 6378137.
    private const string WebMercatorFeatureSet = """
        {
          "spatialReference": { "wkid": 102100, "latestWkid": 3857 },
          "features": [
            { "geometry": { "x": 0.0, "y": 0.0 } },
            { "geometry": { "x": 1113.1949079327358, "y": 1113.1949135842704 } }
          ]
        }
        """;

    private static Dictionary<string, string> Parameters(params (string Key, string Value)[] values)
        => values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

    [UnitTest]
    [Operation(Operations.Directions)]
    public void BuildRouteSolveRequest_StopsFeatureSetSpatialReference_IsTheInputSrid()
    {
        // No inSR: the FeatureSet declaration, not the WGS84 outSR default, describes the ordinates.
        var request = NAServerParameterTranslation.BuildRouteSolveRequest(Parameters(("stops", WebMercatorFeatureSet)));

        request.InSrid.Should().Be(3857, "Web Mercator alias 102100 resolves to EPSG:3857");
        request.OutSrid.Should().Be(4326);
        request.Stops.Should().HaveCount(2);
        request.Stops[1].Lon.Should().Be(1113.1949079327358);
        request.Stops[1].Lat.Should().Be(1113.1949135842704);
    }

    [UnitTest]
    [Operation(Operations.ClosestFacility)]
    public void BuildClosestFacilitySolveRequest_GeometryLevelSpatialReference_AppliesToUndeclaredInputs()
    {
        const string incidents = """
            { "features": [ { "geometry": { "x": 1113.1949079327358, "y": 0.0, "spatialReference": { "wkid": 3857 } } } ] }
            """;

        var request = NAServerParameterTranslation.BuildClosestFacilitySolveRequest(
            Parameters(("incidents", incidents), ("facilities", "0,0;2226.3898158654715,0")));

        request.InSrid.Should().Be(3857);
        request.Facilities[1].Lon.Should().Be(2226.3898158654715);
    }

    [UnitTest]
    [Operation(Operations.OdCostMatrix)]
    public void BuildOdCostMatrixSolveRequest_FeatureSetSpatialReference_IsTheInputSrid()
    {
        const string nztm = """
            { "spatialReference": { "wkid": 2193 }, "features": [ { "geometry": { "x": 1748735.5, "y": 5427916.0 } } ] }
            """;

        var request = NAServerParameterTranslation.BuildOdCostMatrixSolveRequest(
            Parameters(("origins", nztm), ("destinations", nztm), ("outSR", "4326")));

        request.InSrid.Should().Be(2193);
        request.Origins[0].Lon.Should().Be(1748735.5);
    }

    [UnitTest]
    [Operation(Operations.ServiceArea)]
    public void BuildServiceAreaSolveRequest_FeatureSetSpatialReference_IsTheInputSrid()
    {
        var request = NAServerParameterTranslation.BuildServiceAreaSolveRequest(
            Parameters(("facilities", WebMercatorFeatureSet), ("defaultBreaks", "5")));

        request.InSrid.Should().Be(3857);
    }

    [UnitTest]
    [Operation(Operations.LocationAllocation)]
    public void BuildLocationAllocationSolveRequest_DemandPointsSpatialReference_IsTheInputSrid()
    {
        var request = NAServerParameterTranslation.BuildLocationAllocationSolveRequest(
            Parameters(("facilities", "0,0"), ("demandPoints", WebMercatorFeatureSet)));

        request.InSrid.Should().Be(3857);
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void BuildRouteSolveRequest_MatchingInSrAlias_IsAcceptedAndNormalized()
    {
        NAServerParameterTranslation.BuildRouteSolveRequest(
                Parameters(("stops", WebMercatorFeatureSet), ("inSR", "3857")))
            .InSrid.Should().Be(3857);
        NAServerParameterTranslation.BuildRouteSolveRequest(
                Parameters(("stops", "0,0;1113.19,1113.19"), ("inSR", "{\"wkid\":102100,\"latestWkid\":3857}")))
            .InSrid.Should().Be(3857);
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void BuildRouteSolveRequest_InSrConflictsWithFeatureSetSpatialReference_Throws()
    {
        var act = () => NAServerParameterTranslation.BuildRouteSolveRequest(
            Parameters(("stops", WebMercatorFeatureSet), ("inSR", "4326")));

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*'inSR' 4326 conflicts with spatial reference 3857 declared by 'stops'*");
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void BuildRouteSolveRequest_BarrierSpatialReferenceDiffersFromStops_Throws()
    {
        const string wgs84Barriers = """
            { "spatialReference": { "wkid": 4326 }, "features": [ { "geometry": { "x": 0.005, "y": 0.005 } } ] }
            """;

        var act = () => NAServerParameterTranslation.BuildRouteSolveRequest(
            Parameters(("stops", WebMercatorFeatureSet), ("barriers", wgs84Barriers)));

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*'barriers' declares spatial reference 4326 but 'stops' declares 3857*");
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void BuildRouteSolveRequest_SpatialReferenceWithoutWkid_Throws()
    {
        const string wktOnly = """
            { "spatialReference": { "wkt": "PROJCS[\"custom\"]" }, "features": [ { "geometry": { "x": 0, "y": 0 } }, { "geometry": { "x": 1, "y": 1 } } ] }
            """;

        var act = () => NAServerParameterTranslation.BuildRouteSolveRequest(Parameters(("stops", wktOnly)));

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*'stops' spatialReference must carry a positive 'wkid' or 'latestWkid'*");
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void BuildRouteSolveRequest_ParameterTheOperationIgnores_DoesNotDeclareTheInputSrid()
    {
        // A route solve consumes stops and barriers only; a stray facilities FeatureSet must neither
        // reinterpret the stops nor turn the valid request into a conflict.
        var request = NAServerParameterTranslation.BuildRouteSolveRequest(
            Parameters(("stops", "-157.85,21.30;-157.86,21.31"), ("facilities", WebMercatorFeatureSet)));

        request.InSrid.Should().Be(4326);
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void BuildRouteSolveRequest_LegacyWkidWithLatestWkid_UsesLatestWkid()
    {
        // Esri pairs a legacy identifier with its EPSG successor (S-JTSK Krovak East North: 102067 -> 5514);
        // PostGIS only knows the EPSG code.
        const string krovak = """
            { "spatialReference": { "wkid": 102067, "latestWkid": 5514 }, "features": [ { "geometry": { "x": -742000.0, "y": -1043000.0 } }, { "geometry": { "x": -741000.0, "y": -1042000.0 } } ] }
            """;

        NAServerParameterTranslation.BuildRouteSolveRequest(Parameters(("stops", krovak)))
            .InSrid.Should().Be(5514);
        NAServerParameterTranslation.BuildRouteSolveRequest(
                Parameters(("stops", krovak), ("inSR", "{\"wkid\":102067,\"latestWkid\":5514}")))
            .InSrid.Should().Be(5514, "the same reference sent as inSR agrees with the declaration");
    }

    [UnitTest]
    [Operation(Operations.ServiceArea)]
    public void MapServiceArea_GeoJsonCcwOuterRing_IsNormalizedToClockwiseForEsri()
    {
        // GeoJSON outer rings are CCW (RFC 7946). Esri expects CW outer rings, so
        // the mapper must reverse this ring's winding. The unit square below is
        // wound counter-clockwise (positive signed area).
        const string ccwPolygon =
            "{\"type\":\"Polygon\",\"coordinates\":[[[0,0],[1,0],[1,1],[0,1],[0,0]]]}";
        var result = new ServiceAreaSolveResult(
        [
            new ServiceAreaPolygon(FacilityId: 0, FromBreak: 0, ToBreak: 5, ccwPolygon),
        ]);

        var response = NAServerResultMapping.MapServiceArea(result, outSrid: 4326);

        var ring = response.SaPolygons.Features[0].Geometry!.Rings[0];
        ring.Should().HaveCount(5);

        // Signed shoelace area must be negative (clockwise) after normalization.
        var area = 0.0;
        for (var i = 0; i < ring.Length - 1; i++)
        {
            area += (ring[i][0] * ring[i + 1][1]) - (ring[i + 1][0] * ring[i][1]);
        }

        area.Should().BeLessThan(0, "Esri outer rings must be clockwise");
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void ParseTravelMode_BareToken_ReturnsToken()
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["travelMode"] = " walking ",
        };

        NAServerParameterTranslation.ParseTravelMode(parameters).Should().Be("walking");
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void ParseTravelMode_EsriObject_UsesName()
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["travelMode"] = """{ "name": "Driving Time", "type": "AUTOMOBILE" }""",
        };

        NAServerParameterTranslation.ParseTravelMode(parameters).Should().Be("Driving Time");
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void ParseTravelMode_Absent_ReturnsNull()
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        NAServerParameterTranslation.ParseTravelMode(parameters).Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void ParseBarriers_PointFeatureSet_ProducesPointGeoJson()
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["barriers"] = """
            { "features": [ { "geometry": { "x": -157.85, "y": 21.30 } } ] }
            """,
        };

        var barriers = NAServerParameterTranslation.ParseBarriers(parameters, NAServerInputCaps.Default);

        barriers.Should().ContainSingle();
        barriers[0].Kind.Should().Be(RouteBarrierKind.Point);
        barriers[0].GeometryGeoJson.Should().Contain("\"type\":\"Point\"");
        barriers[0].GeometryGeoJson.Should().Contain("-157.85");
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void ParseBarriers_PolylineAndPolygon_ProduceLineAndPolygonGeoJson()
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["polylineBarriers"] = """
            { "features": [ { "geometry": { "paths": [ [ [0,0], [1,1] ] ] } } ] }
            """,
            ["polygonBarriers"] = """
            { "features": [ { "geometry": { "rings": [ [ [0,0], [1,0], [1,1], [0,0] ] ] } } ] }
            """,
        };

        var barriers = NAServerParameterTranslation.ParseBarriers(parameters, NAServerInputCaps.Default);

        barriers.Should().HaveCount(2);
        var line = barriers.Should().ContainSingle(b => b.Kind == RouteBarrierKind.Line).Subject;
        line.GeometryGeoJson.Should().Contain("\"type\":\"MultiLineString\"");
        var polygon = barriers.Should().ContainSingle(b => b.Kind == RouteBarrierKind.Polygon).Subject;
        polygon.GeometryGeoJson.Should().Contain("\"type\":\"Polygon\"");
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void ParseBarriers_OverCap_Throws()
    {
        var caps = new NAServerInputCaps(MaxStops: 10, MaxFacilities: 10, MaxBreaks: 10, MaxBarriers: 1);
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["barriers"] = """
            { "features": [
                { "geometry": { "x": 0, "y": 0 } },
                { "geometry": { "x": 1, "y": 1 } }
            ] }
            """,
        };

        var act = () => NAServerParameterTranslation.ParseBarriers(parameters, caps);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*exceeds the maximum*");
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void BuildRouteSolveRequest_ThreadsBarriersAndTravelMode()
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["stops"] = "-157.85,21.30;-157.86,21.31",
            ["travelMode"] = "driving",
            ["barriers"] = """{ "features": [ { "geometry": { "x": -157.855, "y": 21.305 } } ] }""",
        };

        var request = NAServerParameterTranslation.BuildRouteSolveRequest(parameters);

        request.TravelMode.Should().Be("driving");
        request.Barriers.Should().ContainSingle();
        request.Barriers[0].Kind.Should().Be(RouteBarrierKind.Point);
    }

    [UnitTest]
    [Operation(Operations.ClosestFacility)]
    public void BuildClosestFacilitySolveRequest_ParsesIncidentsFacilitiesTargetCountDirection()
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["incidents"] = "-157.85,21.30;-157.86,21.31",
            ["facilities"] = "-157.90,21.40",
            ["defaultTargetFacilityCount"] = "3",
            ["travelDirection"] = "esriNATravelDirectionFromFacility",
            ["defaultCutoff"] = "15",
        };

        var request = NAServerParameterTranslation.BuildClosestFacilitySolveRequest(parameters);

        request.Incidents.Should().HaveCount(2);
        request.Facilities.Should().ContainSingle();
        request.DefaultTargetFacilityCount.Should().Be(3);
        request.Direction.Should().Be(ClosestFacilityTravelDirection.FromFacility);
        request.Cutoff.Should().Be(15);
    }

    [UnitTest]
    [Operation(Operations.ClosestFacility)]
    public void BuildClosestFacilitySolveRequest_NoFacilities_Throws()
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["incidents"] = "-157.85,21.30",
        };

        var act = () => NAServerParameterTranslation.BuildClosestFacilitySolveRequest(parameters);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>();
    }

    [UnitTest]
    [Operation(Operations.ClosestFacility)]
    public void MapClosestFacility_RanksRoutesAndUses1BasedIds()
    {
        var result = new ClosestFacilitySolveResult(
        [
            new ClosestFacilityRoute(
                IncidentId: 0,
                FacilityId: 2,
                Rank: 1,
                RouteGeometryGeoJson: "{\"type\":\"LineString\",\"coordinates\":[[-157.85,21.30],[-157.86,21.31]]}",
                TotalLengthMeters: 1500,
                TotalTimeMinutes: 5,
                Directions: [new RouteDirectionStep("go", 1500, 5, "straight")]),
        ]);

        var response = NAServerResultMapping.MapClosestFacility(result, new NAServerRouteOutput { OutSrid = 4326, IncludeDirections = true });

        var feature = response.Routes!.Features.Should().ContainSingle().Subject;
        feature.Attributes.IncidentId.Should().Be(1);
        feature.Attributes.FacilityId.Should().Be(3);
        feature.Attributes.FacilityRank.Should().Be(1);
        feature.Geometry!.Paths.Should().HaveCount(1);
        response.Directions.Should().NotBeEmpty();
    }

    [UnitTest]
    [Operation(Operations.OdCostMatrix)]
    public void BuildOdCostMatrixSolveRequest_ParsesOriginsDestinationsCutoffTargetCount()
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["origins"] = "-157.85,21.30;-157.86,21.31",
            ["destinations"] = "-157.90,21.40;-157.91,21.41",
            ["defaultCutoff"] = "30",
            ["defaultTargetDestinationCount"] = "1",
        };

        var request = NAServerParameterTranslation.BuildOdCostMatrixSolveRequest(parameters);

        request.Origins.Should().HaveCount(2);
        request.Destinations.Should().HaveCount(2);
        request.Cutoff.Should().Be(30);
        request.DestinationCount.Should().Be(1);
        request.OutputType.Should().Be(OdLineOutputType.NoLines);
    }

    [UnitTest]
    [Operation(Operations.OdCostMatrix)]
    public void BuildOdCostMatrixSolveRequest_StraightLines_ModelsCanonicalOutputType()
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["origins"] = "-157.85,21.30",
            ["destinations"] = "-157.90,21.40",
            ["outputType"] = "esriNAODOutputStraightLines",
            ["outSR"] = "3857",
        };

        var request = NAServerParameterTranslation.BuildOdCostMatrixSolveRequest(parameters);

        request.OutputType.Should().Be(OdLineOutputType.StraightLines);
        request.OutSrid.Should().Be(3857);
    }

    [UnitTest]
    [Operation(Operations.OdCostMatrix)]
    public void BuildOdCostMatrixSolveRequest_UnsupportedOutputType_Throws()
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["origins"] = "-157.85,21.30",
            ["destinations"] = "-157.90,21.40",
            ["outputType"] = "esriNAODOutputTrueShape",
        };

        var act = () => NAServerParameterTranslation.BuildOdCostMatrixSolveRequest(parameters);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*outputType*");
    }

    [UnitTest]
    [Operation(Operations.OdCostMatrix)]
    public void MapOdCostMatrix_ProducesRankedLinesWith1BasedIds()
    {
        var result = new OdCostMatrixSolveResult(
        [
            new OdLine(OriginId: 0, DestinationId: 1, DestinationRank: 1, TotalCostMinutes: 4.2, TotalLengthMeters: 0),
            new OdLine(OriginId: 0, DestinationId: 0, DestinationRank: 2, TotalCostMinutes: 9.9, TotalLengthMeters: 0),
        ]);

        var response = NAServerResultMapping.MapOdCostMatrix(result, OdLineOutputType.NoLines, outSrid: 4326);

        response.OdLines.Features.Should().HaveCount(2);
        response.OdLines.Features[0].Attributes.OriginId.Should().Be(1);
        response.OdLines.Features[0].Attributes.DestinationId.Should().Be(2);
        response.OdLines.Features[0].Attributes.DestinationRank.Should().Be(1);
        response.OdLines.Features[0].Attributes.TotalTime.Should().Be(4.2);
        response.OdLines.GeometryType.Should().BeNull();
        response.OdLines.SpatialReference.Should().BeNull();
        response.OdLines.Features.Should().OnlyContain(feature => feature.Geometry == null);
    }

    [UnitTest]
    [Operation(Operations.OdCostMatrix)]
    public void MapOdCostMatrix_StraightLines_ProducesPolylineGeometryAndSpatialReference()
    {
        var result = new OdCostMatrixSolveResult(
        [
            new OdLine(
                OriginId: 0,
                DestinationId: 0,
                DestinationRank: 1,
                TotalCostMinutes: 4.2,
                TotalLengthMeters: 100,
                GeometryGeoJson: """{"type":"LineString","coordinates":[[0,0],[1000,1000]]}"""),
        ]);

        var response = NAServerResultMapping.MapOdCostMatrix(
            result, OdLineOutputType.StraightLines, outSrid: 3857);

        response.OdLines.GeometryType.Should().Be("esriGeometryPolyline");
        response.OdLines.SpatialReference.Should().NotBeNull();
        response.OdLines.SpatialReference!.Wkid.Should().Be(3857);
        response.OdLines.Features.Should().ContainSingle();
        var path = response.OdLines.Features[0].Geometry!.Paths[0];
        path.Should().HaveCount(2);
        path[0][0].Should().Be(0);
        path[0][1].Should().Be(0);
        path[1][0].Should().Be(1000);
        path[1][1].Should().Be(1000);
        response.OdLines.Features[0].Attributes.TotalDistance.Should().Be(0.1, "Total_Distance is in kilometres");
    }

    [UnitTest]
    [Operation(Operations.LocationAllocation)]
    public void ParseLocationAllocationProblemType_KnownAndUnknown()
    {
        NAServerParameterTranslation.ParseLocationAllocationProblemType("esriMFPMinimizeImpedance")
            .Should().Be(LocationAllocationProblemType.MinimizeImpedance);
        NAServerParameterTranslation.ParseLocationAllocationProblemType("esriMFPMaximizeCoverage")
            .Should().Be(LocationAllocationProblemType.MaximizeCoverage);
        NAServerParameterTranslation.ParseLocationAllocationProblemType("esriMFPMinimizeFacilities")
            .Should().Be(LocationAllocationProblemType.MinimizeFacilities);
        NAServerParameterTranslation.ParseLocationAllocationProblemType("Minimize Facilities")
            .Should().Be(LocationAllocationProblemType.MinimizeFacilities);

        var act = () => NAServerParameterTranslation.ParseLocationAllocationProblemType("esriMFPTargetMarketShare");
        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>();
    }

    [UnitTest]
    [Operation(Operations.LocationAllocation)]
    public void BuildLocationAllocationSolveRequest_MinimizeFacilitiesWithoutCutoff_ThrowsPreciseError()
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["facilities"] = "-157.85,21.30",
            ["demandPoints"] = "-157.86,21.31",
            ["problemType"] = "esriMFPMinimizeFacilities",
        };

        var act = () => NAServerParameterTranslation.BuildLocationAllocationSolveRequest(parameters);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*requires 'impedanceCutoff' or 'defaultCutoff'*");
    }

    [UnitTest]
    [Operation(Operations.LocationAllocation)]
    public void ParseDemandPoints_FeatureSetWithWeights_ReadsWeightDefaultingToOne()
    {
        const string featureSet = """
        { "features": [
            { "geometry": { "x": -157.85, "y": 21.30 }, "attributes": { "Weight": 7 } },
            { "geometry": { "x": -157.86, "y": 21.31 } }
        ] }
        """;

        var demand = NAServerParameterTranslation.ParseDemandPoints(featureSet);

        demand.Should().HaveCount(2);
        demand[0].Weight.Should().Be(7);
        demand[1].Weight.Should().Be(1);
    }

    [UnitTest]
    [Operation(Operations.LocationAllocation)]
    public void MapLocationAllocation_EmitsChosenFacilitiesAndAllocations()
    {
        var result = new LocationAllocationSolveResult(
            ChosenFacilityIds: [1],
            Allocations:
            [
                new DemandAllocation(DemandPointId: 0, AllocatedFacilityId: 1, Weight: 3, ImpedanceMinutes: 4),
                new DemandAllocation(DemandPointId: 1, AllocatedFacilityId: -1, Weight: 2, ImpedanceMinutes: double.PositiveInfinity),
            ],
            TotalWeightedImpedance: 12,
            TotalWeightCovered: 3);

        var response = NAServerResultMapping.MapLocationAllocation(result);

        var facility = response.Facilities.Features.Should().ContainSingle().Subject;
        facility.Attributes.FacilityId.Should().Be(2); // 1-based
        facility.Attributes.DemandWeight.Should().Be(3);

        response.DemandPoints.Features.Should().HaveCount(2);
        response.DemandPoints.Features[0].Attributes.FacilityId.Should().Be(2);
        response.DemandPoints.Features[0].Attributes.AllocatedTime.Should().Be(4);
        response.DemandPoints.Features[1].Attributes.FacilityId.Should().Be(0); // unallocated
        response.DemandPoints.Features[1].Attributes.AllocatedTime.Should().Be(-1);
    }

    [UnitTest]
    [Operation(Operations.LocationAllocation)]
    public void MapLocationAllocation_WithRequest_PopulatesPointGeometriesAndSpatialReference()
    {
        var request = new LocationAllocationSolveRequest(
            Facilities:
            [
                new RoutePoint(-122.4, 37.7),
                new RoutePoint(-122.3, 37.8),
            ],
            DemandPoints:
            [
                new DemandPoint(new RoutePoint(-122.35, 37.75), Weight: 3),
                new DemandPoint(new RoutePoint(-122.25, 37.85), Weight: 2),
            ],
            ProblemType: LocationAllocationProblemType.MinimizeImpedance,
            FacilitiesToFind: 1,
            ImpedanceCutoff: null,
            OutSrid: 4326);

        var result = new LocationAllocationSolveResult(
            ChosenFacilityIds: [1],
            Allocations:
            [
                new DemandAllocation(DemandPointId: 0, AllocatedFacilityId: 1, Weight: 3, ImpedanceMinutes: 4),
                new DemandAllocation(DemandPointId: 1, AllocatedFacilityId: -1, Weight: 2, ImpedanceMinutes: double.PositiveInfinity),
            ],
            TotalWeightedImpedance: 12,
            TotalWeightCovered: 3);

        var response = NAServerResultMapping.MapLocationAllocation(result, request, request.OutSrid);

        response.Facilities.GeometryType.Should().Be("esriGeometryPoint");
        response.Facilities.SpatialReference.Should().NotBeNull();
        response.Facilities.SpatialReference!.Wkid.Should().Be(4326);
        var facility = response.Facilities.Features.Should().ContainSingle().Subject;
        facility.Geometry.Should().NotBeNull();
        facility.Geometry!.X.Should().Be(-122.3);
        facility.Geometry.Y.Should().Be(37.8);

        response.DemandPoints.GeometryType.Should().Be("esriGeometryPoint");
        response.DemandPoints.SpatialReference.Should().NotBeNull();
        response.DemandPoints.SpatialReference!.Wkid.Should().Be(4326);
        response.DemandPoints.Features[0].Geometry.Should().NotBeNull();
        response.DemandPoints.Features[0].Geometry!.X.Should().Be(-122.35);
        response.DemandPoints.Features[0].Geometry!.Y.Should().Be(37.75);
    }

    [UnitTest]
    [Operation(Operations.ServiceArea)]
    public void MapServiceArea_PolygonResult_AssignsFromToBreakAndRings()
    {
        const string polygon = "{\"type\":\"Polygon\",\"coordinates\":[[[0,0],[1,0],[1,1],[0,1],[0,0]]]}";
        var result = new ServiceAreaSolveResult(
        [
            new ServiceAreaPolygon(FacilityId: 0, FromBreak: 0, ToBreak: 5, polygon),
            new ServiceAreaPolygon(FacilityId: 0, FromBreak: 5, ToBreak: 10, polygon),
        ]);

        var response = NAServerResultMapping.MapServiceArea(result, outSrid: 4326);

        response.SaPolygons.Features.Should().HaveCount(2);
        response.SaPolygons.Features[0].Attributes.FromBreak.Should().Be(0);
        response.SaPolygons.Features[0].Attributes.ToBreak.Should().Be(5);
        response.SaPolygons.Features[0].Attributes.FacilityId.Should().Be(0);
        response.SaPolygons.Features[0].Geometry!.Rings.Should().HaveCount(1);
        response.SaPolygons.Features[0].Geometry!.Rings[0].Should().HaveCount(5);
        response.SaPolygons.Features[1].Attributes.FromBreak.Should().Be(5);
        response.SaPolygons.Features[1].Attributes.ToBreak.Should().Be(10);
    }

    [UnitTest]
    [Operation(Operations.ClosestFacility)]
    public void BuildClosestFacilitySolveRequest_RankedPairsAboveConfiguredBudget_Throws()
    {
        var configuration = new RoutingConfiguration();
        var caps = NAServerInputCaps.FromConfiguration(configuration);
        const int facilities = 200;
        var incidents = configuration.MaxSolvePairs / facilities + 1;
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["incidents"] = Points(incidents),
            ["facilities"] = Points(facilities),
            ["defaultTargetFacilityCount"] = facilities.ToString(CultureInfo.InvariantCulture),
        };

        var act = () => NAServerParameterTranslation.BuildClosestFacilitySolveRequest(parameters, caps);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage($"*maximum of {configuration.MaxSolvePairs}*");
    }

    [UnitTest]
    [Operation(Operations.ClosestFacility)]
    public void BuildClosestFacilitySolveRequest_RankedPairsWithinConfiguredBudget_KeepsTarget()
    {
        var configuration = new RoutingConfiguration();
        var caps = NAServerInputCaps.FromConfiguration(configuration);
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["incidents"] = Points(2),
            ["facilities"] = Points(2),
            ["defaultTargetFacilityCount"] = "1",
        };

        var request = NAServerParameterTranslation.BuildClosestFacilitySolveRequest(parameters, caps);

        request.DefaultTargetFacilityCount.Should().Be(1);
        RoutingSolveBudget.RankedPairCount(request.Incidents.Count, request.Facilities.Count, request.DefaultTargetFacilityCount)
            .Should().BeLessThanOrEqualTo(configuration.MaxSolvePairs);
    }

    [UnitTest]
    [Operation(Operations.ClosestFacility)]
    public void BuildClosestFacilitySolveRequest_TargetAboveConfiguredFacilityCap_Throws()
    {
        var configuration = new RoutingConfiguration();
        var caps = NAServerInputCaps.FromConfiguration(configuration);
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["incidents"] = Points(1),
            ["facilities"] = Points(1),
            ["defaultTargetFacilityCount"] = (configuration.MaxClosestFacilities + 1).ToString(CultureInfo.InvariantCulture),
        };

        var act = () => NAServerParameterTranslation.BuildClosestFacilitySolveRequest(parameters, caps);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage($"*maximum of {configuration.MaxClosestFacilities}*");
    }

    [UnitTest]
    [Operation(Operations.OdCostMatrix)]
    public void BuildOdCostMatrixSolveRequest_RankedPairsAboveConfiguredBudget_Throws()
    {
        var configuration = new RoutingConfiguration();
        var caps = NAServerInputCaps.FromConfiguration(configuration);
        var destinations = configuration.MaxDestinations;
        var origins = configuration.MaxSolvePairs / destinations + 1;
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["origins"] = Points(origins),
            ["destinations"] = Points(destinations),
        };

        var act = () => NAServerParameterTranslation.BuildOdCostMatrixSolveRequest(parameters, caps);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage($"*maximum of {configuration.MaxSolvePairs}*");
    }

    [UnitTest]
    [Operation(Operations.LocationAllocation)]
    public void BuildLocationAllocationSolveRequest_RankedPairsAboveConfiguredBudget_Throws()
    {
        var configuration = new RoutingConfiguration();
        var caps = NAServerInputCaps.FromConfiguration(configuration);
        var demandPoints = configuration.MaxDemandPoints;
        var facilities = configuration.MaxSolvePairs / demandPoints + 1;
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["facilities"] = Points(facilities),
            ["demandPoints"] = Points(demandPoints),
        };

        var act = () => NAServerParameterTranslation.BuildLocationAllocationSolveRequest(parameters, caps);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage($"*maximum of {configuration.MaxSolvePairs}*");
    }

    private static string Points(int count)
        => string.Join(';', Enumerable.Range(0, count).Select(i => $"{i.ToString(CultureInfo.InvariantCulture)},0"));
}
