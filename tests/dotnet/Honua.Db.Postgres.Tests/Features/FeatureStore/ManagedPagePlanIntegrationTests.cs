// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.TestKit;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[Collection("Database")]
public sealed class ManagedPagePlanIntegrationTests(PostgresFixture fixture)
{
    private const int TargetLayerId = 72001;

    [Fact]
    public async Task ExecuteCustomPageReader_UnderGenericPlanSetting_ForcesCustomPlanForSelectWithoutLeakingSetting()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(ManagedPagePlanIntegrationTests));
        try
        {
            await SeedReplacedLayerAsync(schema);

            await using var connection = await fixture.GetConnectionAsync(schema);
            await using (var setGeneric = new NpgsqlCommand("SET plan_cache_mode = 'force_generic_plan'", connection))
            {
                await setGeneric.ExecuteNonQueryAsync();
            }

            // Select current_setting('plan_cache_mode') inside the parameterized query run by
            // ExecuteCustomPageReaderAsync so removing SET LOCAL force_custom_plan fails this test.
            var (ids, observedModes) = await ReadCustomPageIdsAndModesAsync(BuildPageRequest(connection, schema));
            ids.Should().HaveCount(5).And.BeInAscendingOrder();
            observedModes.Should().ContainSingle().Which.Should().Be("force_custom_plan");

            await using var checkSetting = new NpgsqlCommand("SHOW plan_cache_mode", connection);
            (await checkSetting.ExecuteScalarAsync()).Should().Be("force_generic_plan");

            await AssertPreparedCustomPlanUsesOrderedIndexAsync(connection, schema);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [Fact]
    public async Task ExecuteCustomPageReader_WhenSelectFailsDuringNextResult_DisposesReaderAndLeavesConnectionReusable()
    {
        await using var connection = await fixture.GetConnectionAsync();
        var failingRequest = new CachedPlanReadRequest
        {
            Connection = connection,
            Sql = "SELECT 1 / 0",
            Behavior = System.Data.CommandBehavior.SequentialAccess | System.Data.CommandBehavior.SingleResult,
            CommandTimeoutSeconds = 30,
            Operation = "select_failing_page",
        };

        var act = () => FeatureDataAccess.ExecuteCustomPageReaderAsync(failingRequest, CancellationToken.None);
        var ex = await act.Should().ThrowAsync<PostgresException>();
        ex.Which.SqlState.Should().Be(PostgresErrorCodes.DivisionByZero);

        await using var probe = new NpgsqlCommand("SELECT 1", connection);
        (await probe.ExecuteScalarAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ExecuteCustomPageReader_WhenSelectTimesOutDuringNextResult_DisposesReaderAndLeavesConnectionReusable()
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using (var setTimeout = new NpgsqlCommand("SET statement_timeout = '50ms'", connection))
        {
            await setTimeout.ExecuteNonQueryAsync();
        }

        var timedOutRequest = new CachedPlanReadRequest
        {
            Connection = connection,
            Sql = "SELECT pg_catalog.pg_sleep(2)",
            Behavior = System.Data.CommandBehavior.SequentialAccess | System.Data.CommandBehavior.SingleResult,
            CommandTimeoutSeconds = 30,
            Operation = "select_timeout_page",
        };

        var act = () => FeatureDataAccess.ExecuteCustomPageReaderAsync(timedOutRequest, CancellationToken.None);
        var ex = await act.Should().ThrowAsync<PostgresException>();
        ex.Which.SqlState.Should().Be(PostgresErrorCodes.QueryCanceled);

        await using (var resetTimeout = new NpgsqlCommand("RESET statement_timeout", connection))
        {
            await resetTimeout.ExecuteNonQueryAsync();
        }

        await using var probe = new NpgsqlCommand("SELECT 1", connection);
        (await probe.ExecuteScalarAsync()).Should().Be(1);
    }

    private static async Task<(List<long> Ids, HashSet<string> ObservedModes)> ReadCustomPageIdsAndModesAsync(
        Honua.Db.Postgres.Features.Infrastructure.Caching.CachedPlanReadRequest request)
    {
        var (batch, reader) = await FeatureDataAccess.ExecuteCustomPageReaderAsync(request, CancellationToken.None);
        var ids = new List<long>();
        var observedModes = new HashSet<string>(StringComparer.Ordinal);
        await using (batch)
        await using (reader)
        {
            while (await reader.ReadAsync())
            {
                ids.Add(reader.GetInt64(0));
                observedModes.Add(reader.GetString(1));
            }
        }

        return (ids, observedModes);
    }

    private Task SeedReplacedLayerAsync(string schema) => fixture.ExecuteAsync($$"""
        CREATE TABLE {{schema}}.features (
            objectid bigserial PRIMARY KEY,
            layer_id int NOT NULL,
            attributes jsonb NOT NULL DEFAULT '{}'::jsonb
        );
        CREATE INDEX idx_features_layer_id ON {{schema}}.features (layer_id);
        CREATE INDEX idx_features_layer_objectid ON {{schema}}.features (layer_id, objectid);
        INSERT INTO {{schema}}.features (layer_id, attributes)
            SELECT 1, jsonb_build_object('name', 'other-' || g)
            FROM generate_series(1, 5000) g;
        INSERT INTO {{schema}}.features (layer_id, attributes)
            SELECT {{TargetLayerId}}, jsonb_build_object('name', 'row-' || g)
            FROM generate_series(1, 1000) g;
        DELETE FROM {{schema}}.features WHERE layer_id = {{TargetLayerId}};
        INSERT INTO {{schema}}.features (layer_id, attributes)
            SELECT {{TargetLayerId}}, jsonb_build_object('name', 'row-' || g)
            FROM generate_series(1, 1000) g;
        DELETE FROM {{schema}}.features WHERE layer_id = {{TargetLayerId}};
        INSERT INTO {{schema}}.features (layer_id, attributes)
            SELECT {{TargetLayerId}}, jsonb_build_object('name', 'row-' || g)
            FROM generate_series(1, 1000) g;
        ANALYZE {{schema}}.features;
        """);

    private static CachedPlanReadRequest BuildPageRequest(NpgsqlConnection connection, string schema) => new()
    {
        Connection = connection,
        Sql = $"SELECT objectid, pg_catalog.current_setting('plan_cache_mode') FROM {schema}.features WHERE layer_id = $1 ORDER BY objectid ASC LIMIT $2 OFFSET $3",
        Behavior = System.Data.CommandBehavior.SequentialAccess | System.Data.CommandBehavior.SingleResult,
        CommandTimeoutSeconds = 30,
        Operation = "select_raw_geojson",
        ConfigureParameters = command =>
        {
            command.Parameters.AddWithValue(TargetLayerId);
            command.Parameters.AddWithValue(5);
            command.Parameters.AddWithValue(0);
        }
    };

    private static async Task AssertPreparedCustomPlanUsesOrderedIndexAsync(NpgsqlConnection connection, string schema)
    {
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var setCustom = new NpgsqlCommand("SET LOCAL plan_cache_mode = 'force_custom_plan'", connection, transaction))
        {
            await setCustom.ExecuteNonQueryAsync();
        }

        await using (var prepare = new NpgsqlCommand(
            $"PREPARE custom_page_plan(int, int, int) AS SELECT objectid FROM {schema}.features WHERE layer_id = $1 ORDER BY objectid ASC LIMIT $2 OFFSET $3",
            connection,
            transaction))
        {
            await prepare.ExecuteNonQueryAsync();
        }

        await using var explain = new NpgsqlCommand(
            $"EXPLAIN (FORMAT JSON) EXECUTE custom_page_plan({TargetLayerId}, 5, 0)",
            connection,
            transaction);
        var explainJson = (string)(await explain.ExecuteScalarAsync())!;
        explainJson.Should().NotContain("\"Sort\"");
        explainJson.Should().Contain("idx_features_layer_objectid");
        await transaction.RollbackAsync();
    }
}
