// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace Honua.Server.Tests.Routing;

// PgRoutingFixture's 3 x 3 grid: vertices 1-9 at 0.01-degree steps (1 at the origin, 3 at
// (0.02, 0), 7 at (0, 0.02), 9 at (0.02, 0.02)); each edge costs 1 driving minute, 2 walking
// minutes and about 1.1 km. From vertex 1 one minute reaches 1, 2 and 4; two minutes add 3, 5 and 7.
public sealed class TravelTimeAreaPgRoutingTests : IClassFixture<PgRoutingFixture>, IAsyncLifetime
{
    private const string RoutingTestEnv = "HONUA_ROUTING_TEST";
    private const string SolvePath = "/api/v1/routing/travel-time-areas";

    private readonly PgRoutingFixture _network;
    private readonly WebAppFixture _fixture;

    public TravelTimeAreaPgRoutingTests(PgRoutingFixture network)
    {
        _network = network ?? throw new ArgumentNullException(nameof(network));
        _fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureServices(services =>
            {
                services.RemoveAll<IRoutingProvider>();
                services.AddScoped<IRoutingProvider>(_ => new PgRoutingProvider(
                    new FixtureDatabaseSessionFactory(
                        new FixtureDatabaseConnectionProvider(network.DataSource, network.ConnectionString)),
                    NullLogger<PgRoutingProvider>.Instance,
                    new ProfiledNetworkDatasetResolver(),
                    Options.Create(new RoutingConfiguration()),
                    new RoutingSolveCapacityLimiter()));
            });
    }

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [RoutingTest(RoutingTestEnv)]
    public async Task Solve_MinuteLimits_CoverExactlyTheVerticesReachableInTime()
    {
        var areas = await SolveAsync(new { origin = Origin, minutes = new[] { 1.0, 2.0 } });

        (await CoveredVerticesAsync(areas[0])).Should().Equal(1, 2, 4);
        (await CoveredVerticesAsync(areas[1])).Should().Equal(1, 2, 3, 4, 5, 7);
    }

    [RoutingTest(RoutingTestEnv)]
    public async Task Solve_MeterLimits_CoverExactlyTheVerticesReachableByDistance()
    {
        var areas = await SolveAsync(new { origin = Origin, meters = new[] { 1_200.0, 2_300.0 } });

        (await CoveredVerticesAsync(areas[0])).Should().Equal(1, 2, 4);
        (await CoveredVerticesAsync(areas[1])).Should().Equal(1, 2, 3, 4, 5, 7);
    }

    [RoutingTest(RoutingTestEnv)]
    public async Task Solve_WalkingMode_UsesTheWalkingCosts()
    {
        var areas = await SolveAsync(new { origin = Origin, minutes = new[] { 2.0 }, travelMode = "walking" });

        (await CoveredVerticesAsync(areas[0])).Should().Equal(1, 2, 4);
    }

    [RoutingTest(RoutingTestEnv)]
    public async Task Solve_LimitBelowOneEdge_ReturnsNoPolygon()
    {
        var areas = await SolveAsync(new { origin = Origin, minutes = new[] { 0.5 } });

        areas.Should().ContainSingle().Which.Should().BeNull();
    }

    [RoutingTest(RoutingTestEnv)]
    public async Task Describe_NetworkWithPgRouting_IsAvailable()
    {
        using var response = await _fixture.Client.GetAsync("/api/v1/routing");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var description = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        description.RootElement.GetProperty("travelTimeAreas").GetProperty("available").GetBoolean().Should().BeTrue();
        description.RootElement.GetProperty("travelTimeAreas").GetProperty("travelModes").EnumerateArray()
            .Select(mode => mode.GetString()).Should().Equal("driving", "walking");
    }

    private static object Origin => new { longitude = 0.0, latitude = 0.0 };

    private async Task<string?[]> SolveAsync(object request)
    {
        using var response = await _fixture.Client.PostAsJsonAsync(SolvePath, request);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("areas").EnumerateArray()
            .Select(area => area.GetProperty("geometry") is { ValueKind: JsonValueKind.Object } geometry
                ? geometry.GetRawText()
                : null)
            .ToArray();
    }

    private async Task<long[]> CoveredVerticesAsync(string? geometryGeoJson)
    {
        geometryGeoJson.Should().NotBeNull();
        await using var connection = await _network.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT id FROM public.ways_vertices_pgr
            WHERE ST_Covers(ST_SetSRID(ST_GeomFromGeoJSON(@area), 4326), the_geom)
            ORDER BY id
            """,
            connection);
        command.Parameters.AddWithValue("area", geometryGeoJson!);
        var covered = new List<long>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            covered.Add(reader.GetInt64(0));
        }

        return [.. covered];
    }
}
