// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Tests.Features.Admin;

[Collection("Database")]
public sealed class LayerSnapshotCursorTests(PostgresFixture fixture)
{
    [IntegrationTheory]
    [InlineData(SourceLayout.Heap)]
    [InlineData(SourceLayout.Partitioned)]
    public async Task CopySnapshotPages_AcrossPhysicalBlockDigits_CopiesEverySourceRowExactlyOnce(SourceLayout layout)
    {
        const int rowCount = 500;
        const int batchSize = 100;
        await using var connection = await fixture.GetConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await CreateCursorSourceAsync(connection, transaction, layout);

        var sql = PostgreSqlLayerPublishingService.BuildSnapshotPageSql(
            "pg_temp.cursor_target", "pg_temp.cursor_source", "NULL::integer", "jsonb_build_object('id', src.id)");
        var reports = new List<(long Done, long Total)>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var copied = await PostgreSqlLayerPublishingService.CopySnapshotPagesAsync(
            batchSize,
            async (hasCursor, tableOid, ctid, token) =>
            {
                await using var command = new NpgsqlCommand(sql, connection, transaction);
                command.Parameters.AddWithValue("layerId", 1);
                command.Parameters.AddWithValue("hasCursor", hasCursor);
                command.Parameters.AddWithValue("tableOid", NpgsqlDbType.Oid, tableOid);
                command.Parameters.AddWithValue("ctid", NpgsqlDbType.Text, (object?)ctid ?? DBNull.Value);
                command.Parameters.AddWithValue("batchSize", batchSize);
                await using var reader = await command.ExecuteReaderAsync(token);
                (await reader.ReadAsync(token)).Should().BeTrue();
                return new PostgreSqlLayerPublishingService.SnapshotPage(
                    reader.GetInt32(0),
                    reader.IsDBNull(1) ? null : checked((uint)reader.GetInt64(1)),
                    reader.IsDBNull(2) ? null : reader.GetString(2));
            },
            (done, total, _) =>
            {
                reports.Add((done, total));
                return Task.CompletedTask;
            },
            rowCount,
            timeout.Token);

        copied.Should().Be(rowCount);
        reports[^1].Should().Be((500L, 500L));
        reports.Should().OnlyContain(report => report.Done <= rowCount && report.Total == rowCount);
        await using var verify = new NpgsqlCommand("""
            SELECT count(*), count(DISTINCT attributes->>'id'),
                min((attributes->>'id')::integer), max((attributes->>'id')::integer)
            FROM cursor_target;
            """, connection, transaction);
        await using var result = await verify.ExecuteReaderAsync();
        (await result.ReadAsync()).Should().BeTrue();
        result.GetInt64(0).Should().Be(rowCount);
        result.GetInt64(1).Should().Be(rowCount);
        result.GetInt32(2).Should().Be(1);
        result.GetInt32(3).Should().Be(rowCount);
    }

    [IntegrationTest]
    public async Task CopySnapshotBlockRanges_HeapAcrossManyBlocks_CopiesEverySourceRowExactlyOnceByTidRangeScans()
    {
        const int rowCount = 500;
        const int batchSize = 37;
        await using var connection = await fixture.GetConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await CreateCursorSourceAsync(connection, transaction, SourceLayout.Heap);
        await using (var holes = new NpgsqlCommand("DELETE FROM cursor_source WHERE id % 7 = 0", connection, transaction))
        {
            await holes.ExecuteNonQueryAsync();
        }

        var projection = new PostgreSqlLayerPublishingService.SnapshotProjection("pg_temp.cursor_target", "pg_temp.cursor_source")
        {
            CanonicalGeometry = "NULL::integer",
            AttributesExpression = "jsonb_build_object('id', src.id)"
        };
        var size = await ReadSourceSizeAsync(transaction, projection.SourceTable);

        var planNodes = new List<string>();
        var copied = await PostgreSqlLayerPublishingService.CopySnapshotBlockRangesAsync(
            new PostgreSqlLayerPublishingService.SnapshotBlockCopy(size, batchSize, async (range, token) =>
            {
                var nodes = await ExplainBlockRangeAsync(transaction, projection, range);
                planNodes.AddRange(nodes.Select(node => node.GetProperty("Node Type").GetString()!));
                return (int)nodes.Single(node => node.GetProperty("Node Type").GetString() == "Tid Range Scan")
                    .GetProperty("Actual Rows").GetDouble();
            }),
            CancellationToken.None);

        size.Rows.Should().Be(rowCount - rowCount / 7);
        copied.Should().Be(size.Rows);
        planNodes.Should().NotContain(["Seq Scan", "Sort"], "each page reads only its own block range");
        (await ReadCopiedRowsAsync(transaction)).Should().Be((size.Rows, size.Rows), "every source row is copied exactly once");
    }

    private static async Task<PostgreSqlLayerPublishingService.SnapshotSourceSize> ReadSourceSizeAsync(
        NpgsqlTransaction transaction, string sourceTable)
    {
        await using var command = new NpgsqlCommand(
            PostgreSqlLayerPublishingService.BuildSourceSizeSql(sourceTable), transaction.Connection, transaction);
        command.Parameters.AddWithValue("sourceTable", sourceTable);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return new(reader.GetInt64(0), reader.GetInt64(1));
    }

    private static async Task<List<JsonElement>> ExplainBlockRangeAsync(
        NpgsqlTransaction transaction,
        PostgreSqlLayerPublishingService.SnapshotProjection projection,
        PostgreSqlLayerPublishingService.SnapshotBlockRange range)
    {
        var sql = range.EndBlock is null
            ? PostgreSqlLayerPublishingService.BuildSnapshotTailRangeSql(projection)
            : PostgreSqlLayerPublishingService.BuildSnapshotBlockRangeSql(projection);
        await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, FORMAT JSON) " + sql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("layerId", 1);
        command.Parameters.AddWithValue("firstTid", NpgsqlDbType.Text, $"({range.FirstBlock},0)");
        if (range.EndBlock is { } endBlock)
        {
            command.Parameters.AddWithValue("endTid", NpgsqlDbType.Text, $"({endBlock},0)");
        }

        using var plan = JsonDocument.Parse((string)(await command.ExecuteScalarAsync())!);
        return PlanNodes(plan.RootElement[0].GetProperty("Plan")).Select(node => node.Clone()).ToList();
    }

    private static async Task<(long Rows, long DistinctIds)> ReadCopiedRowsAsync(NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand(
            "SELECT count(*), count(DISTINCT attributes->>'id') FROM cursor_target", transaction.Connection, transaction);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    [IntegrationTest]
    public async Task SnapshotLoad_WritesNoChangeLogEntriesWhileOtherWritesAreStillLogged()
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var migration = await File.ReadAllTextAsync(
            RepositoryPaths.Resolve("src", "Honua.Server", "Migrations", "251_SkipChangeLogForSnapshotLoads.sql"));
        await ExecuteAsync(connection, transaction, """
            CREATE SCHEMA IF NOT EXISTS honua;
            CREATE TEMP TABLE snapshot_load_changes (operation TEXT NOT NULL) ON COMMIT DROP;
            CREATE OR REPLACE FUNCTION honua.track_feature_changes() RETURNS TRIGGER AS $$
            BEGIN
                INSERT INTO snapshot_load_changes VALUES (TG_OP);
                RETURN NULL;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TEMP TABLE snapshot_load_features (
                objectid BIGSERIAL PRIMARY KEY,
                attributes JSONB) ON COMMIT DROP;
            CREATE TRIGGER trigger_track_feature_changes
                AFTER INSERT OR UPDATE OR DELETE ON snapshot_load_features
                FOR EACH ROW EXECUTE FUNCTION honua.track_feature_changes();
            """ + migration);

        await ExecuteAsync(connection, transaction, $$"""
            SELECT set_config('{{PostgreSqlLayerPublishingService.SnapshotLoadSetting}}', 'on', true);
            INSERT INTO snapshot_load_features (attributes) SELECT '{}' FROM generate_series(1, 3);
            DELETE FROM snapshot_load_features WHERE objectid = (SELECT min(objectid) FROM snapshot_load_features);
            SELECT set_config('{{PostgreSqlLayerPublishingService.SnapshotLoadSetting}}', '', true);
            UPDATE snapshot_load_features SET attributes = '{"edited": true}'
            WHERE objectid = (SELECT max(objectid) FROM snapshot_load_features);
            """);

        await using var changes = new NpgsqlCommand(
            "SELECT array_agg(operation) FROM snapshot_load_changes", connection, transaction);
        ((string[])(await changes.ExecuteScalarAsync())!).Should().Equal(["UPDATE"],
            "only the edit made after the snapshot load is logged");
        await transaction.RollbackAsync();
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync();
    }

    private static IEnumerable<JsonElement> PlanNodes(JsonElement node)
        => node.TryGetProperty("Plans", out var children)
            ? children.EnumerateArray().SelectMany(PlanNodes).Prepend(node)
            : [node];

    public enum SourceLayout
    {
        Heap,
        Partitioned
    }

    private static async Task CreateCursorSourceAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, SourceLayout layout)
    {
        var partitionClause = layout == SourceLayout.Partitioned ? "PARTITION BY RANGE (id)" : string.Empty;
        var partitionTables = layout == SourceLayout.Partitioned ? """
            CREATE TEMP TABLE cursor_source_low PARTITION OF cursor_source FOR VALUES FROM (MINVALUE) TO (251);
            CREATE TEMP TABLE cursor_source_high PARTITION OF cursor_source FOR VALUES FROM (251) TO (MAXVALUE);
            """ : string.Empty;
        await using var setup = new NpgsqlCommand($"""
            CREATE TEMP TABLE cursor_source(id integer PRIMARY KEY, padding text) {partitionClause} ON COMMIT DROP;
            ALTER TABLE cursor_source ALTER COLUMN padding SET STORAGE PLAIN;
            {partitionTables}
            INSERT INTO cursor_source SELECT id, repeat('x', 1000) FROM generate_series(1, 500) AS id;
            CREATE TEMP TABLE cursor_target(layer_id integer, geometry integer, attributes jsonb) ON COMMIT DROP;
            SELECT EXISTS (SELECT 1 FROM cursor_source WHERE ctid > '(10,0)'::tid);
            """, connection, transaction);
        (await setup.ExecuteScalarAsync()).Should().Be(true,
            "the fixture must cross physical block digits so lexical and native tid ordering differ");
        if (layout == SourceLayout.Partitioned)
        {
            await using var collisions = new NpgsqlCommand("""
                SELECT EXISTS (SELECT 1 FROM cursor_source GROUP BY ctid HAVING count(DISTINCT tableoid) > 1);
                """, connection, transaction);
            (await collisions.ExecuteScalarAsync()).Should().Be(true,
                "partition rows must share tuple identities to require matching the table OID as well");
        }
    }
}
