// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Exceptions;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Migration;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.Infrastructure.Progress;

// An operation whose snapshot has not expired is listed as active whatever its status, unless it was
// quarantined as unreadable; callers filter by status, as they did before.
internal sealed class PostgresUniversalProgressStore(JobStoreDatabase database) : IUniversalProgressStore, IExpiredRowSweep
{
    private const string LiveOperation = "operation_id = @operation_id AND expires_at > now()";
    private const string QuarantinedStatus = "Quarantined";
    private const string SnapshotAssignments =
        "operation_type = @operation_type, status = @status, payload = @payload, expires_at = now() + @lifetime";
    private static readonly TimeSpan _defaultLifetime = TimeSpan.FromHours(24);

    private readonly string _progress = database.Table("operation_progress");

    public Task SetProgressAsync(
        string operationId,
        IOperationProgress progress,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default)
        => WriteAsync(
            $"""
            INSERT INTO {_progress} (operation_id, operation_type, status, payload, expires_at)
            VALUES (@operation_id, @operation_type, @status, @payload, now() + @lifetime)
            ON CONFLICT (operation_id) DO UPDATE SET {SnapshotAssignments}
            """,
            new SnapshotWrite(operationId, progress, ttl ?? _defaultLifetime) { Repeat = StatementRepeat.SafeToRepeat },
            guard: null,
            cancellationToken);

    public async Task<ProgressCompareAndSetResult> TrySetProgressAsync(OperationProgressWrite write, OperationStatus expectedStatus, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write.Progress);

        var updated = await WriteAsync(
            $"UPDATE {_progress} SET {SnapshotAssignments} WHERE {LiveOperation} AND status = @guard",
            new SnapshotWrite(write.OperationId, write.Progress, write.Ttl ?? _defaultLifetime)
            {
                ExecutionFence = write.ExecutionFence,
                LeaseFence = write.LeaseFence,
            },
            expectedStatus.ToString(),
            cancellationToken).ConfigureAwait(false);
        return updated
            ? ProgressCompareAndSetResult.Updated
            : await DescribeFencedRefusalAsync(write, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ProgressCompareAndSetResult> TryReplaceProgressAsync(OperationProgressWrite write, IOperationProgress? expectedProgress, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write.Progress);
        if (expectedProgress is not null && write.Progress.Type != expectedProgress.Type)
        {
            throw new ArgumentException("A progress update cannot change the operation type.", nameof(write));
        }

        if (expectedProgress is null)
        {
            return await TryCreateProgressAsync(write, cancellationToken).ConfigureAwait(false);
        }

        var storedPayload = await ReadPayloadAsync(write.OperationId, cancellationToken).ConfigureAwait(false);
        var current = storedPayload is null ? null : OperationProgressSerializer.Deserialize(storedPayload);
        if (current is null)
        {
            return ProgressCompareAndSetResult.NotFound;
        }

        if (!OperationProgressSerializer.SameSnapshot(current, expectedProgress))
        {
            return ProgressCompareAndSetResult.StatusMismatch(current);
        }

        var updated = await WriteAsync(
            $"UPDATE {_progress} SET {SnapshotAssignments} WHERE {LiveOperation} AND payload = @guard",
            new SnapshotWrite(write.OperationId, write.Progress, write.Ttl ?? _defaultLifetime)
            {
                ExecutionFence = write.ExecutionFence,
                LeaseFence = write.LeaseFence,
            },
            storedPayload,
            cancellationToken).ConfigureAwait(false);
        return updated
            ? ProgressCompareAndSetResult.Updated
            : await DescribeFencedRefusalAsync(write, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ProgressCompareAndSetResult> TryCreateProgressAsync(
        OperationProgressWrite write, CancellationToken cancellationToken)
    {
        var created = await WriteAsync(
            $"""
            INSERT INTO {_progress} AS snapshot (operation_id, operation_type, status, payload, expires_at)
            VALUES (@operation_id, @operation_type, @status, @payload, now() + @lifetime)
            ON CONFLICT (operation_id) DO UPDATE SET {SnapshotAssignments}
            WHERE snapshot.expires_at <= now()
            """,
            new SnapshotWrite(write.OperationId, write.Progress, write.Ttl ?? _defaultLifetime)
            {
                ExecutionFence = write.ExecutionFence,
                LeaseFence = write.LeaseFence,
            },
            guard: null,
            cancellationToken).ConfigureAwait(false);
        return created
            ? ProgressCompareAndSetResult.Updated
            : await DescribeFencedRefusalAsync(write, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TProgress?> GetProgressAsync<TProgress>(string operationId, CancellationToken cancellationToken = default)
        where TProgress : class, IOperationProgress
        => await GetProgressAsync(operationId, cancellationToken).ConfigureAwait(false) as TProgress;

    public async Task<IOperationProgress?> GetProgressAsync(string operationId, CancellationToken cancellationToken = default)
    {
        var payload = await ReadPayloadAsync(operationId, cancellationToken).ConfigureAwait(false);
        return payload is null ? null : OperationProgressSerializer.Deserialize(payload);
    }

    public Task QuarantineProgressAsync(string operationId, OperationType operationType, CancellationToken cancellationToken = default)
        => database.ExecuteAsync(
            async (connection, token) =>
            {
                await using var command = new NpgsqlCommand(
                    $"UPDATE {_progress} SET status = @status WHERE {LiveOperation} AND operation_type = @operation_type",
                    connection);
                command.Parameters.Add(new NpgsqlParameter("operation_id", NpgsqlDbType.Text) { Value = operationId });
                command.Parameters.Add(new NpgsqlParameter("operation_type", NpgsqlDbType.Text) { Value = operationType.ToString() });
                command.Parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Text) { Value = QuarantinedStatus });
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);

    public Task DeleteProgressAsync(string operationId, CancellationToken cancellationToken = default)
        => database.ExecuteAsync(
            async (connection, token) =>
            {
                await using var command = new NpgsqlCommand($"DELETE FROM {_progress} WHERE operation_id = @operation_id", connection);
                command.Parameters.Add(new NpgsqlParameter("operation_id", NpgsqlDbType.Text) { Value = operationId });
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);

    public async Task<IReadOnlyList<string>> GetActiveOperationIdsAsync(
        OperationType? operationType = null,
        CancellationToken cancellationToken = default)
        => await ReadColumnAsync("operation_id", operationType, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<TProgress>> GetActiveOperationsAsync<TProgress>(
        OperationType operationType,
        CancellationToken cancellationToken = default)
        where TProgress : class, IOperationProgress
    {
        var payloads = await ReadColumnAsync("payload", operationType, cancellationToken).ConfigureAwait(false);
        return payloads.Select(DeserializeReadable).OfType<TProgress>().ToList();
    }

    // One unreadable export record must not hide every other active operation; reading that record by id still refuses it.
    private static IOperationProgress? DeserializeReadable(string payload)
    {
        try
        {
            return OperationProgressSerializer.Deserialize(payload);
        }
        catch (InvalidPersistedExportProgressException)
        {
            return null;
        }
    }

    public Task<int> DeleteExpiredAsync(int batchSize, CancellationToken cancellationToken)
        => database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var command = new NpgsqlCommand(
                    $"""
                    WITH expired AS (
                        SELECT operation_id FROM {_progress}
                        WHERE expires_at <= now()
                        ORDER BY expires_at LIMIT @batch_size FOR UPDATE SKIP LOCKED)
                    DELETE FROM {_progress} AS snapshot USING expired WHERE snapshot.operation_id = expired.operation_id
                    """,
                    connection);
                command.Parameters.Add(new NpgsqlParameter("batch_size", NpgsqlDbType.Integer) { Value = batchSize });
                return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);

    private Task<bool> WriteAsync(string statement, SnapshotWrite write, string? guard, CancellationToken cancellationToken)
        => database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var transaction = write.ExecutionFence is not null || write.LeaseFence is not null
                    ? await connection.BeginTransactionAsync(token).ConfigureAwait(false) : null;
                await LockExecutionFenceAsync(new(connection, transaction), write, token).ConfigureAwait(false);
                if (write.LeaseFence is { } claim && !await HoldsLeaseAsync(new(connection, transaction), claim, token).ConfigureAwait(false))
                {
                    return false;
                }

                await using var command = new NpgsqlCommand(statement, connection, transaction);
                var parameters = command.Parameters;
                parameters.Add(new NpgsqlParameter("operation_id", NpgsqlDbType.Text) { Value = write.OperationId });
                parameters.Add(new NpgsqlParameter("operation_type", NpgsqlDbType.Text) { Value = write.Progress.Type.ToString() });
                parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Text) { Value = write.Progress.Status.ToString() });
                parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Text) { Value = OperationProgressSerializer.Serialize(write.Progress) });
                parameters.Add(new NpgsqlParameter("lifetime", NpgsqlDbType.Interval) { Value = write.Lifetime });
                if (guard is not null)
                {
                    parameters.Add(new NpgsqlParameter("guard", NpgsqlDbType.Text) { Value = guard });
                }

                var updated = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
                if (transaction is not null)
                {
                    await transaction.CommitSafelyAsync(token).ConfigureAwait(false);
                }

                return updated;
            },
            write.Repeat,
            cancellationToken);

    private async Task LockExecutionFenceAsync(
        SnapshotTransaction snapshot, SnapshotWrite write, CancellationToken cancellationToken)
    {
        if (write.ExecutionFence is not { } fence)
        {
            return;
        }

        // Lock before publishing progress, serializing against requeue and reclaim.
        await using var lease = new NpgsqlCommand(
            $"SELECT operation_id FROM {database.Table("execution_jobs")} WHERE operation_id = @id AND claimed_by = @worker AND attempt_count = @attempt AND status IN ('Running', 'Provisioning') FOR UPDATE",
            snapshot.Connection, snapshot.Transaction);
        lease.Parameters.AddWithValue("id", write.OperationId);
        lease.Parameters.AddWithValue("worker", fence.WorkerId);
        lease.Parameters.AddWithValue("attempt", fence.AttemptCount);
        if (await lease.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
        {
            throw new OperationCanceledException("The execution attempt no longer owns this import's progress.");
        }
    }

    // Locks the lease row, so the lease cannot change hands before the write commits.
    private async Task<bool> HoldsLeaseAsync(SnapshotTransaction snapshot, LeaseClaim claim, CancellationToken cancellationToken)
    {
        await using var lease = new NpgsqlCommand(
            $"SELECT 1 FROM {database.Table("leases")} WHERE lease_key = @lease_key AND owner_id = @owner_id AND expires_at > now() FOR UPDATE",
            snapshot.Connection, snapshot.Transaction);
        lease.Parameters.AddWithValue("lease_key", claim.LeaseKey);
        lease.Parameters.AddWithValue("owner_id", claim.OwnerId);
        return await lease.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private async Task<ProgressCompareAndSetResult> DescribeFencedRefusalAsync(OperationProgressWrite write, CancellationToken cancellationToken)
    {
        var leaseLost = write.LeaseFence is { } claim && !await database.ExecuteAsync(
            (connection, _, token) => HoldsLeaseAsync(new(connection, null), claim, token),
            StatementRepeat.SafeToRepeat,
            cancellationToken).ConfigureAwait(false);
        return leaseLost
            ? ProgressCompareAndSetResult.LeaseLost
            : await DescribeRefusalAsync(write.OperationId, cancellationToken).ConfigureAwait(false);
    }

    private sealed record SnapshotTransaction(NpgsqlConnection Connection, NpgsqlTransaction? Transaction);

    private async Task<ProgressCompareAndSetResult> DescribeRefusalAsync(string operationId, CancellationToken cancellationToken)
    {
        var current = await GetProgressAsync(operationId, cancellationToken).ConfigureAwait(false);
        return current is null ? ProgressCompareAndSetResult.NotFound : ProgressCompareAndSetResult.StatusMismatch(current);
    }

    private Task<string?> ReadPayloadAsync(string operationId, CancellationToken cancellationToken)
        => database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var command = new NpgsqlCommand($"SELECT payload FROM {_progress} WHERE {LiveOperation}", connection);
                command.Parameters.Add(new NpgsqlParameter("operation_id", NpgsqlDbType.Text) { Value = operationId });
                return await command.ExecuteScalarAsync(token).ConfigureAwait(false) as string;
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);

    private Task<List<string>> ReadColumnAsync(string column, OperationType? operationType, CancellationToken cancellationToken)
        => database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var command = new NpgsqlCommand(
                    $"""
                    SELECT {column} FROM {_progress}
                    WHERE expires_at > now() AND status <> @quarantined
                      AND (@operation_type::text IS NULL OR operation_type = @operation_type)
                    """,
                    connection);
                command.Parameters.Add(new NpgsqlParameter("quarantined", NpgsqlDbType.Text) { Value = QuarantinedStatus });
                command.Parameters.Add(new NpgsqlParameter("operation_type", NpgsqlDbType.Text)
                {
                    Value = operationType.HasValue ? operationType.Value.ToString() : DBNull.Value
                });
                var values = new List<string>();
                await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    values.Add(reader.GetString(0));
                }

                return values;
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);

    private readonly record struct SnapshotWrite(string OperationId, IOperationProgress Progress, TimeSpan Lifetime)
    {
        public ProgressExecutionFence? ExecutionFence { get; init; }
        public LeaseClaim? LeaseFence { get; init; }
        public StatementRepeat Repeat { get; init; } = StatementRepeat.NotAfterSend;
    }
}
