// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Core.Features.Scene.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.Scene;

// Storage is deleted only after its ledger row is claimed. A claim takes the advisory lock that the
// scene registry trigger takes before it lets a scene name that storage, so a claim and a registration
// of the same storage cannot both commit.
internal sealed partial class PostgresSceneJobLedger
{
    private const string LockStorageSql = """
        SET LOCAL lock_timeout = '5s';
        SELECT pg_advisory_xact_lock(hashtextextended('honua.scene_storage:' || storage_prefix, 0))
        FROM honua.scene_job_ledger
        WHERE job_id = @job_id AND storage_prefix IS NOT NULL;
        """;

    // A job that did not publish keeps its objects only while an active scene serves them, such as one
    // whose registration committed before the job failed.
    private const string ClaimRolledBackSql = """
        UPDATE honua.scene_job_ledger l
        SET reclaim_claimed_at = COALESCE(l.reclaim_claimed_at, clock_timestamp())
        WHERE l.job_id = @job_id
          AND l.reclaimed_at IS NULL
          AND NOT EXISTS (
              SELECT 1 FROM honua.scene_datasets d
              WHERE d.asset_storage_prefix = l.storage_prefix AND d.status = 'active')
        """;

    // A scene that a published (or still open) job registered keeps its objects while any registry row
    // names them, so a deactivated scene can be reactivated. A job that did not publish keeps them only
    // while an active scene serves them.
    private const string UnservedSql = """
        (l.closed_at IS NOT NULL OR l.lease_expires_at < clock_timestamp())
        AND NOT EXISTS (
            SELECT 1 FROM honua.scene_datasets d
            WHERE d.asset_storage_prefix = l.storage_prefix
              AND (d.status = 'active' OR l.outcome IS NULL OR l.outcome = 'published'))
        """;

    // The grace period runs from when the sweep first sees the output unserved, not from when its job
    // closed, so readers that resolved a scene just before it was deleted or replaced can finish.
    private const string TrackUnservedSql = $"""
        UPDATE honua.scene_job_ledger l
        SET unserved_since = clock_timestamp()
        WHERE l.reclaimed_at IS NULL
          AND l.reclaim_claimed_at IS NULL
          AND l.storage_prefix IS NOT NULL
          AND l.unserved_since IS NULL
          AND {UnservedSql};

        UPDATE honua.scene_job_ledger l
        SET unserved_since = NULL
        WHERE l.unserved_since IS NOT NULL
          AND l.reclaim_claimed_at IS NULL
          AND NOT ({UnservedSql});
        """;

    private const string ListReclaimableSql = """
        SELECT l.job_id, l.storage_prefix
        FROM honua.scene_job_ledger l
        WHERE l.reclaimed_at IS NULL
          AND l.storage_prefix IS NOT NULL
          AND (l.reclaim_claimed_at IS NOT NULL OR l.unserved_since <= clock_timestamp() - @grace)
        ORDER BY COALESCE(l.reclaim_claimed_at, l.unserved_since)
        LIMIT @max_rows
        """;

    private const string ClaimUnservedSql = $"""
        UPDATE honua.scene_job_ledger l
        SET reclaim_claimed_at = COALESCE(l.reclaim_claimed_at, clock_timestamp())
        WHERE l.job_id = @job_id
          AND l.reclaimed_at IS NULL
          AND (l.reclaim_claimed_at IS NOT NULL
               OR (l.unserved_since <= clock_timestamp() - @grace AND {UnservedSql}))
        """;

    private const string MarkReclaimedSql = """
        UPDATE honua.scene_job_ledger
        SET reclaimed_at = clock_timestamp()
        WHERE job_id = @job_id AND reclaimed_at IS NULL
        """;

    public Task<bool> TryClaimRolledBackOutputAsync(Guid jobId, CancellationToken cancellationToken)
        => ClaimUnderStorageLockAsync(jobId, ClaimRolledBackSql, grace: null, cancellationToken);

    public Task<bool> TryClaimUnservedOutputAsync(Guid jobId, TimeSpan grace, CancellationToken cancellationToken)
        => ClaimUnderStorageLockAsync(jobId, ClaimUnservedSql, grace, cancellationToken);

    public Task<IReadOnlyList<SceneStoredOutput>> ListReclaimableOutputAsync(
        TimeSpan grace,
        int maxRows,
        CancellationToken cancellationToken)
        => WithConnectionAsync<IReadOnlyList<SceneStoredOutput>>(
            async connection =>
            {
                await using (var track = CreateCommand(connection, TrackUnservedSql))
                {
                    await track.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                return await ReadReclaimableAsync(connection, grace, maxRows, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    public Task MarkReclaimedAsync(Guid jobId, CancellationToken cancellationToken)
        => WithConnectionAsync(
            async connection =>
            {
                await using var command = CreateCommand(connection, MarkReclaimedSql, new NpgsqlParameter("job_id", jobId));
                return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    private static async Task<IReadOnlyList<SceneStoredOutput>> ReadReclaimableAsync(
        DbConnection connection,
        TimeSpan grace,
        int maxRows,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            connection,
            ListReclaimableSql,
            new NpgsqlParameter("grace", grace),
            new NpgsqlParameter("max_rows", maxRows));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var outputs = new List<SceneStoredOutput>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            outputs.Add(new SceneStoredOutput(reader.GetGuid(0), reader.GetString(1)));
        }

        return outputs;
    }

    // The claim is a statement that starts after the storage lock is held, so it sees every registration
    // of that storage committed while it waited.
    private Task<bool> ClaimUnderStorageLockAsync(
        Guid jobId,
        string claimSql,
        TimeSpan? grace,
        CancellationToken cancellationToken)
        => WithConnectionAsync(
            async connection =>
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await using (var storageLock = CreateCommand(connection, LockStorageSql, new NpgsqlParameter("job_id", jobId)))
                {
                    await storageLock.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using var claim = CreateCommand(connection, claimSql, new NpgsqlParameter("job_id", jobId));
                if (grace is { } period)
                {
                    claim.Parameters.Add(new NpgsqlParameter("grace", period));
                }

                var claimed = await claim.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
                await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
                return claimed;
            },
            cancellationToken);
}
