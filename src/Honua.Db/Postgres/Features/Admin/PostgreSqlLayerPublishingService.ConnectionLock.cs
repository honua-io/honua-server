// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using Honua.Core.Features.Admin.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    private async Task<ConnectionPublishLease?> AcquireConnectionPublishLeaseAsync(
        NpgsqlTransaction transaction,
        Guid? connectionId,
        CancellationToken cancellationToken)
    {
        if (!connectionId.HasValue)
        {
            return null;
        }

        // Always lock the primary registry database when available: a registered external
        // database may contain an empty migrated honua.data_connections table without the
        // primary registry row. Open a direct connection so holding the lease across
        // Metadata v2 projection does not retain a QueryConcurrencyGate admission slot.
        var primaryConnectionString = _managedConnectionProvider?.GetConnectionString();
        if (!string.IsNullOrWhiteSpace(primaryConnectionString))
        {
            return await LockRegistryConnectionAsync(primaryConnectionString, connectionId.Value, cancellationToken)
                .ConfigureAwait(false);
        }

        if (await HasDataConnectionsTableAsync(transaction, cancellationToken).ConfigureAwait(false))
        {
            await LockConnectionRowForKeyShareAsync(
                transaction, connectionId.Value, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private static async Task<bool> HasDataConnectionsTableAsync(
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        const string tableExistsSql = """
            SELECT EXISTS (
                SELECT 1
                FROM information_schema.tables
                WHERE table_schema = @dataConnectionsSchema
                  AND table_name = 'data_connections'
            );
            """;

        await using var tableCommand = new NpgsqlCommand(tableExistsSql, transaction.Connection!, transaction);
        tableCommand.Parameters.AddWithValue("@dataConnectionsSchema", PostgresSchemaConfiguration.DefaultMetadataSchema);
        return (bool?)await tableCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? false;
    }

    private async Task LockConnectionRowForKeyShareAsync(
        DbTransaction transaction,
        Guid connectionId,
        CancellationToken cancellationToken)
    {
        // Hold FOR KEY SHARE until the publish transaction ends so DELETE (FOR UPDATE) waits
        // until the metadata storage binding commits, while non-key UPDATEs (FOR NO KEY UPDATE)
        // continue without blocking.
        var sql = $"""
            SELECT 1
            FROM {DataConnectionsTable}
            WHERE connection_id = @connectionId
            FOR KEY SHARE;
            """;

        try
        {
            await using var command = transaction.Connection!.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.Parameters.Add(new NpgsqlParameter("@connectionId", connectionId));
            var found = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (found is null or DBNull)
            {
                throw new LayerPublishingException(
                    LayerPublishingErrorKind.NotFound,
                    $"Connection '{connectionId}' was not found.");
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.SerializationFailure)
        {
            // Under RepeatableRead, a concurrent DELETE that commits before FOR KEY SHARE
            // raises 40001 instead of returning zero rows.
            throw new LayerPublishingException(
                LayerPublishingErrorKind.NotFound,
                $"Connection '{connectionId}' was not found.");
        }
    }

    private async Task<ConnectionPublishLease?> LockRegistryConnectionAsync(
        string primaryConnectionString,
        Guid connectionId,
        CancellationToken cancellationToken)
    {
        var resolved = (sessionLockConnections?.Value ?? PostgresSessionLockConnections.Pooled)
            .Resolve(primaryConnectionString);
        var primaryConnection = new NpgsqlConnection(resolved);
        NpgsqlTransaction? primaryTransaction = null;
        try
        {
            await primaryConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
            primaryTransaction = await primaryConnection
                .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                .ConfigureAwait(false);
            await DisableIdleTransactionTimeoutAsync(primaryTransaction, cancellationToken).ConfigureAwait(false);

            var lease = new ConnectionPublishLease(primaryConnection, primaryTransaction);
            if (!await HasDataConnectionsTableAsync(primaryTransaction, cancellationToken).ConfigureAwait(false))
            {
                await lease.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            await LockConnectionRowForKeyShareAsync(primaryTransaction, connectionId, cancellationToken)
                .ConfigureAwait(false);
            return lease;
        }
        catch
        {
            await DisposeLockResourcesAsync(primaryConnection, primaryTransaction).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task DisableIdleTransactionTimeoutAsync(
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        // Prevent role-default idle_in_transaction_session_timeout from terminating the
        // lock-holding transaction during multi-minute source materialization.
        await using var command = new NpgsqlCommand(
            "SET LOCAL idle_in_transaction_session_timeout = 0", transaction.Connection!, transaction);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task DisposeLockResourcesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction)
    {
        try
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class ConnectionPublishLease(DbConnection connection, DbTransaction transaction) : IAsyncDisposable
    {
        public async Task VerifyAliveAsync(CancellationToken cancellationToken)
        {
            await using var ping = connection.CreateCommand();
            ping.Transaction = transaction;
            ping.CommandText = "SELECT 1";
            _ = await ping.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
