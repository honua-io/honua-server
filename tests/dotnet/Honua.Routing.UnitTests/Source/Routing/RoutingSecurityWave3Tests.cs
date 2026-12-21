// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Honua.Server.Tests.Routing;

[Trait("Tier", "Fast")]
public sealed class RoutingSecurityWave3Tests
{
    // --- ROUTE-1: Full matrix pair budget ignoring targetCount truncation ---

    [Fact]
    public void Route1_RankedPairCount_IgnoresTargetCountTruncation()
    {
        RoutingSolveBudget.MatrixPairCount(1000, 1000).Should().Be(1_000_000L);
        RoutingSolveBudget.RankedPairCount(1000, 1000, targetCount: 1).Should().Be(1_000_000);
    }

    [Fact]
    public async Task Route1_SolveClosestFacility_1000x1000WithTargetCount1_RejectsBeforeOpen()
    {
        var factory = new ThrowingSessionFactory();
        var provider = new PgRoutingProvider(factory, NullLogger<PgRoutingProvider>.Instance);
        var request = new ClosestFacilitySolveRequest(Points(1000), Points(1000), DefaultTargetFacilityCount: 1);

        var act = () => provider.SolveClosestFacilityAsync(request);

        await act.Should().ThrowAsync<RoutingSolveBudgetExceededException>()
            .WithMessage("*1000000*");
        factory.Opened.Should().BeFalse();
    }

    [Fact]
    public async Task Route1_SolveOdCostMatrix_1000x1000WithDestinationCount1_RejectsBeforeOpen()
    {
        var factory = new ThrowingSessionFactory();
        var provider = new PgRoutingProvider(factory, NullLogger<PgRoutingProvider>.Instance);
        var request = new OdCostMatrixSolveRequest(Points(1000), Points(1000)) { DestinationCount = 1 };

        var act = () => provider.SolveOdCostMatrixAsync(request);

        await act.Should().ThrowAsync<RoutingSolveBudgetExceededException>()
            .WithMessage("*1000000*");
        factory.Opened.Should().BeFalse();
    }

    // --- ROUTE-2: ServiceArea budget, break caps, finite checks, and single drivingDistance per facility ---

    [Fact]
    public async Task Route2_SolveServiceArea_ExceedingMaxSolvePairs_RejectsBeforeOpen()
    {
        var factory = new ThrowingSessionFactory();
        var provider = new PgRoutingProvider(factory, NullLogger<PgRoutingProvider>.Instance);
        var breaks = Enumerable.Range(1, 50).Select(i => (double)i).ToArray();
        var request = new ServiceAreaSolveRequest(Points(201), breaks);

        var act = () => provider.SolveServiceAreaAsync(request);

        await act.Should().ThrowAsync<RoutingSolveBudgetExceededException>()
            .WithMessage("*10050*");
        factory.Opened.Should().BeFalse();
    }

    [Theory]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NaN)]
    [InlineData(1_000_000_000.0)]
    public async Task Route2_SolveServiceArea_NonFiniteOrExcessiveBreak_RejectsBeforeOpen(double badBreak)
    {
        var factory = new ThrowingSessionFactory();
        var provider = new PgRoutingProvider(factory, NullLogger<PgRoutingProvider>.Instance);
        var request = new ServiceAreaSolveRequest(Points(1), [badBreak]);

        var act = () => provider.SolveServiceAreaAsync(request);

        await act.Should().ThrowAsync<RoutingSolveBudgetExceededException>();
        factory.Opened.Should().BeFalse();
    }

    [Fact]
    public async Task Route2_SolveServiceArea_RunsSingleDrivingDistancePerFacilityAtMaxBreak()
    {
        await using var session = new RecordingServiceAreaSession(
            """[null,"{\"type\":\"Polygon\",\"coordinates\":[[[0,0],[1,0],[1,1],[0,0]]]}","{\"type\":\"Polygon\",\"coordinates\":[[[0,0],[2,0],[2,2],[0,0]]]}"]""");
        var provider = new PgRoutingProvider(new SingleSessionFactory(session), NullLogger<PgRoutingProvider>.Instance);

        var result = await provider.SolveServiceAreaAsync(
            new ServiceAreaSolveRequest([new RoutePoint(0, 0)], [1.0, 5.0, 10.0]),
            CancellationToken.None);

        session.DrivingDistanceQueries.Should().ContainSingle(
            "pgr_drivingDistance must run once per facility at max(breaks) instead of once per break");
        session.LastMaxBreakCost.Should().Be(10.0);
        result.Polygons.Should().HaveCount(2);
        result.Polygons[0].ToBreak.Should().Be(5.0);
        result.Polygons[1].ToBreak.Should().Be(10.0);
    }

    // --- ROUTE-3: Barrier vertex/part complexity limits & EXISTS semi-join ---

    [Fact]
    public void Route3_RoutingBarrierValidation_RejectsExcessiveVerticesAndParts()
    {
        var densePolygon = BuildPolygonGeoJson(vertexCount: 150);
        RoutingBarrierValidation.ValidateComplexity(
                [new RouteBarrier(RouteBarrierKind.Polygon, densePolygon)],
                maxVerticesPerBarrier: 100,
                maxTotalBarrierVertices: 1000,
                maxPartsPerBarrier: 10)
            .Should().Contain("vertex count exceeds");

        var multiBarrier = Enumerable.Range(0, 5)
            .Select(_ => new RouteBarrier(RouteBarrierKind.Polygon, BuildPolygonGeoJson(vertexCount: 50)))
            .ToArray();
        RoutingBarrierValidation.ValidateComplexity(
                multiBarrier,
                maxVerticesPerBarrier: 100,
                maxTotalBarrierVertices: 200,
                maxPartsPerBarrier: 10)
            .Should().Contain("Total barrier vertex count exceeds");

        var manyRings = BuildMultiRingPolygonGeoJson(ringCount: 12);
        RoutingBarrierValidation.ValidateComplexity(
                [new RouteBarrier(RouteBarrierKind.Polygon, manyRings)],
                maxVerticesPerBarrier: 1000,
                maxTotalBarrierVertices: 1000,
                maxPartsPerBarrier: 10)
            .Should().Contain("part/ring count exceeds");
    }

    [Fact]
    public async Task Route3_PgRoutingProvider_RespectsConfiguredMaxVerticesPerBarrierBeforeOpen()
    {
        var factory = new ThrowingSessionFactory();
        using var limiter = new RoutingSolveCapacityLimiter();
        var provider = new PgRoutingProvider(
            factory,
            NullLogger<PgRoutingProvider>.Instance,
            new DefaultNetworkDatasetResolver(),
            Options.Create(new RoutingConfiguration { MaxVerticesPerBarrier = 20 }),
            limiter);
        var request = new RouteSolveRequest([new RoutePoint(0, 0), new RoutePoint(1, 1)])
        {
            Barriers = [new RouteBarrier(RouteBarrierKind.Polygon, BuildPolygonGeoJson(vertexCount: 25))],
        };

        var act = () => provider.SolveRouteAsync(request);

        await act.Should().ThrowAsync<RoutingSolveBudgetExceededException>()
            .WithMessage("*vertex count exceeds*");
        factory.Opened.Should().BeFalse();
    }

    [Fact]
    public async Task Route3_ResolveBlockedEdgesSql_UsesWhereExistsInsteadOfBarrierEdgeJoin()
    {
        await using var session = new BarrierCaptureSession();
        var provider = new PgRoutingProvider(new SingleSessionFactory(session), NullLogger<PgRoutingProvider>.Instance);

        await provider.SolveRouteAsync(
            new RouteSolveRequest([new RoutePoint(0, 0), new RoutePoint(0.01, 0)])
            {
                Barriers = [new RouteBarrier(RouteBarrierKind.Polygon, BuildPolygonGeoJson(vertexCount: 5))],
            },
            CancellationToken.None);

        var insertSql = session.ExecutedSql.Should()
            .ContainSingle(sql => sql.Contains("INSERT INTO pg_temp.honua_blocked_edges", StringComparison.Ordinal))
            .Subject;
        insertSql.Should().Contain("WHERE EXISTS (", "shape_blocked must match each edge at most once via EXISTS");
        insertSql.Should().NotContain("FROM input i\n    JOIN", "shape_blocked must not emit an N×|E| join");
    }

    private static RoutePoint[] Points(int count)
        => Enumerable.Range(0, count).Select(i => new RoutePoint(i * 0.001, 0)).ToArray();

    private static string BuildPolygonGeoJson(int vertexCount)
    {
        var sb = new StringBuilder("{\"type\":\"Polygon\",\"coordinates\":[[");
        for (var i = 0; i < vertexCount; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            var x = (i % 10).ToString(CultureInfo.InvariantCulture);
            var y = (i / 10).ToString(CultureInfo.InvariantCulture);
            sb.Append('[').Append(x).Append(',').Append(y).Append(']');
        }

        sb.Append("]]}");
        return sb.ToString();
    }

    private static string BuildMultiRingPolygonGeoJson(int ringCount)
    {
        var sb = new StringBuilder("{\"type\":\"Polygon\",\"coordinates\":[");
        for (var i = 0; i < ringCount; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append("[[0,0],[1,0],[1,1],[0,0]]");
        }

        sb.Append("]}");
        return sb.ToString();
    }

    private sealed class ThrowingSessionFactory : IDatabaseSessionFactory
    {
        public bool Opened { get; private set; }

        public Task<IDatabaseSession> OpenAsync(CancellationToken cancellationToken = default)
        {
            Opened = true;
            throw new InvalidOperationException("OpenAsync must not run when solve validation fails.");
        }

        public Task<IDatabaseSession> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class SingleSessionFactory(IDatabaseSession session) : IDatabaseSessionFactory
    {
        public Task<IDatabaseSession> OpenAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(session);

        public Task<IDatabaseSession> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class RecordingServiceAreaSession(string jsonArrayPayload) : IDatabaseSession
    {
        public List<string> DrivingDistanceQueries { get; } = [];

        public double LastMaxBreakCost { get; private set; }

        public string ConnectionString => "scripted";

        public bool IsTransactional => false;

        public TimeSpan? CommandTimeout { get; set; }

        public Task<int> ExecuteAsync(string sql, object? parameters = null, CancellationToken cancellationToken = default)
            => Task.FromResult(0);

        public Task<T?> QuerySingleOrDefaultAsync<T>(string sql, object? parameters = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException(sql);

        public IAsyncEnumerable<T> QueryAsync<T>(string sql, object? parameters = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException(sql);

        public Task<T?> QuerySingleOrDefaultAsync<T>(
            string sql,
            Func<IDatabaseRow, T> rowMapper,
            object? parameters = null,
            CancellationToken cancellationToken = default)
        {
            if (sql.Contains("pgr_drivingDistance", StringComparison.Ordinal))
            {
                DrivingDistanceQueries.Add(sql);
                if (parameters is IReadOnlyDictionary<string, object?> dict && dict.TryGetValue("max_break_cost", out var maxCost))
                {
                    LastMaxBreakCost = Convert.ToDouble(maxCost, CultureInfo.InvariantCulture);
                }

                return Task.FromResult<T?>(rowMapper(new SimpleRow([jsonArrayPayload])));
            }

            if (sql.Contains("ways_vertices_pgr", StringComparison.Ordinal))
            {
                return Task.FromResult<T?>(rowMapper(new SimpleRow([1L, 0d])));
            }

            throw new InvalidOperationException("Unexpected SQL: " + sql);
        }

        public async IAsyncEnumerable<T> QueryAsync<T>(
            string sql,
            Func<IDatabaseRow, T> rowMapper,
            object? parameters = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<IDatabaseSession> BeginTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BarrierCaptureSession : ScriptedRoutingSqlSession
    {
        public List<string> ExecutedSql { get; } = [];

        public override Task<int> ExecuteAsync(string sql, object? parameters = null, CancellationToken cancellationToken = default)
        {
            ExecutedSql.Add(sql);
            return Task.FromResult(sql.Contains("INSERT INTO pg_temp.honua_blocked_edges", StringComparison.Ordinal) ? 1 : 0);
        }

        protected override List<object?[]> RowsFor(string sql, object? parameters)
        {
            var args = parameters as IReadOnlyDictionary<string, object?>;
            if (sql.Contains("ways_vertices_pgr", StringComparison.Ordinal))
            {
                return [SnappedVertexRow(args!)];
            }

            if (sql.Contains("pgr_dijkstra", StringComparison.Ordinal))
            {
                var source = Convert.ToInt64(args!["source"], CultureInfo.InvariantCulture);
                return [[source, 10L, 1d]];
            }

            if (sql.Contains("ST_MakeLine", StringComparison.Ordinal))
            {
                return [["{\"type\":\"LineString\",\"coordinates\":[[0,0],[0.01,0]]}", 100d]];
            }

            throw new InvalidOperationException("Unexpected SQL: " + sql);
        }
    }

    private sealed class SimpleRow(object?[] values) : IDatabaseRow
    {
        public int FieldCount => values.Length;

        public bool IsNull(int ordinal) => values[ordinal] is null;

        public T GetFieldValue<T>(int ordinal) => (T)values[ordinal]!;

        public int GetOrdinal(string name) => throw new NotSupportedException(name);
    }
}
