// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Honua.Core.Features.Infrastructure.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Raster;

internal sealed class SingleConnectionTrackingProvider(
    NpgsqlDataSource dataSource,
    Action<DbCommand>? beforeReaderExecute = null) : IAdoNetDatabaseConnectionProvider
{
    private readonly PostgresRasterMapRendererTests.FixtureConnectionProvider _inner = new(dataSource);
    private readonly ConcurrentQueue<string> _commands = new();
    private int _openConnections;
    private int _maxConcurrent;

    public int MaxConcurrentConnections => Volatile.Read(ref _maxConcurrent);

    public IReadOnlyCollection<string> ExecutedCommands => _commands.ToArray();

    public void ClearCommands() => _commands.Clear();

    public string GetConnectionString() => _inner.GetConnectionString();

    public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        var open = Interlocked.Increment(ref _openConnections);
        if (open > 1)
        {
            Interlocked.Decrement(ref _openConnections);
            throw new InvalidOperationException(
                $"Attempted to open connection #{open} while another pooled connection is already held open.");
        }

        UpdateMax(open);
        var connection = await _inner.OpenConnectionAsync(cancellationToken);
        return new TrackingDbConnection(
            connection,
            (_commands, beforeReaderExecute),
            () => Interlocked.Decrement(ref _openConnections));
    }

    public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
        IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
        CancellationToken cancellationToken = default)
    {
        var connection = await OpenConnectionAsync(cancellationToken);
        try
        {
            var transaction = await connection.BeginTransactionAsync(isolationLevel, cancellationToken);
            return (connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
        => _inner.ExecuteWithDeadlockRetryAsync(operation, cancellationToken);

    public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
        => _inner.ExecuteWithDeadlockRetryAsync(operation, cancellationToken);

    private void UpdateMax(int value)
    {
        while (true)
        {
            var current = Volatile.Read(ref _maxConcurrent);
            if (value <= current || Interlocked.CompareExchange(ref _maxConcurrent, value, current) == current)
            {
                return;
            }
        }
    }

    private sealed class TrackingDbConnection(
        DbConnection inner,
        (ConcurrentQueue<string> Commands, Action<DbCommand>? BeforeReaderExecute) hooks,
        Action onClose) : DbConnection
    {
        private int _closed;

        [AllowNull]
        public override string ConnectionString
        {
            get => inner.ConnectionString;
            set => inner.ConnectionString = value;
        }

        public override string Database => inner.Database;
        public override string DataSource => inner.DataSource;
        public override string ServerVersion => inner.ServerVersion;
        public override ConnectionState State => inner.State;

        public override void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);
        public override void Close() => inner.Close();
        public override void Open() => inner.Open();
        public override Task OpenAsync(CancellationToken cancellationToken) => inner.OpenAsync(cancellationToken);

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
            => inner.BeginTransaction(isolationLevel);

        protected override ValueTask<DbTransaction> BeginDbTransactionAsync(
            IsolationLevel isolationLevel,
            CancellationToken cancellationToken)
            => inner.BeginTransactionAsync(isolationLevel, cancellationToken);

        protected override DbCommand CreateDbCommand() => new TrackingDbCommand(inner.CreateCommand(), this, hooks);

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            MarkClosed();
            await base.DisposeAsync();
            GC.SuppressFinalize(this);
        }

        private void MarkClosed()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                onClose();
            }
        }
    }

    private sealed class TrackingDbCommand(
        DbCommand inner,
        DbConnection connection,
        (ConcurrentQueue<string> Commands, Action<DbCommand>? BeforeReaderExecute) hooks) : DbCommand
    {
        [AllowNull]
        public override string CommandText
        {
            get => inner.CommandText;
            set => inner.CommandText = value;
        }

        public override int CommandTimeout
        {
            get => inner.CommandTimeout;
            set => inner.CommandTimeout = value;
        }

        public override CommandType CommandType
        {
            get => inner.CommandType;
            set => inner.CommandType = value;
        }

        public override bool DesignTimeVisible
        {
            get => inner.DesignTimeVisible;
            set => inner.DesignTimeVisible = value;
        }

        public override UpdateRowSource UpdatedRowSource
        {
            get => inner.UpdatedRowSource;
            set => inner.UpdatedRowSource = value;
        }

        protected override DbConnection? DbConnection
        {
            get => connection;
            set => inner.Connection = value;
        }

        protected override DbParameterCollection DbParameterCollection => inner.Parameters;

        protected override DbTransaction? DbTransaction
        {
            get => inner.Transaction;
            set => inner.Transaction = value;
        }

        public override void Cancel() => inner.Cancel();
        public override void Prepare() => inner.Prepare();
        protected override DbParameter CreateDbParameter() => inner.CreateParameter();

        public override int ExecuteNonQuery()
        {
            hooks.Commands.Enqueue(inner.CommandText);
            return inner.ExecuteNonQuery();
        }

        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
        {
            hooks.Commands.Enqueue(inner.CommandText);
            return inner.ExecuteNonQueryAsync(cancellationToken);
        }

        public override object? ExecuteScalar()
        {
            hooks.Commands.Enqueue(inner.CommandText);
            return inner.ExecuteScalar();
        }

        public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
        {
            hooks.Commands.Enqueue(inner.CommandText);
            return inner.ExecuteScalarAsync(cancellationToken);
        }

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            hooks.Commands.Enqueue(inner.CommandText);
            hooks.BeforeReaderExecute?.Invoke(inner);
            return inner.ExecuteReader(behavior);
        }

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
        {
            hooks.Commands.Enqueue(inner.CommandText);
            hooks.BeforeReaderExecute?.Invoke(inner);
            return inner.ExecuteReaderAsync(behavior, cancellationToken);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
            GC.SuppressFinalize(this);
        }
    }
}
