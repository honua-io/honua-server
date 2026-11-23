// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Security.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Security;

internal sealed partial class PostgresSecureConnectionRegistry
{
    // A layer publish holds FOR KEY SHARE on the connection row (AcquirePublishLeaseAsync) until it has
    // committed its storage binding. Holding FOR UPDATE on the same row across the bound-layer count and
    // the delete orders each delete wholly before or after any publish through the connection.
    public async Task<ConnectionDeleteOutcome> DeleteUnboundConnectionAsync(
        Guid connectionId,
        Func<CancellationToken, Task<int>> countBoundLayers,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(countBoundLayers);
        try
        {
            await using var connection = await OpenLockConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            // A publish lease can be held for minutes; give up quickly and report the delete as refused.
            await ExecuteInTransactionAsync(transaction, "SET LOCAL lock_timeout = '5s'", cancellationToken);
            if (!await LockConnectionRowAsync(transaction, new ConnectionRowLock(connectionId, "FOR UPDATE"), cancellationToken))
            {
                _logConnectionNotFoundForDeletion(_logger, connectionId, null);
                return new ConnectionDeleteOutcome(ConnectionDeleteStatus.NotFound);
            }

            var boundLayers = await countBoundLayers(cancellationToken).ConfigureAwait(false);
            if (boundLayers > 0)
            {
                return new ConnectionDeleteOutcome(ConnectionDeleteStatus.InUse, boundLayers);
            }

            await using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            var deletedName = await ExecuteDeleteAsync(delete, connectionId, cancellationToken);
            await transaction.CommitSafelyAsync(cancellationToken);
            _ = RetireDeletedConnection(connectionId, deletedName);
            return new ConnectionDeleteOutcome(ConnectionDeleteStatus.Deleted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logConnectionDeletionFailure(_logger, connectionId, ex);
            throw;
        }
    }

    public async Task<IAsyncDisposable?> AcquirePublishLeaseAsync(Guid connectionId, CancellationToken cancellationToken = default)
    {
        var lease = new RowLease(await OpenLockConnectionAsync(cancellationToken));
        var locked = false;
        try
        {
            locked = await lease.TryLockAsync(connectionId, cancellationToken);
            return locked ? lease : null;
        }
        finally
        {
            if (!locked)
            {
                await lease.DisposeAsync();
            }
        }
    }

    // Lock connections are opened beside the shared query gate: the operation holding one then opens
    // gated metadata connections, which would wait on its own slot at MaxConcurrentQueries=1.
    private async Task<NpgsqlConnection> OpenLockConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(_connectionProvider.GetConnectionString());
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch (Exception)
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task ExecuteInTransactionAsync(DbTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private readonly record struct ConnectionRowLock(Guid ConnectionId, string Clause);

    private static async Task<bool> LockConnectionRowAsync(
        DbTransaction transaction, ConnectionRowLock rowLock, CancellationToken cancellationToken)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT 1 FROM honua.data_connections WHERE connection_id = @connection_id {rowLock.Clause}";
        command.Parameters.Add(new NpgsqlParameter("@connection_id", rowLock.ConnectionId));
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<object?> ExecuteDeleteAsync(
        DbCommand command, Guid connectionId, CancellationToken cancellationToken)
    {
        command.CommandText = "DELETE FROM honua.data_connections WHERE connection_id = @connection_id RETURNING name";
        command.Parameters.Add(new NpgsqlParameter("@connection_id", connectionId));
        return await command.ExecuteScalarAsync(cancellationToken);
    }

    private bool RetireDeletedConnection(Guid connectionId, object? deletedName)
    {
        if (deletedName is not string connectionName)
        {
            _logConnectionNotFoundForDeletion(_logger, connectionId, null);
            return false;
        }

        _dataSources.RetireConnection(connectionId, connectionName);
        _logConnectionDeleted(_logger, connectionId, null);
        return true;
    }

    // The transaction is rolled back on dispose: the lease only ever holds a row lock.
    private sealed class RowLease(DbConnection connection) : IAsyncDisposable
    {
        private DbTransaction? _transaction;

        public async Task<bool> TryLockAsync(Guid connectionId, CancellationToken cancellationToken)
        {
            _transaction = await connection.BeginTransactionAsync(cancellationToken);
            // The lease idles while the publish works on other connections; a session idle timeout
            // (role defaults, or startup options) would end it and release the row before the binding commits.
            await ExecuteInTransactionAsync(_transaction, "SET LOCAL idle_in_transaction_session_timeout = 0", cancellationToken);
            return await LockConnectionRowAsync(
                _transaction, new ConnectionRowLock(connectionId, "FOR KEY SHARE"), cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            if (_transaction is not null)
            {
                await _transaction.DisposeAsync();
            }

            await connection.DisposeAsync();
        }
    }
}
