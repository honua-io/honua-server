// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.Attachments.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Attachments;

internal sealed partial class PostgresAttachmentStore
{
    private const string CleanupRetryDelaySql = "interval '5 minutes'";

    private string CleanupRetriesTable => SchemaSearchPath.QualifyTable("attachment_cleanup_retries", _canonicalSchema);

    private async Task<List<(string Path, long FeatureId)>> ReadPendingCleanupAsync(
        NpgsqlConnection connection, string cleanupTable, int layerId)
    {
        var pending = new List<(string Path, long FeatureId)>();
        await using (var command = new NpgsqlCommand($"""
            SELECT c.storage_path, c.feature_id FROM {cleanupTable} c
            LEFT JOIN {CleanupRetriesTable} r ON r.cleanup_authority = $2 AND r.storage_path = c.storage_path
            WHERE c.layer_id = $1 AND (r.next_attempt_at IS NULL OR r.next_attempt_at <= clock_timestamp())
            ORDER BY r.next_attempt_at NULLS FIRST, c.storage_path LIMIT 100
            """, connection))
        {
            command.Parameters.AddWithValue(layerId);
            command.Parameters.AddWithValue(cleanupTable);
            await using var reader = await command.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
            while (await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                pending.Add((reader.GetString(0), reader.GetInt64(1)));
            }
        }
        return pending;
    }

    private async Task ScheduleCleanupRetryAsync(NpgsqlConnection connection, string authority, string path)
    {
        await using var command = new NpgsqlCommand($"""
            INSERT INTO {CleanupRetriesTable} (cleanup_authority, storage_path, next_attempt_at)
            VALUES ($1, $2, clock_timestamp() + {CleanupRetryDelaySql})
            ON CONFLICT (cleanup_authority, storage_path) DO UPDATE SET next_attempt_at = EXCLUDED.next_attempt_at
            """, connection);
        command.Parameters.AddWithValue(authority);
        command.Parameters.AddWithValue(path);
        await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task ClearCleanupRetryAsync(NpgsqlConnection connection, string authority, string path)
    {
        await using var command = new NpgsqlCommand($"DELETE FROM {CleanupRetriesTable} WHERE cleanup_authority = $1 AND storage_path = $2", connection);
        command.Parameters.AddWithValue(authority);
        command.Parameters.AddWithValue(path);
        await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }

    internal async Task ExpireUploadSessionsAsync(AttachmentPublicationTransaction database, string sessions)
    {
        var (connection, transaction, cancellationToken) = database;
        var tables = await ResolveTablesAsync(connection, transaction, true, cancellationToken).ConfigureAwait(false);
        var ledger = SchemaSearchPath.QualifyTable("attachment_upload_cleanup_ledger", _canonicalSchema);
        await using var command = new NpgsqlCommand($"""
            WITH expired AS MATERIALIZED (
                SELECT session_id, layer_id, feature_id, state FROM {sessions}
                WHERE expires_at <= clock_timestamp()
                ORDER BY expires_at LIMIT 100 FOR UPDATE SKIP LOCKED
            ), tombstones AS (
                INSERT INTO {ledger} (session_id, layer_id, feature_id)
                SELECT session_id, layer_id, feature_id FROM expired WHERE state <> 'committed'
                ON CONFLICT (session_id) DO NOTHING
            ), cleanup AS (
                INSERT INTO {tables.Cleanup} (storage_path, layer_id, feature_id)
                SELECT @prefix || replace(session_id::text, '-', ''), layer_id, feature_id
                FROM expired WHERE state <> 'committed'
                ON CONFLICT (storage_path) DO NOTHING
            )
            DELETE FROM {sessions} WHERE session_id IN (SELECT session_id FROM expired)
            """, connection, transaction);
        command.Parameters.AddWithValue("prefix", AttachmentUploadObjectKey.Prefix);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await RetryUploadCleanupAsync(database, tables.Cleanup, ledger).ConfigureAwait(false);
    }

    private static async Task RetryUploadCleanupAsync(
        AttachmentPublicationTransaction database, string cleanupTable, string ledger)
    {
        var (connection, transaction, cancellationToken) = database;
        // A prior delete can race with an object write that survived a lost DB
        // connection. Keep tombstones and revisit a bounded, fairly ordered batch.
        await using var retry = new NpgsqlCommand($"""
            WITH due AS MATERIALIZED (
                SELECT session_id, layer_id, feature_id FROM {ledger}
                WHERE next_attempt_at <= clock_timestamp()
                ORDER BY next_attempt_at, session_id LIMIT 100 FOR UPDATE SKIP LOCKED
            ), cleanup AS (
                INSERT INTO {cleanupTable} (storage_path, layer_id, feature_id)
                SELECT @prefix || replace(session_id::text, '-', ''), layer_id, feature_id FROM due
                ON CONFLICT (storage_path) DO NOTHING
            )
            UPDATE {ledger} SET next_attempt_at = clock_timestamp() + interval '1 hour'
            WHERE session_id IN (SELECT session_id FROM due)
            """, connection, transaction);
        retry.Parameters.AddWithValue("prefix", AttachmentUploadObjectKey.Prefix);
        await retry.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task DrainPendingAttachmentCleanupAsync(CancellationToken cancellationToken)
    {
        var layers = new List<int>();
        await using (var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            var tables = await ResolveTablesAsync(connection, null, true, cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand($"""
                SELECT DISTINCT c.layer_id FROM {tables.Cleanup} c
                LEFT JOIN {CleanupRetriesTable} r ON r.cleanup_authority = $1 AND r.storage_path = c.storage_path
                WHERE r.next_attempt_at IS NULL OR r.next_attempt_at <= clock_timestamp()
                ORDER BY c.layer_id LIMIT 100
                """, connection);
            command.Parameters.AddWithValue(tables.Cleanup);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                layers.Add(reader.GetInt32(0));
            }
        }
        foreach (var layer in layers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await DrainImportCleanupAsync(layer).ConfigureAwait(false);
        }
    }

    private static readonly TimeSpan CompensationCleanupTimeout = TimeSpan.FromSeconds(10);

    private readonly record struct FailedUploadCleanup
    {
        public required string StoragePath { get; init; }
        public required int LayerId { get; init; }
        public required long FeatureId { get; init; }
        public required string Operation { get; init; }
        public required Exception Failure { get; init; }
    }

    private readonly record struct PendingCleanup
    {
        public required string StoragePath { get; init; }
        public required int LayerId { get; init; }
        public required long FeatureId { get; init; }
        public required AttachmentOrphanKind OrphanKind { get; init; }
        public required string FailureSummary { get; init; }
    }

    private readonly record struct CleanupContext(
        NpgsqlConnection Connection,
        (string Attachments, string Cleanup) Tables,
        CancellationToken Token);

    // A lost connection does not stop the server from committing the write, so only failures
    // reported after the statement was rejected prove that the object is unreferenced.
    private static bool IsWriteDefinitelyUncommitted(Exception writeFailure)
        => writeFailure is PostgresException { InvariantSeverity: "ERROR" }
            or ResourceNotFoundException
            or ValidationException;

    private async Task QueueFailedUploadCleanupAsync(FailedUploadCleanup cleanup)
    {
        var failureSummary = $"{cleanup.Operation} ({cleanup.Failure.GetType().Name})";
        var pending = new PendingCleanup
        {
            StoragePath = cleanup.StoragePath,
            LayerId = cleanup.LayerId,
            FeatureId = cleanup.FeatureId,
            OrphanKind = AttachmentOrphanKind.ObjectWithoutMetadata,
            FailureSummary = $"{failureSummary} and compensating delete failed"
        };
        var failedStep = "cleanup queueing";
        using var timeout = new CancellationTokenSource(CompensationCleanupTimeout);
        try
        {
            await using var connection = await _connectionProvider
                .OpenNpgsqlConnectionAsync(timeout.Token).ConfigureAwait(false);
            var tables = await ResolveTablesAsync(connection, null, true, timeout.Token).ConfigureAwait(false);
            var context = new CleanupContext(connection, tables, timeout.Token);
            await EnqueueDelayedCleanupAsync(context, pending).ConfigureAwait(false);
            failedStep = "queued cleanup";
            if (IsWriteDefinitelyUncommitted(cleanup.Failure))
            {
                await TryDrainCleanupAsync(context, pending).ConfigureAwait(false);
            }
        }
        catch (Exception cleanupException) when (cleanupException is not OutOfMemoryException)
        {
            AttachmentLog.AttachmentCleanupFailed(_logger, cleanupException, cleanup.StoragePath);
            await RecordOrphanAsync(cleanup.StoragePath, cleanup.LayerId, cleanup.FeatureId, pending.OrphanKind,
                $"{failureSummary} and {failedStep} failed ({cleanupException.GetType().Name})").ConfigureAwait(false);
        }
    }

    private async Task EnqueueDelayedCleanupAsync(CleanupContext context, PendingCleanup pending)
    {
        await using var queue = new NpgsqlCommand($"""
            WITH queued AS (
                INSERT INTO {context.Tables.Cleanup} (storage_path, layer_id, feature_id)
                VALUES ($1, $2, $3) ON CONFLICT (storage_path) DO NOTHING
            )
            INSERT INTO {CleanupRetriesTable} (cleanup_authority, storage_path, next_attempt_at)
            VALUES ($4, $1, clock_timestamp() + {CleanupRetryDelaySql})
            ON CONFLICT (cleanup_authority, storage_path) DO UPDATE SET next_attempt_at = EXCLUDED.next_attempt_at
            """, context.Connection);
        queue.Parameters.AddWithValue(pending.StoragePath);
        queue.Parameters.AddWithValue(pending.LayerId);
        queue.Parameters.AddWithValue(pending.FeatureId);
        queue.Parameters.AddWithValue(context.Tables.Cleanup);
        await queue.ExecuteNonQueryAsync(context.Token).ConfigureAwait(false);
    }

    private async Task TryDrainCleanupAsync(CleanupContext context, PendingCleanup pending)
    {
        try
        {
            if (!await IsStoragePathReferencedAsync(context, pending.StoragePath).ConfigureAwait(false))
            {
                await DeleteUnreferencedBlobAsync(pending.StoragePath, context.Token).ConfigureAwait(false);
            }

            await RemovePendingCleanupAsync(context, pending.StoragePath).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AttachmentLog.AttachmentCleanupFailed(_logger, ex, pending.StoragePath);
            await ScheduleCleanupRetryAsync(context.Connection, context.Tables.Cleanup, pending.StoragePath).ConfigureAwait(false);
            await RecordOrphanAsync(pending.StoragePath, pending.LayerId, pending.FeatureId, pending.OrphanKind,
                $"{pending.FailureSummary} ({ex.GetType().Name})").ConfigureAwait(false);
        }
    }

    private async Task DeleteUnreferencedBlobAsync(string storagePath, CancellationToken cancellationToken)
    {
        var storage = RequireFileStorage();
        var deleted = await storage.DeleteAsync(storagePath, cancellationToken).ConfigureAwait(false);
        if (!deleted && await storage.ExistsAsync(storagePath, cancellationToken).ConfigureAwait(false))
        {
            throw new IOException("Attachment object deletion did not complete.");
        }
    }

    private static async Task<bool> IsStoragePathReferencedAsync(CleanupContext context, string storagePath)
    {
        await using var referenced = new NpgsqlCommand(
            $"SELECT EXISTS (SELECT 1 FROM {context.Tables.Attachments} WHERE storage_path = $1)",
            context.Connection);
        referenced.Parameters.AddWithValue(storagePath);
        return await referenced.ExecuteScalarAsync(context.Token).ConfigureAwait(false) is true;
    }

    private async Task RemovePendingCleanupAsync(CleanupContext context, string storagePath)
    {
        await using var remove = new NpgsqlCommand(
            $"DELETE FROM {context.Tables.Cleanup} WHERE storage_path = $1",
            context.Connection);
        remove.Parameters.AddWithValue(storagePath);
        await remove.ExecuteNonQueryAsync(context.Token).ConfigureAwait(false);
        await ClearCleanupRetryAsync(context.Connection, context.Tables.Cleanup, storagePath).ConfigureAwait(false);
    }

    private readonly record struct FailedBlobDelete
    {
        public required string StoragePath { get; init; }
        public required int LayerId { get; init; }
        public required long FeatureId { get; init; }
        public required string Reason { get; init; }
    }

    private async Task RecordFailedBlobDeleteAsync(FailedBlobDelete failed)
    {
        using var timeout = new CancellationTokenSource(CompensationCleanupTimeout);
        try
        {
            await using var connection = await _connectionProvider
                .OpenNpgsqlConnectionAsync(timeout.Token).ConfigureAwait(false);
            var tables = await ResolveTablesAsync(connection, null, true, timeout.Token).ConfigureAwait(false);
            await using var queue = new NpgsqlCommand($"""
                WITH queued AS (
                    INSERT INTO {tables.Cleanup} (storage_path, layer_id, feature_id)
                    VALUES ($1, $2, $3) ON CONFLICT (storage_path) DO NOTHING
                )
                INSERT INTO {CleanupRetriesTable} AS r (cleanup_authority, storage_path, next_attempt_at)
                VALUES ($4, $1, clock_timestamp())
                ON CONFLICT (cleanup_authority, storage_path)
                DO UPDATE SET next_attempt_at = LEAST(r.next_attempt_at, EXCLUDED.next_attempt_at)
                """, connection);
            queue.Parameters.AddWithValue(failed.StoragePath);
            queue.Parameters.AddWithValue(failed.LayerId);
            queue.Parameters.AddWithValue(failed.FeatureId);
            queue.Parameters.AddWithValue(tables.Cleanup);
            await queue.ExecuteNonQueryAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception dbEx) when (dbEx is not OutOfMemoryException)
        {
            AttachmentLog.AttachmentCleanupFailed(_logger, dbEx, failed.StoragePath);
        }

        await RecordOrphanAsync(
            failed.StoragePath,
            failed.LayerId,
            failed.FeatureId,
            AttachmentOrphanKind.UndeletedObject,
            failed.Reason).ConfigureAwait(false);
    }
}
