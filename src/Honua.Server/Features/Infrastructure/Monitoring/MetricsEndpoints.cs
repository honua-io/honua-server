// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Infrastructure.Health;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Streaming;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Monitoring;

public static class MetricsEndpoints
{
    private static ILogger GetLogger(HttpContext context) =>
        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Honua.Monitoring");

    public static WebApplication MapMetricsEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v{version:apiVersion}/metrics")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Metrics")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        group.MapGet("/health", GetHealthMetrics)
            .WithName("GetHealthMetrics")
            .WithSummary("Get basic health metrics")
            .Produces<HealthMetrics>();

        group.MapGet("/performance", GetPerformanceMetrics)
            .WithName("GetPerformanceMetrics")
            .WithSummary("Get detailed performance metrics")
            .WithDescription("HTTP totals, error rate, and durations cover serving-plane requests (excluding health probes and monitoring endpoints). gRPC errors are classified from grpc-status, and long-lived streams/WebSockets are excluded from duration statistics. serverErrorRate, avgDurationMs, maxDurationMs, and p95DurationMs are null until at least ServingLatencyMinSampleCount (default 20) serving-plane requests have been measured; 0 means none failed once enough requests were served.")
            .Produces<PerformanceMetricsResponse>();

        group.MapGet("/database", GetDatabaseMetrics)
            .WithName("GetDatabaseMetrics")
            .WithSummary("Get database performance metrics")
            .Produces<DatabaseMetrics>();

        group.MapGet("/cache", GetCacheMetrics)
            .WithName("GetCacheMetrics")
            .WithSummary("Get cache performance metrics")
            .Produces<CacheMetrics>();

        group.MapGet("/memory", GetMemoryMetrics)
            .WithName("GetMemoryMetrics")
            .WithSummary("Get memory usage metrics")
            .Produces<MemoryUsage>();

        group.MapGet("/streaming", GetStreamingMetrics)
            .WithName("GetStreamingMetrics")
            .WithSummary("Get streaming connection metrics")
            .Produces<StreamingMetrics>();

        return app;
    }

    private static async Task<IResult> GetHealthMetrics(
        HttpContext context,
        [FromServices] MigrationState migrationState,
        [FromServices] IReadinessCheckService readinessCheckService)
    {
        try
        {
            var memoryUsage = MemoryMonitor.GetMemoryUsage();
            var readiness = await readinessCheckService.CheckReadinessAsync(context.RequestAborted).ConfigureAwait(false);
            var migration = new MigrationHealthMetrics
            {
                Status = GetMigrationStatusLabel(migrationState.Status),
                IsReady = migrationState.IsReady,
                IsFailed = migrationState.IsFailed,
                Message = GetMigrationStatusMessage(migrationState)
            };

            var healthMetrics = new HealthMetrics
            {
                Status = readiness.IsReady
                    ? "healthy"
                    : migrationState.IsFailed
                        ? "unhealthy"
                    : migrationState.IsRunning || !migrationState.IsReady
                        ? "initializing"
                        : "unhealthy",
                Timestamp = DateTimeOffset.UtcNow,
                MemoryUsageMB = Environment.WorkingSet / (1024.0 * 1024.0),
                MemoryPressurePercent = memoryUsage.MemoryPressurePercentage,
                GCCollections = memoryUsage.TotalGCCollections,
                Migration = migration
            };

            return Results.Ok(healthMetrics);
        }
        // Intentional broad catch: this is the request-handling boundary for the health metrics
        // endpoint; the failure is logged and mapped to a generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MonitoringLog.HealthMetricsFailed(GetLogger(context), ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "Failed to retrieve health metrics. See server logs for details.");
        }
    }

    private static string GetMigrationStatusLabel(MigrationLifecycleStatus status) =>
        status switch
        {
            MigrationLifecycleStatus.Running => "running",
            MigrationLifecycleStatus.Succeeded => "succeeded",
            MigrationLifecycleStatus.Skipped => "skipped",
            MigrationLifecycleStatus.Failed => "failed",
            _ => "unknown"
        };

    private static string? GetMigrationStatusMessage(MigrationState migrationState)
    {
        if (migrationState.Status == MigrationLifecycleStatus.Failed)
        {
            return "Database migrations failed.";
        }

        if (!string.IsNullOrWhiteSpace(migrationState.StatusMessage))
        {
            return migrationState.StatusMessage;
        }

        return migrationState.Status switch
        {
            MigrationLifecycleStatus.Running => "Database migrations in progress.",
            MigrationLifecycleStatus.Failed => "Database migrations failed.",
            MigrationLifecycleStatus.Unknown => "Database migrations not completed.",
            _ => null
        };
    }

    private static IResult GetPerformanceMetrics(
        HttpContext context,
        [FromServices] IHttpRequestMetricsSnapshotProvider httpMetricsProvider)
    {
        try
        {
            var memoryUsage = MemoryMonitor.GetMemoryUsage();
            var httpSnapshot = httpMetricsProvider.GetHttpRequestMetricsSnapshot();
            var minSampleCount = context.RequestServices.GetService<IOptionsMonitor<OpsFindingsOptions>>()?.CurrentValue.ServingLatencyMinSampleCount
                ?? new OpsFindingsOptions().ServingLatencyMinSampleCount;
            var hasEnoughSamples = httpSnapshot.TotalRequests >= Math.Max(1, minSampleCount);
            var serverErrorRate = ProductionMetricsCollector.WindowedErrorRate(
                httpSnapshot.TotalRequests,
                httpSnapshot.TotalServerErrors,
                minSampleCount);

            var response = new PerformanceMetricsResponse
            {
                Timestamp = DateTimeOffset.UtcNow,
                Memory = memoryUsage,
                SystemInfo = new SystemInfo
                {
                    ProcessorCount = Environment.ProcessorCount,
                    MachineName = Environment.MachineName,
                    WorkingSet = Environment.WorkingSet,
                    FrameworkVersion = Environment.Version.ToString()
                },
                Http = new HttpRequestMetrics
                {
                    TotalRequests = httpSnapshot.TotalRequests,
                    TotalServerErrors = httpSnapshot.TotalServerErrors,
                    TotalClientErrors = httpSnapshot.TotalClientErrors,
                    ActiveRequests = httpSnapshot.ActiveRequests,
                    AvgDurationMs = hasEnoughSamples ? httpSnapshot.AvgDurationMs : null,
                    MaxDurationMs = hasEnoughSamples ? httpSnapshot.MaxDurationMs : null,
                    P95DurationMs = hasEnoughSamples ? httpSnapshot.P95DurationMs : null,
                    SlowRequests = httpSnapshot.SlowRequestCount,
                    SlowRequestThresholdMs = httpSnapshot.SlowRequestThresholdMs,
                    ServerErrorRate = serverErrorRate
                }
            };

            return Results.Ok(response);
        }
        // Intentional broad catch: this is the request-handling boundary for the performance metrics
        // endpoint; the failure is logged and mapped to a generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MonitoringLog.PerformanceMetricsFailed(GetLogger(context), ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "Failed to retrieve performance metrics. See server logs for details.");
        }
    }

    private static IResult GetDatabaseMetrics(
        HttpContext context,
        [FromServices] IDatabasePerformanceMetricsProvider databaseMetricsProvider)
    {
        try
        {
            var snapshot = databaseMetricsProvider.GetMetrics();

            var databaseMetrics = new DatabaseMetrics
            {
                Timestamp = DateTimeOffset.UtcNow,
                CacheHitRate = snapshot.CacheHitRate,
                CacheHits = snapshot.CacheHits,
                CacheMisses = snapshot.CacheMisses,
                Operations = snapshot.Operations.ToDictionary(
                    kvp => kvp.Key,
                    kvp => new DatabaseOperationMetrics
                    {
                        Count = kvp.Value.Count,
                        TotalTimeMs = kvp.Value.TotalTimeMs,
                        MaxTimeMs = kvp.Value.MaxTimeMs,
                        AvgTimeMs = kvp.Value.AvgTimeMs
                    })
            };

            return Results.Ok(databaseMetrics);
        }
        // Intentional broad catch: this is the request-handling boundary for the database metrics
        // endpoint; the failure is logged and mapped to a generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MonitoringLog.DatabaseMetricsFailed(GetLogger(context), ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "Failed to retrieve database metrics. See server logs for details.");
        }
    }

    private static IResult GetCacheMetrics(
        HttpContext context,
        [FromServices] ICacheMetricsSnapshotProvider cacheMetricsSnapshotProvider)
    {
        try
        {
            var snapshot = cacheMetricsSnapshotProvider.GetCacheMetricsSnapshot();
            var totalRequests = snapshot.TotalHits + snapshot.TotalMisses;

            var cacheMetrics = new CacheMetrics
            {
                Timestamp = DateTimeOffset.UtcNow,
                TotalRequests = totalRequests,
                HitRatio = totalRequests > 0
                    ? (double)snapshot.TotalHits / totalRequests
                    : 0.0,
                Types = snapshot.Types.ToDictionary(
                    kvp => kvp.Key,
                    kvp => new CacheTypeMetrics
                    {
                        Hits = kvp.Value.Hits,
                        Misses = kvp.Value.Misses,
                        Evictions = kvp.Value.Evictions
                    })
            };

            return Results.Ok(cacheMetrics);
        }
        // Intentional broad catch: this is the request-handling boundary for the cache metrics
        // endpoint; the failure is logged and mapped to a generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MonitoringLog.CacheMetricsFailed(GetLogger(context), ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "Failed to retrieve cache metrics. See server logs for details.");
        }
    }

    private static IResult GetMemoryMetrics(HttpContext context)
    {
        try
        {
            var memoryUsage = MemoryMonitor.GetMemoryUsage();
            return Results.Ok(memoryUsage);
        }
        // Intentional broad catch: this is the request-handling boundary for the memory metrics
        // endpoint; the failure is logged and mapped to a generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MonitoringLog.MemoryMetricsFailed(GetLogger(context), ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "Failed to retrieve memory metrics. See server logs for details.");
        }
    }

    private static IResult GetStreamingMetrics(
        HttpContext context,
        [FromServices] FeatureStreamSessionManager sessionManager)
    {
        try
        {
            var sessions = sessionManager.GetSessions();
            var metrics = new StreamingMetrics
            {
                Timestamp = DateTimeOffset.UtcNow,
                ActiveConnections = sessions.Count,
                WebSocketConnections = sessions.Count(s => s.Transport == "WebSocket"),
                SseConnections = sessions.Count(s => s.Transport == "SSE"),
                SlowConsumerDrops = sessionManager.SlowConsumerDrops,
                HeartbeatsSent = sessionManager.HeartbeatsSent
            };
            return Results.Ok(metrics);
        }
        // Intentional broad catch: this is the request-handling boundary for the streaming metrics
        // endpoint; the failure is logged and mapped to a generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MonitoringLog.StreamingMetricsFailed(GetLogger(context), ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "Failed to retrieve streaming metrics. See server logs for details.");
        }
    }
}
