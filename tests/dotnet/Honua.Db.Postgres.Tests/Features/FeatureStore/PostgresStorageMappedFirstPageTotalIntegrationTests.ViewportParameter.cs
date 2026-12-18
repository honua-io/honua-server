// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    [IntegrationTest]
    public async Task QueryAsync_TinyNativeView_ProvesShortPageAndCountsFullPage()
    {
        _publishedExtent = new MetadataV2Bbox { West = -180, East = 180, South = -90, North = 90 };
        var reader = CreateReader("points", Reads.OnePass);
        var viewport = Viewport(0, 0);
        var query = viewport with
        {
            SpatialFilter = viewport.SpatialFilter!.Value with
            {
                EnvelopeMinX = -0.05,
                EnvelopeMaxX = 0.05,
                EnvelopeMinY = -0.05,
                EnvelopeMaxY = 0.05
            }
        };

        var single = await reader.QueryAsync(1, query);
        single.Items.Should().ContainSingle(f => f.Id == 1);
        single.TotalCount.Should().Be(1);
        single.HasMoreResults.Should().BeFalse();
        var empty = await reader.QueryAsync(1, query with
        {
            SpatialFilter = query.SpatialFilter!.Value with { EnvelopeMinX = 0.1, EnvelopeMaxX = 0.2 }
        });
        empty.Items.Should().BeEmpty();
        empty.TotalCount.Should().Be(0);
        await AssertTinyViewportPlansAsync();
        var statements = await PreparedStatementsAsync();
        statements.Should().NotContain(sql => sql.Contains(OnePass, StringComparison.Ordinal) ||
            sql.Contains("COUNT(*)::bigint", StringComparison.Ordinal));

        var full = await reader.QueryAsync(1, query with { Limit = 1 });
        full.Items.Should().ContainSingle(f => f.Id == 1);
        full.TotalCount.Should().Be(1);
        full.HasMoreResults.Should().BeFalse();
        (await PreparedStatementsAsync()).Should().Contain(sql => sql.Contains("COUNT(*)::bigint", StringComparison.Ordinal));
        await fixture.ExecuteAsync($"""
            INSERT INTO {_schema}.points VALUES (902, 'second', ST_SetSRID(ST_MakePoint(0, 0), 4326));
            """);
        var more = await reader.QueryAsync(1, query with { Limit = 1 });
        more.Items.Should().ContainSingle(f => f.Id == 1);
        more.TotalCount.Should().Be(2);
        more.HasMoreResults.Should().BeTrue();
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task QueryAsync_RegionalFirstPageWithTotal_BindsOneGeometryAndRechecksExactEdges()
    {
        var reader = CreateReader("points", Reads.OnePass);
        var viewport = Viewport(49, 2);
        await ForceGenericPlanAsync();

        foreach (var east in new[] { 49d, Math.BitDecrement(49d), Math.BitIncrement(49d), 49d })
        {
            var result = await reader.QueryAsync(1, viewport with
            {
                SpatialFilter = viewport.SpatialFilter!.Value with { EnvelopeMaxX = east }
            });

            var matches = Enumerable.Range(1, 150).Where(id => (id - 1) % 50 <= east).ToArray();
            result.TotalCount.Should().Be(matches.Length);
            result.Items.Select(item => item.Id).Should().Equal(matches.Take(100).Select(id => (long)id));
        }

        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            SELECT generic_plans FROM pg_prepared_statements
            WHERE statement LIKE 'SELECT ALL /* honua:first-page-total */%'
              AND cardinality(array_positions(parameter_types, 'geometry'::regtype)) = 1
            """, connection);
        (await command.ExecuteScalarAsync()).Should().Be(4L);
    }

    [IntegrationTest]
    public async Task StreamRasterGeometryBatchesAsync_RegionalView_BindsGeometryAndPreservesExactEdges()
    {
        var reader = CreateReader("points", Reads.OnePass);
        var viewport = Viewport(49, 2);
        await ForceGenericPlanAsync();

        // Exercise one prepared statement with adjacent representable doubles around a grid edge.
        foreach (var east in new[] { 49d, Math.BitDecrement(49d), Math.BitIncrement(49d), 49d })
        {
            var query = viewport with
            {
                SpatialFilter = viewport.SpatialFilter!.Value with { EnvelopeMaxX = east },
                OutputSrid = 3857,
                ExcludeAttributes = true,
                Limit = null,
                Offset = 0
            };

            var count = 0;
            await foreach (var batch in reader.StreamRasterGeometryBatchesAsync(query, 40))
            {
                count += batch.Length;
            }
            count.Should().Be(east < 49 ? 147 : 150);
        }

        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            SELECT parameter_types[1]::text, generic_plans FROM pg_prepared_statements
            WHERE statement LIKE 'SELECT ALL %' AND statement LIKE '%ST_Intersects(%' AND statement LIKE '%AS objectid,%'
            """, connection);
        await using var plans = await command.ExecuteReaderAsync();
        (await plans.ReadAsync()).Should().BeTrue();
        plans.GetString(0).Should().Be("geometry");
        plans.GetInt64(1).Should().Be(4);
        (await plans.ReadAsync()).Should().BeFalse();
    }

    [IntegrationTest]
    public async Task QueryPageAsync_TinyNativeViews_ReuseOnlyTheUnfilteredFirstPagePlan()
    {
        _publishedExtent = new MetadataV2Bbox { West = -180, East = 180, South = -90, North = 90 };
        var reader = CreateReader("points", Reads.OnePass);
        var viewport = Viewport(0, 0);
        var query = viewport with
        {
            SpatialFilter = viewport.SpatialFilter!.Value with
            {
                EnvelopeMinX = -0.05,
                EnvelopeMaxX = 0.05,
                EnvelopeMinY = -0.05,
                EnvelopeMaxY = 0.05
            }
        };

        (await reader.QueryPageAsync(1, query)).Items.Should().ContainSingle(f => f.Id == 1);
        var shifted = query with
        {
            SpatialFilter = query.SpatialFilter!.Value with { EnvelopeMinX = 0.95, EnvelopeMaxX = 1.05 }
        };
        (await reader.QueryPageAsync(1, shifted)).Items.Should().ContainSingle(f => f.Id == 2);
        (await reader.QueryPageAsync(1, query with { ObjectIds = [2L] })).Items.Should().BeEmpty();
        (await reader.QueryPageAsync(1, query with { Offset = 1 })).Items.Should().BeEmpty();
        _layerDiscriminator = 1;
        var shared = CreateReader("points", Reads.OnePass);
        (await shared.QueryPageAsync(1, query)).Items.Should().ContainSingle(f => f.Id == 1);
        (await reader.QueryPageAsync(1, Viewport(1, 1))).Items.Should().HaveCount(4);

        await AssertSessionRestoredAsync();
        await AssertTinyViewportPlansAsync();
    }

    private async Task AssertTinyViewportPlansAsync()
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            SELECT current_setting('plan_cache_mode'), coalesce(sum(generic_plans), 0)::int,
                   max(generic_plans) FILTER (WHERE statement LIKE '%honua:tiny-point-page%')
            FROM pg_prepared_statements WHERE statement LIKE 'SELECT ALL %' AND statement LIKE '%AS objectid,%' AND statement LIKE '%&&%'
            """, connection);
        await using var plans = await command.ExecuteReaderAsync();
        (await plans.ReadAsync()).Should().BeTrue();
        plans.GetString(0).Should().Be("auto");
        plans.GetInt32(1).Should().Be(2);
        plans.GetInt64(2).Should().Be(2);
    }

    [IntegrationTest]
    public async Task QueryPageAsync_TinyNativeView_PreservesExplicitPostgresCustomPlan()
    {
        _publishedExtent = new MetadataV2Bbox { West = -180, East = 180, South = -90, North = 90 };
        var reader = CreateReader("points", Reads.OnePass);
        await using (var setup = await _source.OpenConnectionAsync())
        await using (var force = new NpgsqlCommand("SET plan_cache_mode = force_custom_plan", setup))
        {
            await force.ExecuteNonQueryAsync();
        }

        var viewport = Viewport(0, 0);
        var query = viewport with
        {
            SpatialFilter = viewport.SpatialFilter!.Value with
            {
                EnvelopeMinX = -0.05,
                EnvelopeMaxX = 0.05,
                EnvelopeMinY = -0.05,
                EnvelopeMaxY = 0.05
            }
        };
        (await reader.QueryPageAsync(1, query)).Items.Should().ContainSingle(f => f.Id == 1);

        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            SELECT sum(custom_plans)::int FROM pg_prepared_statements
            WHERE statement LIKE 'SELECT ALL %' AND statement LIKE '%AS objectid,%' AND statement LIKE '%&&%'
            """, connection);
        (await command.ExecuteScalarAsync()).Should().Be(1);
    }

    [IntegrationTest]
    public async Task QueryPageAsync_CustomPlanOptIn_ReplansOnlyTheFirstUnfilteredHundredPointPage()
    {
        _publishedExtent = new MetadataV2Bbox { West = -180, East = 180, South = -90, North = 90 };
        var standard = CreateReader("points", Reads.OnePass);
        _forceCustomPlanForPointViewports = true;
        var reader = CreateReader("points", Reads.OnePass);
        await ForceGenericPlanAsync();

        var wide = Viewport(29, 29);
        var page = await reader.QueryPageAsync(1, wide);
        page.Items.Should().HaveCount(100);
        page.Items[0].Id.Should().Be(1);
        (await reader.QueryPageAsync(1, wide with { Offset = 1 })).Items[0].Id.Should().Be(2);
        (await standard.QueryPageAsync(1, wide)).Items.Should().HaveCount(100);
        (await reader.QueryPageAsync(1, wide with { Limit = 50 })).Items.Should().HaveCount(50);
        (await reader.QueryPageAsync(1, wide with { ObjectIds = [2L] })).Items.Should().ContainSingle(f => f.Id == 2);

        var tiny = Viewport(0, 0);
        var exact = await reader.QueryAsync(1, tiny with
        {
            SpatialFilter = tiny.SpatialFilter!.Value with
            {
                EnvelopeMinX = -0.05,
                EnvelopeMaxX = 0.05,
                EnvelopeMinY = -0.05,
                EnvelopeMaxY = 0.05
            }
        });
        exact.Items.Should().ContainSingle(f => f.Id == 1);
        exact.TotalCount.Should().Be(1);
        exact.HasMoreResults.Should().BeFalse();
        await AssertSessionRestoredAsync();
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            SELECT current_setting('plan_cache_mode'), sum(custom_plans)::int, sum(generic_plans)::int
            FROM pg_prepared_statements
            WHERE statement LIKE 'SELECT ALL %' AND statement LIKE '%AS objectid,%' AND (statement LIKE '%ST_Intersects(%' OR statement LIKE '%&&%')
            """, connection);
        await using var plans = await command.ExecuteReaderAsync();
        (await plans.ReadAsync()).Should().BeTrue();
        plans.GetString(0).Should().Be("force_generic_plan");
        plans.GetInt32(1).Should().Be(2);
        plans.GetInt32(2).Should().Be(4);
    }

    private async Task ForceGenericPlanAsync()
    {
        await using var setup = await _source.OpenConnectionAsync();
        await using var force = new NpgsqlCommand("SET plan_cache_mode = force_generic_plan", setup);
        await force.ExecuteNonQueryAsync();
    }
}
