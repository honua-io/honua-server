// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Routing;

[Trait("Tier", "Fast")]
public sealed class PgRoutingServiceAreaBreakTests
{
    [Fact]
    public async Task SolveServiceArea_MultipleBreaks_LabelsEachCumulativeDiskFromZero()
    {
        var session = new ServiceAreaSession();
        var provider = new PgRoutingProvider(new SingleSessionFactory(session), NullLogger<PgRoutingProvider>.Instance);

        var result = await provider.SolveServiceAreaAsync(
            new ServiceAreaSolveRequest([new RoutePoint(0, 0)], [1.0, 2.0]),
            CancellationToken.None);

        Assert.Equal(2, result.Polygons.Count);
        Assert.Equal(0d, result.Polygons[0].FromBreak);
        Assert.Equal(1d, result.Polygons[0].ToBreak);
        Assert.Equal(0d, result.Polygons[1].FromBreak);
        Assert.Equal(2d, result.Polygons[1].ToBreak);
        Assert.All(session.Sql, sql => Assert.DoesNotContain("ST_Difference", sql, StringComparison.Ordinal));
        Assert.Contains(session.Sql, sql => sql.Contains("ST_ConcaveHull", StringComparison.Ordinal));
    }

    private sealed class SingleSessionFactory(ServiceAreaSession session) : IDatabaseSessionFactory
    {
        public Task<IDatabaseSession> OpenAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IDatabaseSession>(session);

        public Task<IDatabaseSession> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class ServiceAreaSession : ScriptedRoutingSqlSession
    {
        public override Task<int> ExecuteAsync(string sql, object? parameters = null, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Unexpected routing SQL: " + sql);

        protected override List<object?[]> RowsFor(string sql, object? parameters)
        {
            // The concave-hull query joins ways_vertices_pgr, so match it before the snap.
            if (sql.Contains("pgr_drivingDistance", StringComparison.Ordinal))
            {
                return [["{\"type\":\"Polygon\",\"coordinates\":[[[0,0],[1,0],[1,1],[0,0]]]}"]];
            }

            if (sql.Contains("ways_vertices_pgr", StringComparison.Ordinal))
            {
                return [[1L, 0d]];
            }

            throw new InvalidOperationException("Unexpected routing SQL: " + sql);
        }
    }
}
