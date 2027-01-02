// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Security.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Monitoring;
using Honua.Db.Postgres.Features.Infrastructure.Resilience;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Features.Security;

internal sealed class SecureConnectionAwareDatabaseProvider : IAdoNetDatabaseConnectionProvider, ILookupConnectionProvider, IDirectHealthProbeConnectionProvider, IDisposable
{
    private readonly IAdoNetDatabaseConnectionProvider _defaultProvider;
    private readonly ISecureConnectionResolver _secureResolver;
    private readonly SecureConnectionDataSourceCache _dataSourceCache;
    private readonly IConfiguration _configuration;
    private readonly ILogger<SecureConnectionAwareDatabaseProvider> _logger;
    private readonly ISchemaContext? _schemaContext;
    private readonly IActiveDbConnectionTracker? _activeDbConnectionTracker;

    public string GetConnectionString()
    {
        return _defaultProvider.GetConnectionString();
    }
    private readonly QueryConcurrencyGate? _concurrencyGate;
    private readonly GateQueuePlace? _queuePlace;
    private readonly string? _namedConnectionToUse;
    private readonly bool _allowFallbackToDefault;
    private int _acquiredSlots;

    // Logger message delegates for performance
    private static readonly Action<ILogger, string, Exception?> _logSecureConnectionConfigured =
        LoggerMessage.Define<string>(LogLevel.Information, new EventId(1, nameof(_logSecureConnectionConfigured)),
            "Secure connection-aware provider configured to use named connection: {ConnectionName}");

    private static readonly Action<ILogger, Exception?> _logLegacyMode =
        LoggerMessage.Define(LogLevel.Debug, new EventId(2, nameof(_logLegacyMode)),
            "Secure connection-aware provider using legacy DefaultConnection mode");

    private static readonly Action<ILogger, string, Exception?> _logSecureConnectionOpened =
        LoggerMessage.Define<string>(LogLevel.Debug, new EventId(3, nameof(_logSecureConnectionOpened)),
            "Opened secure connection using named connection: {ConnectionName}");

    private static readonly Action<ILogger, string, Exception?> _logSecureConnectionFallback =
        LoggerMessage.Define<string>(LogLevel.Error, new EventId(4, nameof(_logSecureConnectionFallback)),
            "Failed to open secure connection '{ConnectionName}', falling back to default connection");

    private static readonly Action<ILogger, string, Exception?> _logSecureConnectionResolutionFailed =
        LoggerMessage.Define<string>(LogLevel.Error, new EventId(8, nameof(_logSecureConnectionResolutionFailed)),
            "Failed to resolve secure connection '{ConnectionName}' and Database:SecureConnection:AllowFallback is disabled — failing closed");

    private static readonly Action<ILogger, int, Exception?> _logQueryAdmissionTimedOut =
        LoggerMessage.Define<int>(LogLevel.Warning, new EventId(7, nameof(_logQueryAdmissionTimedOut)),
            "No database query slot became free within {TimeoutSeconds} s (Limits:Connections:MaxConcurrentQueries); the request was refused before a secure connection was opened");

    public SecureConnectionAwareDatabaseProvider(
        IAdoNetDatabaseConnectionProvider defaultProvider,
        ISecureConnectionResolver secureResolver,
        SecureConnectionDataSourceCache dataSourceCache,
        IConfiguration configuration,
        ILogger<SecureConnectionAwareDatabaseProvider> logger,
        ISchemaContext? schemaContext = null,
        IActiveDbConnectionTracker? activeDbConnectionTracker = null,
        QueryConcurrencyGate? concurrencyGate = null)
    {
        _defaultProvider = defaultProvider ?? throw new ArgumentNullException(nameof(defaultProvider));
        _secureResolver = secureResolver ?? throw new ArgumentNullException(nameof(secureResolver));
        _dataSourceCache = dataSourceCache ?? throw new ArgumentNullException(nameof(dataSourceCache));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _schemaContext = schemaContext;
        _activeDbConnectionTracker = activeDbConnectionTracker;
        _concurrencyGate = concurrencyGate;
        _queuePlace = concurrencyGate is null ? null : new GateQueuePlace(concurrencyGate);

        // Check if a specific named connection should be used
        _namedConnectionToUse = _configuration["Database:SecureConnection:Name"];

        // Falling back to the default connection on resolution failure is opt-in.
        // Resolution failures include tamper/security checks (decryption failure,
        // secret-resolution failure, SSL-requirement violations), so the default
        // is to fail closed rather than silently run queries against a different
        // database than the operator designated.
        _allowFallbackToDefault = bool.TryParse(
            _configuration["Database:SecureConnection:AllowFallback"], out var allowFallback) && allowFallback;

        if (!string.IsNullOrWhiteSpace(_namedConnectionToUse))
        {
            _logSecureConnectionConfigured(_logger, _namedConnectionToUse, null);
        }
        else
        {
            _logLegacyMode(_logger, null);
        }
    }

    internal bool UsesDefaultProvider(IAdoNetDatabaseConnectionProvider provider)
        => string.IsNullOrWhiteSpace(_namedConnectionToUse) && ReferenceEquals(_defaultProvider, provider);

    public async Task<DbConnection> OpenLookupConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_namedConnectionToUse))
        {
            return await _defaultProvider.OpenLookupConnectionAsync(cancellationToken).ConfigureAwait(false);
        }

        var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        _queuePlace?.Keep();
        return connection;
    }

    public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_namedConnectionToUse))
        {
            // Legacy mode — delegate to the default provider, which enforces
            // the shared QueryConcurrencyGate itself.
            return await _defaultProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        }

        // Secure mode — resolve the connection string FIRST. The registry
        // lookup itself opens a metadata connection through the primary
        // (gated) provider, so taking the gate slot here would either
        // self-deadlock at MaxConcurrentQueries=1 or double-count capacity at
        // higher limits. The primary provider gates its own metadata open and
        // releases the slot before this method returns.
        string connectionString;
        try
        {
            connectionString = await _secureResolver.ResolveConnectionStringAsync(
                _namedConnectionToUse, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (_allowFallbackToDefault)
        {
            _logSecureConnectionFallback(_logger, _namedConnectionToUse, ex);

            // Mixed mode (explicitly enabled): fall back to the default
            // connection if secure resolution fails. The default provider
            // acquires its own gate slot.
            return await _defaultProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        }
        // Intentionally broad: fail closed on any resolution error. Opening the default database
        // instead of the operator-designated secure database would silently read/write the wrong
        // store and defeat the security control, so every failure maps to the same sanitized
        // ServiceUnavailableException.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logSecureConnectionResolutionFailed(_logger, _namedConnectionToUse, ex);

            throw new ServiceUnavailableException(
                "The configured secure database connection could not be resolved.");
        }

        // Now that the connection string is resolved, acquire the shared gate
        // slot just before opening the target secure NpgsqlDataSource. This
        // ensures secure-named connections share the same MaxConcurrentQueries
        // budget as the default path while costing exactly one slot per open.
        // The slot is released when the caller disposes the returned
        // SemaphoreReleasingConnection wrapper.
        var gateAcquired = false;
        var slotAcquiredAt = 0L;
        if (_concurrencyGate is not null)
        {
            if (!await _queuePlace!.WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                _logQueryAdmissionTimedOut(_logger, _concurrencyGate.AcquisitionTimeoutSeconds, null);
                throw new ServiceUnavailableException(
                    "Timed out waiting for a database query slot. All slots stayed busy.",
                    _concurrencyGate.AcquisitionTimeoutSeconds);
            }

            Interlocked.Increment(ref _acquiredSlots);
            gateAcquired = true;
            slotAcquiredAt = Stopwatch.GetTimestamp();
        }

        NpgsqlConnection? connection = null;
        // codeql[cs/missed-using-statement]: ownership moves into the returned lease, or the finally disposes the pin if open fails
        SecureConnectionDataSourceCache.Acquisition? acquisition = null;
        try
        {
            // Multiplexed logical connections need the source command channel for
            // their whole lease, so retain the pool pin until connection disposal.
            var source = _dataSourceCache.Acquire(_namedConnectionToUse, connectionString);
            acquisition = source;
            connection = await source.DataSource.OpenConnectionWithRetryAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            await SchemaSearchPath.ApplyAsync(connection, _schemaContext?.CurrentSchema, cancellationToken: cancellationToken).ConfigureAwait(false);

            _logSecureConnectionOpened(_logger, _namedConnectionToUse, null);
            DbConnectionTracking.Track(connection, _activeDbConnectionTracker);

            var lease = new SemaphoreReleasingConnection(connection, () => ReleaseOneSlot(slotAcquiredAt), acquisition);
            acquisition = null;
            return lease;
        }
        catch
        {
            // The connection never served any work, so release the slot without
            // feeding a failed-open duration into adaptive concurrency metrics.
            await CleanupFailedOpenAsync(connection, gateAcquired ? () => ReleaseOneSlot(0) : null).ConfigureAwait(false);
            throw;
        }
        finally
        {
            acquisition?.Dispose();
        }
    }

    public async Task<DirectHealthProbeLease> OpenHealthProbeConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_namedConnectionToUse))
        {
            return await OpenDefaultHealthProbeAsync(cancellationToken).ConfigureAwait(false);
        }

        string? connectionString;
        try
        {
            connectionString = await _secureResolver.ResolveConnectionStringAsync(
                _namedConnectionToUse, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (_allowFallbackToDefault)
        {
            _logSecureConnectionFallback(_logger, _namedConnectionToUse, ex);
            return await OpenDefaultHealthProbeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logSecureConnectionResolutionFailed(_logger, _namedConnectionToUse, ex);
            throw new ServiceUnavailableException("The configured secure database connection could not be resolved.");
        }

        return await OpenSecureHealthProbeAsync(connectionString, cancellationToken).ConfigureAwait(false);
    }

    private async Task<DirectHealthProbeLease> OpenDefaultHealthProbeAsync(CancellationToken cancellationToken)
    {
        if (_defaultProvider is IDirectHealthProbeConnectionProvider direct)
        {
            return await direct.OpenHealthProbeConnectionAsync(cancellationToken).ConfigureAwait(false);
        }

        var connection = await _defaultProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return new DirectHealthProbeLease(connection, OnProbeSucceeded: null);
    }

    private async Task<DirectHealthProbeLease> OpenSecureHealthProbeAsync(
        string connectionString,
        CancellationToken cancellationToken)
    {
        NpgsqlConnection? connection = null;
        // codeql[cs/missed-using-statement]: ownership moves into SemaphoreReleasingConnection, or finally disposes on failure
        SecureConnectionDataSourceCache.Acquisition? acquisition = null;
        try
        {
            var source = _dataSourceCache.Acquire(_namedConnectionToUse!, connectionString);
            acquisition = source;
            connection = await source.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
#pragma warning disable CA2000 // Ownership moves into the returned probe lease, which disposes the connection and its pool pin.
            var lease = new SemaphoreReleasingConnection(connection, static () => { }, acquisition);
#pragma warning restore CA2000
            acquisition = null;
            return new DirectHealthProbeLease(lease, () => ResiliencePolicies.ResetConnectionCircuitBreaker(source.DataSource));
        }
        catch
        {
            await CleanupFailedOpenAsync(connection, releaseSlot: null).ConfigureAwait(false);
            throw;
        }
        finally
        {
            acquisition?.Dispose();
        }
    }

    private static async ValueTask CleanupFailedOpenAsync(NpgsqlConnection? connection, Action? releaseSlot)
    {
        try
        {
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            releaseSlot?.Invoke();
        }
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

    public async Task<T> ExecuteWithDeadlockRetryAsync<T>(
        Func<Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        // Delegate to default provider for retry logic
        return await _defaultProvider.ExecuteWithDeadlockRetryAsync(operation, cancellationToken);
    }

    public async Task ExecuteWithDeadlockRetryAsync(
        Func<Task> operation,
        CancellationToken cancellationToken = default)
    {
        // Delegate to default provider for retry logic
        await _defaultProvider.ExecuteWithDeadlockRetryAsync(operation, cancellationToken);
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
}
