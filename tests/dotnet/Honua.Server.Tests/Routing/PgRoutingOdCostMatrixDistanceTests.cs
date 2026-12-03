// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Honua.Server.Tests.Routing;

// PgRoutingFixture's 3 x 3 grid at 0.01-degree steps from the origin. Every least-cost path from
// (0, 0) to (0.02, 0.02) crosses two 0.01-degree east steps and two 0.01-degree north steps.
public sealed class PgRoutingOdCostMatrixDistanceTests(PgRoutingFixture network) : IClassFixture<PgRoutingFixture>
{
    private const string RoutingTestEnv = "HONUA_ROUTING_TEST";

    // WGS 84 near the equator: a*pi/180 per degree of longitude, a(1-e^2)*pi/180 per degree of latitude.
    private const double MetersPerDegreeLongitude = 6378137.0 * Math.PI / 180.0;
    private const double MetersPerDegreeLatitude = 6335439.327 * Math.PI / 180.0;

    [RoutingTest(RoutingTestEnv)]
    public async Task SolveOdCostMatrix_DistinctVertices_ReportsTheNetworkDistanceOfTheLeastCostPath()
    {
        using var capacityLimiter = new RoutingSolveCapacityLimiter();
        var provider = new PgRoutingProvider(
            new FixtureDatabaseSessionFactory(new FixtureDatabaseConnectionProvider(network.DataSource, network.ConnectionString)),
            NullLogger<PgRoutingProvider>.Instance,
            new ProfiledNetworkDatasetResolver(),
            Options.Create(new RoutingConfiguration()),
            capacityLimiter);

        var result = await provider.SolveOdCostMatrixAsync(
            new OdCostMatrixSolveRequest([new RoutePoint(0, 0)], [new RoutePoint(0.02, 0.02), new RoutePoint(0.01, 0)]),
            CancellationToken.None);

        var expectedDiagonalMeters = 0.02 * (MetersPerDegreeLongitude + MetersPerDegreeLatitude);
        result.Lines.Single(line => line.DestinationId == 0).TotalLengthMeters
            .Should().BeApproximately(expectedDiagonalMeters, 1.0);
        result.Lines.Single(line => line.DestinationId == 1).TotalLengthMeters
            .Should().BeApproximately(0.01 * MetersPerDegreeLongitude, 1.0);
    }
}
