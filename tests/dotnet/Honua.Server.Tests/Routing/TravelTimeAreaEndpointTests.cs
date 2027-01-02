// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.Routing;

public sealed class TravelTimeAreaEndpointTestsFixture : IAsyncLifetime
{
    public WebAppFixture App { get; } = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Pro)
        .ConfigureServices(services =>
        {
            services.RemoveAll<IRoutingProvider>();
            services.AddScoped<IRoutingProvider, MockRoutingProvider>();
        });

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}

[Protocol(TestProtocols.Routing)]
[Collection("Database")]
public sealed class TravelTimeAreaEndpointTests : IClassFixture<TravelTimeAreaEndpointTestsFixture>
{
    private const string RoutePath = "/api/v1/routing/route";
    private const string SolvePath = "/api/v1/routing/travel-time-areas";

    private readonly WebAppFixture _fixture;

    public TravelTimeAreaEndpointTests(TravelTimeAreaEndpointTestsFixture fixture) => _fixture = fixture.App;

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/routing")]
    public async Task Describe_ProviderWithNetwork_AdvertisesIsochronesAndLimits()
    {
        using var description = await GetJsonAsync(_fixture.Client, "/api/v1/routing");
        var root = description.RootElement;

        root.GetProperty("provider").GetString().Should().Be(MockRoutingProvider.ProviderName);
        root.GetProperty("capabilities").EnumerateArray().Select(value => value.GetString()).Should().Equal("isochrone", "route");
        var areas = root.GetProperty("travelTimeAreas");
        areas.GetProperty("available").GetBoolean().Should().BeTrue();
        areas.GetProperty("entitlementKey").GetString().Should().Be("routing.solve");
        areas.GetProperty("limitKinds").EnumerateArray().Select(value => value.GetString()).Should().Equal("minutes", "meters");
        areas.GetProperty("maxLimits").GetInt32().Should().Be(4);
        areas.GetProperty("maxMinutes").GetDouble().Should().Be(60);
        areas.GetProperty("maxMeters").GetDouble().Should().Be(50_000);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/routing/travel-time-areas")]
    public async Task Solve_MinuteLimits_ReturnsOnePolygonPerLimitInRequestOrder()
    {
        using var response = await _fixture.Client.PostAsJsonAsync(SolvePath, new
        {
            origin = new { longitude = -122.4, latitude = 37.7 },
            minutes = new[] { 10.0, 5.0 },
            travelMode = "walking",
        });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("travelMode").GetString().Should().Be("walking");
        var areas = json.RootElement.GetProperty("areas").EnumerateArray().ToArray();
        areas.Select(area => area.GetProperty("minutes").GetDouble()).Should().Equal(10, 5);
        areas.Should().OnlyContain(area => area.GetProperty("geometry").GetProperty("type").GetString() == "Polygon");
        areas.Select(area => area.TryGetProperty("meters", out var meters) ? meters.ValueKind : JsonValueKind.Undefined)
            .Should().OnlyContain(kind => kind == JsonValueKind.Undefined);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/routing/travel-time-areas")]
    public async Task Solve_MeterLimits_ReportsMeters()
    {
        using var response = await _fixture.Client.PostAsJsonAsync(SolvePath, new
        {
            origin = new { longitude = -122.4, latitude = 37.7 },
            meters = new[] { 800.0 },
        });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        using var json = JsonDocument.Parse(body);
        var area = json.RootElement.GetProperty("areas")[0];
        area.GetProperty("meters").GetDouble().Should().Be(800);
        json.RootElement.GetProperty("travelMode").GetString().Should().Be("driving");
    }

    [IntegrationTheory]
    [Operation(Operations.Validation)]
    [Endpoint("POST /api/v1/routing/travel-time-areas")]
    [InlineData("""{"origin":{"longitude":-122.4,"latitude":37.7},"minutes":[1,2,3,4,5]}""")]
    [InlineData("""{"origin":{"longitude":-122.4,"latitude":37.7},"minutes":[61]}""")]
    [InlineData("""{"origin":{"longitude":-122.4,"latitude":37.7},"meters":[50001]}""")]
    [InlineData("""{"origin":{"longitude":-122.4,"latitude":37.7},"minutes":[5,5]}""")]
    [InlineData("""{"origin":{"longitude":-122.4,"latitude":37.7},"minutes":[0]}""")]
    [InlineData("""{"origin":{"longitude":-122.4,"latitude":37.7},"minutes":[]}""")]
    [InlineData("""{"origin":{"longitude":-122.4,"latitude":37.7},"minutes":[5],"meters":[500]}""")]
    [InlineData("""{"origin":{"longitude":-122.4,"latitude":37.7}}""")]
    [InlineData("""{"origin":{"longitude":-190,"latitude":37.7},"minutes":[5]}""")]
    [InlineData("""{"minutes":[5]}""")]
    [InlineData("""{"origin":{},"minutes":[5]}""")]
    [InlineData("""{"origin":{"longitude":-122.4},"minutes":[5]}""")]
    [InlineData("""{"origin":{"longitude":-122.4,"latitude":37.7},"minutes":[5],"travelMode":"teleport"}""")]
    [InlineData("""not json""")]
    public async Task Solve_OutOfBoundsRequest_IsRejected(string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await _fixture.Client.PostAsync(SolvePath, content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /api/v1/routing/travel-time-areas")]
    [Endpoint("GET /api/v1/routing")]
    public async Task Solve_WithoutRoutingEntitlement_ReturnsPaymentRequiredAndDescribesItUnavailable()
    {
        await using var community = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Community)
            .ConfigureServices(services =>
            {
                services.RemoveAll<IRoutingProvider>();
                services.AddScoped<IRoutingProvider, MockRoutingProvider>();
            });
        await community.InitializeAsync();

        using var response = await community.Client.PostAsJsonAsync(SolvePath, new
        {
            origin = new { longitude = -122.4, latitude = 37.7 },
            minutes = new[] { 5.0 },
        });
        using var description = await GetJsonAsync(community.Client, "/api/v1/routing");

        response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        description.RootElement.GetProperty("travelTimeAreas").GetProperty("available").GetBoolean().Should().BeFalse();
        description.RootElement.GetProperty("capabilities").GetArrayLength().Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /api/v1/routing/travel-time-areas")]
    [Endpoint("GET /api/v1/routing")]
    public async Task Solve_ProviderWithoutNetwork_ReturnsNotImplemented()
    {
        await using var unavailable = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureServices(services =>
            {
                services.RemoveAll<IRoutingProvider>();
                services.AddScoped<IRoutingProvider, UnavailableRoutingProvider>();
            });
        await unavailable.InitializeAsync();

        using var response = await unavailable.Client.PostAsJsonAsync(SolvePath, new
        {
            origin = new { longitude = -122.4, latitude = 37.7 },
            minutes = new[] { 5.0 },
        });
        using var description = await GetJsonAsync(unavailable.Client, "/api/v1/routing");

        response.StatusCode.Should().Be(HttpStatusCode.NotImplemented);
        description.RootElement.GetProperty("travelTimeAreas").GetProperty("available").GetBoolean().Should().BeFalse();
        description.RootElement.GetProperty("capabilities").GetArrayLength().Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/routing/route")]
    public async Task SolveRoute_ValidStops_ReturnsLineStringAndDirections()
    {
        using var response = await _fixture.Client.PostAsJsonAsync(RoutePath, new
        {
            stops = new[]
            {
                new { longitude = -122.4, latitude = 37.7 },
                new { longitude = -122.3, latitude = 37.8 },
            },
            travelMode = "walking",
        });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        root.GetProperty("solved").GetBoolean().Should().BeTrue();
        root.GetProperty("travelMode").GetString().Should().Be("walking");
        root.GetProperty("geometry").GetProperty("type").GetString().Should().Be("LineString");
        root.GetProperty("totalLengthMeters").GetDouble().Should().BeGreaterThan(0);
        root.GetProperty("totalTimeMinutes").GetDouble().Should().BeGreaterThan(0);
        var directions = root.GetProperty("directions").EnumerateArray().ToArray();
        directions.Should().NotBeEmpty();
        directions[0].GetProperty("maneuverType").GetString().Should().Be("depart");
        directions[^1].GetProperty("maneuverType").GetString().Should().Be("arrive");
    }

    [IntegrationTheory]
    [Operation(Operations.Validation)]
    [Endpoint("POST /api/v1/routing/route")]
    [InlineData("""{"stops":[{"longitude":-122.4,"latitude":37.7}]}""")]
    [InlineData("""{"stops":[]}""")]
    [InlineData("""{}""")]
    [InlineData("""{"stops":[{"longitude":-190,"latitude":37.7},{"longitude":-122.3,"latitude":37.8}]}""")]
    [InlineData("""{"stops":[{"longitude":-122.4},{"longitude":-122.3,"latitude":37.8}]}""")]
    [InlineData("""{"stops":[{"longitude":-122.4,"latitude":37.7},{"longitude":-122.3,"latitude":37.8}],"travelMode":"teleport"}""")]
    [InlineData("""not json""")]
    public async Task SolveRoute_InvalidRequest_IsRejected(string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await _fixture.Client.PostAsync(RoutePath, content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /api/v1/routing/route")]
    public async Task SolveRoute_WithoutRoutingEntitlement_ReturnsPaymentRequired()
    {
        await using var community = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Community)
            .ConfigureServices(services =>
            {
                services.RemoveAll<IRoutingProvider>();
                services.AddScoped<IRoutingProvider, MockRoutingProvider>();
            });
        await community.InitializeAsync();

        using var response = await community.Client.PostAsJsonAsync(RoutePath, new
        {
            stops = new[]
            {
                new { longitude = -122.4, latitude = 37.7 },
                new { longitude = -122.3, latitude = 37.8 },
            },
        });

        response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /api/v1/routing/route")]
    public async Task SolveRoute_ProviderWithoutNetwork_ReturnsNotImplemented()
    {
        await using var unavailable = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureServices(services =>
            {
                services.RemoveAll<IRoutingProvider>();
                services.AddScoped<IRoutingProvider, UnavailableRoutingProvider>();
            });
        await unavailable.InitializeAsync();

        using var response = await unavailable.Client.PostAsJsonAsync(RoutePath, new
        {
            stops = new[]
            {
                new { longitude = -122.4, latitude = 37.7 },
                new { longitude = -122.3, latitude = 37.8 },
            },
        });

        response.StatusCode.Should().Be(HttpStatusCode.NotImplemented);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/capabilities/manifest")]
    public async Task Manifest_ProviderWithNetwork_AdvertisesTravelTimeAreas()
    {
        using var manifest = await GetJsonAsync(_fixture.Client, "/api/v1/capabilities/manifest");

        var capability = manifest.RootElement.GetProperty("capabilities").EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == "routing.travel-time-areas");
        capability.GetProperty("available").GetBoolean().Should().BeTrue();
        capability.GetProperty("entitlementKey").GetString().Should().Be("routing.solve");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/capabilities/manifest")]
    [Endpoint("GET /api/v1/routing")]
    public async Task Manifest_DatabaseWithoutRoutingNetwork_ReportsTravelTimeAreasUnavailable()
    {
        await using var plainPostgis = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);
        await plainPostgis.InitializeAsync();

        using var manifest = await GetJsonAsync(plainPostgis.Client, "/api/v1/capabilities/manifest");
        using var description = await GetJsonAsync(plainPostgis.Client, "/api/v1/routing");

        var capability = manifest.RootElement.GetProperty("capabilities").EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == "routing.travel-time-areas");
        capability.GetProperty("available").GetBoolean().Should().BeFalse();
        capability.GetProperty("reasonCode").GetString().Should().Be("dependency-unavailable");
        description.RootElement.GetProperty("travelTimeAreas").GetProperty("available").GetBoolean().Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /api/v1/routing/travel-time-areas")]
    [Endpoint("GET /api/v1/capabilities/manifest")]
    public async Task Solve_NetworkListCannotBeReadForAMoment_IsRetryableAndKeepsTheManifest()
    {
        var datasets = Substitute.For<INetworkDatasetResolver>();
        datasets.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<NetworkDataset?>(new ServiceUnavailableException("Database connection failed.")));
        await using var outage = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureServices(services =>
            {
                services.RemoveAll<INetworkDatasetResolver>();
                services.AddScoped(_ => datasets);
            });
        await outage.InitializeAsync();

        using var response = await outage.Client.PostAsJsonAsync(SolvePath, new
        {
            origin = new { longitude = -122.4, latitude = 37.7 },
            minutes = new[] { 5.0 },
        });
        using var manifest = await GetJsonAsync(outage.Client, "/api/v1/capabilities/manifest");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter.Should().NotBeNull();
        manifest.RootElement.GetProperty("capabilities").EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == "routing.travel-time-areas")
            .GetProperty("available").GetBoolean().Should().BeFalse();
    }

    private static async Task<JsonDocument> GetJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body);
    }
}
