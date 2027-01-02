// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using System.Text.Json.Serialization;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Infrastructure.RateLimiting;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Monitoring;

internal sealed class ProductionMetricsCollector : IDisposable
{
    private readonly Meter _meter;
    private readonly ConnectionPoolMetrics _connectionPoolMetrics;
    private readonly IActiveDbConnectionTracker _connectionTracker;
    private readonly ICacheMetricsSnapshotProvider _cacheMetricsSnapshotProvider;
    private readonly IHttpRequestMetricsSnapshotProvider _httpRequestMetricsSnapshotProvider;
    private readonly ILogger<ProductionMetricsCollector> _logger;
    private readonly IServiceProvider _serviceProvider;

    // Metrics instruments
    private readonly ObservableGauge<double> _memoryUsage;
    private readonly ObservableGauge<double> _cacheHitRatio;
    private readonly ObservableGauge<int> _uploadQueueDepth;

    public ProductionMetricsCollector(
        ConnectionPoolMetrics connectionPoolMetrics,
        IActiveDbConnectionTracker connectionTracker,
        ICacheMetricsSnapshotProvider cacheMetricsSnapshotProvider,
        IHttpRequestMetricsSnapshotProvider httpRequestMetricsSnapshotProvider,
        ILogger<ProductionMetricsCollector> logger,
        IServiceProvider serviceProvider)
    {
        _connectionPoolMetrics = connectionPoolMetrics;
        _connectionTracker = connectionTracker;
        _cacheMetricsSnapshotProvider = cacheMetricsSnapshotProvider;
        _httpRequestMetricsSnapshotProvider = httpRequestMetricsSnapshotProvider;
        _logger = logger;
        _serviceProvider = serviceProvider;

        _meter = new Meter("Honua.Production.Metrics");

        _memoryUsage = _meter.CreateObservableGauge<double>(
            "honua_memory_usage_bytes",
            () => Environment.WorkingSet,
            description: "Current process working set memory in bytes");

        _cacheHitRatio = _meter.CreateObservableGauge<double>(
            "honua_cache_hit_ratio",
            ObserveCacheHitRatio,
            description: "Cache hit ratio (0.0-1.0)");

        _uploadQueueDepth = _meter.CreateObservableGauge<int>(
            "honua_upload_queue_depth",
            () => GetUploadQueueDepth(),
            description: "Current upload queue depth");
    }

    public ProductionHealthMetrics GetHealthMetrics()
    {
        var memoryUsage = Environment.WorkingSet;
        var hasPoolUtilization = _connectionPoolMetrics.TryGetPoolUtilization(out var utilization);
        var cacheSnapshot = _cacheMetricsSnapshotProvider.GetCacheMetricsSnapshot();
        var cacheHitRatio = CalculateCacheHitRatio(cacheSnapshot);
        var cacheLookups = cacheSnapshot.TotalHits + cacheSnapshot.TotalMisses;
        var requestMetrics = _httpRequestMetricsSnapshotProvider.GetHttpRequestMetricsSnapshot();
        var totalRequests = requestMetrics.TotalRequests;
        var totalServerErrors = requestMetrics.TotalServerErrors;

        return new ProductionHealthMetrics
        {
            MemoryUsageBytes = memoryUsage,
            MemoryPressureLevel = ClassifyMemoryPressure(memoryUsage, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes),
            DatabaseConnectionPoolUtilization = hasPoolUtilization ? utilization : 0.0,
            HasDatabaseConnectionPoolUtilization = hasPoolUtilization,
            CacheHitRatio = cacheHitRatio,
            CacheLookups = cacheLookups,
            HasEnoughCacheLookups = cacheLookups >= FindingsOptions().CacheHitRatioMinLookups,
            TotalQueries = totalRequests,
            TotalErrors = totalServerErrors,
            // Error rate is a WINDOWED signal: a lifetime ratio (cumulative errors over cumulative
            // requests since process start) dilutes toward zero and never reflects a current spike. Source it
            // from the rolling serving-latency window instead; the cumulative totals above remain as counters.
            ErrorRate = CalculateWindowedErrorRate(FindingsOptions().ServingLatencyMinSampleCount),
            ActiveConnections = _connectionTracker.GetActiveCount(),
            ConnectionAcquisitionTimeouts = _connectionPoolMetrics.GetTotalTimeouts(),
            ConnectionAcquisitionFailures = _connectionPoolMetrics.GetTotalFailures(),
            RateLimitViolations = RateLimitingMiddleware.TotalRateLimitRejections,
            Timestamp = DateTimeOffset.UtcNow
        };
    }

    private OpsFindingsOptions FindingsOptions()
        => _serviceProvider.GetService<IOptionsMonitor<OpsFindingsOptions>>()?.CurrentValue ?? new OpsFindingsOptions();

    private IEnumerable<Measurement<double>> ObserveCacheHitRatio()
    {
        var snapshot = _cacheMetricsSnapshotProvider.GetCacheMetricsSnapshot();
        var total = snapshot.TotalHits + snapshot.TotalMisses;
        return total >= FindingsOptions().CacheHitRatioMinLookups
            ? [new Measurement<double>((double)snapshot.TotalHits / total)]
            : [];
    }

    private static double CalculateCacheHitRatio(CacheMetricsSnapshot snapshot)
    {
        var hits = snapshot.TotalHits;
        var misses = snapshot.TotalMisses;
        var total = hits + misses;

        return total > 0 ? (double)hits / total : 0.0;
    }

    // A handful of requests on an idle server (one 5xx in ten) says nothing about the error rate.
    private static double? CalculateWindowedErrorRate(long minRequests)
    {
        var serving = HonuaTelemetry.GetServingLatencySnapshot();
        long windowRequests = 0;
        long windowErrors = 0;
        foreach (var protocol in serving.Protocols)
        {
            windowRequests += protocol.RequestCount;
            windowErrors += protocol.ErrorCount;
        }

        return WindowedErrorRate(windowRequests, windowErrors, minRequests);
    }

    internal static double? WindowedErrorRate(long requests, long errors, long minRequests)
        => requests >= Math.Max(1, minRequests) ? (double)errors / requests : null;

    private int GetUploadQueueDepth()
    {
        try
        {
            var uploadQueueMetricsProvider = _serviceProvider.GetService<Abstractions.IUploadQueueMetricsProvider>();
            if (uploadQueueMetricsProvider != null)
            {
                return uploadQueueMetricsProvider.GetQueueSnapshot().QueueDepth;
            }
        }
        // Intentional broad catch: this is a best-effort metrics lookup; a failure to read the
        // upload queue depth must not break the rest of metrics collection, so it is logged and a
        // zero depth is reported instead.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MonitoringLog.UploadQueueDepthRetrievalFailed(_logger, ex);
        }

        return 0;
    }

    // Judged against the memory the runtime may use (the container or task limit), not a fixed heap size.
    internal static string ClassifyMemoryPressure(long memoryUsage, long availableMemory)
    {
        if (availableMemory <= 0)
        {
            return "low";
        }

        return ((double)memoryUsage / availableMemory) switch
        {
            < 0.5 => "low",
            < 0.75 => "medium",
            < 0.9 => "high",
            _ => "critical"
        };
    }

    public void Dispose()
    {
        _meter.Dispose();
    }
}

public sealed class ProductionHealthMetrics
{
    public required long MemoryUsageBytes { get; set; }

    public required string MemoryPressureLevel { get; set; }

    public required double DatabaseConnectionPoolUtilization { get; set; }

    public required bool HasDatabaseConnectionPoolUtilization { get; set; }

    public required double CacheHitRatio { get; set; }

    public required long CacheLookups { get; set; }

    // A hit ratio over a handful of lookups (an idle server's first misses) says nothing about the cache.
    public required bool HasEnoughCacheLookups { get; set; }

    public required long TotalQueries { get; set; }

    public required long TotalErrors { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public required double? ErrorRate { get; set; }

    public required int ActiveConnections { get; set; }

    public required long ConnectionAcquisitionTimeouts { get; set; }

    public required long ConnectionAcquisitionFailures { get; set; }

    public required long RateLimitViolations { get; set; }

    public required DateTimeOffset Timestamp { get; set; }

    public bool IsHealthy()
    {
        return IsCacheHealthy() &&
               (!HasDatabaseConnectionPoolUtilization || DatabaseConnectionPoolUtilization <= 0.8) &&
               !IsErrorRateHigh() &&
               MemoryPressureLevel != "critical";
    }

    private bool IsErrorRateHigh() => ErrorRate > 0.05;

    public bool IsCacheHealthy() => !HasEnoughCacheLookups || CacheHitRatio >= 0.8;

    public List<string> GetAlertConditions()
    {
        var alerts = new List<string>();

        if (!IsCacheHealthy())
        {
            alerts.Add($"Low cache hit ratio: {CacheHitRatio:P2}");
        }

        if (HasDatabaseConnectionPoolUtilization && DatabaseConnectionPoolUtilization > 0.8)
        {
            alerts.Add($"High database connection pool utilization: {DatabaseConnectionPoolUtilization:P2}");
        }

        if (IsErrorRateHigh())
        {
            alerts.Add($"High error rate: {ErrorRate:P2}");
        }

        if (MemoryPressureLevel == "critical")
        {
            alerts.Add($"Critical memory pressure: {MemoryUsageBytes / (1024 * 1024)}MB");
        }

        return alerts;
    }
}

internal sealed class Gen0CollectionTracker
{
    private readonly Lock _gate = new();
    private int _lastCount = -1;
    private DateTimeOffset? _lastTransitionTime;

    public DateTimeOffset? Observe(int currentCount, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_lastCount < 0)
            {
                _lastCount = currentCount;
                return null;
            }

            if (currentCount > _lastCount)
            {
                _lastCount = currentCount;
                _lastTransitionTime = now;
            }

            return _lastTransitionTime;
        }
    }
}
