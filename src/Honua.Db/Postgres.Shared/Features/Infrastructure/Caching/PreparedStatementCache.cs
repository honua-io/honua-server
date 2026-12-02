// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Db.Postgres.Features.Infrastructure.Caching;


internal sealed partial class PreparedStatementCache : IPreparedStatementCacheStatisticsProvider, IDisposable
{
    private readonly QueryCacheOptions _options;
    private readonly ILogger<PreparedStatementCache> _logger;
    private readonly ConcurrentDictionary<StatementHash, StatementMetrics> _executionCounts = new();
    private readonly ConcurrentDictionary<(int ConnectionId, StatementHash StatementHash), CachedStatement> _cache = new();
    private readonly ConcurrentDictionary<int, int> _connectionCounts = new();
    private readonly ConcurrentDictionary<int, ConcurrentDictionary<StatementHash, byte>> _connectionStatements = new();
    // Tracks which connection IDs already have a StateChange subscription so we only subscribe once.
    private readonly ConcurrentDictionary<int, byte> _subscribedConnections = new();
    private readonly ConcurrentDictionary<string, ConnectionPreparePolicy> _connectionPolicies = new(StringComparer.Ordinal);
    private readonly Timer _cleanupTimer;
    private long _planInvalidationHeals;
    private volatile bool _disposed;

    private enum ConnectionPreparePolicy
    {
        Unsupported = 0,
        SupportedResetOnClose = 1,
        SupportedRetainOnClose = 2
    }

    public sealed class StatementMetrics
    {
        private int _executionCount;
        private long _totalExecutionTimeMs;
        private long _minExecutionTimeMs = long.MaxValue;
        private long _maxExecutionTimeMs;

        public int ExecutionCount
        {
            get => Volatile.Read(ref _executionCount);
            set => Volatile.Write(ref _executionCount, value);
        }

        public double AverageExecutionTimeMs
        {
            get
            {
                var count = ExecutionCount;
                return count > 0 ? (double)_totalExecutionTimeMs / count : 0;
            }
        }

        public long MinExecutionTimeMs => _minExecutionTimeMs == long.MaxValue ? 0 : _minExecutionTimeMs;
        public long MaxExecutionTimeMs => _maxExecutionTimeMs;

        // Parameter distribution tracking for adaptive optimization
        public ConcurrentDictionary<string, ParameterDistribution> ParameterDistributions { get; } = new();

        // Query complexity scoring
        public QueryComplexityScore ComplexityScore { get; set; } = new();

        public void IncrementExecutionCount() => Interlocked.Increment(ref _executionCount);

        public void RecordExecutionTime(long executionTimeMs)
        {
            Interlocked.Add(ref _totalExecutionTimeMs, executionTimeMs);

            // Update min/max using atomic operations
            long currentMin, currentMax;
            do
            {
                currentMin = _minExecutionTimeMs;
            } while (executionTimeMs < currentMin && Interlocked.CompareExchange(ref _minExecutionTimeMs, executionTimeMs, currentMin) != currentMin);

            do
            {
                currentMax = _maxExecutionTimeMs;
            } while (executionTimeMs > currentMax && Interlocked.CompareExchange(ref _maxExecutionTimeMs, executionTimeMs, currentMax) != currentMax);
        }

        public DateTime FirstSeen { get; init; } = DateTime.UtcNow;
        public DateTime LastUsed { get; set; } = DateTime.UtcNow;
    }

    public sealed class ParameterDistribution
    {
        private const int MaxTrackedValues = 100;
        private long _totalValues;
        private readonly ConcurrentDictionary<string, long> _valueFrequency = new();

        public void RecordValue(object? value)
        {
            Interlocked.Increment(ref _totalValues);
            // Cap distinct tracked values to prevent unbounded growth for high-cardinality
            // parameters (bounding boxes, object IDs, timestamps, etc.).
            if (_valueFrequency.Count >= MaxTrackedValues)
            {
                return;
            }

            var key = value?.ToString() ?? "<null>";
            _valueFrequency.AddOrUpdate(key, 1, (_, count) => count + 1);
        }
    }

    public sealed class QueryComplexityScore
    {
        public int JoinCount { get; set; }
        public int SubqueryCount { get; set; }
        public int AggregateCount { get; set; }
        public bool HasGeospatialOperations { get; set; }
        public bool HasWindowFunctions { get; set; }
        public int EstimatedCost { get; set; }

        public int GetComplexityScore()
        {
            var score = JoinCount * 2 + SubqueryCount * 3 + AggregateCount;
            if (HasGeospatialOperations) score += 5;
            if (HasWindowFunctions) score += 4;
            return score + (EstimatedCost / 100);
        }
    }

    public sealed class CachedStatement : IDisposable
    {
        private readonly object _syncLock = new();
        private bool _disposed;
        private int _hitCount;
        private long _totalExecutionTimeMs;

        public required string StatementName { get; init; }
        public required NpgsqlCommand Command { get; init; }
        public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
        public DateTime LastUsed { get; set; } = DateTime.UtcNow;
        public int HitCount
        {
            get => Volatile.Read(ref _hitCount);
            set => Volatile.Write(ref _hitCount, value);
        }

        // Performance tracking for cached statements
        public double AverageExecutionTimeMs
        {
            get
            {
                var hits = HitCount;
                return hits > 0 ? (double)_totalExecutionTimeMs / hits : 0;
            }
        }

        // Query plan stability scoring
        public double PlanStabilityScore { get; set; } = 1.0;
        public string? LastExplainPlan { get; set; }
        public int PlanChangeCount { get; set; }

        public void IncrementHitCount() => Interlocked.Increment(ref _hitCount);

        public void RecordExecutionTime(long executionTimeMs)
        {
            Interlocked.Add(ref _totalExecutionTimeMs, executionTimeMs);
        }

        public double GetPriorityScore()
        {
            var age = DateTime.UtcNow - CreatedAt;
            var recentUsage = Math.Max(1, (DateTime.UtcNow - LastUsed).TotalMinutes);
            var hitRate = HitCount / Math.Max(1, age.TotalHours);
            var performanceScore = AverageExecutionTimeMs > 0 ? 1000 / AverageExecutionTimeMs : 1;

            // Higher score = higher priority to keep
            return (hitRate * performanceScore * PlanStabilityScore) / Math.Log10(recentUsage + 1);
        }

        public NpgsqlCommand? TryCloneCommand(NpgsqlConnection connection)
        {
            lock (_syncLock)
            {
                if (_disposed)
                {
                    return null;
                }

                return CloneCommand(Command, connection);
            }
        }

        public void Dispose()
        {
            lock (_syncLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                Command.Dispose();
            }
        }
    }

    public PreparedStatementCache(IOptions<QueryCacheOptions> options, ILogger<PreparedStatementCache> logger)
    {
        _options = options.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        // Start background cleanup timer
        _cleanupTimer = new Timer(CleanupExpiredStatements, null,
            TimeSpan.FromMinutes(_options.CleanupIntervalMinutes),
            TimeSpan.FromMinutes(_options.CleanupIntervalMinutes));
    }

    public Task<NpgsqlCommand?> GetOrCreatePreparedCommandAsync(
        NpgsqlConnection connection,
        string sql,
        CancellationToken cancellationToken = default)
    {
        return GetOrCreatePreparedCommandAsync(connection, sql, configureParameters: null, cancellationToken);
    }

    public async Task<NpgsqlCommand?> GetOrCreatePreparedCommandAsync(
        NpgsqlConnection connection,
        string sql,
        Action<NpgsqlCommand>? configureParameters,
        CancellationToken cancellationToken = default)
    {
        if (!_options.EnableAutomaticCaching || string.IsNullOrEmpty(sql))
            return null;

        if (!PostgresSqlSafety.IsReadOnlySingleStatement(sql))
            return null;

        if (!IsPreparationSupported(connection))
            return null;

        if (configureParameters == null && sql.Contains('$', StringComparison.Ordinal))
            return null;

        var statementHash = StatementHash.Compute(sql);
        var connectionId = GetConnectionId(connection);
        var cacheKey = (connectionId, statementHash);

        // Update execution metrics via TryGetValue fast path to avoid closure allocation on hits
        if (!_executionCounts.TryGetValue(statementHash, out var metrics))
        {
            metrics = _executionCounts.GetOrAdd(statementHash, static (_, querySql) => new StatementMetrics
            {
                ExecutionCount = 0,
                LastUsed = DateTime.UtcNow,
                ComplexityScore = AnalyzeQueryComplexity(querySql)
            }, sql);
        }

        metrics.IncrementExecutionCount();
        metrics.LastUsed = DateTime.UtcNow;

        // Check if we have a cached prepared statement
        if (_cache.TryGetValue(cacheKey, out var cached))
        {
            cached.LastUsed = DateTime.UtcNow;
            cached.IncrementHitCount();

            if (_options.EnablePerformanceLogging && _logger.IsEnabled(LogLevel.Debug))
            {
                var hitHex = statementHash.ToHexString();
                PreparedStatementCacheLog.CacheHit(_logger, hitHex);
            }

            // Pass metrics so configureParameters is invoked exactly once and parameter
            // distributions are recorded from the same invocation that applies values.
            var cachedClone = await TryCreatePreparedExecutionCommandAsync(
                new PreparedCommandCloneRequest
                {
                    CachedStatement = cached,
                    Connection = connection,
                    ConfigureParameters = configureParameters,
                    Metrics = metrics,
                    Operation = "prepare_cache_hit"
                },
                cancellationToken).ConfigureAwait(false);

            if (cachedClone != null)
            {
                return cachedClone;
            }

            RemoveAndDisposeCachedStatement(cacheKey, cached);

            return null;
        }

        // Intelligent caching decision based on complexity and execution patterns
        var shouldCache = ShouldCacheStatement(metrics, statementHash);
        if (shouldCache)
        {
            var statementHex = statementHash.ToHexString();
            try
            {
                var (executionCommand, templateCommand) = await CreatePreparedExecutionAndTemplateAsync(
                    connection,
                    sql,
                    configureParameters,
                    metrics,
                    cancellationToken).ConfigureAwait(false);

                if (GetConnectionCacheCount(connectionId) >= _options.MaxCachedStatements)
                {
                    EvictLowestPriorityStatement(connectionId); // Use priority-based eviction
                }

                var cachedStatement = new CachedStatement
                {
                    StatementName = $"stmt_{statementHex}",
                    Command = templateCommand
                };

                var added = TryAddCachedStatement(cacheKey, cachedStatement, connection);
                if (added && _options.EnablePerformanceLogging)
                {
                    PreparedStatementCacheLog.CreatedStatement(_logger, statementHex);
                }
                else if (!added)
                {
                    cachedStatement.Dispose();
                }

                return executionCommand;
            }
            // Intentionally generic: statement preparation is a best-effort optimization; on
            // failure, log and fall back to unprepared execution rather than failing the
            // caller's query.
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                PreparedStatementCacheLog.PrepareFailed(_logger, statementHex, ex);
                return null;
            }
        }

        if (_options.EnablePerformanceLogging && _logger.IsEnabled(LogLevel.Debug))
        {
            var missHex = statementHash.ToHexString();
            PreparedStatementCacheLog.CacheMiss(_logger, missHex, metrics.ExecutionCount);
        }

        return null;
    }

    public Task<NpgsqlCommand?> PreparePriorityStatementAsync(
        NpgsqlConnection connection,
        string sql,
        string statementName,
        CancellationToken cancellationToken = default)
    {
        return PreparePriorityStatementAsync(connection, sql, statementName, configureParameters: null, cancellationToken);
    }

    public async Task<NpgsqlCommand?> PreparePriorityStatementAsync(
        NpgsqlConnection connection,
        string sql,
        string statementName,
        Action<NpgsqlCommand>? configureParameters,
        CancellationToken cancellationToken = default)
    {
        if (!IsPreparationSupported(connection))
        {
            return null;
        }

        if (!PostgresSqlSafety.IsReadOnlySingleStatement(sql))
        {
            return null;
        }

        if (configureParameters == null && sql.Contains('$', StringComparison.Ordinal))
        {
            return null;
        }

        var connectionId = GetConnectionId(connection);
        var statementHash = StatementHash.Compute(sql);
        var cacheKey = (connectionId, statementHash);

        // Check if already cached
        if (_cache.TryGetValue(cacheKey, out var existing))
        {
            existing.LastUsed = DateTime.UtcNow;
            existing.IncrementHitCount();
            var cachedClone = await TryCreatePreparedExecutionCommandAsync(
                new PreparedCommandCloneRequest
                {
                    CachedStatement = existing,
                    Connection = connection,
                    ConfigureParameters = configureParameters,
                    Operation = "prepare_priority_hit"
                },
                cancellationToken).ConfigureAwait(false);

            if (cachedClone != null)
            {
                return cachedClone;
            }

            RemoveAndDisposeCachedStatement(cacheKey, existing);

            return null;
        }

        // Create prepared statement once; keep an unprepared template in the cache.
        var (executionCommand, templateCommand) = await CreatePreparedExecutionAndTemplateAsync(
            connection,
            sql,
            configureParameters,
            metrics: null,
            cancellationToken).ConfigureAwait(false);

        var cached = new CachedStatement
        {
            StatementName = statementName,
            Command = templateCommand
        };

        if (GetConnectionCacheCount(connectionId) >= _options.MaxCachedStatements)
        {
            EvictLeastRecentlyUsed(connectionId);
        }

        var added = TryAddCachedStatement(cacheKey, cached, connection);
        if (!added)
        {
            cached.Dispose();
            return executionCommand;
        }

        PreparedStatementCacheLog.PriorityStatementPrepared(_logger, statementName);
        return executionCommand;
    }

    public PreparedStatementCacheStatistics GetStatistics()
    {
        var totalHits = 0;
        foreach (var entry in _cache)
        {
            totalHits += entry.Value.HitCount;
        }

        var totalCachedEligibleExecutions = 0;
        foreach (var entry in _executionCounts)
        {
            if (entry.Value.ExecutionCount >= _options.MinExecutionsForCaching)
            {
                totalCachedEligibleExecutions += entry.Value.ExecutionCount;
            }
        }

        return new PreparedStatementCacheStatistics
        {
            TotalStatements = _executionCounts.Count,
            CacheHits = totalHits,
            CacheMisses = Math.Max(0, totalCachedEligibleExecutions - totalHits),
            PreparedStatements = _cache.Count,
            PlanInvalidationHeals = Volatile.Read(ref _planInvalidationHeals)
        };
    }

    internal void RecordPlanInvalidationHeal()
        => Interlocked.Increment(ref _planInvalidationHeals);

    private sealed record PreparedCommandCloneRequest
    {
        public required CachedStatement CachedStatement { get; init; }
        public required NpgsqlConnection Connection { get; init; }
        public Action<NpgsqlCommand>? ConfigureParameters { get; init; }
        public StatementMetrics? Metrics { get; init; }
        public required string Operation { get; init; }
    }

    private async Task<NpgsqlCommand?> TryCreatePreparedExecutionCommandAsync(
        PreparedCommandCloneRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await CreatePreparedExecutionCommandAsync(
                request.CachedStatement,
                request.Connection,
                request.ConfigureParameters,
                request.Metrics,
                cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (PostgresCachedPlanHealer.IsCachedPlanInvalidation(ex) &&
                                           !cancellationToken.IsCancellationRequested &&
                                           request.Connection.State == System.Data.ConnectionState.Open)
        {
            var healContext = new CachedPlanHealContext(this, _logger);
            PostgresCachedPlanHealer.HealConnection(request.Connection, healContext, request.Operation);
            PostgresCachedPlanHealer.RecordHealOutcome(request.Operation, "healed");
            return null;
        }
    }

    public void ClearConnectionCache(NpgsqlConnection connection)
    {
        ClearConnectionCache(GetConnectionId(connection));
    }

    private bool IsPreparationSupported(NpgsqlConnection connection)
        => ResolveConnectionPolicy(connection) != ConnectionPreparePolicy.Unsupported;

    private ConnectionPreparePolicy ResolveConnectionPolicy(NpgsqlConnection connection)
    {
        var connectionString = connection.ConnectionString ?? string.Empty;
        if (_connectionPolicies.TryGetValue(connectionString, out var policy))
        {
            return policy;
        }

        try
        {
            var builder = new NpgsqlConnectionStringBuilder(connectionString);
            // Yield to Npgsql's native per-physical-connection auto-prepare LRU when enabled.
            if (builder.Multiplexing || builder.MaxAutoPrepare != 0)
            {
                policy = ConnectionPreparePolicy.Unsupported;
            }
            else
            {
                policy = builder.Pooling && builder.NoResetOnClose
                    ? ConnectionPreparePolicy.SupportedRetainOnClose
                    : ConnectionPreparePolicy.SupportedResetOnClose;
            }
        }
        // Intentionally generic: a malformed/unparseable connection string defaults to
        // "unsupported" so callers safely fall back to unprepared execution, but it is logged
        // since this otherwise hides a real config problem.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            PreparedStatementCacheLog.PreparationSupportDetectionFailed(_logger, ex);
            policy = ConnectionPreparePolicy.Unsupported;
        }

        _connectionPolicies.TryAdd(connectionString, policy);
        return policy;
    }

    private static async Task<(NpgsqlCommand ExecutionCommand, NpgsqlCommand TemplateCommand)> CreatePreparedExecutionAndTemplateAsync(
        NpgsqlConnection connection,
        string sql,
        Action<NpgsqlCommand>? configureParameters,
        StatementMetrics? metrics,
        CancellationToken cancellationToken)
    {
        var executionCommand = PostgresSqlSafety.CreateReadCommand(connection, sql);
        try
        {
            if (configureParameters != null)
            {
                ConfigureAndTrackParameters(executionCommand, configureParameters, metrics);
            }

            await executionCommand.PrepareAsync(cancellationToken).ConfigureAwait(false);
            var templateCommand = CloneCommand(executionCommand, connection);
            return (executionCommand, templateCommand);
        }
        catch
        {
            await executionCommand.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static NpgsqlCommand CloneCommand(NpgsqlCommand original, NpgsqlConnection connection)
    {
        var cloned = PostgresSqlSafety.CreateReadCommand(connection, original.CommandText);
        cloned.CommandType = original.CommandType;
        cloned.CommandTimeout = original.CommandTimeout;

        // Clone parameters structure but not values (will be set by caller)
        foreach (NpgsqlParameter param in original.Parameters)
        {
            cloned.Parameters.Add(CloneParameter(param, includeValue: false));
        }

        return cloned;
    }

    private static NpgsqlParameter CloneParameter(NpgsqlParameter original, bool includeValue)
    {
        var cloned = new NpgsqlParameter
        {
            ParameterName = original.ParameterName,
            NpgsqlDbType = original.NpgsqlDbType,
            DbType = original.DbType,
            Direction = original.Direction,
            Size = original.Size,
            Precision = original.Precision,
            Scale = original.Scale
        };

        if (includeValue)
        {
            cloned.Value = original.Value;
        }

        return cloned;
    }

    internal static async Task<NpgsqlCommand?> CreatePreparedExecutionCommandAsync(
        CachedStatement cachedStatement,
        NpgsqlConnection connection,
        Action<NpgsqlCommand>? configureParameters,
        StatementMetrics? metrics,
        CancellationToken cancellationToken)
    {
        var cloned = cachedStatement.TryCloneCommand(connection);
        try
        {
            if (cloned is null)
            {
                return null;
            }

            if (configureParameters != null)
            {
                ConfigureAndTrackParameters(cloned, configureParameters, metrics);
            }

            await cloned.PrepareAsync(cancellationToken).ConfigureAwait(false);
            var ready = cloned;
            cloned = null;
            return ready;
        }
        finally
        {
            cloned?.Dispose();
        }
    }

    private int GetConnectionCacheCount(int connectionId)
        => _connectionCounts.TryGetValue(connectionId, out var count) ? count : 0;

    private bool TryAddCachedStatement(
        (int ConnectionId, StatementHash StatementHash) cacheKey,
        CachedStatement cachedStatement,
        NpgsqlConnection connection)
    {
        if (_cache.TryAdd(cacheKey, cachedStatement))
        {
            TrackConnectionStatement(cacheKey);
            _connectionCounts.AddOrUpdate(cacheKey.ConnectionId, 1, static (_, count) => count + 1);
            SubscribeToConnectionClose(connection, cacheKey.ConnectionId);
            return true;
        }

        return false;
    }

    private void SubscribeToConnectionClose(NpgsqlConnection connection, int connectionId)
    {
        if (!_subscribedConnections.TryAdd(connectionId, 0))
        {
            return;
        }

        var retainsAcrossPoolReturn = ResolveConnectionPolicy(connection) == ConnectionPreparePolicy.SupportedRetainOnClose;

        void OnStateChange(object? sender, System.Data.StateChangeEventArgs e)
        {
            if (e.CurrentState is System.Data.ConnectionState.Closed or System.Data.ConnectionState.Broken)
            {
                connection.StateChange -= OnStateChange;
                _subscribedConnections.TryRemove(connectionId, out _);
                if (e.CurrentState == System.Data.ConnectionState.Broken || !retainsAcrossPoolReturn)
                {
                    ClearConnectionCache(connectionId);
                }
            }
        }

        connection.StateChange += OnStateChange;
    }

    private void ClearConnectionCache(int connectionId)
    {
        if (!_connectionStatements.TryRemove(connectionId, out var statementHashes))
        {
            return;
        }

        var removedCount = 0;
        foreach (var entry in statementHashes)
        {
            if (TryRemoveAndDisposeCachedStatement((connectionId, entry.Key), out _))
            {
                removedCount++;
            }
        }

        if (removedCount > 0)
        {
            PreparedStatementCacheLog.ConnectionCacheCleared(_logger, removedCount, connectionId);
        }
    }

    private void RemoveAndDisposeCachedStatement(
        (int ConnectionId, StatementHash StatementHash) cacheKey,
        CachedStatement expected)
    {
        if (_cache.TryRemove(KeyValuePair.Create(cacheKey, expected)))
        {
            UntrackConnectionStatement(cacheKey);
            DecrementConnectionCount(cacheKey.ConnectionId);
            expected.Dispose();
        }
    }

    private bool TryRemoveAndDisposeCachedStatement(
        (int ConnectionId, StatementHash StatementHash) cacheKey,
        out string? statementName)
    {
        if (_cache.TryRemove(cacheKey, out var removed))
        {
            UntrackConnectionStatement(cacheKey);
            DecrementConnectionCount(cacheKey.ConnectionId);
            statementName = removed.StatementName;
            removed.Dispose();
            return true;
        }

        statementName = null;
        return false;
    }

    private void TrackConnectionStatement((int ConnectionId, StatementHash StatementHash) cacheKey)
    {
        var hashes = _connectionStatements.GetOrAdd(
            cacheKey.ConnectionId,
            static _ => new ConcurrentDictionary<StatementHash, byte>());
        hashes.TryAdd(cacheKey.StatementHash, 0);
    }

    private void UntrackConnectionStatement((int ConnectionId, StatementHash StatementHash) cacheKey)
    {
        if (_connectionStatements.TryGetValue(cacheKey.ConnectionId, out var hashes))
        {
            hashes.TryRemove(cacheKey.StatementHash, out _);
        }
    }

    private void DecrementConnectionCount(int connectionId)
    {
        var updated = _connectionCounts.AddOrUpdate(connectionId, 0, static (_, count) => Math.Max(0, count - 1));
        if (updated == 0)
        {
            _connectionCounts.TryRemove(KeyValuePair.Create(connectionId, 0));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetConnectionId(NpgsqlConnection connection)
    {
        try
        {
            return connection.ProcessID;
        }
        catch (InvalidOperationException)
        {
            return RuntimeHelpers.GetHashCode(connection);
        }
    }

    private static QueryComplexityScore AnalyzeQueryComplexity(string sql)
    {
        var score = new QueryComplexityScore();
        var sqlLower = sql.ToLowerInvariant();

        // Count joins
        score.JoinCount = CountOccurrences(sqlLower, "join");

        // Count subqueries
        score.SubqueryCount = CountOccurrences(sqlLower, "(select") + CountOccurrences(sqlLower, "exists(");

        // Count aggregates
        score.AggregateCount = CountOccurrences(sqlLower, "group by") + CountOccurrences(sqlLower, "having") +
                              CountOccurrences(sqlLower, "count(") + CountOccurrences(sqlLower, "sum(") +
                              CountOccurrences(sqlLower, "avg(") + CountOccurrences(sqlLower, "max(") + CountOccurrences(sqlLower, "min(");

        // Check for geospatial operations
        score.HasGeospatialOperations = sqlLower.Contains("st_") || sqlLower.Contains("geometry") || sqlLower.Contains("geography");

        // Check for window functions
        score.HasWindowFunctions = sqlLower.Contains("over(") || sqlLower.Contains("partition by") || sqlLower.Contains("row_number()");

        return score;
    }

    private static void RecordParameterDistributions(StatementMetrics metrics, NpgsqlCommand configured)
    {
        foreach (NpgsqlParameter param in configured.Parameters)
        {
            var paramName = param.ParameterName ?? string.Empty;
            var distribution = metrics.ParameterDistributions.GetOrAdd(paramName, _ => new ParameterDistribution());
            distribution.RecordValue(param.Value);
        }
    }

    private bool ShouldCacheStatement(StatementMetrics metrics, StatementHash statementHash)
    {
        // Always cache if execution count threshold is met (traditional approach)
        if (metrics.ExecutionCount >= _options.MinExecutionsForCaching)
            return true;

        var complexityScore = metrics.ComplexityScore.GetComplexityScore();

        // Early caching for high-complexity queries with lower execution threshold
        if (complexityScore >= 10 && metrics.ExecutionCount >= Math.Max(1, _options.MinExecutionsForCaching / 2))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                var statementHex = statementHash.ToHexString();
                PreparedStatementCacheLog.EarlyCachingTriggered(_logger, statementHex, complexityScore);
            }
            return true;
        }

        // Cache geospatial queries earlier due to high cost
        if (metrics.ComplexityScore.HasGeospatialOperations && metrics.ExecutionCount >= 2)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                var statementHex = statementHash.ToHexString();
                PreparedStatementCacheLog.GeospatialCachingTriggered(_logger, statementHex);
            }
            return true;
        }

        // Predictive caching for queries with consistent performance patterns
        if (metrics.ExecutionCount >= 3 && metrics.AverageExecutionTimeMs > 50 && IsConsistentPerformance(metrics))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                var statementHex = statementHash.ToHexString();
                PreparedStatementCacheLog.PredictiveCachingTriggered(_logger, statementHex, metrics.AverageExecutionTimeMs);
            }
            return true;
        }

        return false;
    }

    private static bool IsConsistentPerformance(StatementMetrics metrics)
    {
        if (metrics.ExecutionCount < 3)
            return false;

        var avgTime = metrics.AverageExecutionTimeMs;
        var minTime = metrics.MinExecutionTimeMs;
        var maxTime = metrics.MaxExecutionTimeMs;

        // Consider performance consistent if variance is low
        var variance = (maxTime - minTime) / Math.Max(1, avgTime);
        return variance < 0.5; // Less than 50% variance
    }

    private void EvictLowestPriorityStatement(int connectionId)
    {
        var connectionEntries = _cache
            .Where(kvp => kvp.Key.ConnectionId == connectionId)
            .ToArray();

        if (connectionEntries.Length == 0)
            return;

        // Find statement with lowest priority score
        var lowestPriorityEntry = connectionEntries.MinBy(kvp => kvp.Value.GetPriorityScore());

        if (TryRemoveAndDisposeCachedStatement(lowestPriorityEntry.Key, out var statementName) && statementName != null)
        {
            if (_options.EnablePerformanceLogging)
            {
                PreparedStatementCacheLog.EvictedStatement(_logger, statementName);
            }
        }
    }

    private void EvictLeastRecentlyUsed(int connectionId)
    {
        var connectionEntries = _cache
            .Where(kvp => kvp.Key.ConnectionId == connectionId)
            .ToArray();

        if (connectionEntries.Length == 0)
            return;

        var lruEntry = connectionEntries.MinBy(kvp => kvp.Value.LastUsed);

        if (TryRemoveAndDisposeCachedStatement(lruEntry.Key, out var statementName) && statementName != null)
        {
            if (_options.EnablePerformanceLogging)
            {
                PreparedStatementCacheLog.EvictedStatement(_logger, statementName);
            }
        }
    }

    private static int CountOccurrences(string text, string pattern)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(pattern, index, StringComparison.OrdinalIgnoreCase)) != -1)
        {
            count++;
            index += pattern.Length;
        }
        return count;
    }

    private void CleanupExpiredStatements(object? state)
    {
        if (_disposed)
            return;

        try
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-_options.StatementLifetimeMinutes);
            var expiredKeys = _cache
                .Where(kvp => kvp.Value.CreatedAt < cutoff)
                .Select(kvp => kvp.Key)
                .ToList();

            var expiredKeyIndex = 0;
            while (expiredKeyIndex < expiredKeys.Count)
            {
                TryRemoveAndDisposeCachedStatement(expiredKeys[expiredKeyIndex], out _);
                expiredKeyIndex++;
            }

            // Also cleanup execution metrics for old statements
            var oldMetrics = _executionCounts
                .Where(kvp => kvp.Value.LastUsed < cutoff)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var key in oldMetrics)
            {
                _executionCounts.TryRemove(key, out _);
            }

            if (expiredKeys.Count > 0 || oldMetrics.Count > 0)
            {
                PreparedStatementCacheLog.CleanupCompleted(_logger, expiredKeys.Count, oldMetrics.Count);
            }
        }
        // Intentionally generic: this runs on a background timer callback with no caller to
        // observe a thrown exception; logging and continuing preserves the next scheduled
        // cleanup tick.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            PreparedStatementCacheLog.CleanupFailed(_logger, ex);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _cleanupTimer?.Dispose();

        // Dispose all cached statements
        foreach (var entry in _cache)
        {
            entry.Value.Dispose();
        }

        _cache.Clear();
        _executionCounts.Clear();
        _connectionCounts.Clear();
        _connectionStatements.Clear();
        _subscribedConnections.Clear();
        _connectionPolicies.Clear();
    }
}

internal static partial class PreparedStatementCacheLog
{
    [LoggerMessage(
        EventId = 8701,
        Level = LogLevel.Debug,
        Message = "Cache HIT for statement: {StatementHash}")]
    public static partial void CacheHit(ILogger logger, string statementHash);

    [LoggerMessage(
        EventId = 8702,
        Level = LogLevel.Debug,
        Message = "Created and cached prepared statement: {StatementHash}")]
    public static partial void CreatedStatement(ILogger logger, string statementHash);

    [LoggerMessage(
        EventId = 8703,
        Level = LogLevel.Warning,
        Message = "Failed to create prepared statement for: {StatementHash}")]
    public static partial void PrepareFailed(ILogger logger, string statementHash, Exception exception);

    [LoggerMessage(
        EventId = 8704,
        Level = LogLevel.Debug,
        Message = "Cache MISS for statement: {StatementHash} (executions: {Count})")]
    public static partial void CacheMiss(ILogger logger, string statementHash, int count);

    [LoggerMessage(
        EventId = 8705,
        Level = LogLevel.Information,
        Message = "Prepared priority statement: {StatementName}")]
    public static partial void PriorityStatementPrepared(ILogger logger, string statementName);

    [LoggerMessage(
        EventId = 8706,
        Level = LogLevel.Debug,
        Message = "Cleared {Count} cached statements for connection {ConnectionId}")]
    public static partial void ConnectionCacheCleared(ILogger logger, int count, int connectionId);

    [LoggerMessage(
        EventId = 8707,
        Level = LogLevel.Debug,
        Message = "Evicted LRU statement: {StatementName}")]
    public static partial void EvictedStatement(ILogger logger, string statementName);

    [LoggerMessage(
        EventId = 8708,
        Level = LogLevel.Debug,
        Message = "Cleaned up {StatementCount} expired statements and {MetricCount} old metrics")]
    public static partial void CleanupCompleted(ILogger logger, int statementCount, int metricCount);

    [LoggerMessage(
        EventId = 8709,
        Level = LogLevel.Error,
        Message = "Error during cache cleanup")]
    public static partial void CleanupFailed(ILogger logger, Exception exception);

    // Advanced caching decision logging
    [LoggerMessage(
        EventId = 8710,
        Level = LogLevel.Debug,
        Message = "Early caching triggered for complex statement: {StatementHash} (complexity: {ComplexityScore})")]
    public static partial void EarlyCachingTriggered(ILogger logger, string statementHash, int complexityScore);

    [LoggerMessage(
        EventId = 8711,
        Level = LogLevel.Debug,
        Message = "Geospatial caching triggered for statement: {StatementHash}")]
    public static partial void GeospatialCachingTriggered(ILogger logger, string statementHash);

    [LoggerMessage(
        EventId = 8712,
        Level = LogLevel.Debug,
        Message = "Predictive caching triggered for statement: {StatementHash} (avg time: {AverageTimeMs}ms)")]
    public static partial void PredictiveCachingTriggered(ILogger logger, string statementHash, double averageTimeMs);

    [LoggerMessage(
        EventId = 8715,
        Level = LogLevel.Debug,
        Message = "Failed to parse connection string to detect multiplexing; assuming statement preparation is unsupported.")]
    public static partial void PreparationSupportDetectionFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 8716,
        Level = LogLevel.Warning,
        Message = "Detected PostgreSQL 0A000 cached-plan invalidation on connection {ConnectionId} during {Operation}; evicted cached statements and retrying once.")]
    public static partial void CachedPlanInvalidationHealed(ILogger logger, int connectionId, string operation);

    [LoggerMessage(
        EventId = 8717,
        Level = LogLevel.Warning,
        Message = "PostgreSQL 0A000 cached-plan invalidation retry failed on connection {ConnectionId} during {Operation}.")]
    public static partial void CachedPlanInvalidationRetryFailed(ILogger logger, int connectionId, string operation, Exception exception);
}
