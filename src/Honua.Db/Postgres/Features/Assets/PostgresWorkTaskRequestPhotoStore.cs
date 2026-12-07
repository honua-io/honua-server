// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using Honua.Core.Features.Assets;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Assets;

internal sealed class PostgresWorkTaskRequestPhotoStore(
    IAdoNetDatabaseConnectionProvider connections,
    string? schemaName = null) : IWorkTaskRequestPhotoStore
{
    private readonly string _generationTable = SchemaSearchPath.QualifyTable("configuration_generation", schemaName);

    public async Task<WorkTaskRequestPhotoReservation> ReserveAsync(
        WorkTaskRequestPhoto photo,
        WorkTaskRequestPhotoLimits limits,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(photo);
        ArgumentNullException.ThrowIfNull(limits);

        await using var connection = await connections.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        if (!await ConfigurationMatchesAsync(transaction, limits.ConfigurationGeneration, cancellationToken).ConfigureAwait(false))
        {
            return new(WorkTaskRequestPhotoReservationOutcome.ConfigurationChanged,
                Reason: "Configuration changed or is unavailable; reload and retry.");
        }

        await AcquireReservationLocksAsync(transaction, photo, cancellationToken).ConfigureAwait(false);
        if (await FindExistingAsync(transaction, photo.PhotoId, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return ReconcileExisting(existing, photo);
        }

        if (await CheckNewPhotoConflictsAsync(transaction, photo, cancellationToken).ConfigureAwait(false) is { } conflict)
        {
            return conflict;
        }

        if (await CheckQuotasAsync(transaction, (photo, limits), cancellationToken).ConfigureAwait(false) is { } exceeded)
        {
            return exceeded;
        }

        var inserted = await InsertPendingAsync(transaction, photo, cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return new(WorkTaskRequestPhotoReservationOutcome.Reserved, inserted);
    }

    public async Task<WorkTaskRequestPhoto?> MarkReadyAsync(Guid photoId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connections.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"""
            UPDATE honua.work_task_request_photos
            SET status = 'ready'
            WHERE photo_id = @id AND status = 'pending' AND expires_at > clock_timestamp()
            RETURNING {PostgresWorkTaskRequestPhotoClaims.Columns}
            """,
            connection);
        command.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, photoId);
        var rows = await PostgresWorkTaskRequestPhotoClaims.ReadRowsAsync(command, cancellationToken).ConfigureAwait(false);
        return rows.FirstOrDefault();
    }

    public async Task<WorkTaskRequestPhoto?> GetAsync(Guid photoId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connections.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"SELECT {PostgresWorkTaskRequestPhotoClaims.Columns} FROM honua.work_task_request_photos WHERE photo_id = @id",
            connection);
        command.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, photoId);
        var rows = await PostgresWorkTaskRequestPhotoClaims.ReadRowsAsync(command, cancellationToken).ConfigureAwait(false);
        return rows.FirstOrDefault();
    }

    public async Task<WorkTaskRequestPhoto[]> ListClaimedAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connections.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await PostgresWorkTaskRequestPhotoClaims.LoadClaimedAsync((connection, null), taskId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkTaskRequestPhoto[]> ScheduleCleanupAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await connections.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"""
            WITH due AS (
                SELECT photo_id
                FROM honua.work_task_request_photos
                WHERE status <> 'claimed'
                  AND cleaned_at IS NULL
                  AND expires_at <= clock_timestamp()
                  AND cleanup_after <= clock_timestamp()
                ORDER BY cleanup_after
                LIMIT 100
                FOR UPDATE SKIP LOCKED
            )
            UPDATE honua.work_task_request_photos
            SET status = 'expired',
                cleanup_after = clock_timestamp() + interval '15 minutes'
            WHERE photo_id IN (SELECT photo_id FROM due)
            RETURNING {PostgresWorkTaskRequestPhotoClaims.Columns}
            """,
            connection);
        return await PostgresWorkTaskRequestPhotoClaims.ReadRowsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkCleanedAsync(Guid photoId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connections.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            UPDATE honua.work_task_request_photos
            SET cleaned_at = clock_timestamp()
            WHERE photo_id = @id AND status = 'expired' AND cleaned_at IS NULL
            """,
            connection);
        command.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, photoId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> ConfigurationMatchesAsync(NpgsqlTransaction transaction, long expected, CancellationToken cancellationToken)
    {
        await using var fence = new NpgsqlCommand(
            $"SELECT generation FROM {_generationTable} WHERE singleton FOR SHARE",
            transaction.Connection,
            transaction);
        return await fence.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long generation && generation == expected;
    }

    // Strict lock ordering: photo -> prospective task -> owner, preventing deadlocks across concurrent uploads.
    private static async Task AcquireReservationLocksAsync(
        NpgsqlTransaction transaction,
        WorkTaskRequestPhoto photo,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT pg_advisory_xact_lock(hashtextextended(@photo_lock, 0)),
                   pg_advisory_xact_lock(hashtextextended(@task_lock, 0)),
                   pg_advisory_xact_lock(hashtextextended(@owner_lock, 0))
            """,
            transaction.Connection,
            transaction);
        command.Parameters.AddWithValue("photo_lock", NpgsqlDbType.Text, $"request-photo:{photo.PhotoId:D}");
        command.Parameters.AddWithValue("task_lock", NpgsqlDbType.Text, $"request-photo-task:{photo.TaskId:D}");
        command.Parameters.AddWithValue("owner_lock", NpgsqlDbType.Text, $"request-photo-owner:{photo.OwnerSubject}");
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(WorkTaskRequestPhoto Photo, bool Unexpired)?> FindExistingAsync(
        NpgsqlTransaction transaction,
        Guid photoId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {PostgresWorkTaskRequestPhotoClaims.Columns}, expires_at > clock_timestamp()
            FROM honua.work_task_request_photos
            WHERE photo_id = @id
            FOR UPDATE
            """,
            transaction.Connection,
            transaction);
        command.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, photoId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? (PostgresWorkTaskRequestPhotoClaims.ReadRow(reader), reader.GetBoolean(15))
            : null;
    }

    private static WorkTaskRequestPhotoReservation ReconcileExisting(
        (WorkTaskRequestPhoto Photo, bool Unexpired) found,
        WorkTaskRequestPhoto candidate)
    {
        var existing = found.Photo;
        if (!MatchesImmutableIdentity(existing, candidate))
        {
            return new(WorkTaskRequestPhotoReservationOutcome.Conflict,
                Reason: "The photo upload identity was already used with different scope, metadata, or content.");
        }

        if (existing.Status == WorkTaskRequestPhotoStatus.Claimed)
        {
            return new(WorkTaskRequestPhotoReservationOutcome.AlreadyClaimed, existing);
        }

        if (existing.Status == WorkTaskRequestPhotoStatus.Ready && found.Unexpired)
        {
            return new(WorkTaskRequestPhotoReservationOutcome.AlreadyReady, existing);
        }

        if (existing.Status == WorkTaskRequestPhotoStatus.Pending && found.Unexpired)
        {
            return new(WorkTaskRequestPhotoReservationOutcome.RetryPending, existing);
        }

        return new(WorkTaskRequestPhotoReservationOutcome.Conflict,
            Reason: "The staged photo upload has expired; stage a new photo ID.");
    }

    private static bool MatchesImmutableIdentity(WorkTaskRequestPhoto existing, WorkTaskRequestPhoto candidate)
        => existing.TaskId == candidate.TaskId
            && string.Equals(existing.OwnerSubject, candidate.OwnerSubject, StringComparison.Ordinal)
            && string.Equals(existing.ServiceId, candidate.ServiceId, StringComparison.Ordinal)
            && existing.ProfileId == candidate.ProfileId
            && string.Equals(existing.AssetId, candidate.AssetId, StringComparison.Ordinal)
            && string.Equals(existing.Filename, candidate.Filename, StringComparison.Ordinal)
            && string.Equals(existing.ContentType, candidate.ContentType, StringComparison.Ordinal)
            && existing.SizeBytes == candidate.SizeBytes
            && string.Equals(existing.Sha256, candidate.Sha256, StringComparison.Ordinal);

    private const string RequestQuotaSql = """
        SELECT count(*), coalesce(sum(size_bytes), 0)::bigint
        FROM honua.work_task_request_photos
        WHERE task_id = @key
          AND (status = 'claimed' OR (status IN ('pending', 'ready') AND expires_at > clock_timestamp()))
        """;

    private const string PrincipalQuotaSql = """
        SELECT count(*), coalesce(sum(size_bytes), 0)::bigint
        FROM honua.work_task_request_photos
        WHERE owner_subject = @key
          AND status IN ('pending', 'ready')
          AND expires_at > clock_timestamp()
        """;

    private readonly record struct ActiveQuotaQuery(string Sql, NpgsqlDbType KeyType, object KeyValue);

    private static async Task<WorkTaskRequestPhotoReservation?> CheckNewPhotoConflictsAsync(
        NpgsqlTransaction transaction,
        WorkTaskRequestPhoto photo,
        CancellationToken cancellationToken)
    {
        if (await TaskExistsAsync(transaction, photo.TaskId, cancellationToken).ConfigureAwait(false))
        {
            return new(WorkTaskRequestPhotoReservationOutcome.Conflict,
                Reason: "Cannot stage new request photos for a task that already exists.");
        }

        return await HasConflictingTaskScopeAsync(transaction, photo, cancellationToken).ConfigureAwait(false)
            ? new(WorkTaskRequestPhotoReservationOutcome.Conflict,
                Reason: "The prospective task ID is already bound to another principal or asset scope.")
            : null;
    }

    private static async Task<bool> TaskExistsAsync(NpgsqlTransaction transaction, Guid taskId, CancellationToken cancellationToken)
    {
        await using var taskCheck = new NpgsqlCommand(
            "SELECT 1 FROM honua.work_tasks WHERE task_id = @task_id",
            transaction.Connection,
            transaction);
        taskCheck.Parameters.AddWithValue("task_id", NpgsqlDbType.Uuid, taskId);
        return await taskCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private static async Task<bool> HasConflictingTaskScopeAsync(
        NpgsqlTransaction transaction,
        WorkTaskRequestPhoto photo,
        CancellationToken cancellationToken)
    {
        await using var scopeCheck = new NpgsqlCommand(
            """
            SELECT owner_subject, service_id, profile_id, asset_id
            FROM honua.work_task_request_photos
            WHERE task_id = @task_id
            ORDER BY created_at DESC
            LIMIT 1
            """,
            transaction.Connection,
            transaction);
        scopeCheck.Parameters.AddWithValue("task_id", NpgsqlDbType.Uuid, photo.TaskId);
        await using var reader = await scopeCheck.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        return !string.Equals(reader.GetString(0), photo.OwnerSubject, StringComparison.Ordinal)
            || !string.Equals(reader.GetString(1), photo.ServiceId, StringComparison.Ordinal)
            || reader.GetGuid(2) != photo.ProfileId
            || !string.Equals(reader.GetString(3), photo.AssetId, StringComparison.Ordinal);
    }

    private static async Task<WorkTaskRequestPhotoReservation?> CheckQuotasAsync(
        NpgsqlTransaction transaction,
        (WorkTaskRequestPhoto Photo, WorkTaskRequestPhotoLimits Limits) request,
        CancellationToken cancellationToken)
    {
        var (photo, limits) = request;
        var (requestCount, requestBytes) = await CountActiveAsync(
            transaction, new ActiveQuotaQuery(RequestQuotaSql, NpgsqlDbType.Uuid, photo.TaskId), cancellationToken)
            .ConfigureAwait(false);
        if (requestCount >= limits.MaxPhotosPerRequest || requestBytes + photo.SizeBytes > limits.MaxBytesPerRequest)
        {
            return new(WorkTaskRequestPhotoReservationOutcome.RequestLimitExceeded,
                Reason: $"Request photo limits exceeded (max {limits.MaxPhotosPerRequest} photos and {limits.MaxBytesPerRequest} bytes per request).");
        }

        var (ownerCount, ownerBytes) = await CountActiveAsync(
            transaction, new ActiveQuotaQuery(PrincipalQuotaSql, NpgsqlDbType.Text, photo.OwnerSubject), cancellationToken)
            .ConfigureAwait(false);
        if (ownerCount >= limits.MaxStagedPhotosPerPrincipal || ownerBytes + photo.SizeBytes > limits.MaxStagedBytesPerPrincipal)
        {
            return new(WorkTaskRequestPhotoReservationOutcome.StagingQuotaExceeded,
                Reason: $"Aggregate staging quota exceeded (max {limits.MaxStagedPhotosPerPrincipal} photos and {limits.MaxStagedBytesPerPrincipal} bytes across unclaimed uploads).");
        }

        return null;
    }

    private static async Task<(long Count, long TotalBytes)> CountActiveAsync(
        NpgsqlTransaction transaction,
        ActiveQuotaQuery query,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(query.Sql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("key", query.KeyType, query.KeyValue);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? (reader.GetInt64(0), reader.GetInt64(1))
            : (0, 0);
    }

    private static async Task<WorkTaskRequestPhoto> InsertPendingAsync(
        NpgsqlTransaction transaction,
        WorkTaskRequestPhoto photo,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            INSERT INTO honua.work_task_request_photos
                (photo_id, task_id, owner_subject, service_id, profile_id, asset_id,
                 filename, content_type, size_bytes, sha256, blob_key, status, expires_at)
            VALUES (@photo_id, @task_id, @owner, @service_id, @profile_id, @asset_id,
                    @filename, @content_type, @size_bytes, @sha256, @blob_key, 'pending', @expires_at)
            RETURNING {PostgresWorkTaskRequestPhotoClaims.Columns}
            """,
            transaction.Connection,
            transaction);
        command.Parameters.AddWithValue("photo_id", NpgsqlDbType.Uuid, photo.PhotoId);
        command.Parameters.AddWithValue("task_id", NpgsqlDbType.Uuid, photo.TaskId);
        command.Parameters.AddWithValue("owner", NpgsqlDbType.Text, photo.OwnerSubject);
        command.Parameters.AddWithValue("service_id", NpgsqlDbType.Text, photo.ServiceId);
        command.Parameters.AddWithValue("profile_id", NpgsqlDbType.Uuid, photo.ProfileId);
        command.Parameters.AddWithValue("asset_id", NpgsqlDbType.Text, photo.AssetId);
        command.Parameters.AddWithValue("filename", NpgsqlDbType.Text, photo.Filename);
        command.Parameters.AddWithValue("content_type", NpgsqlDbType.Text, photo.ContentType);
        command.Parameters.AddWithValue("size_bytes", NpgsqlDbType.Bigint, photo.SizeBytes);
        command.Parameters.AddWithValue("sha256", NpgsqlDbType.Text, photo.Sha256);
        command.Parameters.AddWithValue("blob_key", NpgsqlDbType.Text, photo.BlobKey);
        command.Parameters.AddWithValue("expires_at", NpgsqlDbType.TimestampTz, photo.ExpiresAt.UtcDateTime);
        var rows = await PostgresWorkTaskRequestPhotoClaims.ReadRowsAsync(command, cancellationToken).ConfigureAwait(false);
        return rows[0];
    }
}
