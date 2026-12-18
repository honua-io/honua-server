// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.AuditLog;

internal sealed class PostgresAuditChainKeyStateProbe : IAuditChainKeyStateProbe
{
    private readonly IAdoNetDatabaseConnectionProvider? _connectionProvider;
    private readonly string _table;

    public PostgresAuditChainKeyStateProbe(
        IAdoNetDatabaseConnectionProvider? connectionProvider,
        string? schemaName = null)
    {
        _connectionProvider = connectionProvider;
        _table = SchemaSearchPath.QualifyTable("audit_log", schemaName);
    }

    public async Task<bool> HasKeyedRowsAsync(CancellationToken cancellationToken = default)
    {
        if (_connectionProvider is null)
        {
            // No database wired in this host (mirrors AddHonuaAuditLog's NullAuditLog fallback).
            return false;
        }

        var sql = $"""
            SELECT {PostgresAuditLinkReader.LinkSelectColumns}
            FROM {_table}
            WHERE entry_hash IS NOT NULL
            ORDER BY audit_id DESC
            """;

        await using var connection = await _connectionProvider
            .OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var link = PostgresAuditLinkReader.ReadLink(reader);
                if (!PostgresAuditLinkReader.IsLegacyDigest(in link))
                {
                    return true;
                }
            }

            return false;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return false;
        }
    }
}
