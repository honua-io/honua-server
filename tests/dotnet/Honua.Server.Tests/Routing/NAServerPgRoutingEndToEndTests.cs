// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Honua.Server.Tests.Routing;

public sealed class NAServerPgRoutingEndToEndTests : IClassFixture<PgRoutingFixture>, IAsyncLifetime
{
    private const string StraightLinesOutputType = "esriNAODOutputStraightLines";
    private const string RoutingTestEnv = "HONUA_ROUTING_TEST";

    // Same serviceId path segment used by the protocol-level NAServerEndpointTests.
    private const string ServiceId = "Routing";

    private readonly WebAppFixture _fixture;

    public NAServerPgRoutingEndToEndTests(PgRoutingFixture routingFixture)
    {
        ArgumentNullException.ThrowIfNull(routingFixture);

        _fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IRoutingProvider>();
                services.AddScoped<IRoutingProvider>(_ => new PgRoutingProvider(
                    new FixtureDatabaseSessionFactory(
                        new FixtureDatabaseConnectionProvider(
                            routingFixture.DataSource,
                            routingFixture.ConnectionString)),
                    NullLogger<PgRoutingProvider>.Instance,
                    new ProfiledNetworkDatasetResolver(),
                    Options.Create(new RoutingConfiguration()),
                    new RoutingSolveCapacityLimiter()));
            });
    }

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [RoutingTest(RoutingTestEnv)]
    public async Task RouteSolve_OverRealPgRouting_ReturnsGsrRouteWithPaths()
    {
        // Two stops at the SW (0,0 -> vertex 1) and NE (.02,.02 -> vertex 9) corners.
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("stops", "0.0,0.0;0.02,0.02"),
            new KeyValuePair<string, string>("returnRoutes", "true"),
            new KeyValuePair<string, string>("returnDirections", "true"),
        ]);

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{ServiceId}/NAServer/Route/solve",
            payload,
            CancellationToken.None);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(CancellationToken.None));
        var root = document.RootElement;

        var feature = root.GetProperty("routes").GetProperty("features")[0];

        // Geometry is present and non-empty (the exact path may vary among
        // equal-cost routes through the uniform lattice).
        var paths = feature.GetProperty("geometry").GetProperty("paths");
        paths.GetArrayLength().Should().BeGreaterThan(0);
        paths[0].GetArrayLength().Should().BeGreaterThan(0);

        var attributes = feature.GetProperty("attributes");
        attributes.GetProperty("Total_Length").GetDouble().Should().BeGreaterThan(0);
        attributes.GetProperty("Total_TravelTime").GetDouble().Should().BeGreaterThan(0);
    }

    [RoutingTest(RoutingTestEnv)]
    public async Task RouteSolve_ProfileBackedTravelModes_ReturnDistinctCosts()
    {
        async Task<double> SolveAsync(string travelMode)
        {
            using var payload = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("f", "json"),
                new KeyValuePair<string, string>("stops", "0.0,0.0;0.02,0.02"),
                new KeyValuePair<string, string>("travelMode", travelMode),
            ]);
            var response = await _fixture.Client.PostAsync(
                $"/rest/services/{ServiceId}/NAServer/Route/solve", payload, CancellationToken.None);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(CancellationToken.None));
            return document.RootElement.GetProperty("routes").GetProperty("features")[0]
                .GetProperty("attributes").GetProperty("Total_TravelTime").GetDouble();
        }

        var driving = await SolveAsync("driving");
        var walking = await SolveAsync("walking");

        driving.Should().BeApproximately(4, 0.001);
        walking.Should().BeApproximately(8, 0.001);
    }

    [RoutingTest(RoutingTestEnv)]
    public async Task RouteSolve_WithPolygonBarrier_OverRealPgRouting_StillSolves()
    {
        // A polygon barrier over the central vertex (5) excludes the edges that
        // touch it. The 3x3 lattice still has a perimeter path between the SW (1)
        // and NE (9) corners, so the route solves but must avoid the blocked edges.
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("stops", "0.0,0.0;0.02,0.02"),
            new KeyValuePair<string, string>("returnRoutes", "true"),
            new KeyValuePair<string, string>(
                "polygonBarriers",
                """{ "features": [ { "geometry": { "rings": [ [ [0.008,0.008],[0.012,0.008],[0.012,0.012],[0.008,0.012],[0.008,0.008] ] ] } } ] }"""),
        ]);

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{ServiceId}/NAServer/Route/solve",
            payload,
            CancellationToken.None);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(CancellationToken.None));
        var root = document.RootElement;

        // The route still solves over the perimeter; geometry is present and the
        // blocked central edges did not produce a 500.
        var paths = root.GetProperty("routes").GetProperty("features")[0]
            .GetProperty("geometry").GetProperty("paths");
        paths.GetArrayLength().Should().BeGreaterThan(0);
    }

    [RoutingTest(RoutingTestEnv)]
    public async Task RouteSolve_WithUnsupportedTravelMode_OverRealPgRouting_Returns400()
    {
        // The PgRoutingProvider advertises driving only; cycling is rejected with a
        // GeoServices 400 envelope (no fabricated solve).
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("stops", "0.0,0.0;0.02,0.02"),
            new KeyValuePair<string, string>("travelMode", "cycling"),
        ]);

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{ServiceId}/NAServer/Route/solve",
            payload,
            CancellationToken.None);

        await response.AssertGeoServicesErrorAsync(400);
    }

    [RoutingTest(RoutingTestEnv)]
    public async Task ServiceAreaSolve_OverRealPgRouting_ReturnsSaPolygons()
    {
        // One facility at vertex 1 (SW corner) with breaks at cost 1 and 2.
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("facilities", "0.0,0.0"),
            new KeyValuePair<string, string>("defaultBreaks", "1,2"),
        ]);

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{ServiceId}/NAServer/ServiceArea/solveServiceArea",
            payload,
            CancellationToken.None);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(CancellationToken.None));
        var features = document.RootElement.GetProperty("saPolygons").GetProperty("features");

        // One facility x two breaks => two cumulative disks.
        features.GetArrayLength().Should().Be(2);

        var first = features[0].GetProperty("attributes");
        first.GetProperty("FromBreak").GetDouble().Should().Be(0);
        first.GetProperty("ToBreak").GetDouble().Should().Be(1);

        var second = features[1].GetProperty("attributes");
        second.GetProperty("FromBreak").GetDouble().Should().Be(0);
        second.GetProperty("ToBreak").GetDouble().Should().Be(2);

        features[0].GetProperty("geometry").GetProperty("rings").GetArrayLength().Should().BeGreaterThan(0);
        features[1].GetProperty("geometry").GetProperty("rings").GetArrayLength().Should().BeGreaterThan(0);
    }

    [RoutingTest(RoutingTestEnv)]
    public async Task RouteSolve_WebMercatorStopsFeatureSet_OverRealPgRouting_SolvesDeclaredLocations()
    {
        // Stops declared in EPSG:3857 on the FeatureSet (no inSR) are vertex 1 (0,0) and
        // vertex 5 (.01,.01), projected with x = R*lon, y = R*ln(tan(pi/4 + lat/2)), R = 6378137.
        // Read as WGS84 degrees, (1113.19, 1113.19) snaps to the far corner, vertex 9, instead.
        const string webMercatorStops = """
            {
              "spatialReference": { "wkid": 102100, "latestWkid": 3857 },
              "features": [
                { "geometry": { "x": 0.0, "y": 0.0 } },
                { "geometry": { "x": 1113.1949079327358, "y": 1113.1949135842704 } }
              ]
            }
            """;

        var declared = await SolveRouteAsync(webMercatorStops);
        var toVertex5 = await SolveRouteAsync("0.0,0.0;0.01,0.01");
        var toVertex9 = await SolveRouteAsync("0.0,0.0;0.02,0.02");

        toVertex5.Length.Should().BeLessThan(toVertex9.Length, "the oracle routes must be distinguishable");
        declared.Length.Should().BeApproximately(toVertex5.Length, 1e-6);
        declared.End.X.Should().BeApproximately(0.01, 1e-9);
        declared.End.Y.Should().BeApproximately(0.01, 1e-9);
    }

    private async Task<(double Length, (double X, double Y) End)> SolveRouteAsync(string stops)
    {
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("stops", stops),
            new KeyValuePair<string, string>("returnRoutes", "true"),
        ]);

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{ServiceId}/NAServer/Route/solve",
            payload,
            CancellationToken.None);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(CancellationToken.None);
        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse(body);
        var feature = document.RootElement.GetProperty("routes").GetProperty("features")[0];
        var paths = feature.GetProperty("geometry").GetProperty("paths");
        var lastPath = paths[paths.GetArrayLength() - 1];
        var end = lastPath[lastPath.GetArrayLength() - 1];
        return (
            feature.GetProperty("attributes").GetProperty("Total_Length").GetDouble(),
            (end[0].GetDouble(), end[1].GetDouble()));
    }

    [RoutingTest(RoutingTestEnv)]
    public async Task ClosestFacility_OverRealPgRouting_RanksNearestFacility()
    {
        // Incident at vertex 1 (SW corner). Two facilities: vertex 2 (1 hop) and
        // vertex 9 (NE corner, 4 hops). The nearest (vertex 2) must rank 1.
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("incidents", "0.0,0.0"),
            new KeyValuePair<string, string>("facilities", "0.01,0.0;0.02,0.02"),
            new KeyValuePair<string, string>("defaultTargetFacilityCount", "1"),
        ]);

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{ServiceId}/NAServer/ClosestFacility/solveClosestFacility",
            payload,
            CancellationToken.None);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(CancellationToken.None));
        var feature = document.RootElement.GetProperty("routes").GetProperty("features")[0];
        feature.GetProperty("attributes").GetProperty("FacilityRank").GetInt32().Should().Be(1);
        // Facility index 0 (vertex 2, 1 hop) is closest -> GSR 1-based FacilityID 1.
        feature.GetProperty("attributes").GetProperty("FacilityID").GetInt32().Should().Be(1);
        feature.GetProperty("geometry").GetProperty("paths").GetArrayLength().Should().BeGreaterThan(0);
    }

    [RoutingTest(RoutingTestEnv)]
    public async Task OdCostMatrix_OverRealPgRouting_ReturnsCostCells()
    {
        // 2x2 over the uniform-cost lattice: origins at vertices 1 & 3, destinations
        // at vertices 7 & 9. Every edge cost = 1, so each pair has an integer cost.
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("origins", "0.0,0.0;0.02,0.0"),
            new KeyValuePair<string, string>("destinations", "0.0,0.02;0.02,0.02"),
        ]);

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{ServiceId}/NAServer/ODCostMatrix/solveODCostMatrix",
            payload,
            CancellationToken.None);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(CancellationToken.None));
        var features = document.RootElement.GetProperty("odLines").GetProperty("features");

        // 2 origins x 2 destinations => 4 cost cells.
        features.GetArrayLength().Should().Be(4);
        features[0].GetProperty("attributes").GetProperty("Total_Time").GetDouble().Should().BeGreaterThan(0);
    }

    [RoutingTest(RoutingTestEnv)]
    public async Task OdCostMatrix_StraightLines_OverRealPgRouting_TransformsGeometryToOutSrid()
    {
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("origins", "0.0,0.0"),
            new KeyValuePair<string, string>("destinations", "0.02,0.02"),
            new KeyValuePair<string, string>("inSR", "4326"),
            new KeyValuePair<string, string>("outSR", "3857"),
            new KeyValuePair<string, string>("outputType", StraightLinesOutputType),
        ]);

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{ServiceId}/NAServer/ODCostMatrix/solveODCostMatrix",
            payload,
            CancellationToken.None);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(CancellationToken.None));
        var odLines = document.RootElement.GetProperty("odLines");
        odLines.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(3857);
        var path = odLines.GetProperty("features")[0].GetProperty("geometry").GetProperty("paths")[0];
        path[0][0].GetDouble().Should().BeApproximately(0, 1e-6);
        path[0][1].GetDouble().Should().BeApproximately(0, 1e-6);
        path[1][0].GetDouble().Should().BeApproximately(2226.39, 1);
        path[1][1].GetDouble().Should().BeApproximately(2226.39, 1);
    }

    [RoutingTest(RoutingTestEnv)]
    public async Task LocationAllocation_MinimizeFacilities_OverRealPgRouting_CoversBothDemandClusters()
    {
        // Each bottom-corner facility reaches its top-corner demand in two hops;
        // the cross-corner path costs four, so a two-minute cutoff requires both.
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("facilities", "0.0,0.0;0.02,0.0"),
            new KeyValuePair<string, string>("demandPoints", "0.0,0.02;0.02,0.02"),
            new KeyValuePair<string, string>("numberFacilitiesToFind", "1"),
            new KeyValuePair<string, string>("impedanceCutoff", "2"),
            new KeyValuePair<string, string>("problemType", "esriMFPMinimizeFacilities"),
        ]);

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{ServiceId}/NAServer/LocationAllocation/solveLocationAllocation",
            payload,
            CancellationToken.None);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(CancellationToken.None));
        document.RootElement.GetProperty("facilities").GetProperty("features")
            .GetArrayLength().Should().Be(2);
        document.RootElement.GetProperty("demandPoints").GetProperty("features")
            .EnumerateArray()
            .Should().OnlyContain(feature =>
                feature.GetProperty("attributes").GetProperty("FacilityID").GetInt32() > 0);
    }

    [RoutingTest(RoutingTestEnv)]
    public async Task RouteSolve_RepeatedStop_OverRealPgRouting_ReturnsPath()
    {
        // The last two stops snap to vertex 2. That zero-cost leg must not fail the
        // route from vertex 1.
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("stops", "0,0;0.01,0;0.01,0"),
            new KeyValuePair<string, string>("returnRoutes", "true"),
        ]);

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{ServiceId}/NAServer/Route/solve",
            payload,
            CancellationToken.None);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(CancellationToken.None));
        var root = document.RootElement;
        root.TryGetProperty("messages", out var messages).Should().BeFalse();
        var paths = root.GetProperty("routes").GetProperty("features")[0]
            .GetProperty("geometry").GetProperty("paths");
        paths.GetArrayLength().Should().BeGreaterThan(0);
        paths[0].GetArrayLength().Should().BeGreaterThan(0);
    }

    [RoutingTest(RoutingTestEnv)]
    public async Task ClosestFacility_CoLocatedFacility_OverRealPgRouting_RanksAtZero()
    {
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("incidents", "0.0,0.0"),
            new KeyValuePair<string, string>("facilities", "0.0,0.0;0.02,0.02"),
            new KeyValuePair<string, string>("defaultTargetFacilityCount", "1"),
        ]);

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{ServiceId}/NAServer/ClosestFacility/solveClosestFacility",
            payload,
            CancellationToken.None);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(CancellationToken.None));
        var attributes = document.RootElement.GetProperty("routes").GetProperty("features")[0]
            .GetProperty("attributes");
        attributes.GetProperty("FacilityID").GetInt32().Should().Be(1);
        attributes.GetProperty("Total_TravelTime").GetDouble().Should().Be(0);
    }

    [RoutingTest(RoutingTestEnv)]
    public async Task OdCostMatrix_OriginEqualsDestination_OverRealPgRouting_ReturnsZeroCost()
    {
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("origins", "0.0,0.0"),
            new KeyValuePair<string, string>("destinations", "0.0,0.0"),
        ]);

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{ServiceId}/NAServer/ODCostMatrix/solveODCostMatrix",
            payload,
            CancellationToken.None);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(CancellationToken.None));
        var features = document.RootElement.GetProperty("odLines").GetProperty("features");
        features.GetArrayLength().Should().Be(1);
        features[0].GetProperty("attributes").GetProperty("Total_Time").GetDouble().Should().Be(0);
    }

    [RoutingTest(RoutingTestEnv)]
    public async Task ClosestFacility_FromFacility_OverRealPgRouting_StartsAtFacility()
    {
        // Incident at vertex 1, facility at vertex 2. FromFacility travel must
        // orient the path facility -> incident.
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("incidents", "0.0,0.0"),
            new KeyValuePair<string, string>("facilities", "0.01,0.0"),
            new KeyValuePair<string, string>("travelDirection", "esriNATravelDirectionFromFacility"),
        ]);

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{ServiceId}/NAServer/ClosestFacility/solveClosestFacility",
            payload,
            CancellationToken.None);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(CancellationToken.None));
        var path = document.RootElement.GetProperty("routes").GetProperty("features")[0]
            .GetProperty("geometry").GetProperty("paths")[0];
        path[0][0].GetDouble().Should().BeApproximately(0.01, 1e-6);
        path[0][1].GetDouble().Should().BeApproximately(0.0, 1e-6);
    }

    [RoutingTest(RoutingTestEnv)]
    public async Task AllSolveRoutesAndWebTools_UnsupportedOutSr999999_ReturnSanitized400()
    {
        var requests = new (string Path, Dictionary<string, string> Form)[]
        {
            ($"/rest/services/{ServiceId}/NAServer/Route/solve", new() { ["f"] = "json", ["stops"] = "0.0,0.0;0.02,0.02", ["outSR"] = "999999" }),
            ($"/rest/services/{ServiceId}/NAServer/ServiceArea/solveServiceArea", new() { ["f"] = "json", ["facilities"] = "0.0,0.0", ["defaultBreaks"] = "5", ["outSR"] = "999999" }),
            ($"/rest/services/{ServiceId}/NAServer/ClosestFacility/solveClosestFacility", new() { ["f"] = "json", ["incidents"] = "0.0,0.0", ["facilities"] = "0.02,0.02", ["outSR"] = "999999" }),
            ($"/rest/services/{ServiceId}/NAServer/ODCostMatrix/solveODCostMatrix", new() { ["f"] = "json", ["origins"] = "0.0,0.0", ["destinations"] = "0.02,0.02", ["outputType"] = StraightLinesOutputType, ["outSR"] = "999999" }),
            ($"/rest/services/{ServiceId}/NAServer/FindRoutes/execute", new() { ["f"] = "json", ["Stops"] = "0.0,0.0;0.02,0.02", ["outSR"] = "999999" }),
            ($"/rest/services/{ServiceId}/GPServer/FindRoutes/execute", new() { ["f"] = "json", ["Stops"] = "0.0,0.0;0.02,0.02", ["outSR"] = "999999" }),
            ($"/rest/services/{ServiceId}/NAServer/GenerateServiceAreas/execute", new() { ["f"] = "json", ["Facilities"] = "0.0,0.0", ["Break_Values"] = "5", ["outSR"] = "999999" }),
            ($"/rest/services/{ServiceId}/GPServer/GenerateServiceAreas/execute", new() { ["f"] = "json", ["Facilities"] = "0.0,0.0", ["Break_Values"] = "5", ["outSR"] = "999999" }),
        };

        foreach (var (path, form) in requests)
        {
            using var payload = new FormUrlEncodedContent(form);
            using var response = await _fixture.Client.PostAsync(path, payload, CancellationToken.None);
            response.StatusCode.Should().Be(HttpStatusCode.OK, path);
            var body = await response.Content.ReadAsStringAsync(CancellationToken.None);
            body.Should().NotContain("spatial_ref_sys", path);
            using var document = JsonDocument.Parse(body);
            document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400, path);
        }
    }
}
