// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.ControlPlane;
using Honua.Core.Features.Mcp.Provenance;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.Infrastructure.McpSessions;

internal sealed class PostgresMcpProvenanceReceiptStore(
    JobStoreDatabase database,
    TimeProvider? timeProvider = null) : IMcpProvenanceReceiptStore, IExpiredRowSweep
{
    private const int DefaultSweepBatchSize = 1000;
    private const int MaxSweepBatchSize = 10_000;

    private readonly string _table = database.Table("mcp_provenance_receipts");
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public Task SaveAsync(McpProvenanceReceiptRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        record.EnsureValidForStorage();

        return database.ExecuteAsync(
            async (connection, token) =>
            {
                await using var command = BuildSaveCommand(connection, record);
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);
    }

    public Task<McpProvenanceReceiptRecord?> TryGetAuthorizedAsync(
        string receiptId,
        McpProvenanceReceiptAccessContext caller,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(receiptId);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(caller.TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(caller.ActorId);

        var query = new AuthorizedReceiptQuery(receiptId, caller, _timeProvider.GetUtcNow().ToUniversalTime());
        return database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var command = BuildAuthorizedGetCommand(connection, query);
                var record = await ReadRecordAsync(command, token).ConfigureAwait(false);
                return record is not null && caller.CanRead(record) ? record : null;
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);
    }

    public async Task<int> SweepExpiredAsync(DateTimeOffset asOf, CancellationToken cancellationToken = default)
    {
        var cutoff = asOf.ToUniversalTime();
        var totalRemoved = 0;
        int batchRemoved;
        do
        {
            batchRemoved = await DeleteExpiredBatchAsync(cutoff, DefaultSweepBatchSize, cancellationToken)
                .ConfigureAwait(false);
            totalRemoved += batchRemoved;
        }
        while (batchRemoved == DefaultSweepBatchSize);

        return totalRemoved;
    }

    public Task<int> DeleteExpiredAsync(int batchSize, CancellationToken cancellationToken)
    {
        var boundedBatch = Math.Clamp(batchSize, 1, MaxSweepBatchSize);
        return DeleteExpiredBatchAsync(_timeProvider.GetUtcNow().ToUniversalTime(), boundedBatch, cancellationToken);
    }

    private Task<int> DeleteExpiredBatchAsync(
        DateTimeOffset asOf,
        int batchSize,
        CancellationToken cancellationToken)
        => database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var command = new NpgsqlCommand(
                    $"""
                    WITH expired AS (
                        SELECT receipt_id FROM {_table}
                        WHERE expires_at <= @as_of
                        ORDER BY expires_at
                        LIMIT @batch_size
                        FOR UPDATE SKIP LOCKED)
                    DELETE FROM {_table} AS target
                    USING expired
                    WHERE target.receipt_id = expired.receipt_id
                    """,
                    connection);
                command.Parameters.Add(new NpgsqlParameter("as_of", NpgsqlDbType.TimestampTz) { Value = asOf });
                command.Parameters.Add(new NpgsqlParameter("batch_size", NpgsqlDbType.Integer) { Value = batchSize });
                return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            },
            StatementRepeat.NotAfterSend,
            cancellationToken);

    private NpgsqlCommand BuildSaveCommand(NpgsqlConnection connection, McpProvenanceReceiptRecord record)
    {
        var command = new NpgsqlCommand(BuildUpsertSql(), connection);
        AddSaveParameters(command, record);
        return command;
    }

    private string BuildUpsertSql() =>
        $"""
        INSERT INTO {_table} (
            receipt_id, tenant_id, actor_id, tool_name, candidate_digest, result_digest,
            rls_policy_fingerprint, envelope, created_at, expires_at)
        VALUES (
            @receipt_id, @tenant_id, @actor_id, @tool_name, @candidate_digest, @result_digest,
            @rls_policy_fingerprint, @envelope, @created_at, @expires_at)
        ON CONFLICT (receipt_id) DO UPDATE SET
            tenant_id = EXCLUDED.tenant_id,
            actor_id = EXCLUDED.actor_id,
            tool_name = EXCLUDED.tool_name,
            candidate_digest = EXCLUDED.candidate_digest,
            result_digest = EXCLUDED.result_digest,
            rls_policy_fingerprint = EXCLUDED.rls_policy_fingerprint,
            envelope = EXCLUDED.envelope,
            created_at = EXCLUDED.created_at,
            expires_at = EXCLUDED.expires_at
        """;

    private static void AddSaveParameters(NpgsqlCommand command, McpProvenanceReceiptRecord record)
    {
        command.Parameters.Add(new NpgsqlParameter("receipt_id", NpgsqlDbType.Text) { Value = record.ReceiptId });
        command.Parameters.Add(new NpgsqlParameter("tenant_id", NpgsqlDbType.Text) { Value = record.TenantId });
        command.Parameters.Add(new NpgsqlParameter("actor_id", NpgsqlDbType.Text) { Value = record.ActorId });
        command.Parameters.Add(new NpgsqlParameter("tool_name", NpgsqlDbType.Text) { Value = record.ToolName });
        command.Parameters.Add(new NpgsqlParameter("candidate_digest", NpgsqlDbType.Text) { Value = record.CandidateDigest });
        command.Parameters.Add(new NpgsqlParameter("result_digest", NpgsqlDbType.Text) { Value = record.ResultDigest });
        command.Parameters.Add(new NpgsqlParameter("rls_policy_fingerprint", NpgsqlDbType.Text)
        {
            Value = (object?)record.RlsPolicyFingerprint ?? DBNull.Value,
        });
        command.Parameters.Add(new NpgsqlParameter("envelope", NpgsqlDbType.Json)
        {
            Value = JsonSerializer.Serialize(
                record.Envelope,
                McpProvenanceJsonContext.Default.McpAnswerProvenanceEnvelope),
        });
        command.Parameters.Add(new NpgsqlParameter("created_at", NpgsqlDbType.TimestampTz)
        {
            Value = record.CreatedAt.ToUniversalTime(),
        });
        command.Parameters.Add(new NpgsqlParameter("expires_at", NpgsqlDbType.TimestampTz)
        {
            Value = record.ExpiresAt.ToUniversalTime(),
        });
    }

    private NpgsqlCommand BuildAuthorizedGetCommand(NpgsqlConnection connection, AuthorizedReceiptQuery query)
    {
        var command = new NpgsqlCommand(
            $"""
            SELECT receipt_id, tenant_id, actor_id, tool_name, candidate_digest, result_digest,
                   rls_policy_fingerprint, envelope::text, created_at, expires_at
            FROM {_table}
            WHERE receipt_id = @receipt_id
              AND expires_at > @now
              AND tenant_id = @tenant_id
              AND (@is_platform_admin OR actor_id = @actor_id)
            """,
            connection);
        command.Parameters.Add(new NpgsqlParameter("receipt_id", NpgsqlDbType.Text) { Value = query.ReceiptId });
        command.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = query.Now });
        command.Parameters.Add(new NpgsqlParameter("tenant_id", NpgsqlDbType.Text) { Value = query.Caller.TenantId });
        command.Parameters.Add(new NpgsqlParameter("is_platform_admin", NpgsqlDbType.Boolean) { Value = query.Caller.IsPlatformAdmin });
        command.Parameters.Add(new NpgsqlParameter("actor_id", NpgsqlDbType.Text) { Value = query.Caller.ActorId });
        return command;
    }

    private static async Task<McpProvenanceReceiptRecord?> ReadRecordAsync(
        NpgsqlCommand command,
        CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var envelope = JsonSerializer.Deserialize(
            reader.GetString(7),
            McpProvenanceJsonContext.Default.McpAnswerProvenanceEnvelope);
        if (envelope is null)
        {
            return null;
        }

        return new McpProvenanceReceiptRecord
        {
            ReceiptId = reader.GetString(0),
            TenantId = reader.GetString(1),
            ActorId = reader.GetString(2),
            ToolName = reader.GetString(3),
            CandidateDigest = reader.GetString(4),
            ResultDigest = reader.GetString(5),
            RlsPolicyFingerprint = reader.IsDBNull(6) ? null : reader.GetString(6),
            Envelope = envelope,
            CreatedAt = reader.GetFieldValue<DateTimeOffset>(8),
            ExpiresAt = reader.GetFieldValue<DateTimeOffset>(9),
        };
    }

    private readonly record struct AuthorizedReceiptQuery(
        string ReceiptId,
        McpProvenanceReceiptAccessContext Caller,
        DateTimeOffset Now);
}
