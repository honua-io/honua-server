// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.StagedUploads;

internal sealed class PostgresStagedUploadCleanupStore(StagedUploadDatabase database) : IStagedUploadCleanupStore
{
    private const int BatchSize = 100;

    public Task ExpireDueAsync(TimeSpan tombstoneRetention, CancellationToken cancellationToken = default)
        => database.InTransactionAsync(async query =>
        {
            await DeleteExpiredLeasesAsync(query).ConfigureAwait(false);
            var due = await LockDueSessionsAsync(query).ConfigureAwait(false);

            // A renewal can commit between the snapshot above and its row lock. This second statement
            // takes a new snapshot while the rows are locked, so it sees every such renewal.
            await using var command = query.Command($"""
                UPDATE {database.Sessions} AS session
                SET state = 'expired', cleanup_pending = TRUE, purge_after = clock_timestamp() + @tombstone
                WHERE session_id = ANY(@due) AND {NotLeased()}
                """);
            command.Parameters.AddWithValue("due", due);
            command.Parameters.AddWithValue("tombstone", tombstoneRetention);
            return await command.ExecuteNonQueryAsync(query.CancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    // Listing stamps the attempt, so rows that failed last time move behind rows not yet tried.
    public Task<IReadOnlyList<StagedUploadCleanup>> ListPendingCleanupAsync(CancellationToken cancellationToken = default)
        => ListAsync($"""
            WITH claimed AS (
                UPDATE {database.Sessions} AS session SET cleanup_attempted_at = clock_timestamp()
                FROM (SELECT session_id, cleanup_attempted_at AS previous_attempt FROM {database.Sessions} WHERE cleanup_pending
                    ORDER BY cleanup_attempted_at NULLS FIRST, expires_at LIMIT @limit FOR UPDATE SKIP LOCKED) AS due
                WHERE session.session_id = due.session_id
                RETURNING session.session_id, session.state, session.content_key, session.expires_at, due.previous_attempt)
            SELECT session_id, state, CASE WHEN state = 'completed' THEN content_key END
            FROM claimed ORDER BY previous_attempt NULLS FIRST, expires_at
            """,
            static reader => new StagedUploadCleanup(
                reader.GetGuid(0), StagedUploadDatabase.ParseState(reader.GetString(1)), reader.IsDBNull(2) ? null : reader.GetString(2)),
            cancellationToken);

    public Task MarkCleanedAsync(StagedUploadCleanup cleanup, CancellationToken cancellationToken = default)
        => database.ReadAsync(async query =>
        {
            // The state check keeps the flag when the artifact expired after this cleanup was listed.
            await using var command = query.Command(
                $"UPDATE {database.Sessions} SET cleanup_pending = FALSE WHERE session_id = @session AND state = @state");
            command.Parameters.AddWithValue("session", cleanup.SessionId);
            command.Parameters.AddWithValue("state", cleanup.State.ToString().ToLowerInvariant());
            return await command.ExecuteNonQueryAsync(query.CancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    // A closed session has no close time of its own; its tombstone started then.
    public Task<TimeSpan?> GetOldestPendingAgeAsync(TimeSpan tombstoneRetention, CancellationToken cancellationToken = default)
        => database.ReadAsync(async query =>
        {
            await using var command = query.Command($"""
                SELECT GREATEST(clock_timestamp() - min(COALESCE(purge_after - @tombstone, completed_at)), interval '0')
                FROM {database.Sessions} WHERE cleanup_pending HAVING count(*) > 0
                """);
            command.Parameters.AddWithValue("tombstone", tombstoneRetention);
            return await command.ExecuteScalarAsync(query.CancellationToken).ConfigureAwait(false) as TimeSpan?;
        }, cancellationToken);

    public Task<IReadOnlyList<Guid>> ListPurgeableAsync(CancellationToken cancellationToken = default)
        => ListAsync(
            $"SELECT session_id FROM {database.Sessions} WHERE purge_after <= clock_timestamp() AND NOT cleanup_pending ORDER BY purge_after LIMIT @limit",
            static reader => reader.GetGuid(0),
            cancellationToken);

    public Task PurgeAsync(Guid sessionId, CancellationToken cancellationToken = default)
        => database.ReadAsync(async query =>
        {
            await using var command = query.Command(
                $"DELETE FROM {database.Sessions} WHERE session_id = @session AND purge_after <= clock_timestamp() AND NOT cleanup_pending");
            command.Parameters.AddWithValue("session", sessionId);
            return await command.ExecuteNonQueryAsync(query.CancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public Task<IReadOnlyList<Guid>> ListUnknownSessionsAsync(IReadOnlyList<Guid> sessionIds, CancellationToken cancellationToken = default)
        => database.ReadAsync<IReadOnlyList<Guid>>(async query =>
        {
            await using var command = query.Command($"""
                SELECT candidate FROM unnest(@sessions) AS candidate
                WHERE NOT EXISTS (SELECT 1 FROM {database.Sessions} WHERE session_id = candidate)
                """);
            command.Parameters.AddWithValue("sessions", sessionIds.ToArray());
            await using var reader = await command.ExecuteReaderAsync(query.CancellationToken).ConfigureAwait(false);
            var unknown = new List<Guid>();
            while (await reader.ReadAsync(query.CancellationToken).ConfigureAwait(false))
            {
                unknown.Add(reader.GetGuid(0));
            }

            return unknown;
        }, cancellationToken);

    private async Task DeleteExpiredLeasesAsync(PostgresCommandContext query)
    {
        await using var command = query.Command($"""
            DELETE FROM {database.Leases} WHERE ctid IN (
                SELECT ctid FROM {database.Leases} WHERE expires_at <= clock_timestamp()
                ORDER BY expires_at LIMIT @limit FOR UPDATE SKIP LOCKED)
            """);
        command.Parameters.AddWithValue("limit", BatchSize);
        await command.ExecuteNonQueryAsync(query.CancellationToken).ConfigureAwait(false);
    }

    private async Task<Guid[]> LockDueSessionsAsync(PostgresCommandContext query)
    {
        await using var command = query.Command($"""
            SELECT session_id FROM {database.Sessions} AS session
            WHERE state IN ('uploading', 'completed') AND expires_at <= clock_timestamp() AND {NotLeased()}
            ORDER BY expires_at LIMIT @limit FOR UPDATE SKIP LOCKED
            """);
        command.Parameters.AddWithValue("limit", BatchSize);
        await using var reader = await command.ExecuteReaderAsync(query.CancellationToken).ConfigureAwait(false);
        var due = new List<Guid>();
        while (await reader.ReadAsync(query.CancellationToken).ConfigureAwait(false))
        {
            due.Add(reader.GetGuid(0));
        }

        return [.. due];
    }

    private string NotLeased() => $"""
        NOT EXISTS (SELECT 1 FROM {database.Leases} AS lease
            WHERE lease.session_id = session.session_id AND lease.expires_at > clock_timestamp())
        """;

    private Task<IReadOnlyList<T>> ListAsync<T>(string sql, Func<NpgsqlDataReader, T> map, CancellationToken cancellationToken)
        => database.ReadAsync<IReadOnlyList<T>>(async query =>
        {
            await using var command = query.Command(sql);
            command.Parameters.AddWithValue("limit", BatchSize);
            await using var reader = await command.ExecuteReaderAsync(query.CancellationToken).ConfigureAwait(false);
            var rows = new List<T>();
            while (await reader.ReadAsync(query.CancellationToken).ConfigureAwait(false))
            {
                rows.Add(map(reader));
            }

            return rows;
        }, cancellationToken);
}
