// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Diagnostics;
using System.Globalization;
using Npgsql;

namespace Honua.Db.Postgres.Features.Infrastructure.Migrations;

internal sealed class MigrationAdvisoryLockTimeoutException : TimeoutException
{
    internal MigrationAdvisoryLockTimeoutException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

internal sealed class PostgresMigrationAdvisoryLock : IAsyncDisposable
{
    private readonly long _lockKey;
    private int _released;

    private PostgresMigrationAdvisoryLock(NpgsqlConnection connection, long lockKey)
    {
        Connection = connection;
        _lockKey = lockKey;
    }

    internal NpgsqlConnection Connection { get; }

    internal static Task<PostgresMigrationAdvisoryLock> AcquireAsync(
        string connectionString,
        TimeSpan waitTimeout,
        CancellationToken cancellationToken)
        => AcquireForKeyAsync(connectionString, new AdvisoryLockRequest(PostgresDatabaseMigrationRunner.MigrationLockKey, waitTimeout), cancellationToken);

    internal static async Task<PostgresMigrationAdvisoryLock> AcquireForKeyAsync(
        string connectionString,
        AdvisoryLockRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        cancellationToken.ThrowIfCancellationRequested();

        var connection = new NpgsqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await AcquireOnSessionAsync(connection, request, cancellationToken).ConfigureAwait(false);
            return new PostgresMigrationAdvisoryLock(connection, request.LockKey);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static string FormatTimeoutMessage(TimeSpan waitTimeout)
    {
        if (waitTimeout >= TimeSpan.FromMinutes(1) && waitTimeout.TotalSeconds % 60 == 0)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "Timed out waiting {0:F0} minute(s) for database migration lock.",
                waitTimeout.TotalMinutes);
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            "Timed out waiting {0:F1} second(s) for database migration lock.",
            Math.Max(0.1, waitTimeout.TotalSeconds));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return;
        }

        try
        {
            await ReleaseOnSessionAsync(Connection, _lockKey).ConfigureAwait(false);
        }
        finally
        {
            await Connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task AcquireOnSessionAsync(
        NpgsqlConnection connection,
        AdvisoryLockRequest request,
        CancellationToken cancellationToken)
    {
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        waitCts.CancelAfter(request.WaitTimeout);
        var waitContext = new LockWaitContext(request.WaitTimeout, waitCts, cancellationToken);

        try
        {
            // Clear role-level lock/statement timeouts on this dedicated unpooled session so a waiting
            // replica blocks for the full bounded wait window instead of failing early on a short role default.
            await using (var configure = new NpgsqlCommand("SET lock_timeout = '0'; SET statement_timeout = '0';", connection))
            {
                _ = await configure.ExecuteNonQueryAsync(waitCts.Token).ConfigureAwait(false);
            }

            await using var command = new NpgsqlCommand("SELECT pg_advisory_lock(@lock_key);", connection)
            {
                CommandTimeout = 0,
            };
            _ = command.Parameters.AddWithValue("lock_key", request.LockKey);
            _ = await command.ExecuteScalarAsync(waitCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && waitCts.IsCancellationRequested)
        {
            throw new MigrationAdvisoryLockTimeoutException(FormatTimeoutMessage(request.WaitTimeout), ex);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.QueryCanceled)
        {
            TranslateQueryCanceled(ex, waitContext);
            throw;
        }
        catch (NpgsqlException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled })
        {
            TranslateQueryCanceled(ex, waitContext);
            throw;
        }
    }

    private static void TranslateQueryCanceled(Exception ex, LockWaitContext context)
    {
        context.CallerToken.ThrowIfCancellationRequested();
        if (context.WaitCts.IsCancellationRequested)
        {
            throw new MigrationAdvisoryLockTimeoutException(FormatTimeoutMessage(context.WaitTimeout), ex);
        }
    }

    private readonly record struct LockWaitContext(
        TimeSpan WaitTimeout,
        CancellationTokenSource WaitCts,
        CancellationToken CallerToken);

    private static async Task ReleaseOnSessionAsync(NpgsqlConnection connection, long lockKey)
    {
        if (connection.State != ConnectionState.Open)
        {
            return;
        }

        try
        {
            using var unlockCts = new CancellationTokenSource(PostgresDatabaseMigrationRunner.MigrationUnlockTimeout);
            await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(@lock_key);", connection);
            _ = command.Parameters.AddWithValue("lock_key", lockKey);
            _ = await command.ExecuteScalarAsync(unlockCts.Token).ConfigureAwait(false);
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            Debug.WriteLine(caughtException);
        }
    }

    internal readonly record struct AdvisoryLockRequest(long LockKey, TimeSpan WaitTimeout);
}
