// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.NAServer;

[Collection("Database.GeoServicesCatalog")]
[Protocol(TestProtocols.NAServer)]
public sealed class NAServerEndpointTests : IClassFixture<NAServerEndpointTestsFixture>
{
    private readonly WebAppFixture _fixture;

    public NAServerEndpointTests(NAServerEndpointTestsFixture wrapper)
    {
        _fixture = wrapper.App;
    }

    [IntegrationTest]
    [Operation(Operations.Directions)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/Route/solve")]
    public async Task RouteSolve_TwoStops_ReturnsEsriRouteFeatureSet()
    {
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("stops", "-157.858333,21.306944;-157.862,21.31"),
            new KeyValuePair<string, string>("returnRoutes", "true"),
            new KeyValuePair<string, string>("returnDirections", "true"),
        ]);

        var response = await _fixture.Client.PostAsync("/rest/services/Routing/NAServer/Route/solve", payload);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;

        var feature = root.GetProperty("routes").GetProperty("features")[0];
        feature.GetProperty("geometry").GetProperty("paths").GetArrayLength().Should().BeGreaterThan(0);
        feature.GetProperty("geometry").GetProperty("paths")[0].GetArrayLength().Should().BeGreaterThan(0);

        var attributes = feature.GetProperty("attributes");
        attributes.GetProperty("Total_Length").GetDouble().Should().BeGreaterThan(0);
        attributes.GetProperty("Total_TravelTime").GetDouble().Should().BeGreaterThan(0);

        // GSR clients attach a direction set to the route whose Name equals its
        // routeName; an unnamed set becomes a phantom second route result.
        var direction = root.GetProperty("directions").EnumerateArray().Should().ContainSingle().Subject;
        direction.GetProperty("routeId").GetInt32().Should().Be(1);
        direction.GetProperty("routeName").GetString().Should().Be(attributes.GetProperty("Name").GetString());
        var summary = direction.GetProperty("summary");
        summary.GetProperty("totalLength").GetDouble().Should().Be(attributes.GetProperty("Total_Length").GetDouble());
        summary.GetProperty("totalTime").GetDouble().Should().Be(attributes.GetProperty("Total_TravelTime").GetDouble());
        var envelope = summary.GetProperty("envelope");
        envelope.GetProperty("xmin").GetDouble().Should().Be(-157.862);
        envelope.GetProperty("ymin").GetDouble().Should().Be(21.306944);
        envelope.GetProperty("xmax").GetDouble().Should().Be(-157.858333);
        envelope.GetProperty("ymax").GetDouble().Should().Be(21.31);
        direction.GetProperty("features").GetArrayLength().Should().Be(3);
    }

    [IntegrationTest]
    [Operation(Operations.Directions)]
    [Endpoint("GET /rest/services/{serviceId}/NAServer/Route/solve")]
    public async Task RouteSolve_GetWithQueryParameters_ReturnsEsriRouteFeatureSet()
    {
        var stops = Uri.EscapeDataString("-157.858333,21.306944;-157.862,21.31");
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/Routing/NAServer/Route/solve?f=json&stops={stops}" +
            "&returnRoutes=true&returnDirections=true");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;

        root.GetProperty("routes").GetProperty("features").GetArrayLength().Should().Be(1);
        root.GetProperty("directions").GetArrayLength().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.Directions)]
    [Endpoint("GET /rest/services/{serviceId}/NAServer/Route/solve")]
    public async Task RouteSolve_GetWithInsufficientStops_ReturnsGeoServicesError()
    {
        var response = await _fixture.Client.GetAsync(
            "/rest/services/Routing/NAServer/Route/solve?f=json&stops=-157.858333%2C21.306944");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
        document.RootElement.TryGetProperty("routes", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.ServiceArea)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/ServiceArea/solveServiceArea")]
    public async Task ServiceArea_DefaultBreaks_ReturnsSaPolygonsWithFromToBreak()
    {
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("facilities", "-157.858333,21.306944"),
            new KeyValuePair<string, string>("defaultBreaks", "5,10"),
        ]);

        var response = await _fixture.Client.PostAsync(
            "/rest/services/Routing/NAServer/ServiceArea/solveServiceArea",
            payload);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var features = document.RootElement.GetProperty("saPolygons").GetProperty("features");

        // One facility x two breaks => two concentric polygons.
        features.GetArrayLength().Should().Be(2);

        var first = features[0].GetProperty("attributes");
        first.GetProperty("FacilityID").GetInt32().Should().Be(0);
        first.GetProperty("FromBreak").GetDouble().Should().Be(0);
        first.GetProperty("ToBreak").GetDouble().Should().Be(5);

        var second = features[1].GetProperty("attributes");
        second.GetProperty("FromBreak").GetDouble().Should().Be(5);
        second.GetProperty("ToBreak").GetDouble().Should().Be(10);

        features[0].GetProperty("geometry").GetProperty("rings").GetArrayLength().Should().BeGreaterThan(0);
    }

    [IntegrationTheory]
    [InlineData("json")]
    [InlineData("pjson")]
    [Operation(Operations.ServiceArea)]
    [Endpoint("GET /rest/services/{serviceId}/NAServer/ServiceArea/solveServiceArea")]
    public async Task ServiceArea_Get_ReturnsIdenticalPostPolygons(string format)
    {
        const string path = "/rest/services/Routing/NAServer/ServiceArea/solveServiceArea";
        using var form = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", format),
            new KeyValuePair<string, string>("facilities", "-157.858333,21.306944"),
            new KeyValuePair<string, string>("defaultBreaks", "5,10")
        ]);
        var query = await form.ReadAsStringAsync();
        using var post = await _fixture.Client.PostAsync(path, form);
        using var get = await _fixture.Client.GetAsync(path + "?" + query);

        var expected = await post.Content.ReadAsStringAsync();
        post.StatusCode.Should().Be(HttpStatusCode.OK, expected);
        using var document = JsonDocument.Parse(expected);
        document.RootElement.GetProperty("saPolygons").GetProperty("features").GetArrayLength().Should().Be(2);
        get.StatusCode.Should().Be(HttpStatusCode.OK);
        (await get.Content.ReadAsStringAsync()).Should().Be(expected);
    }

    [IntegrationTest]
    [Operation(Operations.ServiceArea)]
    [Endpoint("GET /rest/services/{serviceId}/NAServer/ServiceArea/solveServiceArea")]
    public async Task ServiceArea_GetWithoutFacilities_ReturnsValidationError()
    {
        using var response = await _fixture.Client.GetAsync(
            "/rest/services/Routing/NAServer/ServiceArea/solveServiceArea?f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
        document.RootElement.TryGetProperty("saPolygons", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.Directions)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/Route/solve")]
    public async Task RouteSolve_PJsonFormat_ReturnsIndentedJson()
    {
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "pjson"),
            new KeyValuePair<string, string>("stops", "-157.858333,21.306944;-157.862,21.31"),
        ]);

        var response = await _fixture.Client.PostAsync("/rest/services/Routing/NAServer/Route/solve", payload);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();

        // Indented output contains newlines and leading-space indentation; the
        // compact json path would not.
        body.Should().Contain("\n");
        body.Should().Contain("  ");

        // Still valid, parseable JSON.
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("routes").GetProperty("features").GetArrayLength().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.Directions)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/Route/solve")]
    public async Task RouteSolve_MissingStops_Returns400()
    {
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("stops", "-157.858333,21.306944"),
        ]);

        var response = await _fixture.Client.PostAsync("/rest/services/Routing/NAServer/Route/solve", payload);

        // Invalid input maps to the GeoServices error envelope, not a 500.
        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.ServiceArea)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/ServiceArea/solveServiceArea")]
    public async Task ServiceArea_ProviderWithoutServiceAreaSupport_ReturnsError()
    {
        var capabilities = new RoutingProviderCapabilities(SupportsRoute: true, SupportsServiceArea: false);
        var fixture = await CreateFixtureWithCapabilitiesAsync(capabilities);
        try
        {
            using var payload = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("f", "json"),
                new KeyValuePair<string, string>("facilities", "-157.858333,21.306944"),
                new KeyValuePair<string, string>("defaultBreaks", "5,10"),
            ]);

            var response = await fixture.Client.PostAsync(
                "/rest/services/Routing/NAServer/ServiceArea/solveServiceArea",
                payload);

            // Capability gate fires before solving: standard GSR error, not a solved result.
            // GeoServices always returns HTTP 200; error code is in the JSON body.
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var error = document.RootElement.GetProperty("error");
            error.GetProperty("code").GetInt32().Should().Be(400);
            error.GetProperty("details").EnumerateArray().Select(d => d.GetString())
                .Should().Contain(d => d!.Contains("Service-area solves are not supported"));
            document.RootElement.TryGetProperty("saPolygons", out _).Should().BeFalse();
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Directions)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/Route/solve")]
    public async Task RouteSolve_ProviderWithoutRouteSupport_ReturnsError()
    {
        var capabilities = new RoutingProviderCapabilities(SupportsRoute: false, SupportsServiceArea: true);
        var fixture = await CreateFixtureWithCapabilitiesAsync(capabilities);
        try
        {
            using var payload = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("f", "json"),
                new KeyValuePair<string, string>("stops", "-157.858333,21.306944;-157.862,21.31"),
            ]);

            var response = await fixture.Client.PostAsync("/rest/services/Routing/NAServer/Route/solve", payload);

            // Capability gate fires before solving: standard GSR error, not a solved route.
            // GeoServices always returns HTTP 200; error code is in the JSON body.
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var error = document.RootElement.GetProperty("error");
            error.GetProperty("code").GetInt32().Should().Be(400);
            error.GetProperty("details").EnumerateArray().Select(d => d.GetString())
                .Should().Contain(d => d!.Contains("Route solves are not supported"));
            document.RootElement.TryGetProperty("routes", out _).Should().BeFalse();
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Directions)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/Route/solve")]
    public async Task RouteSolve_ProviderInvalidSridFailure_ReturnsSanitized400()
    {
        var provider = new TestRoutingProvider(
            new RoutingProviderCapabilities(SupportsRoute: true, SupportsServiceArea: true),
            _ => new InvalidOperationException("PostGIS ST_Transform failed: invalid SRID 999999 in spatial_ref_sys."));
        var fixture = await CreateFixtureWithRoutingProviderAsync(provider);
        try
        {
            using var payload = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("f", "json"),
                new KeyValuePair<string, string>("stops", "-157.858333,21.306944;-157.862,21.31"),
                new KeyValuePair<string, string>("outSR", "999999"),
            ]);

            var response = await fixture.Client.PostAsync("/rest/services/Routing/NAServer/Route/solve", payload);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await response.Content.ReadAsStringAsync();
            body.Should().NotContain("PostGIS");
            body.Should().NotContain("ST_Transform");
            using var document = JsonDocument.Parse(body);
            var error = document.RootElement.GetProperty("error");
            error.GetProperty("code").GetInt32().Should().Be(400);
            error.GetProperty("details").EnumerateArray().Select(d => d.GetString())
                .Should().Contain(d => d!.Contains("spatial reference"));
            document.RootElement.TryGetProperty("routes", out _).Should().BeFalse();
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Directions)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/Route/solve")]
    public async Task RouteSolve_ProviderCannotFindSridInSpatialRefSys_ReturnsSanitized400()
    {
        var provider = new TestRoutingProvider(
            new RoutingProviderCapabilities(SupportsRoute: true, SupportsServiceArea: true),
            _ => new InvalidOperationException("XX000: Cannot find SRID (999999) in spatial_ref_sys"));
        var fixture = await CreateFixtureWithRoutingProviderAsync(provider);
        try
        {
            using var payload = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("f", "json"),
                new KeyValuePair<string, string>("stops", "-157.858333,21.306944;-157.862,21.31"),
                new KeyValuePair<string, string>("outSR", "999999"),
            ]);

            var response = await fixture.Client.PostAsync("/rest/services/Routing/NAServer/Route/solve", payload);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await response.Content.ReadAsStringAsync();
            body.Should().NotContain("spatial_ref_sys");
            body.Should().NotContain("XX000");
            using var document = JsonDocument.Parse(body);
            var error = document.RootElement.GetProperty("error");
            error.GetProperty("code").GetInt32().Should().Be(400);
            error.GetProperty("details").EnumerateArray().Select(d => d.GetString())
                .Should().Contain(d => d!.Contains("spatial reference"));
            document.RootElement.TryGetProperty("routes", out _).Should().BeFalse();
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Directions)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/Route/solve")]
    public async Task RouteSolve_StopsFeatureSetSpatialReference_ReachesProviderAsInputSrid()
    {
        // A GSR client declares Web Mercator stops on the FeatureSet and sends no inSR. The
        // canonical request must carry EPSG:3857 with the ordinates untouched, not the WGS84 fallback.
        RouteSolveRequest? captured = null;
        var provider = new TestRoutingProvider(
            new RoutingProviderCapabilities(SupportsRoute: true, SupportsServiceArea: true),
            request =>
            {
                captured = request;
                return null;
            });
        var fixture = await CreateFixtureWithRoutingProviderAsync(provider);
        try
        {
            using var payload = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("f", "json"),
                new KeyValuePair<string, string>("stops", WebMercatorStops),
            ]);

            var response = await fixture.Client.PostAsync("/rest/services/Routing/NAServer/Route/solve", payload);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(body);
            document.RootElement.TryGetProperty("error", out _).Should().BeFalse(body);
            document.RootElement.GetProperty("routes").GetProperty("features").GetArrayLength().Should().Be(1);

            captured.Should().NotBeNull();
            captured!.InSrid.Should().Be(3857);
            captured.OutSrid.Should().Be(4326);
            captured.Stops.Should().HaveCount(2);
            captured.Stops[1].Lon.Should().Be(1113.1949079327358);
            captured.Stops[1].Lat.Should().Be(1113.1949135842704);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Directions)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/Route/solve")]
    public async Task RouteSolve_InSrConflictingWithFeatureSetSpatialReference_Returns400WithoutSolving()
    {
        // A declared FeatureSet reference and a different inSR cannot both describe the same
        // ordinates; the adapter must reject the request instead of solving one guess.
        RouteSolveRequest? captured = null;
        var provider = new TestRoutingProvider(
            new RoutingProviderCapabilities(SupportsRoute: true, SupportsServiceArea: true),
            request =>
            {
                captured = request;
                return null;
            });
        var fixture = await CreateFixtureWithRoutingProviderAsync(provider);
        try
        {
            using var payload = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("f", "json"),
                new KeyValuePair<string, string>("stops", WebMercatorStops),
                new KeyValuePair<string, string>("inSR", "4326"),
            ]);

            var response = await fixture.Client.PostAsync("/rest/services/Routing/NAServer/Route/solve", payload);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
            document.RootElement.TryGetProperty("routes", out _).Should().BeFalse();
            captured.Should().BeNull("the provider must never receive a request with an ambiguous input reference");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    // Stops at lon/lat (0,0) and (0.01,0.01) projected to EPSG:3857 with the spherical Mercator
    // formulas x = R*lon, y = R*ln(tan(pi/4 + lat/2)), R = 6378137.
    private const string WebMercatorStops = """
        {
          "spatialReference": { "wkid": 102100, "latestWkid": 3857 },
          "features": [
            { "geometry": { "x": 0.0, "y": 0.0 } },
            { "geometry": { "x": 1113.1949079327358, "y": 1113.1949135842704 } }
          ]
        }
        """;

    [IntegrationTest]
    [Operation(Operations.ServiceArea)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/ServiceArea/solveServiceArea")]
    public async Task ServiceArea_UnsupportedTravelDirection_Returns400()
    {
        // Provider advertises only FromFacility; a ToFacility request must be rejected.
        var capabilities = new RoutingProviderCapabilities
        {
            SupportedTravelDirections = [ServiceAreaTravelDirection.FromFacility],
        };
        var fixture = await CreateFixtureWithCapabilitiesAsync(capabilities);
        try
        {
            using var payload = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("f", "json"),
                new KeyValuePair<string, string>("facilities", "-157.858333,21.306944"),
                new KeyValuePair<string, string>("defaultBreaks", "5,10"),
                new KeyValuePair<string, string>("travelDirection", "esriNATravelDirectionToFacility"),
            ]);

            var response = await fixture.Client.PostAsync(
                "/rest/services/Routing/NAServer/ServiceArea/solveServiceArea",
                payload);

            // GeoServices always returns HTTP 200; error code is in the JSON body.
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var error = document.RootElement.GetProperty("error");
            error.GetProperty("code").GetInt32().Should().Be(400);
            error.GetProperty("details").EnumerateArray().Select(d => d.GetString())
                .Should().Contain(d => d!.Contains("travelDirection"));
            document.RootElement.TryGetProperty("saPolygons", out _).Should().BeFalse();
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Directions)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/Route/solve")]
    public async Task RouteSolve_WithBarriersAndTravelMode_OnCapableProvider_Solves()
    {
        // The shared fixture's TestRoutingProvider advertises all barrier kinds and
        // driving/walking modes, so a barrier+mode request is accepted and solved.
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("stops", "-157.858333,21.306944;-157.862,21.31"),
            new KeyValuePair<string, string>("travelMode", "walking"),
            new KeyValuePair<string, string>(
                "barriers",
                """{ "features": [ { "geometry": { "x": -157.86, "y": 21.308 } } ] }"""),
            new KeyValuePair<string, string>(
                "polygonBarriers",
                """{ "features": [ { "geometry": { "rings": [ [ [-157.87,21.30],[-157.86,21.30],[-157.86,21.31],[-157.87,21.30] ] ] } } ] }"""),
        ]);

        var response = await _fixture.Client.PostAsync("/rest/services/Routing/NAServer/Route/solve", payload);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("routes").GetProperty("features").GetArrayLength().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.Directions)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/Route/solve")]
    public async Task RouteSolve_WithBarriers_OnProviderWithoutBarrierSupport_Returns400()
    {
        // Provider advertises route+service-area but no barrier kinds.
        var capabilities = new RoutingProviderCapabilities(SupportsRoute: true, SupportsServiceArea: true);
        var fixture = await CreateFixtureWithCapabilitiesAsync(capabilities);
        try
        {
            using var payload = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("f", "json"),
                new KeyValuePair<string, string>("stops", "-157.858333,21.306944;-157.862,21.31"),
                new KeyValuePair<string, string>(
                    "barriers",
                    """{ "features": [ { "geometry": { "x": -157.86, "y": 21.308 } } ] }"""),
            ]);

            var response = await fixture.Client.PostAsync("/rest/services/Routing/NAServer/Route/solve", payload);

            // GeoServices always returns HTTP 200; error code is in the JSON body.
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var error = document.RootElement.GetProperty("error");
            error.GetProperty("code").GetInt32().Should().Be(400);
            error.GetProperty("details").EnumerateArray().Select(d => d.GetString())
                .Should().Contain(d => d!.Contains("barriers are not supported"));
            document.RootElement.TryGetProperty("routes", out _).Should().BeFalse();
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Directions)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/Route/solve")]
    public async Task RouteSolve_WithUnsupportedTravelMode_Returns400()
    {
        // The shared fixture provider advertises only driving/walking; trucking is rejected.
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("stops", "-157.858333,21.306944;-157.862,21.31"),
            new KeyValuePair<string, string>("travelMode", "trucking"),
        ]);

        var response = await _fixture.Client.PostAsync("/rest/services/Routing/NAServer/Route/solve", payload);

        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = document.RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(400);
        error.GetProperty("details").EnumerateArray().Select(d => d.GetString())
            .Should().Contain(d => d!.Contains("travelMode"));
    }

    [IntegrationTest]
    [Operation(Operations.Directions)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/Route/solve")]
    public async Task RouteSolve_ProfileBackedTravelModes_ReturnDistinctCosts()
    {
        async Task<double> SolveAsync(string mode)
        {
            using var payload = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("f", "json"),
                new KeyValuePair<string, string>("stops", "-157.86,21.30;-157.80,21.40"),
                new KeyValuePair<string, string>("travelMode", mode),
            ]);
            var response = await _fixture.Client.PostAsync(
                "/rest/services/Routing/NAServer/Route/solve", payload);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return document.RootElement.GetProperty("routes").GetProperty("features")[0]
                .GetProperty("attributes").GetProperty("Total_TravelTime").GetDouble();
        }

        var driving = await SolveAsync("driving");
        var walking = await SolveAsync("walking");

        walking.Should().BeApproximately(driving * 2, 1e-9);
    }

    [IntegrationTest]
    [Operation(Operations.ServiceArea)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/ServiceArea/solveServiceArea")]
    public async Task ServiceArea_WithUnsupportedTravelMode_Returns400()
    {
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("facilities", "-157.858333,21.306944"),
            new KeyValuePair<string, string>("defaultBreaks", "5,10"),
            new KeyValuePair<string, string>("travelMode", "trucking"),
        ]);

        var response = await _fixture.Client.PostAsync(
            "/rest/services/Routing/NAServer/ServiceArea/solveServiceArea",
            payload);

        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("error").GetProperty("details").EnumerateArray()
            .Select(d => d.GetString()).Should().Contain(d => d!.Contains("travelMode"));
    }

    private static async Task<WebAppFixture> CreateFixtureWithCapabilitiesAsync(RoutingProviderCapabilities capabilities)
    {
        var fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IRoutingProvider>();
                services.AddScoped<IRoutingProvider>(_ => new TestRoutingProvider(capabilities));
            });

        await fixture.InitializeAsync();
        return fixture;
    }

    private static async Task<WebAppFixture> CreateFixtureWithRoutingProviderAsync(IRoutingProvider provider)
    {
        var fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IRoutingProvider>();
                services.AddScoped(_ => provider);
            });

        await fixture.InitializeAsync();
        return fixture;
    }

    [IntegrationTest]
    [Operation(Operations.ClosestFacility)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/ClosestFacility/solveClosestFacility")]
    public async Task SolveClosestFacility_WithIncidentAndFacilities_ReturnsRankedRoute()
    {
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("incidents", "-157.858333,21.306944"),
            // Two facilities: the first is closer, so it ranks 1.
            new KeyValuePair<string, string>("facilities", "-157.862,21.31;-158.0,21.5"),
            new KeyValuePair<string, string>("returnDirections", "true"),
        ]);

        var response = await _fixture.Client.PostAsync(
            "/rest/services/Routing/NAServer/ClosestFacility/solveClosestFacility",
            payload);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var feature = document.RootElement.GetProperty("routes").GetProperty("features")[0];
        feature.GetProperty("attributes").GetProperty("FacilityRank").GetInt32().Should().Be(1);
        // GSR 1-based ids; the closer facility is index 0 -> FacilityID 1.
        feature.GetProperty("attributes").GetProperty("FacilityID").GetInt32().Should().Be(1);
        feature.GetProperty("attributes").GetProperty("Total_TravelTime").GetDouble().Should().BeGreaterThan(0);
        document.RootElement.GetProperty("directions").GetArrayLength().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.ClosestFacility)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/ClosestFacility/solveClosestFacility")]
    public async Task SolveClosestFacility_ProviderWithoutSupport_Returns400()
    {
        var capabilities = new RoutingProviderCapabilities(SupportsClosestFacility: false);
        var fixture = await CreateFixtureWithCapabilitiesAsync(capabilities);
        try
        {
            using var payload = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("f", "json"),
                new KeyValuePair<string, string>("incidents", "-157.858333,21.306944"),
                new KeyValuePair<string, string>("facilities", "-157.862,21.31"),
            ]);

            var response = await fixture.Client.PostAsync(
                "/rest/services/Routing/NAServer/ClosestFacility/solveClosestFacility",
                payload);

            // GeoServices always returns HTTP 200; error code is in the JSON body.
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            document.RootElement.GetProperty("error").GetProperty("details").EnumerateArray()
                .Select(d => d.GetString()).Should().Contain(d => d!.Contains("Closest-facility solves are not supported"));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.OdCostMatrix)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/ODCostMatrix/solveODCostMatrix")]
    public async Task SolveOdCostMatrix_TwoByTwo_ReturnsRankedLines()
    {
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("origins", "-157.86,21.30;-157.80,21.40"),
            new KeyValuePair<string, string>("destinations", "-157.85,21.31;-157.70,21.50"),
            new KeyValuePair<string, string>("outputType", "esriNAODOutputNoLines"),
        ]);

        var response = await _fixture.Client.PostAsync(
            "/rest/services/Routing/NAServer/ODCostMatrix/solveODCostMatrix",
            payload);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var features = document.RootElement.GetProperty("odLines").GetProperty("features");
        // 2 origins x 2 destinations => 4 lines.
        features.GetArrayLength().Should().Be(4);
        var attrs = features[0].GetProperty("attributes");
        attrs.GetProperty("OriginID").GetInt32().Should().Be(1);
        attrs.GetProperty("DestinationRank").GetInt32().Should().Be(1);
        attrs.GetProperty("Total_Time").GetDouble().Should().BeGreaterThan(0);
        features[0].TryGetProperty("geometry", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.OdCostMatrix)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/ODCostMatrix/solveODCostMatrix")]
    public async Task SolveOdCostMatrix_StraightLines_ReturnsGeometryInRequestedSpatialReference()
    {
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("origins", "-157.86,21.30"),
            new KeyValuePair<string, string>("destinations", "-157.85,21.31"),
            new KeyValuePair<string, string>("outputType", "esriNAODOutputStraightLines"),
            new KeyValuePair<string, string>("outSR", "4326"),
        ]);

        var response = await _fixture.Client.PostAsync(
            "/rest/services/Routing/NAServer/ODCostMatrix/solveODCostMatrix", payload);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var odLines = document.RootElement.GetProperty("odLines");
        odLines.GetProperty("geometryType").GetString().Should().Be("esriGeometryPolyline");
        odLines.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(4326);
        var path = odLines.GetProperty("features")[0].GetProperty("geometry").GetProperty("paths")[0];
        path.GetArrayLength().Should().Be(2);
        path[0][0].GetDouble().Should().BeApproximately(-157.86, 1e-9);
        path[1][0].GetDouble().Should().BeApproximately(-157.85, 1e-9);
    }

    [IntegrationTest]
    [Operation(Operations.OdCostMatrix)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/ODCostMatrix/solveODCostMatrix")]
    public async Task SolveOdCostMatrix_TrueShape_ReturnsPrecise400()
    {
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("origins", "-157.86,21.30"),
            new KeyValuePair<string, string>("destinations", "-157.85,21.31"),
            new KeyValuePair<string, string>("outputType", "esriNAODOutputTrueShape"),
        ]);

        var response = await _fixture.Client.PostAsync(
            "/rest/services/Routing/NAServer/ODCostMatrix/solveODCostMatrix", payload);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = document.RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(400);
        var details = error.GetProperty("details").EnumerateArray()
            .Select(detail => detail.GetString())
            .Where(detail => detail != null)
            .ToArray();
        details.Should().Contain(detail => detail!.Contains("esriNAODOutputTrueShape", StringComparison.Ordinal));
        details.Should().Contain(detail => detail!.Contains("not implemented", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Operation(Operations.OdCostMatrix)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/ODCostMatrix/solveODCostMatrix")]
    public async Task SolveOdCostMatrix_ProviderWithoutSupport_Returns400()
    {
        var capabilities = new RoutingProviderCapabilities(SupportsOdCostMatrix: false);
        var fixture = await CreateFixtureWithCapabilitiesAsync(capabilities);
        try
        {
            using var payload = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("f", "json"),
                new KeyValuePair<string, string>("origins", "-157.86,21.30"),
                new KeyValuePair<string, string>("destinations", "-157.85,21.31"),
            ]);

            var response = await fixture.Client.PostAsync(
                "/rest/services/Routing/NAServer/ODCostMatrix/solveODCostMatrix",
                payload);

            // GeoServices always returns HTTP 200; error code is in the JSON body.
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            document.RootElement.GetProperty("error").GetProperty("details").EnumerateArray()
                .Select(d => d.GetString()).Should().Contain(d => d!.Contains("OD cost matrix solves are not supported"));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.OdCostMatrix)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/ODCostMatrix/solveODCostMatrix")]
    public async Task SolveOdCostMatrix_ProviderWithoutStraightLineSupport_Returns400()
    {
        var capabilities = new RoutingProviderCapabilities(SupportsOdCostMatrix: true)
        {
            SupportsOdStraightLines = false,
        };
        var fixture = await CreateFixtureWithCapabilitiesAsync(capabilities);
        try
        {
            using var payload = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("f", "json"),
                new KeyValuePair<string, string>("origins", "-157.86,21.30"),
                new KeyValuePair<string, string>("destinations", "-157.85,21.31"),
                new KeyValuePair<string, string>("outputType", "esriNAODOutputStraightLines"),
            ]);

            var response = await fixture.Client.PostAsync(
                "/rest/services/Routing/NAServer/ODCostMatrix/solveODCostMatrix",
                payload);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            document.RootElement.GetProperty("error").GetProperty("details").EnumerateArray()
                .Select(detail => detail.GetString())
                .Should().Contain(detail => detail!.Contains("not supported by the configured routing provider"));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.LocationAllocation)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/LocationAllocation/solveLocationAllocation")]
    public async Task SolveLocationAllocation_MinimizeImpedance_ChoosesFacilityAndAllocatesDemand()
    {
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            // Two candidate facilities; demand clusters near the first.
            new KeyValuePair<string, string>("facilities", "-157.86,21.30;-158.20,21.80"),
            new KeyValuePair<string, string>(
                "demandPoints",
                """{ "features": [ { "geometry": { "x": -157.861, "y": 21.301 }, "attributes": { "Weight": 5 } }, { "geometry": { "x": -157.859, "y": 21.299 } } ] }"""),
            new KeyValuePair<string, string>("numberFacilitiesToFind", "1"),
            new KeyValuePair<string, string>("problemType", "esriMFPMinimizeImpedance"),
        ]);

        var response = await _fixture.Client.PostAsync(
            "/rest/services/Routing/NAServer/LocationAllocation/solveLocationAllocation",
            payload);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var facilities = document.RootElement.GetProperty("facilities").GetProperty("features");
        facilities.GetArrayLength().Should().Be(1);
        // The closer candidate (index 0 -> FacilityID 1) is chosen.
        facilities[0].GetProperty("attributes").GetProperty("FacilityID").GetInt32().Should().Be(1);

        var demand = document.RootElement.GetProperty("demandPoints").GetProperty("features");
        demand.GetArrayLength().Should().Be(2);
        demand[0].GetProperty("attributes").GetProperty("FacilityID").GetInt32().Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.LocationAllocation)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/LocationAllocation/solveLocationAllocation")]
    public async Task SolveLocationAllocation_DifferentOutputSrid_ProjectsFacilityAndDemandGeometries()
    {
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("facilities", "10,10"),
            new KeyValuePair<string, string>("demandPoints", "11,11"),
            new KeyValuePair<string, string>("inSR", "4326"),
            new KeyValuePair<string, string>("outSR", "3857"),
            new KeyValuePair<string, string>("numberFacilitiesToFind", "1"),
        ]);

        var response = await _fixture.Client.PostAsync(
            "/rest/services/Routing/NAServer/LocationAllocation/solveLocationAllocation", payload);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var facilities = document.RootElement.GetProperty("facilities");
        facilities.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(3857);
        var facility = facilities.GetProperty("features")[0].GetProperty("geometry");
        facility.GetProperty("x").GetDouble().Should().BeApproximately(1113194.9079, 0.01);
        facility.GetProperty("y").GetDouble().Should().BeApproximately(1118889.9749, 0.01);
        var demandPoints = document.RootElement.GetProperty("demandPoints");
        demandPoints.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(3857);
        var demand = demandPoints.GetProperty("features")[0].GetProperty("geometry");
        demand.GetProperty("x").GetDouble().Should().BeApproximately(1224514.3987, 0.01);
        demand.GetProperty("y").GetDouble().Should().BeApproximately(1232106.8019, 0.01);
    }

    [IntegrationTest]
    [Operation(Operations.LocationAllocation)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/LocationAllocation/solveLocationAllocation")]
    public async Task SolveLocationAllocation_MinimizeFacilities_CoversDemandWithDeterministicFacilitySet()
    {
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("facilities", "0,0;0.02,0;0.1,0.1"),
            new KeyValuePair<string, string>("demandPoints", "0,0;0.001,0;0.02,0"),
            new KeyValuePair<string, string>("numberFacilitiesToFind", "1"),
            new KeyValuePair<string, string>("impedanceCutoff", "0.5"),
            new KeyValuePair<string, string>("problemType", "esriMFPMinimizeFacilities"),
        ]);

        var response = await _fixture.Client.PostAsync(
            "/rest/services/Routing/NAServer/LocationAllocation/solveLocationAllocation",
            payload);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var facilities = document.RootElement.GetProperty("facilities").GetProperty("features");
        facilities.GetArrayLength().Should().Be(2);
        facilities[0].GetProperty("attributes").GetProperty("FacilityID").GetInt32().Should().Be(1);
        facilities[1].GetProperty("attributes").GetProperty("FacilityID").GetInt32().Should().Be(2);
        document.RootElement.GetProperty("demandPoints").GetProperty("features")
            .EnumerateArray()
            .Should().OnlyContain(feature =>
                feature.GetProperty("attributes").GetProperty("FacilityID").GetInt32() > 0);
    }

    [IntegrationTest]
    [Operation(Operations.LocationAllocation)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/LocationAllocation/solveLocationAllocation")]
    public async Task SolveLocationAllocation_UnsupportedProblemType_Returns400()
    {
        using var payload = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("facilities", "-157.86,21.30"),
            new KeyValuePair<string, string>("demandPoints", "-157.861,21.301"),
            new KeyValuePair<string, string>("problemType", "esriMFPMaximizeAttendance"),
        ]);

        var response = await _fixture.Client.PostAsync(
            "/rest/services/Routing/NAServer/LocationAllocation/solveLocationAllocation",
            payload);

        // An unsupported problem type is rejected at parse time with a 400.
        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = document.RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(400);
        error.GetProperty("details").EnumerateArray()
            .Select(detail => detail.GetString())
            .Should().Contain(detail =>
                detail!.Contains("esriMFPMaximizeAttendance", StringComparison.Ordinal) &&
                detail.Contains("not supported", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Operation(Operations.LocationAllocation)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/LocationAllocation/solveLocationAllocation")]
    public async Task SolveLocationAllocation_ProviderWithoutMinimizeFacilitiesCapability_Returns400()
    {
        var capabilities = new RoutingProviderCapabilities(SupportsLocationAllocation: true)
        {
            SupportedLocationAllocationProblemTypes =
            [
                LocationAllocationProblemType.MinimizeImpedance,
                LocationAllocationProblemType.MaximizeCoverage,
            ],
        };
        var fixture = await CreateFixtureWithCapabilitiesAsync(capabilities);
        try
        {
            using var payload = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("f", "json"),
                new KeyValuePair<string, string>("facilities", "0,0"),
                new KeyValuePair<string, string>("demandPoints", "0,0"),
                new KeyValuePair<string, string>("impedanceCutoff", "1"),
                new KeyValuePair<string, string>("problemType", "esriMFPMinimizeFacilities"),
            ]);

            var response = await fixture.Client.PostAsync(
                "/rest/services/Routing/NAServer/LocationAllocation/solveLocationAllocation",
                payload);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            document.RootElement.GetProperty("error").GetProperty("details").EnumerateArray()
                .Select(detail => detail.GetString())
                .Should().Contain(detail =>
                    detail!.Contains("MinimizeFacilities", StringComparison.Ordinal) &&
                    detail.Contains("not supported by the configured routing provider", StringComparison.Ordinal));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.LocationAllocation)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/LocationAllocation/solveLocationAllocation")]
    public async Task SolveLocationAllocation_ProviderWithoutSupport_Returns400()
    {
        var capabilities = new RoutingProviderCapabilities(SupportsLocationAllocation: false);
        var fixture = await CreateFixtureWithCapabilitiesAsync(capabilities);
        try
        {
            using var payload = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("f", "json"),
                new KeyValuePair<string, string>("facilities", "-157.86,21.30"),
                new KeyValuePair<string, string>("demandPoints", "-157.861,21.301"),
            ]);

            var response = await fixture.Client.PostAsync(
                "/rest/services/Routing/NAServer/LocationAllocation/solveLocationAllocation",
                payload);

            // GeoServices always returns HTTP 200; error code is in the JSON body.
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            document.RootElement.GetProperty("error").GetProperty("details").EnumerateArray()
                .Select(d => d.GetString()).Should().Contain(d => d!.Contains("Location-allocation solves are not supported"));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }
}

public sealed class NAServerEndpointTestsFixture : IAsyncLifetime
{
    public WebAppFixture App { get; } = new WebAppFixture()
        .ConfigureServices(services =>
        {
            services.RemoveAll<IRoutingProvider>();
            services.AddScoped<IRoutingProvider, TestRoutingProvider>();
            services.RemoveAll<INetworkDatasetResolver>();
            services.AddScoped(_ => ResolverOfTheDefaultNetwork());
        });

    private static INetworkDatasetResolver ResolverOfTheDefaultNetwork()
    {
        var networks = Substitute.For<INetworkDatasetResolver>();
        networks.ResolveAsync(NetworkDataset.DefaultId, Arg.Any<CancellationToken>()).Returns(NetworkDataset.Default);
        return networks;
    }

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}
