// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.ControlPlane;
using Honua.Core.Features.Capabilities;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.Capabilities;

// Bounded, TTL-expiring omission read model shared by every replica through the system database.
// Stores only canonical resource, protocol, scope, sanitized error class, and timestamps.
// Separate from metadata_v2 tables so recording an omission never changes canonical ETags.
internal sealed class PostgresCapabilitiesOmissionStore(
    JobStoreDatabase database,
    IOptions<CapabilitiesOmissionStoreOptions> options,
    TimeProvider? timeProvider = null) : ICapabilitiesOmissionStore, IExpiredRowSweep
{
    private readonly string _table = database.Table("capabilities_omissions");
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public Task RecordAsync(CapabilitiesOmissionRecord omission, CancellationToken cancellationToken = default)
    {
        var configured = options.Value;
        var ttl = configured.EntryTtl > TimeSpan.Zero ? configured.EntryTtl : CapabilitiesOmissionStoreOptions.DefaultEntryTtl;
        var maxEntries = Math.Max(1, configured.MaxEntries);
        var entry = CapabilitiesOmissionSanitizer.ToEntry(omission, ttl, _timeProvider);
        var now = _timeProvider.GetUtcNow();

        return database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
                // Serialize membership mutations across replicas so concurrent writers cannot exceed maxEntries.
                // Readers (SELECT) remain unblocked under SHARE ROW EXCLUSIVE.
                await using var capacityLock = new NpgsqlCommand(
                    $"LOCK TABLE {_table} IN SHARE ROW EXCLUSIVE MODE", connection, transaction);
                await capacityLock.ExecuteNonQueryAsync(token).ConfigureAwait(false);

                await using var command = new NpgsqlCommand(BuildUpsertSql(), connection, transaction);
                command.Parameters.Add(new NpgsqlParameter("resource_id", NpgsqlDbType.Text) { Value = entry.ResourceId });
                command.Parameters.Add(new NpgsqlParameter("protocol", NpgsqlDbType.Text) { Value = entry.Protocol });
                command.Parameters.Add(new NpgsqlParameter("scope", NpgsqlDbType.Text) { Value = entry.Scope });
                command.Parameters.Add(new NpgsqlParameter("error_class", NpgsqlDbType.Text) { Value = entry.ErrorClass });
                command.Parameters.Add(new NpgsqlParameter("observed_at", NpgsqlDbType.TimestampTz) { Value = entry.ObservedAt });
                command.Parameters.Add(new NpgsqlParameter("expires_at", NpgsqlDbType.TimestampTz) { Value = entry.ExpiresAt });
                command.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = now });
                command.Parameters.Add(new NpgsqlParameter("max_entries", NpgsqlDbType.Integer) { Value = maxEntries });
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);

                await transaction.CommitSafelyAsync(token).ConfigureAwait(false);
                return 0;
            },
            StatementRepeat.NotAfterSend,
            cancellationToken);
    }

    public Task<IReadOnlyList<CapabilitiesOmissionEntry>> ListAsync(
        CapabilitiesOmissionQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var filter = new OmissionQueryFilter
        {
            Protocol = CapabilitiesOmissionSanitizer.NormalizeProtocolFilter(query.Protocol),
            Scope = CapabilitiesOmissionSanitizer.NormalizeFilter(query.Scope),
            ResourceId = CapabilitiesOmissionSanitizer.NormalizeFilter(query.ResourceId),
            Limit = CapabilitiesOmissionSanitizer.ClampLimit(query.Limit),
            Now = _timeProvider.GetUtcNow(),
        };

        return database.ExecuteAsync<IReadOnlyList<CapabilitiesOmissionEntry>>(
            async (connection, _, token) =>
            {
                await using var command = BuildListCommand(connection, filter);
                return await ReadEntriesAsync(command, token).ConfigureAwait(false);
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);
    }

    private readonly record struct OmissionQueryFilter
    {
        public string? Protocol { get; init; }
        public string? Scope { get; init; }
        public string? ResourceId { get; init; }
        public required int Limit { get; init; }
        public required DateTimeOffset Now { get; init; }
    }

    private NpgsqlCommand BuildListCommand(NpgsqlConnection connection, OmissionQueryFilter filter)
    {
        var sql = new StringBuilder();
        sql.Append("SELECT resource_id, protocol, scope, error_class, observed_at, expires_at FROM ");
        sql.Append(_table);
        sql.Append(" WHERE expires_at > @now");
        var command = new NpgsqlCommand { Connection = connection };
        command.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = filter.Now });
        command.Parameters.Add(new NpgsqlParameter("limit", NpgsqlDbType.Integer) { Value = filter.Limit });
        AppendFilter(sql, command, ("protocol", filter.Protocol));
        AppendFilter(sql, command, ("scope", filter.Scope));
        AppendFilter(sql, command, ("resource_id", filter.ResourceId));
        sql.Append(" ORDER BY observed_at DESC, resource_id ASC, protocol ASC, scope ASC LIMIT @limit");
        command.CommandText = sql.ToString();
        return command;
    }

    private static void AppendFilter(StringBuilder sql, NpgsqlCommand command, (string Column, string? Value) filter)
    {
        if (filter.Value is null)
        {
            return;
        }

        sql.Append(" AND ").Append(filter.Column).Append(" = @").Append(filter.Column);
        command.Parameters.Add(new NpgsqlParameter(filter.Column, NpgsqlDbType.Text) { Value = filter.Value });
    }

    private static async Task<List<CapabilitiesOmissionEntry>> ReadEntriesAsync(
        NpgsqlCommand command,
        CancellationToken cancellationToken)
    {
        var entries = new List<CapabilitiesOmissionEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(new CapabilitiesOmissionEntry
            {
                ResourceId = reader.GetString(0),
                Protocol = reader.GetString(1),
                Scope = reader.GetString(2),
                ErrorClass = reader.GetString(3),
                ObservedAt = reader.GetFieldValue<DateTimeOffset>(4),
                ExpiresAt = reader.GetFieldValue<DateTimeOffset>(5),
            });
        }

        return entries;
    }

    public Task<int> DeleteExpiredAsync(int batchSize, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        var boundedBatch = Math.Clamp(batchSize, 1, 10_000);
        return database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var command = new NpgsqlCommand($"""
                    WITH expired AS (
                        SELECT resource_id, protocol, scope FROM {_table}
                        WHERE expires_at <= @now
                        ORDER BY expires_at
                        LIMIT @batch_size
                        FOR UPDATE SKIP LOCKED)
                    DELETE FROM {_table} AS target
                    USING expired
                    WHERE target.resource_id = expired.resource_id
                      AND target.protocol = expired.protocol
                      AND target.scope = expired.scope
                    """, connection);
                command.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = now });
                command.Parameters.Add(new NpgsqlParameter("batch_size", NpgsqlDbType.Integer) { Value = boundedBatch });
                return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            },
            StatementRepeat.NotAfterSend,
            cancellationToken);
    }

    private string BuildUpsertSql() =>
        $"""
        WITH existing AS (
            SELECT 1 FROM {_table}
            WHERE resource_id = @resource_id AND protocol = @protocol AND scope = @scope),
        occupied AS (
            SELECT count(*) AS total FROM {_table}
            WHERE NOT EXISTS (SELECT 1 FROM existing)),
        evict_candidate AS (
            SELECT resource_id, protocol, scope FROM {_table}
            WHERE NOT EXISTS (SELECT 1 FROM existing)
              AND (SELECT total FROM occupied) >= @max_entries
            ORDER BY (expires_at <= @now) DESC, observed_at ASC, resource_id ASC, protocol ASC, scope ASC
            LIMIT GREATEST(0, (SELECT total FROM occupied) - @max_entries + 1)),
        evicted AS (
            DELETE FROM {_table} AS target
            USING evict_candidate
            WHERE target.resource_id = evict_candidate.resource_id
              AND target.protocol = evict_candidate.protocol
              AND target.scope = evict_candidate.scope
            RETURNING 1)
        INSERT INTO {_table} AS stored (resource_id, protocol, scope, error_class, observed_at, expires_at)
        VALUES (@resource_id, @protocol, @scope, @error_class, @observed_at, @expires_at)
        ON CONFLICT (resource_id, protocol, scope) DO UPDATE SET
            error_class = CASE
                WHEN EXCLUDED.observed_at >= stored.observed_at OR stored.expires_at <= @now
                    THEN EXCLUDED.error_class
                ELSE stored.error_class END,
            observed_at = CASE
                WHEN EXCLUDED.observed_at >= stored.observed_at OR stored.expires_at <= @now
                    THEN EXCLUDED.observed_at
                ELSE stored.observed_at END,
            expires_at = CASE
                WHEN EXCLUDED.observed_at >= stored.observed_at OR stored.expires_at <= @now
                    THEN EXCLUDED.expires_at
                ELSE stored.expires_at END
        """;
}
