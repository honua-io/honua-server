// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Monitoring;
using Honua.Db.Postgres.Features.Infrastructure.Resilience;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Features.Infrastructure.Caching;

internal sealed partial class CachingDatabaseConnectionProvider : IPrimaryDatabaseConnectionProvider, ILookupConnectionProvider, IDirectHealthProbeConnectionProvider, IDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly ILogger<CachingDatabaseConnectionProvider> _logger;
    private readonly ISchemaContext? _schemaContext;
    private readonly IActiveDbConnectionTracker? _activeDbConnectionTracker;
    private readonly QueryConcurrencyGate? _concurrencyGate;
    private readonly GateQueuePlace? _queuePlace;
    private readonly ConnectionPoolMetrics? _connectionPoolMetrics;
    private int _acquiredSlots;

    internal string? ConnectionStringDefaultSchema { get; init; }

    // ActivitySource for tracing (same name as HonuaTelemetry for correlation)
    private static readonly ActivitySource _activitySource = new("Honua", "1.0.0");

    public string GetConnectionString()
    {
        return _dataSource.ConnectionString;
    }

    public CachingDatabaseConnectionProvider(
        NpgsqlDataSource dataSource,
        ILogger<CachingDatabaseConnectionProvider> logger,
        ISchemaContext? schemaContext = null,
        IActiveDbConnectionTracker? activeDbConnectionTracker = null,
        QueryConcurrencyGate? concurrencyGate = null,
        ConnectionPoolMetrics? connectionPoolMetrics = null)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _schemaContext = schemaContext;
        _activeDbConnectionTracker = activeDbConnectionTracker;
        _concurrencyGate = concurrencyGate;
        _queuePlace = concurrencyGate is null ? null : new GateQueuePlace(concurrencyGate);
        _connectionPoolMetrics = connectionPoolMetrics;

        // Publish the admission ceiling as the pool size so ConnectionPoolMetrics can report a real
        // utilization ratio to the database health check. The gate's MaxLimit is clamped to the configured Npgsql
        // pool maximum, so it is the effective bound on concurrent connections.
        if (_connectionPoolMetrics is not null && _concurrencyGate is not null)
        {
            _connectionPoolMetrics.UpdatePoolSize(_concurrencyGate.MaxLimit);
        }
    }

    public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        => OpenConnectionCoreAsync(_dataSource, null, applyPrimarySchema: true, cancellationToken);

    public async Task<DirectHealthProbeLease> OpenHealthProbeConnectionAsync(CancellationToken cancellationToken = default)
    {
        var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return new DirectHealthProbeLease(connection, () => ResiliencePolicies.ResetConnectionCircuitBreaker(_dataSource));
    }

    public async Task<DbConnection> OpenLookupConnectionAsync(CancellationToken cancellationToken = default)
    {
        var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        _queuePlace?.Keep();
        return connection;
    }

    internal Task<DbConnection> OpenConnectionAsync(
        Func<(NpgsqlDataSource DataSource, IDisposable Acquisition)> acquireDataSource,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(acquireDataSource);
        return OpenConnectionCoreAsync(null, acquireDataSource, applyPrimarySchema: false, cancellationToken);
    }

    private async Task<DbConnection> OpenConnectionCoreAsync(
        NpgsqlDataSource? dataSource,
        Func<(NpgsqlDataSource DataSource, IDisposable Acquisition)>? acquireDataSource,
        bool applyPrimarySchema, CancellationToken cancellationToken)
    {
        if (_concurrencyGate is not null)
        {
            if (!await _queuePlace!.WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                _connectionPoolMetrics?.RecordConnectionTimeout();
                QueryAdmissionTimedOut(_logger, _concurrencyGate.AcquisitionTimeoutSeconds);
                throw new ServiceUnavailableException(
                    "Timed out waiting for a database query slot. All slots stayed busy.",
                    _concurrencyGate.AcquisitionTimeoutSeconds);
            }

            Interlocked.Increment(ref _acquiredSlots);
        }

        var slotAcquiredAt = Stopwatch.GetTimestamp();
        NpgsqlConnection? connection = null;
        // codeql[cs/missed-using-statement]: ownership moves into the returned lease, or the finally disposes the pin if open fails
        IDisposable? acquisition = null;
        try
        {
            // Acquire after admission and pin the generation through connection
            // disposal. Multiplexed logical connections still need their source's
            // command channel after OpenConnectionAsync has completed.
            var acquired = acquireDataSource?.Invoke();
            acquisition = acquired?.Acquisition;
            var source = dataSource ?? acquired!.Value.DataSource;
            connection = await source.OpenConnectionWithRetryAsync(
                onRetry: (ex, delay, attempt) => DatabaseConnectionRetry(_logger, attempt, ex.Message, ex),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (applyPrimarySchema)
            {
                await SchemaSearchPath.ApplyAsync(
                    connection,
                    _schemaContext?.CurrentSchema,
                    connectionStringDefaultSchema: ConnectionStringDefaultSchema,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            DbConnectionTracking.Track(connection, _activeDbConnectionTracker);

            DbConnection lease = _concurrencyGate is null && acquisition is null
                ? connection
                : new SemaphoreReleasingConnection(connection, () => ReleaseOneSlot(slotAcquiredAt), acquisition);
            acquisition = null; // Ownership moved into the returned connection.
            return lease;
        }
        catch (Exception ex)
        {
            // A genuine connection-open failure is telemetry for the database health check; a cooperative
            // cancellation is not a pool failure, so it is excluded.
            if (ex is not OperationCanceledException)
            {
                _connectionPoolMetrics?.RecordConnectionAcquisitionFailure(ex.GetType().Name);
            }

            try
            {
                if (connection is not null)
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                // The connection never served any work, so do not feed a (near-zero)
                // lease duration into the adaptive concurrency controller — that would
                // bias the EWMA downward and nudge the limit upward exactly when the
                // database is unhealthy. Release the slot without recording metrics.
                ReleaseOneSlot(0);
            }
            throw;
        }
        finally
        {
            acquisition?.Dispose();
        }
    }

    public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
        IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
        CancellationToken cancellationToken = default)
    {
        using var activity = _activitySource.StartActivity("honua.db.transaction", ActivityKind.Client);
        activity?.SetTag("db.system", "postgresql");
        activity?.SetTag("db.transaction.isolation_level", isolationLevel.ToString());

        // Get the connection using existing resilience logic
        var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            // Begin transaction with specified isolation level
            var transaction = await connection.BeginTransactionAsync(isolationLevel, cancellationToken).ConfigureAwait(false);

            activity?.SetTag("db.transaction.id", transaction.GetHashCode().ToString(CultureInfo.InvariantCulture));
            activity?.SetStatus(ActivityStatusCode.Ok);

            DatabaseTransactionStarted(_logger, isolationLevel);

            return (connection, transaction);
        }
        catch
        {
            // If transaction creation fails, dispose the connection
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<T> ExecuteWithDeadlockRetryAsync<T>(
        Func<Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        using var activity = _activitySource.StartActivity("honua.db.deadlock_retry", ActivityKind.Client);
        activity?.SetTag("db.system", "postgresql");

        return await _dataSource.ExecuteWithDeadlockRetryAsync(
            operation,
            onRetry: (ex, delay, attempt) =>
            {
                activity?.AddEvent(PostgresRetryActivityEvent.Create("deadlock_retry", ex, delay, attempt));

                DatabaseDeadlockRetry(_logger, attempt, ex.Message, ex);
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task ExecuteWithDeadlockRetryAsync(
        Func<Task> operation,
        CancellationToken cancellationToken = default)
    {
        using var activity = _activitySource.StartActivity("honua.db.deadlock_retry", ActivityKind.Client);
        activity?.SetTag("db.system", "postgresql");

        await _dataSource.ExecuteWithDeadlockRetryAsync(
            operation,
            onRetry: (ex, delay, attempt) =>
            {
                activity?.AddEvent(PostgresRetryActivityEvent.Create("deadlock_retry", ex, delay, attempt));

                DatabaseDeadlockRetry(_logger, attempt, ex.Message, ex);
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        var slots = Interlocked.Exchange(ref _acquiredSlots, 0);
        if (slots > 0)
        {
            _concurrencyGate?.Release(slots);
        }
    }

    private void ReleaseOneSlot(long slotAcquiredAt = 0)
    {
        if (Interlocked.Decrement(ref _acquiredSlots) >= 0)
        {
            if (_concurrencyGate is not null)
            {
                if (slotAcquiredAt > 0)
                {
                    _concurrencyGate.Release(Stopwatch.GetElapsedTime(slotAcquiredAt));
                }
                else
                {
                    _concurrencyGate.Release();
                }
            }
        }
        else
        {
            // Underflow guard — restore count if no slot was actually held.
            Interlocked.Increment(ref _acquiredSlots);
        }
    }

    [LoggerMessage(1, LogLevel.Warning, "Database connection retry attempt {Attempt}: {ErrorMessage}")]
    private static partial void DatabaseConnectionRetry(ILogger logger, int attempt, string errorMessage, Exception exception);

    [LoggerMessage(2, LogLevel.Warning, "Database deadlock detected, retry attempt {Attempt}: {ErrorMessage}")]
    private static partial void DatabaseDeadlockRetry(ILogger logger, int attempt, string errorMessage, Exception exception);

    [LoggerMessage(3, LogLevel.Debug, "Started transaction with isolation level {IsolationLevel}")]
    private static partial void DatabaseTransactionStarted(ILogger logger, IsolationLevel isolationLevel);

    [LoggerMessage(4, LogLevel.Warning, "No database query slot became free within {TimeoutSeconds} s (Limits:Connections:MaxConcurrentQueries); the request was refused before a connection was opened")]
    private static partial void QueryAdmissionTimedOut(ILogger logger, int timeoutSeconds);
}
