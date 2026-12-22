// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Routing;

[Trait("Tier", "Fast")]
public sealed class PgRoutingSameVertexTests
{
    [Fact]
    public async Task SolveRoute_SameVertexLeg_KeepsTheEarlierPath()
    {
        var session = new ScriptedRoutingSession();
        var provider = CreateProvider(session);

        var result = await provider.SolveRouteAsync(
            new RouteSolveRequest(
            [
                new RoutePoint(0, 0),
                new RoutePoint(0.01, 0),
                new RoutePoint(0.01, 0),
            ]),
            CancellationToken.None);

        Assert.True(result.Solved);
        Assert.Contains("LineString", result.RouteGeometryGeoJson, StringComparison.Ordinal);
        Assert.Equal(1, result.TotalTimeMinutes, precision: 3);
        // The repeated stop is not sent to pgr_dijkstra; only the real leg is.
        Assert.Equal(
            1,
            session.Sql.Count(sql => sql.Contains("pgr_dijkstra(", StringComparison.Ordinal)
                && !sql.Contains("pgr_dijkstraCost", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task SolveRoute_OnlySameVertex_ReturnsZeroCostDegeneratePath()
    {
        var session = new ScriptedRoutingSession();
        var provider = CreateProvider(session);

        var result = await provider.SolveRouteAsync(
            new RouteSolveRequest([new RoutePoint(0, 0), new RoutePoint(0, 0)]),
            CancellationToken.None);

        Assert.True(result.Solved);
        Assert.Equal(0, result.TotalTimeMinutes, precision: 3);
        Assert.Equal(0, result.TotalLengthMeters, precision: 3);
        Assert.Contains("LineString", result.RouteGeometryGeoJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SolveClosestFacility_CoLocatedFacility_RanksAtCostZero()
    {
        var session = new ScriptedRoutingSession();
        var provider = CreateProvider(session);

        var result = await provider.SolveClosestFacilityAsync(
            new ClosestFacilitySolveRequest(
                [new RoutePoint(0, 0)],
                [new RoutePoint(0, 0), new RoutePoint(0.02, 0.02)]),
            CancellationToken.None);

        var route = Assert.Single(result.Routes);
        Assert.Equal(0, route.FacilityId);
        Assert.Equal(1, route.Rank);
        Assert.Equal(0, route.TotalTimeMinutes, precision: 3);
    }

    [Fact]
    public async Task SolveOdCostMatrix_OriginEqualsDestination_EmitsZeroCostLine()
    {
        var session = new ScriptedRoutingSession();
        var provider = CreateProvider(session);

        var result = await provider.SolveOdCostMatrixAsync(
            new OdCostMatrixSolveRequest([new RoutePoint(0, 0)], [new RoutePoint(0, 0)]),
            CancellationToken.None);

        var line = Assert.Single(result.Lines);
        Assert.Equal(0, line.OriginId);
        Assert.Equal(0, line.DestinationId);
        Assert.Equal(0, line.TotalCostMinutes, precision: 3);
    }

    [Fact]
    public async Task SolveLocationAllocation_DemandOnFacility_IsReachableAtCostZero()
    {
        var session = new ScriptedRoutingSession();
        var provider = CreateProvider(session);

        var result = await provider.SolveLocationAllocationAsync(
            new LocationAllocationSolveRequest(
                [new RoutePoint(0, 0)],
                [new DemandPoint(new RoutePoint(0, 0))]),
            CancellationToken.None);

        var allocation = Assert.Single(result.Allocations);
        Assert.Equal(0, allocation.AllocatedFacilityId);
        Assert.Equal(0, allocation.ImpedanceMinutes, precision: 3);
    }

    [Fact]
    public async Task SolveLocationAllocation_UsesOutboundEdgesSql_AndGeographyVertexSnap()
    {
        await using var session = new ScriptedRoutingSession();
        var provider = CreateProvider(session);

        var result = await provider.SolveLocationAllocationAsync(
            new LocationAllocationSolveRequest(
                [new RoutePoint(0, 0)],
                [new DemandPoint(new RoutePoint(0.01, 0))]),
            CancellationToken.None);

        var allocation = Assert.Single(result.Allocations);
        Assert.Equal(0, allocation.AllocatedFacilityId);
        Assert.Contains(
            session.Sql,
            sql => sql.Contains("the_geom::geography <->", StringComparison.Ordinal));
        Assert.Contains(
            session.BoundParameters,
            p => p.TryGetValue("edges_sql", out var edgesSqlObj)
                 && edgesSqlObj is string edgesSql
                 && edgesSql.Contains("AS cost", StringComparison.Ordinal)
                 && edgesSql.Contains("AS reverse_cost", StringComparison.Ordinal)
                 && edgesSql.IndexOf("reverse_cost", StringComparison.Ordinal) > edgesSql.IndexOf("AS cost", StringComparison.Ordinal));
    }

    [Fact]
    public async Task IsNetworkAvailableAsync_ReturnsFalseWhenTablesAreEmpty_AndTrueWhenPopulated()
    {
        await using var emptySession = new NetworkAvailabilitySession(NetworkTableState.Empty);
        var emptyProvider = CreateProvider(emptySession);
        Assert.False(await emptyProvider.IsNetworkAvailableAsync(CancellationToken.None));
        Assert.Contains(emptySession.Sql, sql => sql.Contains("EXISTS (SELECT 1 FROM", StringComparison.Ordinal));

        await using var readySession = new NetworkAvailabilitySession(NetworkTableState.Populated);
        var readyProvider = CreateProvider(readySession);
        Assert.True(await readyProvider.IsNetworkAvailableAsync(CancellationToken.None));

        await using var missingSession = new NetworkAvailabilitySession(NetworkTableState.Missing);
        var missingProvider = CreateProvider(missingSession);
        Assert.False(await missingProvider.IsNetworkAvailableAsync(CancellationToken.None));
        Assert.DoesNotContain(missingSession.Sql, sql => sql.Contains("EXISTS (SELECT 1 FROM public.ways)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SolveRoute_MergeEdgeGeometry_NormalizesMultiLineStringEdges()
    {
        await using var session = new ScriptedRoutingSession();
        var provider = CreateProvider(session);

        var result = await provider.SolveRouteAsync(
            new RouteSolveRequest([new RoutePoint(0, 0), new RoutePoint(0.01, 0)]),
            CancellationToken.None);

        Assert.True(result.Solved);
        var mergeSql = Assert.Single(session.Sql, sql => sql.Contains("WITH steps", StringComparison.Ordinal));
        Assert.Contains("ST_LineMerge(o.raw_geom)", mergeSql, StringComparison.Ordinal);
        Assert.Contains("ST_Dump(", mergeSql, StringComparison.Ordinal);
        Assert.Contains("GeometryType(d.geom) = 'LINESTRING'", mergeSql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY ord, part_ord", mergeSql, StringComparison.Ordinal);
        Assert.Contains("SELECT SUM(ST_Length(raw_geom::geography)) FROM oriented", mergeSql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 0)]
    public async Task ShadowTopologyBuilder_CreatesGeographyGistIndexesOnlyForGeographicNetworks(
        bool hasGeographicCoordinates,
        int expectedIndexCount)
    {
        await using var session = new ShadowBuilderSqlSession(hasGeographicCoordinates);
        var builder = new NetworkTopologyShadowTopologyBuilder(new SingleSessionFactory(session));

        var result = await builder.BuildAsync("roads", 1, 1, CancellationToken.None);

        Assert.Equal(2, result.EdgeCount);
        Assert.Equal(
            expectedIndexCount,
            session.Sql.Count(sql => sql.Contains("USING GIST ((the_geom::geography))", StringComparison.Ordinal)));
    }

    private static PgRoutingProvider CreateProvider(IDatabaseSession session)
        => new(new SingleSessionFactory(session), NullLogger<PgRoutingProvider>.Instance);

    private sealed class SingleSessionFactory(IDatabaseSession session) : IDatabaseSessionFactory
    {
        public Task<IDatabaseSession> OpenAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(session);

        public Task<IDatabaseSession> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class ShadowBuilderSqlSession(bool hasGeographicCoordinates) : ScriptedRoutingSqlSession
    {
        public override Task<IDatabaseSession> BeginTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IDatabaseSession>(this);

        public override Task<int> ExecuteAsync(string sql, object? parameters = null, CancellationToken cancellationToken = default)
        {
            Sql.Add(sql);
            return Task.FromResult(0);
        }

        protected override List<object?[]> RowsFor(string sql, object? parameters)
        {
            if (sql.Contains("spatial_ref_sys", StringComparison.Ordinal))
            {
                return [[hasGeographicCoordinates]];
            }

            if (sql.Contains("FROM honua.network_topology_generations", StringComparison.Ordinal))
            {
                return [["public.ways", "public.ways_vertices_pgr"]];
            }

            if (sql.Contains("information_schema.columns", StringComparison.Ordinal))
            {
                return [["cost"], ["reverse_cost"]];
            }

            if (sql.Contains("SELECT COUNT(*)", StringComparison.Ordinal))
            {
                return [[2L, 3L, 0L]];
            }

            throw new InvalidOperationException("Unexpected shadow builder SQL: " + sql);
        }
    }

    private enum NetworkTableState
    {
        Missing,
        Empty,
        Populated,
    }

    private sealed class NetworkAvailabilitySession(NetworkTableState state) : ScriptedRoutingSqlSession
    {
        protected override List<object?[]> RowsFor(string sql, object? parameters)
        {
            if (sql.Contains("to_regclass", StringComparison.Ordinal))
            {
                return [[state != NetworkTableState.Missing]];
            }

            if (sql.Contains("EXISTS (SELECT 1 FROM", StringComparison.Ordinal))
            {
                return [[state == NetworkTableState.Populated]];
            }

            throw new InvalidOperationException("Unexpected availability SQL: " + sql);
        }
    }

    private sealed class ScriptedRoutingSession : ScriptedRoutingSqlSession
    {
        protected override List<object?[]> RowsFor(string sql, object? parameters)
        {
            var args = parameters as IReadOnlyDictionary<string, object?>;
            if (sql.Contains("ways_vertices_pgr", StringComparison.Ordinal))
            {
                return [SnappedVertexRow(args!)];
            }

            if (sql.Contains("pgr_dijkstraCost", StringComparison.Ordinal))
            {
                var source = Convert.ToInt64(args!["source"], System.Globalization.CultureInfo.InvariantCulture);
                var targets = (long[])args["targets"]!;
                var rows = new List<object?[]>();
                foreach (var target in targets)
                {
                    // pgRouting omits start = end. Any other pair has cost 1.
                    if (target != source)
                    {
                        rows.Add([target, 1d]);
                    }
                }

                return rows;
            }

            if (sql.Contains("pgr_dijkstra", StringComparison.Ordinal))
            {
                var source = Convert.ToInt64(args!["source"], System.Globalization.CultureInfo.InvariantCulture);
                var target = Convert.ToInt64(args["target"], System.Globalization.CultureInfo.InvariantCulture);
                if (source == target)
                {
                    return [];
                }

                return [[source, 10L, 1d]];
            }

            if (sql.Contains("ST_MakeLine", StringComparison.Ordinal) && sql.Contains("WITH steps", StringComparison.Ordinal))
            {
                return [["{\"type\":\"LineString\",\"coordinates\":[[0,0],[0.01,0]]}", 100d]];
            }

            if (sql.Contains("ST_MakeLine", StringComparison.Ordinal))
            {
                return [["{\"type\":\"LineString\",\"coordinates\":[[0,0],[0,0]]}"]];
            }

            throw new InvalidOperationException("Unexpected routing SQL: " + sql);
        }
    }
}
