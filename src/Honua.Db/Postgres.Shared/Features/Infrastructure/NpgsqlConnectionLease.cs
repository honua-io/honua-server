// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using Honua.Core.Features.Infrastructure.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Features.Infrastructure;

// Disposing only the inner connection would skip the concurrency-gate release on the wrapper and leak the slot for the rest of the scope.
internal readonly struct NpgsqlConnectionLease : IAsyncDisposable
{
    private readonly DbConnection? _owner;
    private readonly bool _ownsTransaction;

    public NpgsqlConnectionLease(DbConnection owner, NpgsqlConnection connection)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        Connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _ownsTransaction = false;
    }

    internal NpgsqlConnectionLease(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        _owner = null;
        Connection = connection;
        Transaction = transaction;
        _ownsTransaction = false;
    }

    private NpgsqlConnectionLease(DbConnection? owner, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        _owner = owner;
        Connection = connection;
        Transaction = transaction;
        _ownsTransaction = true;
    }

    internal static NpgsqlConnectionLease WithOwnedTransaction(
        NpgsqlConnectionLease owner,
        NpgsqlTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return new NpgsqlConnectionLease(owner._owner, owner.Connection, transaction);
    }

    internal NpgsqlTransaction? Transaction { get; }

    public NpgsqlConnection Connection { get; }

    public static implicit operator NpgsqlConnection(NpgsqlConnectionLease lease) => lease.Connection;

    public ValueTask<NpgsqlTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
        => Connection.BeginTransactionAsync(cancellationToken);

    public ValueTask<NpgsqlTransaction> BeginTransactionAsync(
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken = default)
        => Connection.BeginTransactionAsync(isolationLevel, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_ownsTransaction && Transaction is not null)
            {
                await Transaction.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            if (_owner is not null)
            {
                await _owner.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
