// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.AuditLog;

internal sealed class PostgresAuditLogIntegrityVerifier : IAuditLogIntegrityVerifier
{
    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly string _table;
    private readonly AuditChainKeySet _keys;

    public PostgresAuditLogIntegrityVerifier(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        string? schemaName = null,
        ReadOnlyMemory<byte> chainKey = default)
        : this(connectionProvider, schemaName, new AuditChainKeySet(chainKey.ToArray()))
    {
    }

    public PostgresAuditLogIntegrityVerifier(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        string? schemaName,
        AuditChainKeySet keys)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _table = SchemaSearchPath.QualifyTable("audit_log", schemaName);
        _keys = keys;
    }

    // Null when the deployment keeps no chain head outside the database.
    public IAuditChainAnchorStore? AnchorStore { get; init; }

    public async Task<AuditIntegrityReport> VerifyAsync(CancellationToken cancellationToken = default)
    {
        var published = await ReadPublishedHeadAsync(cancellationToken).ConfigureAwait(false);
        var report = published.Status == AuditChainAnchorStatus.Rejected
            ? new AuditIntegrityReport
            {
                Verified = false,
                RowsChecked = 0,
                UnhashedRows = 0,
                FailureReason = "the published chain head is not an anchor signed with the audit chain key.",
            }
            : await VerifyRowsAsync(published, cancellationToken).ConfigureAwait(false);
        return report with { AnchorStatus = published.Status };
    }

    // The declarations and the rows come from one snapshot, so a concurrent retention sweep cannot remove rows between
    // the two reads.
    private async Task<AuditIntegrityReport> VerifyRowsAsync(PublishedHead published, CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider
            .OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var ownedTransaction = connection.Transaction is null
            ? await connection.Connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false)
            : null;
        var snapshot = new ChainSnapshot(connection, connection.Transaction ?? ownedTransaction);
        var context = await ReadDeclarationsAsync(snapshot, cancellationToken).ConfigureAwait(false);

        await using var command = snapshot.Command(
            $"SELECT {PostgresAuditLinkReader.LinkSelectColumns} FROM {_table} ORDER BY audit_id ASC");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var cursor = new AuditChainVerificationCursor(context with { Anchor = published.Anchor, AnchorKeyAge = published.KeyAge });

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var link = PostgresAuditLinkReader.ReadLink(reader);
            var failure = cursor.Observe(in link, _keys);
            if (failure is not null)
            {
                return failure;
            }
        }

        return cursor.Complete(_keys);
    }

    private async Task<PublishedHead> ReadPublishedHeadAsync(CancellationToken cancellationToken)
    {
        if (AnchorStore is null || !_keys.HasCurrent)
        {
            return new PublishedHead(AuditChainAnchorStatus.NotConfigured);
        }

        AuditChainAnchor? anchor;
        try
        {
            anchor = await AnchorStore.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return new PublishedHead(AuditChainAnchorStatus.Rejected);
        }
        // Intentionally generic: a storage outage must not stop the rows themselves from being verified.
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            return new PublishedHead(AuditChainAnchorStatus.Unavailable);
        }

        if (anchor is null)
        {
            return new PublishedHead(AuditChainAnchorStatus.NotPublished);
        }

        return _keys.FindSigningKeyAge(anchor) is { } keyAge
            ? new PublishedHead(AuditChainAnchorStatus.Checked, anchor, keyAge)
            : new PublishedHead(AuditChainAnchorStatus.Rejected);
    }

    private sealed record PublishedHead(AuditChainAnchorStatus Status, AuditChainAnchor? Anchor = null, int KeyAge = 0);

    // Gap attestations and retention markers are read before the walk because they follow the rows they describe. A
    // declaration here is only a candidate: the cursor accepts it when it matches the stored rows and its own row
    // verifies.
    private async Task<AuditChainVerificationContext> ReadDeclarationsAsync(ChainSnapshot snapshot, CancellationToken cancellationToken)
    {
        await using var command = snapshot.Command($"""
            SELECT audit_id, details, action = @retention_action
            FROM {_table}
            WHERE action IN (@gap_action, @retention_action) AND entry_hash IS NOT NULL
            ORDER BY audit_id ASC
            """);
        command.Parameters.AddWithValue("@gap_action", AuditChainGapAttestation.Action);
        command.Parameters.AddWithValue("@retention_action", AuditChainRetentionMarker.Action);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var attestations = new List<AuditChainGapAttestation?>();
        var markers = new List<AuditChainRetentionMarker?>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var auditId = reader.GetInt64(0);
            var details = reader.IsDBNull(1) ? null : reader.GetString(1);
            if (reader.GetBoolean(2))
            {
                markers.Add(AuditChainRetentionMarker.TryParse(auditId, details));
            }
            else
            {
                attestations.Add(AuditChainGapAttestation.TryParse(auditId, details));
            }
        }

        return new AuditChainVerificationContext
        {
            Attestations = [.. attestations.OfType<AuditChainGapAttestation>()],
            RetentionMarkers = [.. markers.OfType<AuditChainRetentionMarker>()],
        };
    }

    private readonly record struct ChainSnapshot(NpgsqlConnection Connection, NpgsqlTransaction? Transaction)
    {
        public NpgsqlCommand Command(string sql) => new(sql, Connection, Transaction);
    }
}
