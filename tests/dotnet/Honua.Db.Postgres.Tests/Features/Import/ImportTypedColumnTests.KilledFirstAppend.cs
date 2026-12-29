// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_FirstAppendInterruptedDuringLoad_LeavesNoEmptyTableAndRetrySetsKeyAndGeometryKind()
    {
        const string logicalName = "killed_first_append_stream";
        var dataset = await CreateKeyedDatasetAsync(logicalName);
        var physicalTable = ImportedTableNames.Current(logicalName);
        var stagingTable = $"{physicalTable}__staging";
        var sawStagingWithoutLive = false;
        using var cancellation = new CancellationTokenSource();
        using var payloadStream = new MemoryStream(Encoding.UTF8.GetBytes(Parcels((10, "a"), (20, "b"))));
        using var abortedStream = new CancellingOnConditionStream(
            payloadStream,
            cancellation,
            async () =>
            {
                if (!await TableExistsAsync(dataset.Schema, stagingTable))
                {
                    return false;
                }

                sawStagingWithoutLive = !await TableExistsAsync(dataset.Schema, physicalTable);
                return true;
            });

        var interrupted = () => dataset.Service.ImportFileAsync(
            dataset.Request(abortedStream, ImportLoadMode.Append) with { KeyColumns = ["parcel"] },
            cancellationToken: cancellation.Token);
        await interrupted.Should().ThrowAsync<OperationCanceledException>();

        sawStagingWithoutLive.Should().BeTrue();
        (await TableExistsAsync(dataset.Schema, physicalTable)).Should().BeFalse();
        (await TableExistsAsync(dataset.Schema, stagingTable)).Should().BeFalse();
        await AssertRetrySucceedsWithKeyAsync(dataset, physicalTable);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_FirstAppendRetryAfterAbandonedEmptyTable_AcceptsKeyFieldAndFixesGeometryKind()
    {
        const string logicalName = "killed_first_append_shell";
        var dataset = await CreateKeyedDatasetAsync(logicalName);
        var physicalTable = ImportedTableNames.Current(logicalName);
        await SeedAbandonedEmptyFirstAppendShellAsync(dataset.Schema, physicalTable, srid: 4326);

        await AssertRetrySucceedsWithKeyAsync(dataset, physicalTable);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_FirstUpsertRetryAfterAbandonedEmptyTable_FixesGeometryKind()
    {
        const string logicalName = "killed_first_upsert_shell";
        var dataset = await CreateKeyedDatasetAsync(logicalName);
        var physicalTable = ImportedTableNames.Current(logicalName);
        await SeedAbandonedEmptyFirstAppendShellAsync(dataset.Schema, physicalTable, srid: 4326);

        await AssertRetrySucceedsWithKeyAsync(dataset, physicalTable, ImportLoadMode.Upsert);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_RetryWhileAnotherSessionInsertsIntoTheEmptyTable_KeepsThatRow()
    {
        const string logicalName = "abandoned_shell_open_writer";
        var dataset = await CreateKeyedDatasetAsync(logicalName);
        var physicalTable = ImportedTableNames.Current(logicalName);
        await SeedAbandonedEmptyFirstAppendShellAsync(dataset.Schema, physicalTable, srid: 4326);
        await using var writer = await fixture.DataSource.OpenConnectionAsync();
        await using var open = await writer.BeginTransactionAsync();
        await InsertRowAsync(open, dataset.Schema, physicalTable);

        var retry = dataset.LoadAsync(ImportLoadMode.Append, Parcels((10, "a")));
        await WaitUntilBlockedByAsync(writer.ProcessID);
        await open.CommitAsync();

        (await retry).Success.Should().BeTrue((await retry).ErrorMessage);
        (await dataset.ScalarAsync("SELECT count(*)::text FROM {0}")).Should().Be("2");
    }

    [IntegrationTheory]
    [InlineData("rows")]
    [InlineData("layer")]
    [InlineData("view")]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_RetryOnATableThatIsInUse_KeepsTheTable(string use)
    {
        var logicalName = "used_shell_" + use;
        var dataset = await CreateKeyedDatasetAsync(logicalName);
        var physicalTable = ImportedTableNames.Current(logicalName);
        await SeedAbandonedEmptyFirstAppendShellAsync(dataset.Schema, physicalTable, srid: 4326);
        await UseTableAsync(use, dataset.Schema, physicalTable);
        var before = await RelationIdAsync(dataset.Schema, physicalTable);

        var retry = await dataset.LoadAsync(ImportLoadMode.Append, Parcels((10, "a")));
        await fixture.ApplyGlobalSeedSqlAsync($"DELETE FROM honua.layers WHERE table_schema = '{dataset.Schema}';");

        retry.Success.Should().BeTrue(retry.ErrorMessage);
        (await RelationIdAsync(dataset.Schema, physicalTable)).Should().Be(before);
    }

    private async Task UseTableAsync(string use, string schema, string table)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        if (use == "rows")
        {
            await InsertRowAsync(transaction, schema, table);
        }
        else
        {
            var sql = use == "view"
                ? $"CREATE VIEW \"{schema}\".\"{table}_view\" AS SELECT id FROM \"{schema}\".\"{table}\""
                : $"""
                    INSERT INTO honua.layers (layer_id, layer_name, table_schema, table_name, geometry_type, srid, storage_srid, primary_key_column)
                    SELECT COALESCE(max(layer_id), 0) + 100000, '{table}', '{schema}', '{table}', 'Geometry', 4326, 4326, 'id' FROM honua.layers
                    """;
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    private static async Task InsertRowAsync(NpgsqlTransaction transaction, string schema, string table)
    {
        await using var insert = new NpgsqlCommand(
            $"INSERT INTO \"{schema}\".\"{table}\" (properties) VALUES ('{{}}')", transaction.Connection, transaction);
        await insert.ExecuteNonQueryAsync();
    }

    private async Task WaitUntilBlockedByAsync(int processId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var blocked = fixture.DataSource.CreateCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE @writer = ANY (pg_blocking_pids(pid)))");
        blocked.Parameters.AddWithValue("writer", processId);
        while (await blocked.ExecuteScalarAsync(timeout.Token) is not true)
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    private async Task<uint> RelationIdAsync(string schema, string table)
    {
        await using var command = fixture.DataSource.CreateCommand("SELECT to_regclass(format('%I.%I', @schema, @table))::oid");
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("table", table);
        return (uint)(await command.ExecuteScalarAsync())!;
    }

    private async Task AssertRetrySucceedsWithKeyAsync(
        KeyedDataset dataset, string physicalTable, ImportLoadMode mode = ImportLoadMode.Append)
    {
        var retry = await dataset.LoadAsync(mode, Parcels((10, "a"), (20, "b")), "parcel");

        retry.Success.Should().BeTrue(retry.ErrorMessage);
        retry.KeyField.Should().Be("parcel");
        retry.FeatureCount.Should().Be(2);
        (await GeometryTypeConstraintExistsAsync(dataset.Schema, physicalTable)).Should().BeTrue();
        (await dataset.ScalarAsync("SELECT string_agg(parcel::text || ':' || name, ',' ORDER BY parcel) FROM {0}"))
            .Should().Be("10:a,20:b");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_AppendSettingNewKeyOnCommittedExistingDataset_IsStillRefused()
    {
        var dataset = await CreateKeyedDatasetAsync("existing_append_key_refused");
        var initial = await dataset.LoadAsync(ImportLoadMode.Append, Parcels((10, "a")));
        initial.Success.Should().BeTrue(initial.ErrorMessage);

        // Even when its rows are deleted, a committed Dataset keeps its geometry and column history.
        await dataset.ScalarAsync("DELETE FROM {0}");

        var refused = await dataset.LoadAsync(ImportLoadMode.Append, Parcels((20, "b")), "parcel");

        refused.Success.Should().BeFalse();
        refused.ErrorMessage.Should().Contain("An append cannot set the key field");
    }

    private async Task SeedAbandonedEmptyFirstAppendShellAsync(string schema, string table, int srid)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var ensure = new NpgsqlCommand(
            "SELECT honua.ensure_import_table(@schema_name, @table_name, @target_srid)", connection, transaction))
        {
            ensure.Parameters.AddWithValue("schema_name", schema);
            ensure.Parameters.AddWithValue("table_name", table);
            ensure.Parameters.AddWithValue("target_srid", srid);
            await ensure.ExecuteNonQueryAsync();
        }

        var identity = await ImportedDatasetSpatialMetadata.LockAndResolveAsync(
            connection, transaction, schema, table, "geometry", CancellationToken.None);
        await ImportedDatasetSpatialMetadata.WriteAsync(
            connection, transaction, "honua", schema, table, "geometry", identity, srid, null, CancellationToken.None);
        await transaction.CommitAsync();
    }

    private async Task<bool> TableExistsAsync(string schema, string table)
    {
        await using var command = fixture.DataSource.CreateCommand("""
            SELECT EXISTS (
                SELECT 1
                FROM pg_catalog.pg_class c
                JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = @schema AND c.relname = @table)
            """);
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("table", table);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private async Task<bool> GeometryTypeConstraintExistsAsync(string schema, string table)
    {
        await using var command = fixture.DataSource.CreateCommand("""
            SELECT EXISTS (
                SELECT 1
                FROM pg_catalog.pg_constraint c
                WHERE c.conrelid = to_regclass(format('%I.%I', @schema, @table))
                  AND c.conname = 'honua_import_geometry_type')
            """);
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("table", table);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private sealed class CancellingOnConditionStream(
        Stream inner,
        CancellationTokenSource cancellation,
        Func<Task<bool>> shouldCancel) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (shouldCancel().GetAwaiter().GetResult())
            {
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            }

            return inner.Read(buffer, offset, count);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (await shouldCancel())
            {
                await cancellation.CancelAsync();
                cancellation.Token.ThrowIfCancellationRequested();
            }

            return await inner.ReadAsync(buffer, cancellationToken);
        }
    }
}
