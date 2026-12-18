// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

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
        : this(connectionProvider, schemaName, new AuditChainKeySet(chainKey.ToArray(), ReadOnlyMemory<byte>.Empty))
    {
    }

    public PostgresAuditLogIntegrityVerifier(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        string? schemaName,
        AuditChainKeySet keys)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _table = SchemaSearchPath.QualifyTable("audit_log", schemaName);
        _keys = new AuditChainKeySet(keys.Current.ToArray(), keys.Previous.ToArray());
    }

    public async Task<AuditIntegrityReport> VerifyAsync(CancellationToken cancellationToken = default)
    {
        var sql = $"""
            SELECT {PostgresAuditLinkReader.LinkSelectColumns}
            FROM {_table}
            ORDER BY audit_id ASC
            """;

        await using var connection = await _connectionProvider
            .OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var attestations = await ReadGapAttestationsAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var cursor = new AuditChainVerificationCursor(attestations);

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

    // Gap attestations are read before the walk because they follow the gap they
    // describe. A declaration here is only a candidate: the cursor accepts it when it
    // matches the stored rows and its own row verifies as a keyed MAC.
    private async Task<IReadOnlyList<AuditChainGapAttestation>> ReadGapAttestationsAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT audit_id, details
            FROM {_table}
            WHERE action = @action AND entry_hash IS NOT NULL
            ORDER BY audit_id ASC
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@action", AuditChainGapAttestation.Action);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var attestations = new List<AuditChainGapAttestation>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var parsed = AuditChainGapAttestation.TryParse(
                reader.GetInt64(0),
                reader.IsDBNull(1) ? null : reader.GetString(1));
            if (parsed is not null)
            {
                attestations.Add(parsed);
            }
        }

        return attestations;
    }
}
