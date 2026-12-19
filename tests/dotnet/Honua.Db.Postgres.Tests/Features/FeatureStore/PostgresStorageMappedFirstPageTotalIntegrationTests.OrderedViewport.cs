// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Transactions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    private const string OrderedViewportTag = "honua:custom-ordered-viewport";
    private const string PlannerSettingsSql = "current_setting('plan_cache_mode') || ' ' || " +
        "current_setting('max_parallel_workers_per_gather') || ' ' || current_setting('jit')";

    [IntegrationTheory]
    [InlineData(MetadataV2GeometryType.Polygon)]
    [InlineData(MetadataV2GeometryType.LineString)]
    public async Task StreamFeaturesAsync_RepeatedOrderedViewports_PlanForCurrentBoundsAndRestoreSession(
        MetadataV2GeometryType geometryType)
    {
        await CreateShapesAsync(geometryType);
        var reader = CreateReader("shapes", Reads.OnePass);

        for (var pass = 0; pass < 8; pass++)
        {
            var north = pass % 2 == 0 ? 2 : 4;
            var expected = (north + 1) * 50;
            var query = OrderedViewport(49, north) with { Limit = 1000 };
            (await reader.CountAsync(1, query)).Should().Be(expected);
            var ids = new List<long>();
            await foreach (var row in reader.StreamFeaturesAsync(1, query with { Limit = 1001 }))
            {
                row.Attributes["name"].Should().Be("force_custom_plan 2 on");
                ids.Add(row.Id);
            }
            ids.Should().Equal(Enumerable.Range(1, expected).Select(id => (long)id));
        }

        await AssertViewportPlansAsync("auto", 8, 0);
    }

    [IntegrationTheory]
    [InlineData(null)]
    [InlineData("1=1")]
    [InlineData(" 1 = 1 ")]
    [InlineData(" true ")]
    public async Task QueryPageAsync_MatchAllViewport_ReplansProbeWithoutCounting(string? where)
    {
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        var reader = CreateReader("shapes", Reads.OnePass);
        for (var pass = 0; pass < 8; pass++)
        {
            var north = pass % 2 == 0 ? 2 : 0;
            var page = await reader.QueryPageAsync(1, OrderedViewport(49, north) with { Where = where });
            page.Items[0].Attributes["name"].Should().Be("force_custom_plan 2 on");
            page.Items.Select(row => row.Id).Should().Equal(
                Enumerable.Range(1, north == 2 ? 100 : 50).Select(id => (long)id));
            page.HasMoreResults.Should().Be(north == 2);
        }

        await AssertSessionRestoredAsync();
        var prepared = await PreparedStatementsAsync();
        prepared.Should().Contain(sql => sql.Contains(OrderedViewportTag, StringComparison.Ordinal));
        prepared.Should().NotContain(sql => sql.Contains("COUNT(*)", StringComparison.Ordinal));
    }

    [IntegrationTest]
    public async Task QueryPageAsync_RestrictedViewport_KeepsFiltersAndOrdinaryPlan()
    {
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = OrderedViewport(49, 2);
        var restricted = new[]
        {
            query with { Where = "id > 100" },
            query with { Where = "1=1", EnforcedSqlFilter = new SqlFragment("\"id\" > @p0", [100L]) }
        };
        foreach (var filtered in restricted)
        {
            var page = await reader.QueryPageAsync(1, filtered);
            page.Items[0].Attributes["name"].Should().Be("auto 2 on");
            page.Items.Select(row => row.Id).Should().Equal(Enumerable.Range(101, 50).Select(id => (long)id));
            page.HasMoreResults.Should().BeFalse();
        }
        await AssertNoOrderedViewportPlanAsync();
    }

    [IntegrationTest]
    public async Task QueryAsync_OrderedPolygonPage_ReplansPageAndAssociatedCount()
    {
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        var reader = CreateReader("shapes", Reads.OnePass);
        var page = await reader.QueryAsync(1, OrderedViewport(49, 2));

        page.TotalCount.Should().Be(150);
        page.HasMoreResults.Should().BeTrue();
        page.Items.Select(row => row.Id).Should().Equal(Enumerable.Range(1, 100).Select(id => (long)id));
        page.Items[0].Attributes["name"].Should().Be("force_custom_plan 2 on");
        await AssertViewportPlansAsync("auto", 1, 0);
    }

    [IntegrationTheory]
    [InlineData(MetadataV2GeometryType.MultiPolygon, "POLYGON((-1 4,4 -1,4 4,-1 4))")]
    [InlineData(MetadataV2GeometryType.MultiLineString, "LINESTRING(-1 4,4 -1)")]
    public async Task QueryAsync_MultipartBoundsOverlap_RequiresExactIntersectionForPageAndCount(
        MetadataV2GeometryType geometryType, string wkt)
    {
        // Both bounding boxes cover the origin. Only the shifted shape touches the viewport.
        _geometryType = geometryType;
        await fixture.ExecuteAsync($"""
            CREATE VIEW {_schema}.shapes AS
            SELECT id, name, ST_Translate(ST_Multi(ST_GeomFromText('{wkt}', 4326)), delta, delta) AS geom
            FROM (VALUES (1::bigint, 'miss', 0), (2::bigint, 'hit', -1.5)) AS shapes(id, name, delta);
            """);
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = OrderedViewport(0, 0) with { Limit = 1 };

        var page = await reader.QueryAsync(1, query);

        page.TotalCount.Should().Be(1);
        page.Items.Should().ContainSingle().Which.Id.Should().Be(2);
        await AssertViewportPlansAsync("auto", 1, 0);
    }

    [IntegrationTheory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task CountAsync_OrderedViewportSqlError_RestoresPlanModeOnSameBackend(int queuedWaiters)
    {
        SetAdmissionPressure(queuedWaiters);
        _geometryType = MetadataV2GeometryType.Polygon;
        await fixture.ExecuteAsync($"""
            CREATE FUNCTION {_schema}.check_plan() RETURNS bool LANGUAGE plpgsql VOLATILE AS $$
            BEGIN
                IF current_setting('plan_cache_mode') = 'force_custom_plan' THEN
                    RAISE EXCEPTION 'custom plan probe';
                END IF;
                RETURN true;
            END $$;
            CREATE VIEW {_schema}.shapes AS
            SELECT id, name, ST_Expand(geom, 0.1) AS geom FROM {_schema}.points
            WHERE id <= 250 AND {_schema}.check_plan();
            """);
        var reader = CreateReader("shapes", Reads.OnePass);
        var backend = await ReadBackendSettingsAsync();

        Func<Task> count = () => reader.CountAsync(1, Viewport(49, 2));

        await count.Should().ThrowAsync<PostgresException>().WithMessage("*custom plan probe*");
        await AssertSessionRestoredAsync();
        (await ReadBackendSettingsAsync()).Should().Be(backend);
        (await reader.CountAsync(1, Viewport(49, 2) with { Limit = null })).Should().Be(150);
    }

    [IntegrationTest]
    public async Task QueryAsync_ExplicitGenericPlan_PreservesSettingForPageCountAndNextBorrower()
    {
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        await ForceGenericPlanAsync();
        var page = await CreateReader("shapes", Reads.OnePass).QueryAsync(1, Viewport(49, 2));

        page.TotalCount.Should().Be(150);
        page.Items[0].Attributes["name"].Should().Be("force_generic_plan 2 on");
        await AssertViewportPlansAsync("force_generic_plan", 0, 1);
    }

    [IntegrationTheory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task QueryAsync_BorrowedTransaction_KeepsCallerPlanMode(int queuedWaiters)
    {
        SetAdmissionPressure(queuedWaiters);
        await CreateShapesAsync(MetadataV2GeometryType.LineString);
        await PostgresMutationTransaction.ExecuteAsync(_provider, async () =>
        {
            await using var lease = await _provider.OpenNpgsqlConnectionAsync();
            lease.Transaction.Should().NotBeNull();
            var page = await CreateReader("shapes", Reads.OnePass).QueryAsync(1, Viewport(49, 2));
            page.TotalCount.Should().Be(150);
            page.Items[0].Attributes["name"].Should().Be("auto 2 on");
            await using var command = new NpgsqlCommand("SHOW plan_cache_mode", lease);
            (await command.ExecuteScalarAsync()).Should().Be("auto");
            return true;
        }, _ => true, CancellationToken.None);

        await AssertNoOrderedViewportPlanAsync();
    }

    [IntegrationTheory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task QueryAsync_AmbientTransaction_KeepsCallerPlanMode(int queuedWaiters)
    {
        SetAdmissionPressure(queuedWaiters);
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            var page = await CreateReader("shapes", Reads.OnePass).QueryAsync(1, Viewport(49, 2));
            page.TotalCount.Should().Be(150);
            page.Items[0].Attributes["name"].Should().Be("auto 2 on");
            scope.Complete();
        }
        await AssertNoOrderedViewportPlanAsync();
    }

    [IntegrationTest]
    public async Task QueryAsync_NonDefaultPages_KeepOrdinaryPlanning()
    {
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        var reader = CreateReader("shapes", Reads.OnePass);
        var viewport = Viewport(49, 2);
        var queries = new[]
        {
            viewport with { Offset = 1 },
            viewport with { Limit = null },
            viewport with { Limit = 1001 },
            viewport with { StatementBudget = TimeSpan.FromSeconds(30) },
            viewport with { OrderBy = [OrderByClause.Desc("id")] },
            viewport with { EnforcedSqlFilter = new SqlFragment("\"id\" > @p0", [1L]) },
            viewport with { IncludeNullGeometry = true }
        };
        foreach (var query in queries)
        {
            var page = await reader.QueryAsync(1, query);
            page.Items[0].Attributes["name"].Should().Be("auto 2 on");
            (await reader.CountAsync(1, query)).Should().Be(page.TotalCount);
        }
        await AssertNoOrderedViewportPlanAsync();
    }

    [IntegrationTest]
    public async Task StreamFeaturesAsync_EarlyDisposal_RestoresPlanModeOnSameBackend()
    {
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        var reader = CreateReader("shapes", Reads.OnePass);
        var backend = await ReadBackendSettingsAsync();
        await using (var rows = reader.StreamFeaturesAsync(1, Viewport(49, 2)).GetAsyncEnumerator())
        {
            (await rows.MoveNextAsync()).Should().BeTrue();
            rows.Current.Attributes["name"].Should().Be("force_custom_plan 2 on");
        }
        (await ReadBackendSettingsAsync()).Should().Be(backend);
    }

    private static FeatureQuery OrderedViewport(int maxX, int maxY)
    {
        var viewport = Viewport(maxX, maxY);
        return viewport with
        {
            Offset = 0,
            OrderBy = [OrderByClause.Asc("id")],
            SpatialFilter = viewport.SpatialFilter!.Value with { AllowEnvelopeOnly = true }
        };
    }

    private async Task<(int Pid, string Settings)> ReadBackendSettingsAsync()
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"SELECT {PlannerSettingsSql}", connection);
        return (connection.ProcessID, (string)(await command.ExecuteScalarAsync())!);
    }

    private async Task AssertNoOrderedViewportPlanAsync() =>
        (await PreparedStatementsAsync()).Should().NotContain(sql =>
            sql.Contains(OrderedViewportTag, StringComparison.Ordinal) ||
            sql.Contains("honua:serial-ordered-viewport-count", StringComparison.Ordinal));

    private async Task CreateShapesAsync(MetadataV2GeometryType geometryType)
    {
        _geometryType = geometryType;
        var geometry = geometryType == MetadataV2GeometryType.Polygon
            ? "ST_Expand(geom, 0.1)"
            : "ST_MakeLine(geom, ST_Translate(geom, 0.1, 0.1))";
        await fixture.ExecuteAsync($"""
            CREATE VIEW {_schema}.shapes AS
            SELECT id, {PlannerSettingsSql} AS name, {geometry} AS geom
            FROM {_schema}.points WHERE id <= 250;
            """);
    }

    private async Task AssertViewportPlansAsync(string mode, long customPlans, long genericPlans)
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT current_setting('plan_cache_mode'), custom_plans, generic_plans,
                   statement LIKE '%COUNT(*)%' AS is_count
            FROM pg_prepared_statements
            WHERE statement LIKE 'SELECT ALL /* {OrderedViewportTag} */%'
            ORDER BY is_count
            """, connection);
        await using var plans = await command.ExecuteReaderAsync();
        foreach (var isCount in new[] { false, true })
        {
            (await plans.ReadAsync()).Should().BeTrue();
            plans.GetString(0).Should().Be(mode);
            plans.GetInt64(1).Should().Be(customPlans);
            plans.GetInt64(2).Should().Be(genericPlans);
            plans.GetBoolean(3).Should().Be(isCount);
        }
        (await plans.ReadAsync()).Should().BeFalse();
    }
}
