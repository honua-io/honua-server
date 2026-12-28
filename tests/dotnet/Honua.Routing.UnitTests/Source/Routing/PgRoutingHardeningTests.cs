// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;
using Honua.Server.Tests.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Routing.UnitTests.Routing;

[Trait("Tier", "Fast")]
[Trait("Category", "Unit")]
public sealed class PgRoutingHardeningTests
{
    private const string ShadowEdgesTable = "honua.topology_shadow_roads_1_edges";
    private const string ShadowVerticesTable = "honua.topology_shadow_roads_1_vertices";

    private static NetworkDataset ShadowDataset()
        => new("roads", "Roads", ShadowEdgesTable, ShadowVerticesTable, 4326);

    [Fact]
    public void BuildRestrictionsQuery_ChecksViaVertexAggregatesRequiredAndScalesPenalty()
    {
        var secondsSql = PgRoutingTurnRestrictions.BuildRestrictionsQuery(
            new TurnRestrictionContext(ShadowDataset(), RoutingCostUnit.Seconds));

        secondsSql.Should().Contain($"JOIN {ShadowVerticesTable} vv ON vv.vertex_ref = r.via_vertex_id");
        secondsSql.Should().Contain("AND (fe.source = vv.id OR fe.target = vv.id)");
        secondsSql.Should().Contain("AND (te.source = vv.id OR te.target = vv.id)");
        secondsSql.Should().Contain("GROUP BY r.dataset_id, r.generation, r.from_edge_id, r.via_vertex_id");
        secondsSql.Should().Contain("WHERE NOT EXISTS (");
        secondsSql.Should().NotContain("other.gid <> fe.gid");
        secondsSql.Should().Contain("r.penalty::double precision * 60");

        var hoursSql = PgRoutingTurnRestrictions.BuildRestrictionsQuery(
            new TurnRestrictionContext(ShadowDataset(), RoutingCostUnit.Hours));
        hoursSql.Should().Contain("r.penalty::double precision / 60");

        var minutesSql = PgRoutingTurnRestrictions.BuildRestrictionsQuery(
            new TurnRestrictionContext(ShadowDataset(), RoutingCostUnit.Minutes));
        minutesSql.Should().Contain("ELSE r.penalty::double precision END");
    }

    [Fact]
    public void BuildRestrictionsQuery_ReverseDirection_SwapsRestrictionPathOrder()
    {
        var sql = PgRoutingTurnRestrictions.BuildRestrictionsQuery(
            new TurnRestrictionContext(ShadowDataset(), RoutingCostUnit.Minutes, TurnRestrictionDirection.Reversed));

        sql.Should().Contain("ARRAY[te.gid, fe.gid]::bigint[]");
        sql.Should().Contain("ARRAY[other.gid, fe.gid]::bigint[]");
    }

    [Fact]
    public async Task SolveClosestFacility_OnRestrictedShadowTable_ToFacility_UsesForwardPgrTrsp()
    {
        await using var session = HardeningRoutingSession.WithRestrictions(ShadowVerticesTable);
        var provider = CreateProvider(session, ShadowDataset());

        var result = await provider.SolveClosestFacilityAsync(
            new ClosestFacilitySolveRequest(
                [new RoutePoint(0, 0)],
                [new RoutePoint(0.01, 0), new RoutePoint(0.02, 0.02)],
                DefaultTargetFacilityCount: 2,
                Direction: ClosestFacilityTravelDirection.ToFacility),
            CancellationToken.None);

        result.Routes.Should().HaveCount(2);
        session.Sql.Should().Contain(sql => sql.Contains("pgr_trsp(", StringComparison.Ordinal));
        session.Sql.Should().NotContain(sql => sql.Contains("pgr_dijkstraCost", StringComparison.Ordinal));
        AssertRestrictionsContain(session, "ARRAY[fe.gid, te.gid]::bigint[]");
    }

    [Fact]
    public async Task SolveClosestFacility_OnRestrictedShadowTable_FromFacility_UsesReversedPgrTrsp()
    {
        await using var session = HardeningRoutingSession.WithRestrictions(ShadowVerticesTable);
        var provider = CreateProvider(session, ShadowDataset());

        var result = await provider.SolveClosestFacilityAsync(
            new ClosestFacilitySolveRequest(
                [new RoutePoint(0, 0)],
                [new RoutePoint(0.01, 0), new RoutePoint(0.02, 0.02)],
                DefaultTargetFacilityCount: 2,
                Direction: ClosestFacilityTravelDirection.FromFacility),
            CancellationToken.None);

        result.Routes.Should().HaveCount(2);
        session.Sql.Should().Contain(sql => sql.Contains("pgr_trsp(", StringComparison.Ordinal));
        session.Sql.Should().NotContain(sql => sql.Contains("pgr_dijkstraCost", StringComparison.Ordinal));
        AssertRestrictionsContain(session, "ARRAY[te.gid, fe.gid]::bigint[]");
    }

    private static void AssertRestrictionsContain(HardeningRoutingSession session, string expectedPath)
    {
        var restrictions = session.BoundParameters
            .Where(p => p.ContainsKey("restrictions_sql"))
            .Select(p => (string)p["restrictions_sql"]!)
            .ToList();
        restrictions.Should().NotBeEmpty();
        restrictions.Should().AllSatisfy(r => r.Should().Contain(expectedPath));
    }

    [Fact]
    public async Task SolveClosestFacility_MultipleTargets_BatchesLegAndMergeQueries()
    {
        await using var session = HardeningRoutingSession.WithoutRestrictions("ways_vertices_pgr");
        var provider = CreateProvider(session, dataset: null);

        var result = await provider.SolveClosestFacilityAsync(
            new ClosestFacilitySolveRequest(
                [new RoutePoint(0, 0)],
                [new RoutePoint(0.01, 0), new RoutePoint(0.02, 0.02), new RoutePoint(0.03, 0.03)],
                DefaultTargetFacilityCount: 3),
            CancellationToken.None);

        result.Routes.Should().HaveCount(3);
        session.Sql.Count(sql => sql.Contains("pgr_dijkstra(", StringComparison.Ordinal)).Should().Be(1);
        session.Sql.Count(sql => sql.Contains("ST_MakeLine", StringComparison.Ordinal)).Should().Be(1);
        session.Sql.Should().Contain(sql => sql.Contains("unnest(@path_ids)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SolveClosestFacility_NonFiniteAndNegativeCosts_AreExcludedFromRanking()
    {
        await using var session = HardeningRoutingSession.WithoutRestrictions("ways_vertices_pgr");
        session.CostOverrides = new Dictionary<long, double>
        {
            [2] = double.NaN,
            [9] = double.PositiveInfinity,
            [12] = -5.0,
            [15] = 4.0,
        };
        var provider = CreateProvider(session, dataset: null);

        var result = await provider.SolveClosestFacilityAsync(
            new ClosestFacilitySolveRequest(
                [new RoutePoint(0, 0)],
                [
                    new RoutePoint(0.01, 0),
                    new RoutePoint(0.02, 0.02),
                    new RoutePoint(0.03, 0.03),
                    new RoutePoint(0.04, 0.04),
                ],
                DefaultTargetFacilityCount: 4),
            CancellationToken.None);

        var route = result.Routes.Should().ContainSingle().Subject;
        route.FacilityId.Should().Be(3);
        route.Rank.Should().Be(1);
        route.TotalTimeMinutes.Should().Be(4.0);
    }

    [Fact]
    public async Task SolveOdCostMatrix_SinglePassComputesCostAndLengthAndDropsNonFiniteCosts()
    {
        await using var session = HardeningRoutingSession.WithoutRestrictions("ways_vertices_pgr");
        session.CostOverrides = new Dictionary<long, double>
        {
            [2] = double.NaN,
            [9] = double.PositiveInfinity,
            [12] = -1.0,
            [15] = 3.5,
        };
        var provider = CreateProvider(session, dataset: null);

        var result = await provider.SolveOdCostMatrixAsync(
            new OdCostMatrixSolveRequest(
                [new RoutePoint(0, 0)],
                [
                    new RoutePoint(0.01, 0),
                    new RoutePoint(0.02, 0.02),
                    new RoutePoint(0.03, 0.03),
                    new RoutePoint(0.04, 0.04),
                ])
            {
                Cutoff = 10.0,
            },
            CancellationToken.None);

        session.Sql.Should().NotContain(sql => sql.Contains("pgr_dijkstraCost", StringComparison.Ordinal));
        session.Sql.Count(sql => sql.Contains("pgr_dijkstra(", StringComparison.Ordinal)).Should().Be(1);
        var line = result.Lines.Should().ContainSingle().Subject;
        line.DestinationId.Should().Be(3);
        line.DestinationRank.Should().Be(1);
        line.TotalCostMinutes.Should().Be(3.5);
        line.TotalLengthMeters.Should().Be(250.0);
    }

    [Fact]
    public async Task SolveOdCostMatrix_AndLocationAllocation_OnRestrictedShadowTable_UsePgrTrsp()
    {
        await using var session = HardeningRoutingSession.WithRestrictions(ShadowVerticesTable);
        var provider = CreateProvider(session, ShadowDataset());

        var od = await provider.SolveOdCostMatrixAsync(
            new OdCostMatrixSolveRequest([new RoutePoint(0, 0)], [new RoutePoint(0.01, 0)]),
            CancellationToken.None);
        var la = await provider.SolveLocationAllocationAsync(
            new LocationAllocationSolveRequest(
                [new RoutePoint(0, 0)],
                [new DemandPoint(new RoutePoint(0.01, 0))]),
            CancellationToken.None);

        od.Lines.Should().ContainSingle();
        la.Allocations.Should().ContainSingle();
        session.Sql.Count(sql => sql.Contains("pgr_trsp(", StringComparison.Ordinal)).Should().Be(2);
    }

    [Fact]
    public async Task ResolveBlockedEdges_PointBarrier_AppliesSnapToleranceFilter()
    {
        await using var session = HardeningRoutingSession.WithoutRestrictions("ways_vertices_pgr");
        var provider = CreateProvider(session, dataset: null);

        await provider.SolveRouteAsync(
            new RouteSolveRequest([new RoutePoint(0, 0), new RoutePoint(0.01, 0)])
            {
                Barriers = [new RouteBarrier(RouteBarrierKind.Point, """{"type":"Point","coordinates":[0,0]}""")],
            },
            CancellationToken.None);

        var insertSql = session.ExecutedSql.Should()
            .ContainSingle(sql => sql.Contains("INSERT INTO pg_temp.honua_blocked_edges", StringComparison.Ordinal))
            .Subject;
        insertSql.Should().Contain("ST_DWithin(w.the_geom::geography, i.geom::geography, @snap_tolerance_m, false)");
        session.ExecutedParameters.Any(static p =>
            p.TryGetValue("snap_tolerance_m", out var tolerance)
            && Convert.ToInt32(tolerance, CultureInfo.InvariantCulture) == NetworkLocateTolerance.MaximumSnapDistanceMeters)
            .Should().BeTrue();
    }

    private static PgRoutingProvider CreateProvider(IDatabaseSession session, NetworkDataset? dataset)
        => dataset is null
            ? new PgRoutingProvider(new SingleSessionFactory(session), NullLogger<PgRoutingProvider>.Instance)
            : new PgRoutingProvider(
                new SingleSessionFactory(session),
                NullLogger<PgRoutingProvider>.Instance,
                new StaticDatasetResolver(dataset),
                Options.Create(new RoutingConfiguration { NetworkDatasetId = dataset.Id }),
                new RoutingSolveCapacityLimiter());

    private sealed class SingleSessionFactory(IDatabaseSession session) : IDatabaseSessionFactory
    {
        public Task<IDatabaseSession> OpenAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(session);

        public Task<IDatabaseSession> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class StaticDatasetResolver(NetworkDataset dataset) : INetworkDatasetResolver
    {
        public Task<NetworkDataset?> ResolveAsync(string datasetId, CancellationToken cancellationToken = default)
            => Task.FromResult<NetworkDataset?>(dataset);
    }

    private enum RestrictionTableMode { Present, Absent }

    private sealed class HardeningRoutingSession : ScriptedRoutingSqlSession
    {
        private readonly string _vertexTableToken;
        private readonly bool _hasRestrictions;

        private HardeningRoutingSession(string vertexTableToken, RestrictionTableMode mode)
        {
            _vertexTableToken = vertexTableToken;
            _hasRestrictions = mode == RestrictionTableMode.Present;
        }

        public static HardeningRoutingSession WithRestrictions(string vertexTableToken)
            => new(vertexTableToken, RestrictionTableMode.Present);

        public static HardeningRoutingSession WithoutRestrictions(string vertexTableToken)
            => new(vertexTableToken, RestrictionTableMode.Absent);

        public List<string> ExecutedSql { get; } = [];

        public List<IReadOnlyDictionary<string, object?>> ExecutedParameters { get; } = [];

        public Dictionary<long, double> CostOverrides { get; set; } = [];

        public override Task<int> ExecuteAsync(string sql, object? parameters = null, CancellationToken cancellationToken = default)
        {
            ExecutedSql.Add(sql);
            if (parameters is IReadOnlyDictionary<string, object?> dict)
            {
                ExecutedParameters.Add(dict);
            }

            return Task.FromResult(sql.Contains("INSERT INTO pg_temp.honua_blocked_edges", StringComparison.Ordinal) ? 1 : 0);
        }

        protected override List<object?[]> RowsFor(string sql, object? parameters)
        {
            var args = parameters as IReadOnlyDictionary<string, object?>;
            if (sql.Contains("network_topology_restriction_edits", StringComparison.Ordinal)
                && sql.Contains("to_regclass", StringComparison.Ordinal))
            {
                return [[_hasRestrictions]];
            }

            if (sql.Contains(_vertexTableToken, StringComparison.Ordinal))
            {
                return [SnapVertexRow(args!)];
            }

            return RowsForRoutingQuery(sql, args!)
                ?? throw new InvalidOperationException("Unexpected routing SQL: " + sql);
        }

        private static object?[] SnapVertexRow(IReadOnlyDictionary<string, object?> args)
        {
            var lon = Convert.ToDouble(args["lon"], CultureInfo.InvariantCulture);
            var vertex = lon switch
            {
                < 0.005 => 1L,
                < 0.015 => 2L,
                < 0.025 => 9L,
                < 0.035 => 12L,
                _ => 15L,
            };
            return [vertex, 0d];
        }

        private List<object?[]>? RowsForRoutingQuery(string sql, IReadOnlyDictionary<string, object?> args)
        {
            if (sql.Contains("pgr_dijkstraCost", StringComparison.Ordinal)
                || (sql.Contains("pgr_trsp(", StringComparison.Ordinal) && sql.Contains("WHERE edge = -1", StringComparison.Ordinal)))
            {
                var targets = (long[])args["targets"]!;
                return targets.Select(target => new object?[] { target, CostOverrides.GetValueOrDefault(target, 2.0) }).ToList();
            }

            if (sql.Contains("length_m", StringComparison.Ordinal)
                && (sql.Contains("pgr_dijkstra(", StringComparison.Ordinal) || sql.Contains("pgr_trsp(", StringComparison.Ordinal)))
            {
                var targets = (long[])args["targets"]!;
                return targets.Select(target => new object?[] { target, CostOverrides.GetValueOrDefault(target, 2.0), 250.0 }).ToList();
            }

            return RowsForPathOrMergeQuery(sql, args);
        }

        private static List<object?[]>? RowsForPathOrMergeQuery(string sql, IReadOnlyDictionary<string, object?> args)
        {
            if (sql.Contains("SELECT end_vid, node, edge, cost", StringComparison.Ordinal))
            {
                var source = Convert.ToInt64(args["source"], CultureInfo.InvariantCulture);
                var targets = (long[])args["targets"]!;
                return targets.Select(target => new object?[] { target, source, 10L + target, 1.0 }).ToList();
            }

            if (sql.Contains("unnest(@path_ids)", StringComparison.Ordinal))
            {
                var pathIds = ((long[])args["path_ids"]!).Distinct().ToArray();
                return pathIds.Select(id => new object?[] { id, "{\"type\":\"LineString\",\"coordinates\":[[0,0],[0.01,0]]}", 100.0 }).ToList();
            }

            if (sql.Contains("pgr_dijkstra(", StringComparison.Ordinal) || sql.Contains("pgr_trsp(", StringComparison.Ordinal))
            {
                var source = Convert.ToInt64(args["source"], CultureInfo.InvariantCulture);
                return [[source, 10L, 1.0]];
            }

            return sql.Contains("ST_MakeLine", StringComparison.Ordinal)
                ? [["{\"type\":\"LineString\",\"coordinates\":[[0,0],[0.01,0]]}", 100.0]]
                : null;
        }
    }
}
