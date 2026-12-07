// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Globalization;
using Honua.ControlPlane;
using Honua.Server.Features.Orchestration;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.FeatureStore;

// Compacts honua.feature_changes behind the oldest live cursor and retention floor in bounded
// batches: keeps the newest row per live (layer_id, objectid) promoted to an insert baseline so
// gen-0 createReplica still sees every live feature, and drops superseded rows and deleted objects.
internal sealed class PostgresFeatureChangeCompactor(
    JobStoreDatabase database,
    IOptions<ControlPlaneRetentionOptions> retention,
    TimeProvider? clock = null) : IExpiredRowSweep
{
    private const int AdvisoryLockNamespace = 144047712;
    private const int CompactionAdvisoryLockKey = 3;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly string _extentCursorTable = database.Table("layer_extent_refresh_cursor");
    private readonly string _workflowCursorTable = database.Table("workflow_trigger_cursors");

    public Task<int> DeleteExpiredAsync(int batchSize, CancellationToken cancellationToken)
        => CompactOnceAsync(batchSize, cancellationToken);

    internal async Task<int> CompactOnceAsync(int batchSize, CancellationToken cancellationToken)
    {
        if (batchSize <= 0 || retention.Value.FeatureChangeHistory is not { } retentionWindow)
        {
            return 0;
        }

        var retentionCutoff = _clock.GetUtcNow() - retentionWindow;
        return await database.ExecuteAsync(
            (connection, _, token) => CompactOnConnectionAsync(
                connection,
                new CompactionRequest(batchSize, retentionCutoff),
                token),
            StatementRepeat.NotAfterSend,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> CompactOnConnectionAsync(
        NpgsqlConnection connection,
        CompactionRequest request,
        CancellationToken cancellationToken)
    {
        if (!await RelationExistsAsync(connection, transaction: null, "honua.feature_changes", cancellationToken)
                .ConfigureAwait(false))
        {
            return 0;
        }

        var readHorizon = await ReadSettledHorizonAsync(connection, cancellationToken).ConfigureAwait(false);
        if (readHorizon <= 0)
        {
            return 0;
        }

        await using var transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);

        if (!await TryAcquireCompactionLockAsync(connection, transaction, cancellationToken).ConfigureAwait(false))
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        var session = new CompactionSession(connection, transaction);
        var cutoff = await ResolveCutoffGenerationAsync(session, readHorizon, request.RetentionCutoff, cancellationToken)
            .ConfigureAwait(false);
        if (cutoff <= 0)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        var result = await ExecuteCompactionBatchAsync(session, cutoff, request.BatchSize, cancellationToken)
            .ConfigureAwait(false);
        if (result.DeletedCount > 0 || result.PromotedCount > 0)
        {
            await RecordCompactedThroughAsync(session, cutoff, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result.DeletedCount;
    }

    private static async Task<long> ReadSettledHorizonAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        if (await FunctionExistsAsync(connection, "honua.publish_feature_change_prefix()", cancellationToken)
                .ConfigureAwait(false))
        {
            try
            {
                await using var publish = new NpgsqlCommand("SELECT honua.publish_feature_change_prefix()", connection);
                var published = await publish.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (published is long settled)
                {
                    return settled;
                }
            }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.InvalidTransactionState
                                               or PostgresErrorCodes.ReadOnlySqlTransaction
                                               or PostgresErrorCodes.ObjectNotInPrerequisiteState)
            {
                // Fall back to reading the existing horizon below.
            }
        }

        var sql = await FunctionExistsAsync(connection, "honua.feature_change_read_horizon()", cancellationToken)
                .ConfigureAwait(false)
            ? "SELECT honua.feature_change_read_horizon()"
            : "SELECT COALESCE(MAX(generation), 0)::BIGINT FROM honua.feature_changes";
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is long horizon ? horizon : 0L;
    }

    private static async Task<bool> TryAcquireCompactionLockAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_try_advisory_xact_lock(@ns, @key)", connection, transaction);
        command.Parameters.AddWithValue("@ns", NpgsqlDbType.Integer, AdvisoryLockNamespace);
        command.Parameters.AddWithValue("@key", NpgsqlDbType.Integer, CompactionAdvisoryLockKey);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private async Task<long> ResolveCutoffGenerationAsync(
        CompactionSession session,
        long readHorizon,
        DateTimeOffset retentionCutoff,
        CancellationToken cancellationToken)
    {
        var cutoff = readHorizon;

        // Retention floor: never compact a generation that has any row within the retention window.
        var firstRetained = await ReadFirstRetainedGenerationAsync(session, retentionCutoff, cancellationToken)
            .ConfigureAwait(false);
        if (firstRetained is { } retained)
        {
            cutoff = Math.Min(cutoff, Math.Max(0L, retained - 1));
        }

        if (cutoff <= 0)
        {
            return 0;
        }

        var cursorBounds = new (string Table, string Sql)[]
        {
            (
                "honua.replicas",
                """
                SELECT MIN(
                    CASE
                        WHEN upload_base_generation > 0 THEN LEAST(last_sync_generation, upload_base_generation)
                        ELSE last_sync_generation
                    END
                )::BIGINT
                FROM honua.replicas
                """
            ),
            (
                "honua.alert_worker_checkpoint",
                """
                SELECT MIN(last_generation)::BIGINT
                FROM honua.alert_worker_checkpoint
                WHERE last_generation > 0
                   OR (to_regclass('honua.alert_rules') IS NOT NULL
                       AND EXISTS (SELECT 1 FROM honua.alert_rules WHERE is_active = TRUE))
                """
            ),
            (
                "honua.gdb_versions",
                """
                SELECT MIN(common_ancestor_gen)::BIGINT
                FROM honua.gdb_versions
                WHERE state <> 3
                """
            ),
            (
                _extentCursorTable,
                $"SELECT MIN(generation)::BIGINT FROM {_extentCursorTable}"
            ),
            (
                _workflowCursorTable,
                $"""
                SELECT MIN(marker::BIGINT)::BIGINT
                FROM {_workflowCursorTable}
                WHERE cursor_kind = '{WorkflowTriggerCursors.ChangeFeedCursorKind}'
                  AND marker ~ '^[0-9]+$'
                """
            ),
            (
                "honua.temporal_checkpoints",
                "SELECT MIN(generation)::BIGINT FROM honua.temporal_checkpoints"
            ),
        };

        foreach (var (table, sql) in cursorBounds)
        {
            if (!await RelationExistsAsync(session.Connection, session.Transaction, table, cancellationToken)
                    .ConfigureAwait(false))
            {
                continue;
            }

            var bound = await ReadNullableInt64Async(session, sql, cancellationToken).ConfigureAwait(false);
            if (bound is { } value)
            {
                cutoff = Math.Min(cutoff, value);
                if (cutoff <= 0)
                {
                    return 0;
                }
            }
        }

        return cutoff;
    }

    private static async Task<long?> ReadFirstRetainedGenerationAsync(
        CompactionSession session,
        DateTimeOffset retentionCutoff,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT MIN(generation)::BIGINT
            FROM honua.feature_changes
            WHERE version_id IS NULL
              AND changed_at >= @retention_cutoff
            """;
        await using var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@retention_cutoff", NpgsqlDbType.TimestampTz, retentionCutoff);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is long generation ? generation : null;
    }

    private static async Task<CompactionBatchResult> ExecuteCompactionBatchAsync(
        CompactionSession session,
        long cutoff,
        int batchSize,
        CancellationToken cancellationToken)
    {
        var clearPreImage = await HasPreImageColumnsAsync(session, cancellationToken).ConfigureAwait(false)
            ? ", pre_geometry = NULL, pre_attributes = NULL, pre_created_at = NULL, pre_updated_at = NULL"
            : string.Empty;

        var sql = $"""
            WITH ranked AS (
                SELECT change_id, layer_id, objectid, operation, generation,
                       ROW_NUMBER() OVER (PARTITION BY layer_id, objectid ORDER BY generation DESC, change_id DESC) AS rn,
                       FIRST_VALUE(operation) OVER (PARTITION BY layer_id, objectid ORDER BY generation DESC, change_id DESC) AS newest_op
                FROM honua.feature_changes
                WHERE generation <= @cutoff
                  AND version_id IS NULL
            ),
            promoted AS (
                UPDATE honua.feature_changes AS fc
                SET operation = 1{clearPreImage}
                FROM ranked AS r
                WHERE fc.change_id = r.change_id
                  AND r.rn = 1
                  AND r.newest_op = 2
                RETURNING fc.change_id
            ),
            to_delete AS (
                SELECT change_id
                FROM ranked
                WHERE rn > 1 OR newest_op = 3
                ORDER BY
                    CASE
                        WHEN newest_op = 3 THEN (CASE WHEN operation = 3 THEN 1 ELSE 0 END)
                        ELSE (CASE WHEN operation = 1 THEN 1 ELSE 0 END)
                    END ASC,
                    generation ASC,
                    change_id ASC
                LIMIT @batch_size
            ),
            deleted AS (
                DELETE FROM honua.feature_changes
                WHERE change_id IN (SELECT change_id FROM to_delete)
                RETURNING change_id
            )
            SELECT (SELECT COUNT(*) FROM deleted)::INT,
                   (SELECT COUNT(*) FROM promoted)::INT
            """;

        await using var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@cutoff", NpgsqlDbType.Bigint, cutoff);
        command.Parameters.AddWithValue("@batch_size", NpgsqlDbType.Integer, batchSize);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new CompactionBatchResult(0, 0);
        }

        return new CompactionBatchResult(reader.GetInt32(0), reader.GetInt32(1));
    }

    private static async Task RecordCompactedThroughAsync(
        CompactionSession session,
        long cutoff,
        CancellationToken cancellationToken)
    {
        if (!await ColumnExistsAsync(session, "feature_change_prefix", "compacted_through", cancellationToken)
                .ConfigureAwait(false))
        {
            return;
        }

        const string sql = """
            UPDATE honua.feature_change_prefix
            SET compacted_through = GREATEST(compacted_through, @cutoff)
            WHERE singleton
            """;
        await using var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@cutoff", NpgsqlDbType.Bigint, cutoff);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> HasPreImageColumnsAsync(
        CompactionSession session,
        CancellationToken cancellationToken)
        => await ColumnExistsAsync(session, "feature_changes", "pre_attributes", cancellationToken)
            .ConfigureAwait(false);

    private static async Task<bool> ColumnExistsAsync(
        CompactionSession session,
        string tableName,
        string columnName,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT EXISTS (
                SELECT 1
                FROM information_schema.columns
                WHERE table_schema = 'honua'
                  AND table_name = @table
                  AND column_name = @column
            )
            """;
        await using var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@table", NpgsqlDbType.Text, tableName);
        command.Parameters.AddWithValue("@column", NpgsqlDbType.Text, columnName);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static async Task<bool> RelationExistsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string relationName,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT to_regclass(@rel) IS NOT NULL", connection, transaction);
        command.Parameters.AddWithValue("@rel", NpgsqlDbType.Text, relationName);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static async Task<bool> FunctionExistsAsync(
        NpgsqlConnection connection,
        string signature,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT to_regproc(@sig) IS NOT NULL", connection);
        command.Parameters.AddWithValue("@sig", NpgsqlDbType.Text, signature);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static async Task<long?> ReadNullableInt64Async(
        CompactionSession session,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is null or DBNull ? null : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    private readonly record struct CompactionRequest(int BatchSize, DateTimeOffset RetentionCutoff);

    private readonly record struct CompactionSession(NpgsqlConnection Connection, NpgsqlTransaction Transaction);

    private readonly record struct CompactionBatchResult(int DeletedCount, int PromotedCount);
}
