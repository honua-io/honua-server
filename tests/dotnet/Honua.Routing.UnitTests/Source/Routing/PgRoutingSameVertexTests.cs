// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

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

    public static TheoryData<Exception> PassingReadFailures => new()
    {
        new ServiceUnavailableException("Database connection failed."),
        new TimeoutException(),
        new ConnectionLostException(),
    };

    [Theory]
    [MemberData(nameof(PassingReadFailures))]
    public async Task IsNetworkAvailableAsync_ListOfNetworksCannotBeReadForAMoment_IsRetryable(Exception failure)
    {
        var refusal = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => ProviderReading(failure).IsNetworkAvailableAsync(CancellationToken.None));

        Assert.NotNull(refusal.RetryAfterSeconds);
    }

    [Fact]
    public async Task IsNetworkAvailableAsync_InvalidRegistration_HasNoNetwork()
        => Assert.False(await ProviderReading(new InvalidOperationException("invalid profile"))
            .IsNetworkAvailableAsync(CancellationToken.None));

    [Fact]
    public async Task GetCapabilitiesAsync_RegisteredNetworkHasNoRoadTables_IsUnavailable()
    {
        var unusable = new InvalidOperationException("Network dataset requires a fully backed 'driving' travel profile.");

        var refusal = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => ProviderReading(unusable).GetCapabilitiesAsync(CancellationToken.None));

        Assert.Same(unusable, refusal.InnerException);
    }

    private static PgRoutingProvider ProviderReading(Exception failure)
        => new(
            new SingleSessionFactory(new NetworkAvailabilitySession(NetworkTableState.Populated)),
            NullLogger<PgRoutingProvider>.Instance,
            new FailingDatasetResolver(failure),
            Options.Create(new RoutingConfiguration()),
            new RoutingSolveCapacityLimiter());

    private sealed class ConnectionLostException : DbException
    {
        public override bool IsTransient => true;
    }

    private sealed class FailingDatasetResolver(Exception failure) : INetworkDatasetResolver
    {
        public Task<NetworkDataset?> ResolveAsync(string datasetId, CancellationToken cancellationToken = default)
            => Task.FromException<NetworkDataset?>(failure);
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

    [Fact]
    public async Task ShadowTopologyBuilder_WithDeclaredTravelProfiles_CopiesEveryProfileCostColumn()
    {
        const string profilesJson =
            """[{"name":"driving","forwardCostColumn":"drive_cost","reverseCostColumn":"drive_rev_cost"},{"name":"walking","forwardCostColumn":"walk_cost","reverseCostColumn":"walk_rev_cost"}]""";
        await using var session = new ShadowBuilderSqlSession(
            4326,
            profilesJson,
            ["drive_cost", "drive_rev_cost", "walk_cost", "walk_rev_cost"]);
        var builder = new NetworkTopologyShadowTopologyBuilder(new SingleSessionFactory(session));

        await builder.BuildAsync("roads", 1, 1, CancellationToken.None);

        var createEdgesSql = Assert.Single(session.Sql, sql => sql.StartsWith("CREATE TABLE", StringComparison.Ordinal) && sql.Split('\n')[0].Contains("_edges AS", StringComparison.Ordinal));
        Assert.Contains("\"drive_cost\"", createEdgesSql, StringComparison.Ordinal);
        Assert.Contains("\"drive_rev_cost\"", createEdgesSql, StringComparison.Ordinal);
        Assert.Contains("\"walk_cost\"", createEdgesSql, StringComparison.Ordinal);
        Assert.Contains("\"walk_rev_cost\"", createEdgesSql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShadowTopologyBuilder_WithMissingDeclaredProfileColumn_RefusesRebuild()
    {
        const string profilesJson =
            """[{"name":"driving","forwardCostColumn":"cost","reverseCostColumn":"reverse_cost"},{"name":"walking","forwardCostColumn":"walk_cost","reverseCostColumn":"walk_rev_cost"}]""";
        await using var session = new ShadowBuilderSqlSession(
            4326,
            profilesJson,
            ["cost", "reverse_cost"]);
        var builder = new NetworkTopologyShadowTopologyBuilder(new SingleSessionFactory(session));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => builder.BuildAsync("roads", 1, 1, CancellationToken.None));
        Assert.Contains("walk_cost", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SolveRoute_OnPromotedShadowTableWithTurnRestrictions_UsesPgrTrsp()
    {
        await using var session = new RestrictedShadowRoutingSession();
        var dataset = new NetworkDataset("roads", "Roads", "honua.topology_shadow_roads_1_edges", "honua.topology_shadow_roads_1_vertices", 4326);
        var provider = new PgRoutingProvider(
            new SingleSessionFactory(session),
            NullLogger<PgRoutingProvider>.Instance,
            new StaticDatasetResolver(dataset),
            Microsoft.Extensions.Options.Options.Create(new RoutingConfiguration { NetworkDatasetId = "roads" }),
            new RoutingSolveCapacityLimiter());

        var result = await provider.SolveRouteAsync(
            new RouteSolveRequest([new RoutePoint(0, 0), new RoutePoint(0.01, 0)]),
            CancellationToken.None);

        Assert.True(result.Solved);
        var trspSql = Assert.Single(session.Sql, sql => sql.Contains("pgr_trsp(", StringComparison.Ordinal));
        Assert.Contains("network_topology_restriction_edits", trspSql, StringComparison.Ordinal);
        Assert.Contains("Infinity", trspSql, StringComparison.Ordinal);
        Assert.Contains("required", trspSql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(4326, 2)]
    [InlineData(3857, 0)]
    public async Task ShadowTopologyBuilder_CreatesGeographyGistIndexesOnlyForGeographicNetworks(
        int networkSrid,
        int expectedIndexCount)
    {
        await using var session = new ShadowBuilderSqlSession(networkSrid);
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

    private sealed class ShadowBuilderSqlSession(
        int networkSrid,
        string? travelProfilesJson = null,
        string[]? numericColumns = null) : ScriptedRoutingSqlSession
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
            if (sql.Contains("to_regclass('honua.network_datasets')", StringComparison.Ordinal))
            {
                return [[travelProfilesJson is not null]];
            }

            if (sql.Contains("FROM honua.network_datasets", StringComparison.Ordinal))
            {
                return travelProfilesJson is null ? [] : [[travelProfilesJson]];
            }

            if (sql.Contains("spatial_ref_sys", StringComparison.Ordinal))
            {
                return [[networkSrid == 4326]];
            }

            if (sql.Contains("FROM honua.network_topology_generations", StringComparison.Ordinal))
            {
                return [["public.ways", "public.ways_vertices_pgr"]];
            }

            if (sql.Contains("information_schema.columns", StringComparison.Ordinal))
            {
                var columns = numericColumns ?? ["cost", "reverse_cost"];
                return columns.Select(static c => new object?[] { c }).ToList();
            }

            if (sql.Contains("SELECT COUNT(*)", StringComparison.Ordinal))
            {
                return [[2L, 3L, 0L]];
            }

            throw new InvalidOperationException("Unexpected shadow builder SQL: " + sql);
        }
    }

    private sealed class StaticDatasetResolver(NetworkDataset dataset) : INetworkDatasetResolver
    {
        public Task<NetworkDataset?> ResolveAsync(string datasetId, CancellationToken cancellationToken = default)
            => Task.FromResult<NetworkDataset?>(dataset);
    }

    private sealed class RestrictedShadowRoutingSession : ScriptedRoutingSqlSession
    {
        protected override List<object?[]> RowsFor(string sql, object? parameters)
        {
            var args = parameters as IReadOnlyDictionary<string, object?>;
            if (sql.Contains("pgr_trsp(", StringComparison.Ordinal))
            {
                var source = Convert.ToInt64(args!["source"], System.Globalization.CultureInfo.InvariantCulture);
                return [[source, 10L, 1d]];
            }

            if (sql.Contains("network_topology_restriction_edits", StringComparison.Ordinal)
                && sql.Contains("to_regclass", StringComparison.Ordinal))
            {
                return [[true]];
            }

            if (sql.Contains("topology_shadow_roads_1_vertices", StringComparison.Ordinal))
            {
                return [SnappedVertexRow(args!)];
            }

            if (sql.Contains("ST_MakeLine", StringComparison.Ordinal) && sql.Contains("WITH steps", StringComparison.Ordinal))
            {
                return [["{\"type\":\"LineString\",\"coordinates\":[[0,0],[0.01,0]]}", 100d]];
            }

            throw new InvalidOperationException("Unexpected restricted routing SQL: " + sql);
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
