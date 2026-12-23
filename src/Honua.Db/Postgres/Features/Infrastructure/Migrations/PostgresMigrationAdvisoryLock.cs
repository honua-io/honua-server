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

    internal static string FormatTimeoutMessage(TimeSpan waitTimeout, string? holderSummary = null)
    {
        var baseMessage = waitTimeout >= TimeSpan.FromMinutes(1) && waitTimeout.TotalSeconds % 60 == 0
            ? string.Format(
                CultureInfo.InvariantCulture,
                "Timed out waiting {0:F0} minute(s) for database migration lock.",
                waitTimeout.TotalMinutes)
            : string.Format(
                CultureInfo.InvariantCulture,
                "Timed out waiting {0:F1} second(s) for database migration lock.",
                Math.Max(0.1, waitTimeout.TotalSeconds));

        return string.IsNullOrWhiteSpace(holderSummary)
            ? baseMessage
            : $"{baseMessage} {holderSummary}";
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
            var holderSummary = await TryDescribeLockHolderAsync(connection, request.LockKey, cancellationToken).ConfigureAwait(false);
            throw new MigrationAdvisoryLockTimeoutException(FormatTimeoutMessage(request.WaitTimeout, holderSummary), ex);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.QueryCanceled)
        {
            await TranslateQueryCanceledAsync(connection, request.LockKey, ex, waitContext).ConfigureAwait(false);
            throw;
        }
        catch (NpgsqlException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled })
        {
            await TranslateQueryCanceledAsync(connection, request.LockKey, ex, waitContext).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task TranslateQueryCanceledAsync(
        NpgsqlConnection connection,
        long lockKey,
        Exception ex,
        LockWaitContext context)
    {
        context.CallerToken.ThrowIfCancellationRequested();
        if (context.WaitCts.IsCancellationRequested)
        {
            var holderSummary = await TryDescribeLockHolderAsync(connection, lockKey, context.CallerToken).ConfigureAwait(false);
            throw new MigrationAdvisoryLockTimeoutException(FormatTimeoutMessage(context.WaitTimeout, holderSummary), ex);
        }
    }

    // Best-effort diagnostic only: omits query text so credentials or SQL never surface in lock errors.
    private static async Task<string?> TryDescribeLockHolderAsync(
        NpgsqlConnection connection,
        long lockKey,
        CancellationToken callerToken)
    {
        try
        {
            using var diagnosticCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
            diagnosticCts.CancelAfter(TimeSpan.FromSeconds(2));
            await using var command = new NpgsqlCommand(
                """
                SELECT a.pid,
                       COALESCE(NULLIF(a.application_name, ''), 'unknown'),
                       COALESCE(a.state, 'unknown'),
                       GREATEST(0, EXTRACT(EPOCH FROM (now() - COALESCE(a.state_change, a.backend_start)))::bigint)
                FROM pg_catalog.pg_locks l
                JOIN pg_catalog.pg_stat_activity a ON a.pid = l.pid
                WHERE l.locktype = 'advisory'
                  AND l.granted
                  AND l.objsubid = 1
                  AND l.classid = ((@lock_key::bigint >> 32) & 4294967295)::oid
                  AND l.objid = (@lock_key::bigint & 4294967295)::oid
                ORDER BY a.backend_start ASC
                LIMIT 1;
                """,
                connection);
            _ = command.Parameters.AddWithValue("lock_key", lockKey);
            await using var reader = await command.ExecuteReaderAsync(diagnosticCts.Token).ConfigureAwait(false);
            if (!await reader.ReadAsync(diagnosticCts.Token).ConfigureAwait(false))
            {
                return null;
            }

            var pid = reader.GetInt32(0);
            var application = reader.GetString(1);
            var state = reader.GetString(2);
            var ageSeconds = reader.GetInt64(3);
            return string.Create(
                CultureInfo.InvariantCulture,
                $"Lock holder: pid={pid}, application={application}, state={state}, age={ageSeconds}s.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine(ex);
            return null;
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
