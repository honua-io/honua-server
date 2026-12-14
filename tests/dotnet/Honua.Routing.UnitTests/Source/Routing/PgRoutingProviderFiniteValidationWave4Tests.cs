// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Routing.UnitTests.Routing;

[Trait("Tier", "Fast")]
[Trait("Category", "Unit")]
public sealed class PgRoutingProviderFiniteValidationWave4Tests
{
    [Theory]
    [InlineData(double.NaN, 0d)]
    [InlineData(double.PositiveInfinity, 0d)]
    [InlineData(0d, double.NegativeInfinity)]
    public async Task SolveRouteAsync_NonFiniteStop_ThrowsBudgetExceptionBeforeOpeningSession(double lon, double lat)
    {
        var provider = CreateProvider();

        await Assert.ThrowsAsync<RoutingSolveBudgetExceededException>(() =>
            provider.SolveRouteAsync(
                new RouteSolveRequest([new RoutePoint(lon, lat), new RoutePoint(1, 1)]),
                CancellationToken.None));
    }

    [Fact]
    public async Task SolveServiceAreaAsync_NonFiniteFacility_ThrowsBudgetExceptionBeforeOpeningSession()
    {
        var provider = CreateProvider();

        await Assert.ThrowsAsync<RoutingSolveBudgetExceededException>(() =>
            provider.SolveServiceAreaAsync(
                new ServiceAreaSolveRequest([new RoutePoint(double.NaN, 0)], [5.0]),
                CancellationToken.None));
    }

    [Fact]
    public async Task SolveClosestFacilityAsync_NonFinitePointOrCutoff_ThrowsBudgetExceptionBeforeOpeningSession()
    {
        var provider = CreateProvider();

        await Assert.ThrowsAsync<RoutingSolveBudgetExceededException>(() =>
            provider.SolveClosestFacilityAsync(
                new ClosestFacilitySolveRequest([new RoutePoint(double.PositiveInfinity, 0)], [new RoutePoint(1, 1)]),
                CancellationToken.None));

        await Assert.ThrowsAsync<RoutingSolveBudgetExceededException>(() =>
            provider.SolveClosestFacilityAsync(
                new ClosestFacilitySolveRequest(
                    [new RoutePoint(0, 0)],
                    [new RoutePoint(1, 1)],
                    Cutoff: double.PositiveInfinity),
                CancellationToken.None));
    }

    [Fact]
    public async Task SolveOdCostMatrixAsync_NonFinitePointOrCutoff_ThrowsBudgetExceptionBeforeOpeningSession()
    {
        var provider = CreateProvider();

        await Assert.ThrowsAsync<RoutingSolveBudgetExceededException>(() =>
            provider.SolveOdCostMatrixAsync(
                new OdCostMatrixSolveRequest([new RoutePoint(0, double.NaN)], [new RoutePoint(1, 1)]),
                CancellationToken.None));

        await Assert.ThrowsAsync<RoutingSolveBudgetExceededException>(() =>
            provider.SolveOdCostMatrixAsync(
                new OdCostMatrixSolveRequest([new RoutePoint(0, 0)], [new RoutePoint(1, 1)])
                {
                    Cutoff = double.PositiveInfinity,
                },
                CancellationToken.None));
    }

    [Fact]
    public async Task SolveLocationAllocationAsync_NonFiniteDemandWeightOrCutoff_ThrowsBudgetExceptionBeforeOpeningSession()
    {
        var provider = CreateProvider();

        await Assert.ThrowsAsync<RoutingSolveBudgetExceededException>(() =>
            provider.SolveLocationAllocationAsync(
                new LocationAllocationSolveRequest(
                    [new RoutePoint(0, 0)],
                    [new DemandPoint(new RoutePoint(1, 1), double.PositiveInfinity)]),
                CancellationToken.None));

        await Assert.ThrowsAsync<RoutingSolveBudgetExceededException>(() =>
            provider.SolveLocationAllocationAsync(
                new LocationAllocationSolveRequest(
                    [new RoutePoint(0, 0)],
                    [new DemandPoint(new RoutePoint(1, 1), 1.0)],
                    ImpedanceCutoff: double.NaN),
                CancellationToken.None));
    }

    private static PgRoutingProvider CreateProvider()
        => new(new ThrowingSessionFactory(), NullLogger<PgRoutingProvider>.Instance);

    private sealed class ThrowingSessionFactory : IDatabaseSessionFactory
    {
        public Task<IDatabaseSession> OpenAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Non-finite inputs must be rejected before opening a database session.");

        public Task<IDatabaseSession> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Non-finite inputs must be rejected before opening a transaction.");
    }
}
