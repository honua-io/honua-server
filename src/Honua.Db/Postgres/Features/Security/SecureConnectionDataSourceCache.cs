// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Features.Security;

// Identifies the stored ciphertext a credential was unwrapped from, and when the key service was
// asked. The reuse window runs from the request, so waiting for the answer or for a connection
// slot afterwards never lengthens it.
internal readonly record struct UnwrapMark(string Stamp, UnwrapInstant RequestedAt);

// One moment on both clocks. The monotonic one ignores wall-clock corrections; the wall clock
// keeps counting while a suspended host (a frozen Lambda environment) stops the monotonic one.
internal readonly record struct UnwrapInstant(long Timestamp, DateTimeOffset WallClock);

internal sealed class SecureConnectionDataSourceCache : IDisposable, IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly Dictionary<(string Name, bool PreservePrimarySchema), CacheEntry> _dataSources = new();
    private readonly bool _schemaHeadersEnabled;
    private readonly ConnectionLimits _connectionLimits;
    private readonly string? _defaultSchema;
    private readonly bool _releaseSessionOnClose;
    private readonly Func<string, NpgsqlDataSource>? _createDataSource;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _idleLifetime;
    private readonly TimeSpan _unwrapReuse;
    private readonly ITimer _pruningTimer;
    private readonly ILogger<SecureConnectionDataSourceCache> _logger;
    private bool _disposed;

    private static readonly Action<ILogger, Exception?> _logRetiredPoolDisposalFailed =
        LoggerMessage.Define(LogLevel.Warning, new EventId(1, nameof(_logRetiredPoolDisposalFailed)),
            "Failed to dispose a retired secure connection pool");

    public SecureConnectionDataSourceCache(
        IConfiguration configuration,
        TimeProvider? timeProvider = null,
        ILogger<SecureConnectionDataSourceCache>? logger = null)
        : this(configuration, createDataSource: null, timeProvider, logger)
    {
    }

    internal SecureConnectionDataSourceCache(
        IConfiguration configuration,
        Func<string, NpgsqlDataSource>? createDataSource,
        TimeProvider? timeProvider = null,
        ILogger<SecureConnectionDataSourceCache>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        // Request-scoped schema mode covers per-test schema headers and tenant schema routing.
        _schemaHeadersEnabled = RequestScopedSchemaConfiguration.IsEnabled(configuration);
        _connectionLimits = PostgresDataSourceFactory.ResolveConnectionLimits(configuration);
        // Preserve the configured default schema so named secure connections get the
        // same search_path wiring as the default data source built in
        // ServiceCollectionExtensions.AddPostgreSqlServices — both call
        // PostgresDataSourceFactory.Create with this value, so the schema is applied via
        // the same RDS-Proxy-safe mechanism (physical-connection initializer SET, or the
        // libpq `options` startup parameter under multiplexing/schema-header modes).
        // Without this, background/service callers (where ISchemaContext.CurrentSchema
        // is null) fall back to the PostgreSQL default search_path and miss
        // schema-qualified tables.
        _defaultSchema = configuration["Database:Schema"];
        // Named and bound pools always SET their session settings per connection (see below).
        // Behind RDS Proxy that pins the proxy session, and a frozen Lambda never prunes its
        // pool, so on Lambda these pools are unpooled: each logical close ends the pinned
        // session.
        _releaseSessionOnClose = ControlPlaneEventHandlerHost.IsLambda(configuration);
        _createDataSource = createDataSource;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<SecureConnectionDataSourceCache>.Instance;
        _idleLifetime = TimeSpan.FromSeconds(Math.Max(1, _connectionLimits.ConnectionIdleLifetimeSeconds));
        _unwrapReuse = TimeSpan.FromSeconds(Math.Clamp(_connectionLimits.CredentialUnwrapReuseSeconds, 0, 60));
        var interval = TimeSpan.FromSeconds(Math.Max(1, _connectionLimits.ConnectionPruningIntervalSeconds));
        _pruningTimer = CreatePruningTimer(interval);
    }

    private ITimer CreatePruningTimer(TimeSpan interval)
    {
        if (ExecutionContext.IsFlowSuppressed())
        {
            return _timeProvider.CreateTimer(static state =>
                ((SecureConnectionDataSourceCache)state!).PruneIdlePools(), this, interval, interval);
        }

        // A singleton may first resolve inside a request. Its maintenance timer must
        // not retain that request's AsyncLocals/ExecutionContext for the host lifetime.
        using (ExecutionContext.SuppressFlow())
        {
            return _timeProvider.CreateTimer(static state =>
                ((SecureConnectionDataSourceCache)state!).PruneIdlePools(), this, interval, interval);
        }
    }

    public NpgsqlDataSource GetOrCreate(string connectionString)
        => GetOrCreate(connectionString, connectionString);

    public NpgsqlDataSource GetOrCreate(string connectionName, string connectionString)
    {
        ValidateArguments(connectionName, connectionString);
        CacheEntry entry;
        NpgsqlDataSource? retired;
        lock (_sync)
        {
            (entry, retired) = GetOrCreateEntry(connectionName, connectionString, preservePrimarySchema: true);
        }

        DisposeRetiredPool(retired);
        return entry.DataSource;
    }

    public Acquisition Acquire(string connectionName, string connectionString, bool preservePrimarySchema = true)
    {
        ValidateArguments(connectionName, connectionString);
        CacheEntry entry;
        NpgsqlDataSource? retired;
        lock (_sync)
        {
            (entry, retired) = GetOrCreateEntry(connectionName, connectionString, preservePrimarySchema);
            entry.Acquisitions++;
        }

        DisposeRetiredPool(retired);
        return new Acquisition(entry.DataSource, () => Release(entry));
    }

    // Opens a bound pool from a credential the key service unwrapped for this read, and
    // stamps the pool with the identity of the stored ciphertext that produced it.
    public Acquisition AcquireUnwrapped(string connectionName, string connectionString, UnwrapMark unwrap)
    {
        ValidateArguments(connectionName, connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(unwrap.Stamp);
        CacheEntry entry;
        NpgsqlDataSource? retired;
        lock (_sync)
        {
            (entry, retired) = GetOrCreateEntry(connectionName, connectionString, preservePrimarySchema: false);
            entry.UnwrapStamp = unwrap.Stamp;
            entry.UnwrappedAt = unwrap.RequestedAt;
            entry.Acquisitions++;
        }

        DisposeRetiredPool(retired);
        return new Acquisition(entry.DataSource, () => Release(entry));
    }

    // The clocks the reuse window is measured on. Reuse ends when either says the window is over.
    public UnwrapInstant UnwrapClock() => new(_timeProvider.GetTimestamp(), _timeProvider.GetUtcNow());

    // Returns the bound pool without its credential when the same stored ciphertext was
    // unwrapped within the reuse window. The stamp is a digest: no credential is compared or
    // kept here beyond the one the pool already holds.
    public Acquisition? TryAcquireUnwrapped(string connectionName, string unwrapStamp)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var now = _timeProvider.GetTimestamp();
            if (_unwrapReuse <= TimeSpan.Zero
                || !_dataSources.TryGetValue((connectionName, false), out var entry)
                || !string.Equals(entry.UnwrapStamp, unwrapStamp, StringComparison.Ordinal)
                || _timeProvider.GetElapsedTime(entry.UnwrappedAt.Timestamp, now) >= _unwrapReuse
                || _timeProvider.GetUtcNow() - entry.UnwrappedAt.WallClock >= _unwrapReuse)
            {
                return null;
            }

            entry.LastUsedTimestamp = now;
            entry.Acquisitions++;
            return new Acquisition(entry.DataSource, () => Release(entry));
        }
    }

    private static void ValidateArguments(string connectionName, string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionName))
        {
            throw new ArgumentException("Connection name cannot be null or empty.", nameof(connectionName));
        }

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("Connection string cannot be null or empty.", nameof(connectionString));
        }
    }

    // Caller holds _sync across lookup, construction, replacement and acquisition.
    private (CacheEntry Entry, NpgsqlDataSource? Retired) GetOrCreateEntry(
        string connectionName,
        string connectionString,
        bool preservePrimarySchema)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var key = (connectionName, preservePrimarySchema);
        _dataSources.TryGetValue(key, out var entry);
        if (entry != null && string.Equals(entry.ConnectionString, connectionString, StringComparison.Ordinal))
        {
            entry.LastUsedTimestamp = _timeProvider.GetTimestamp();
            return (entry, null);
        }

        // Construction opens no database connection. Build before replacing the
        // entry so a failed rotation preserves the old pool. Source-bound pools use
        // common limits/timeouts without inheriting the primary database's schema.
        // Named pools always apply the session settings per connection, even with
        // Database:SessionSettings:Mode=role-defaults: their role can differ from the
        // DefaultConnection role the startup check verifies.
#pragma warning disable CA2000 // Ownership moves into _dataSources[key]; retired pools are disposed via DisposeRetiredPool.
        var dataSource = _createDataSource?.Invoke(connectionString) ?? (preservePrimarySchema
            ? PostgresDataSourceFactory.Create(
                connectionString, _schemaHeadersEnabled, _connectionLimits, _defaultSchema,
                releaseSessionOnClose: _releaseSessionOnClose)
            : PostgresDataSourceFactory.CreateForBoundSource(
                connectionString, _connectionLimits, _releaseSessionOnClose));
#pragma warning restore CA2000
        var replacement = new CacheEntry(connectionString, dataSource, _timeProvider.GetTimestamp());
        _dataSources[key] = replacement;
        var retired = entry is not null ? Retire(entry) : null;
        return (replacement, retired);
    }

    private void Release(CacheEntry entry)
    {
        NpgsqlDataSource? toDispose = null;
        lock (_sync)
        {
            entry.Acquisitions--;
            entry.LastUsedTimestamp = _timeProvider.GetTimestamp();
            if (entry.Retired && entry.Acquisitions == 0)
            {
                toDispose = entry.DataSource;
            }
        }

        DisposeRetiredPool(toDispose);
    }

    private static NpgsqlDataSource? Retire(CacheEntry entry)
    {
        entry.Retired = true;
        return entry.Acquisitions == 0 ? entry.DataSource : null;
    }

    public void RetireConnection(Guid connectionId, string connectionName)
    {
        List<NpgsqlDataSource> retired = [];
        lock (_sync)
        {
            RemoveEntry((connectionName, true), retired);
            RemoveEntry(("bound-id:" + connectionId.ToString("D"), false), retired);
        }

        DisposeRetiredPools(retired);
    }

    private void RemoveEntry((string Name, bool PreservePrimarySchema) key, List<NpgsqlDataSource> retired)
    {
        if (_dataSources.Remove(key, out var entry))
        {
            entry.Retired = true;
            if (entry.Acquisitions == 0)
            {
                retired.Add(entry.DataSource);
            }
        }
    }

    private void PruneIdlePools()
    {
        List<NpgsqlDataSource> retired = [];
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            var now = _timeProvider.GetTimestamp();
            List<(string Name, bool PreservePrimarySchema)>? expired = null;
            foreach (var (key, entry) in _dataSources)
            {
                // Pins cover ongoing opens and the full logical connection lifetime.
                // Idle time starts when the last lease returns, not when it opened.
                if (entry.Acquisitions == 0 &&
                    _timeProvider.GetElapsedTime(entry.LastUsedTimestamp, now) >= _idleLifetime)
                {
                    (expired ??= []).Add(key);
                }
            }

            if (expired is not null)
            {
                foreach (var key in expired)
                {
                    RemoveEntry(key, retired);
                }
            }
        }

        // A sweep can retire many pools. Close them outside the shared lookup lock
        // so unrelated sources can continue acquiring connections during cleanup.
        DisposeRetiredPools(retired);
    }

    private void DisposeRetiredPools(List<NpgsqlDataSource> retired)
    {
        foreach (var source in retired)
        {
            DisposeRetiredPool(source);
        }
    }

    private void DisposeRetiredPool(NpgsqlDataSource? source)
    {
        if (source is null)
        {
            return;
        }

        try
        {
            source.Dispose();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Timer callbacks must not terminate the host, and one failed close
            // must not prevent the rest of a retired batch from being released.
            _logRetiredPoolDisposalFailed(_logger, exception);
        }
    }

    public void Dispose()
    {
        var retired = DetachForDisposal();
        if (retired is null)
        {
            return;
        }

        try
        {
            _pruningTimer.Dispose();
        }
        finally
        {
            DisposeRetiredPools(retired);
        }
    }

    public async ValueTask DisposeAsync()
    {
        var retired = DetachForDisposal();
        try
        {
            // No lookup lock is held while waiting for an active maintenance callback.
            await _pruningTimer.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (retired is not null)
            {
                DisposeRetiredPools(retired);
            }
        }
    }

    private List<NpgsqlDataSource>? DetachForDisposal()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return null;
            }

            _disposed = true;
            List<NpgsqlDataSource> retired = [];
            foreach (var entry in _dataSources.Values)
            {
                entry.Retired = true;
                if (entry.Acquisitions == 0)
                {
                    retired.Add(entry.DataSource);
                }
            }

            _dataSources.Clear();
            return retired;
        }
    }

    private sealed class CacheEntry(string connectionString, NpgsqlDataSource dataSource, long lastUsedTimestamp)
    {
        public string ConnectionString { get; } = connectionString;
        public NpgsqlDataSource DataSource { get; } = dataSource;
        public int Acquisitions { get; set; }
        public bool Retired { get; set; }
        public long LastUsedTimestamp { get; set; } = lastUsedTimestamp;
        public string? UnwrapStamp { get; set; }
        public UnwrapInstant UnwrappedAt { get; set; }
    }

    internal sealed class Acquisition(NpgsqlDataSource dataSource, Action release) : IDisposable
    {
        private Action? _release = release;

        public NpgsqlDataSource DataSource { get; } = dataSource;

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
