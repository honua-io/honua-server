// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.AuditLog;

internal readonly record struct RetentionResumeQuery(NpgsqlConnection Connection, string Table, long KeepFrom);

// Pruning proceeds only from a chain without a broken row, so retention never covers rows someone else removed, and
// only after a record names the row the chain will resume at.
internal sealed class AuditRetentionChainRecorder
{
    private const string SystemActor = "audit-retention";

    private readonly IAuditLog _auditLog;
    private readonly IAuditLogIntegrityVerifier _verifier;
    private readonly Func<AuditIntegrityReport, bool> _canPrune;

    private AuditRetentionChainRecorder(
        IAuditLog auditLog,
        IAuditLogIntegrityVerifier verifier,
        Func<AuditIntegrityReport, bool> canPrune)
    {
        _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        _canPrune = canPrune;
    }

    public static AuditRetentionChainRecorder ForKeyedChain(IAuditLog auditLog, IAuditLogIntegrityVerifier verifier)
        => new(auditLog, verifier, static report => report.Verified);

    // An unkeyed chain never reports Verified, so only a broken row stops its retention.
    public static AuditRetentionChainRecorder ForUnkeyedChain(IAuditLog auditLog, IAuditLogIntegrityVerifier verifier)
        => new(auditLog, verifier, static report => report.Verified || report.FirstBrokenAuditId is null);

    public async Task<bool> RecordResumeAsync(RetentionResumeQuery query, CancellationToken cancellationToken)
    {
        var resume = await ReadResumeRowAsync(query, cancellationToken).ConfigureAwait(false);
        if (resume is not { StartsChain: false } row)
        {
            return true;
        }

        var report = await _verifier.VerifyAsync(cancellationToken).ConfigureAwait(false);
        if (!_canPrune(report))
        {
            return false;
        }

        var marker = new AuditChainRetentionMarker { ResumeAuditId = row.AuditId, ResumeEntryHash = row.EntryHash };
        return await _auditLog.RecordAsync(MarkerEvent(marker), cancellationToken).ConfigureAwait(false) is not null;
    }

    private static AuditEvent MarkerEvent(AuditChainRetentionMarker marker) => new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        EventType = AuditEventType.DataDelete,
        Actor = SystemActor,
        ActorType = AuditActorType.System,
        ResourceType = AuditChainRetentionMarker.ResourceType,
        ResourceId = marker.ResourceId,
        Action = AuditChainRetentionMarker.Action,
        Outcome = AuditOutcome.Success,
        CorrelationId = Guid.NewGuid().ToString("N"),
        Details = marker.ToDetails(),
    };

    private static async Task<ResumeRow?> ReadResumeRowAsync(RetentionResumeQuery query, CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT audit_id, entry_hash, prev_hash
            FROM {query.Table}
            WHERE audit_id >= @keep_from AND entry_hash IS NOT NULL
            ORDER BY audit_id
            LIMIT 1
            """;
        await using var command = new NpgsqlCommand(sql, query.Connection);
        command.Parameters.AddWithValue("keep_from", NpgsqlDbType.Bigint, query.KeepFrom);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new ResumeRow(reader.GetInt64(0), reader.GetString(1).Trim(), reader.IsDBNull(2) ? null : reader.GetString(2))
            : null;
    }

    private readonly record struct ResumeRow(long AuditId, string EntryHash, string? PreviousHash)
    {
        public bool StartsChain => PreviousHash is null;
    }
}
