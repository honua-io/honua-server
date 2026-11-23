// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Db.Postgres.Features.FeatureStore.Internal;
using Microsoft.Extensions.Logging;
using Npgsql;
using CoreGeometryStorageType = Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed class FeatureCacheManager : IFeatureCacheManager
{
    private static readonly TimeSpan _layerSridCacheRetention = TimeSpan.FromHours(24);
    private const int MaxLayerSridCacheEntries = 10000;
    private const int MaxLayerSridExpiryScansPerCleanup = 512;
    private const int MaxLayerSridOverflowRemovalsPerCleanup = 256;

    // Cache state is static so it persists across scoped instances (FeatureCacheManager is registered
    // as scoped because it depends on scoped IAdoNetDatabaseConnectionProvider, but the cached values are
    // stable for the lifetime of the application).
    // All caches are keyed by schema identity to ensure correctness across multi-schema deployments.
    private static readonly ConcurrentDictionary<(string Identity, int LayerId), LayerSridCacheEntry> _layerSridCache = new();
    private static readonly SemaphoreSlim _geometryStorageInitLock = new(1, 1);
    private static readonly SemaphoreSlim _layerCatalogInitLock = new(1, 1);
    private static readonly ConcurrentDictionary<string, int> _geometryStorageTypeCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, int> _hasLayerCatalogCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> _layerCatalogTableCache = new(StringComparer.Ordinal);

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly ILogger<FeatureCacheManager> _logger;
    private readonly string? _tableSchema;
    private readonly string _cacheIdentity;
    private readonly string _layerCatalogSchema;
    private readonly string _layerCatalogTable;

    private static class PerformanceMetrics
    {
        private const int MaxMetricEntries = 500;

        private static readonly ConcurrentDictionary<string, long> _executionCounts = new();
        private static readonly ConcurrentDictionary<string, long> _totalExecutionTimeMs = new();
        private static readonly ConcurrentDictionary<string, long> _maxExecutionTimeMs = new();
        private static readonly ConcurrentDictionary<string, long> _totalResultCounts = new();

        private static readonly object _evictionLock = new();

        public static void RecordQueryExecution(string operationType, long executionTimeMs, int? resultCount = null)
        {
            if (_executionCounts.Count >= MaxMetricEntries && !_executionCounts.ContainsKey(operationType))
            {
                // Atomic eviction under lock to prevent concurrent threads from
                // observing partially-cleared state across the four dictionaries.
                lock (_evictionLock)
                {
                    if (_executionCounts.Count >= MaxMetricEntries)
                    {
                        _totalResultCounts.Clear();
                        _maxExecutionTimeMs.Clear();
                        _totalExecutionTimeMs.Clear();
                        _executionCounts.Clear();
                    }
                }
            }

            _executionCounts.AddOrUpdate(operationType, 1, (key, value) => value + 1);
            _totalExecutionTimeMs.AddOrUpdate(operationType, executionTimeMs, (key, value) => value + executionTimeMs);
            _maxExecutionTimeMs.AddOrUpdate(operationType, executionTimeMs, (key, value) => Math.Max(value, executionTimeMs));

            if (resultCount is { } resultCountValue)
            {
                // Capture as a non-nullable local so the AddOrUpdate closure (invoked later,
                // possibly on another thread) never re-reads the nullable parameter directly.
                _totalResultCounts.AddOrUpdate(operationType, resultCountValue, (key, value) => value + resultCountValue);
            }
        }

        public static Dictionary<string, DatabaseOperationMetricsSnapshot> GetStatistics()
        {
            var stats = new Dictionary<string, DatabaseOperationMetricsSnapshot>(StringComparer.OrdinalIgnoreCase);

            foreach (var (operationType, count) in _executionCounts)
            {
                var totalTime = _totalExecutionTimeMs.GetValueOrDefault(operationType, 0);
                var maxTime = _maxExecutionTimeMs.GetValueOrDefault(operationType, 0);

                stats[operationType] = new DatabaseOperationMetricsSnapshot
                {
                    Count = count,
                    TotalTimeMs = totalTime,
                    AvgTimeMs = count > 0 ? totalTime / (double)count : 0,
                    MaxTimeMs = maxTime
                };
            }

            return stats;
        }
    }

    public FeatureCacheManager(IAdoNetDatabaseConnectionProvider connectionProvider, ILogger<FeatureCacheManager> logger, string? schemaName = null)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _tableSchema = string.IsNullOrEmpty(schemaName) ? null : schemaName;
        _cacheIdentity = _tableSchema ?? string.Empty;
        _layerCatalogSchema = string.IsNullOrWhiteSpace(schemaName) ? "honua" : schemaName.Trim();
        var quotedSchema = global::Honua.Db.Postgres.Features.Infrastructure.SchemaSearchPath.ValidateAndQuote(_layerCatalogSchema);
        _layerCatalogTable = $"{quotedSchema}.\"layers\"";
    }

    public async Task<int?> GetLayerSridAsync(int layerId, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var cacheKey = (_cacheIdentity, layerId);

        // Check cache first
        if (_layerSridCache.TryGetValue(cacheKey, out var cachedEntry) &&
            !IsLayerSridCacheExpired(cachedEntry, now))
        {
            return cachedEntry.Srid;
        }

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);

        if (!await IsLayerCatalogAvailableAsync(connection, cancellationToken).ConfigureAwait(false))
        {
            _layerSridCache[cacheKey] = new LayerSridCacheEntry(null, now);
            CleanupCacheIfNeeded();
            return null;
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var catalogTable = _layerCatalogTableCache.GetValueOrDefault(_cacheIdentity, _layerCatalogTable);
            var sql = $"SELECT srid FROM {catalogTable} WHERE layer_id = $1";

            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue(layerId);

            var result = await command.ExecuteScalarAsync(cancellationToken);
            var srid = result is int sridValue ? sridValue : (int?)null;

            // Update cache
            _layerSridCache[cacheKey] = new LayerSridCacheEntry(srid, now);

            stopwatch.Stop();
            PerformanceMetrics.RecordQueryExecution("srid_lookup", stopwatch.ElapsedMilliseconds);

            // Cleanup cache if needed
            CleanupCacheIfNeeded();

            return srid;
        }
        catch (OperationCanceledException)
        {
            // Cancellation is not "no SRID": never cache a null for it and let the caller observe the
            // cancellation. Matches IsLayerCatalogAvailableInternalAsync, which also rethrows cancellation.
            stopwatch.Stop();
            throw;
        }
        catch (Exception ex)
        {
            // A failed lookup (transient/unknown DB error) is not the same as a layer with no SRID, and
            // the success path above is the only place a result is cached. Do NOT swallow-and-return-null
            // here: that would conflate failure with "no SRID" and (via the caller) risk caching a wrong
            // null for 24h. Record the error metric, log, and let the exception propagate so the caller
            // can retry rather than cache a bogus result.
            stopwatch.Stop();
            PerformanceMetrics.RecordQueryExecution("srid_lookup_error", stopwatch.ElapsedMilliseconds);
            MonitoredFeatureStoreLog.SridLookupFailed(_logger, layerId, ex);
            throw;
        }
    }

    public async Task<CoreGeometryStorageType> GetGeometryStorageTypeAsync(CancellationToken cancellationToken)
    {
        if (_geometryStorageTypeCache.TryGetValue(_cacheIdentity, out var cached))
        {
            return (CoreGeometryStorageType)cached;
        }

        await _geometryStorageInitLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_geometryStorageTypeCache.TryGetValue(_cacheIdentity, out cached))
            {
                return (CoreGeometryStorageType)cached;
            }

            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);

            // Unqualified features can resolve after current_schema() on the search path.
            // Inspect the relation the writer uses, not an empty leading namespace.
            const string sql = """
                SELECT data_type, udt_name
                FROM information_schema.columns
                WHERE table_schema = COALESCE(@schema, (
                    SELECT namespace.nspname
                    FROM pg_class relation
                    JOIN pg_namespace namespace ON namespace.oid = relation.relnamespace
                    WHERE relation.oid = to_regclass(@table)))
                  AND table_name = @table
                  AND column_name = @column
                """;

            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("schema", (object?)_tableSchema ?? DBNull.Value);
            command.Parameters.AddWithValue("table", "features");
            command.Parameters.AddWithValue("column", "geometry");

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);

            CoreGeometryStorageType result;
            if (await reader.ReadAsync(cancellationToken))
            {
                var dataTypeOrdinal = reader.GetOrdinal("data_type");
                var udtNameOrdinal = reader.GetOrdinal("udt_name");
                var dataType = reader.GetString(dataTypeOrdinal);
                var udtName = reader.GetString(udtNameOrdinal);
                result = ResolveGeometryStorageType(dataType, udtName);
            }
            else
            {
                result = CoreGeometryStorageType.Bytea; // Default fallback
            }

            _geometryStorageTypeCache[_cacheIdentity] = (int)result;
            return result;
        }
        finally
        {
            _geometryStorageInitLock.Release();
        }
    }

    public async Task<bool> IsLayerCatalogAvailableAsync(CancellationToken cancellationToken)
    {
        if (_hasLayerCatalogCache.TryGetValue(_cacheIdentity, out var cached))
        {
            return cached == 1;
        }

        await _layerCatalogInitLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_hasLayerCatalogCache.TryGetValue(_cacheIdentity, out cached))
            {
                return cached == 1;
            }

            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);

            return await IsLayerCatalogAvailableInternalAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _layerCatalogInitLock.Release();
        }
    }

    private async Task<bool> IsLayerCatalogAvailableAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (_hasLayerCatalogCache.TryGetValue(_cacheIdentity, out var cached))
        {
            return cached == 1;
        }

        await _layerCatalogInitLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_hasLayerCatalogCache.TryGetValue(_cacheIdentity, out cached))
            {
                return cached == 1;
            }

            return await IsLayerCatalogAvailableInternalAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _layerCatalogInitLock.Release();
        }
    }

    private async Task<bool> IsLayerCatalogAvailableInternalAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            // The configured schema holds the registry once it has been adopted there; feature tables in a
            // schema without its own registry keep reading the default honua catalog.
            const string sql = """
                SELECT table_schema
                FROM information_schema.tables
                WHERE table_name = 'layers'
                  AND table_schema IN (@schema, 'honua')
                ORDER BY table_schema = @schema DESC
                LIMIT 1
                """;

            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("schema", _layerCatalogSchema);

            var resolvedSchema = await command.ExecuteScalarAsync(cancellationToken) as string;
            var available = resolvedSchema is not null;
            if (available)
            {
                var quotedSchema = global::Honua.Db.Postgres.Features.Infrastructure.SchemaSearchPath.ValidateAndQuote(resolvedSchema!);
                _layerCatalogTableCache[_cacheIdentity] = $"{quotedSchema}.\"layers\"";
            }

            _hasLayerCatalogCache[_cacheIdentity] = available ? 1 : 0;

            return available;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentionally generic: this is a best-effort catalog probe. On failure, log and assume
            // "no layer catalog" rather than failing the caller — callers treat false as "fall back to
            // non-catalog behavior".
            MonitoredFeatureStoreLog.LayerCatalogCheckFailed(_logger, ex);
            return false;
        }
    }

    public void RecordQueryMetrics(string operationType, long executionTimeMs, int? resultCount = null)
    {
        PerformanceMetrics.RecordQueryExecution(operationType, executionTimeMs, resultCount);
    }

    public Dictionary<string, DatabaseOperationMetricsSnapshot> GetPerformanceStatistics()
    {
        return PerformanceMetrics.GetStatistics();
    }

    public void CleanupExpiredCacheEntries()
    {
        CleanupCacheIfNeeded();
    }

    public void InvalidateLayerCache(int layerId)
    {
        if (layerId <= 0)
        {
            return;
        }

        // Only remove the layer-scoped entry. The geometry-storage-type and layer-catalog-availability
        // caches are keyed by schema identity (not layerId) and reflect schema/DDL state, not per-layer
        // row state, so a single-layer invalidation must not clear them for the whole schema.
        _layerSridCache.TryRemove((_cacheIdentity, layerId), out _);
    }

    private static bool IsLayerSridCacheExpired(Internal.LayerSridCacheEntry entry, DateTimeOffset now)
    {
        return now - entry.CreatedAt > _layerSridCacheRetention;
    }

    private static void CleanupCacheIfNeeded()
    {
        var now = DateTimeOffset.UtcNow;
        var scannedEntries = 0;

        // Remove expired entries using a bounded scan so cleanup does not block on large caches.
        foreach (var (key, entry) in _layerSridCache)
        {
            if (scannedEntries++ >= MaxLayerSridExpiryScansPerCleanup)
            {
                break;
            }

            if (IsLayerSridCacheExpired(entry, now))
            {
                _layerSridCache.TryRemove(key, out _);
            }
        }

        // If the cache still exceeds the cap, trim a bounded number of entries. This cache is
        // advisory only, so bounded best-effort eviction is preferable to a full sort of the map.
        var overflow = _layerSridCache.Count - MaxLayerSridCacheEntries;
        if (overflow > 0)
        {
            var removalsRemaining = Math.Min(overflow, MaxLayerSridOverflowRemovalsPerCleanup);
            foreach (var (key, _) in _layerSridCache)
            {
                if (removalsRemaining == 0)
                {
                    break;
                }

                if (_layerSridCache.TryRemove(key, out _))
                {
                    removalsRemaining--;
                }
            }
        }
    }

    private static CoreGeometryStorageType ResolveGeometryStorageType(string dataType, string udtName)
    {
        return dataType.ToLowerInvariant() switch
        {
            "user-defined" when udtName.Equals("geometry", StringComparison.OrdinalIgnoreCase) => CoreGeometryStorageType.Geometry,
            "user-defined" when udtName.Equals("geography", StringComparison.OrdinalIgnoreCase) => CoreGeometryStorageType.Geography,
            "bytea" => CoreGeometryStorageType.Bytea,
            _ => CoreGeometryStorageType.Bytea
        };
    }
}
