// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Abstractions;
using Honua.Infrastructure.Monitoring;
using Honua.Plugins;

namespace Honua.Server.Features.HealthCheck;

internal static class ProductionHealthChecks
{
    private static readonly string[] DatabaseTags = ["db", "sql", "postgres"];
    private static readonly string[] RasterTags = ["raster", "postgres"];
    private static readonly string[] SettingsTags = ["settings", "security"];
    private static readonly string[] UploadTags = ["upload", "queue"];
    private static readonly string[] MetricsTags = ["metrics", "monitoring"];
    private static readonly string[] OutboxTags = ["outbox", "events"];
    private static readonly string[] AlertsTags = ["alerts", "notifications"];
    private static readonly string[] StreamingTags = ["streaming", "realtime"];
    private static readonly string[] PluginTags = ["plugins", "extensibility"];
    private static readonly string[] AuditTags = ["audit", "security"];
    private static readonly string[] LicensingTags = ["licensing", "resilience"];
    private static readonly string[] ProxyTags = ["proxy", "networking", "diagnostics"];

    public static IServiceCollection AddProductionHealthChecks(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var healthChecksBuilder = services.AddHealthChecks();

        if (UsesPostgresProvider(configuration))
        {
            // Database health check with connection pool monitoring
            healthChecksBuilder.AddCheck<DatabaseHealthCheck>(
                "database",
                HealthStatus.Degraded,
                DatabaseTags);

            healthChecksBuilder.AddCheck<RasterGdalDriversHealthCheck>(
                RasterGdalDriversHealthCheck.CheckName,
                HealthStatus.Degraded,
                RasterTags);

            healthChecksBuilder.AddCheck<SavedSettingsHealthCheck>(
                SavedSettingsHealthCheck.CheckName,
                HealthStatus.Degraded,
                SettingsTags);

            healthChecksBuilder.AddCheck<PublishedLayersHealthCheck>(
                PublishedLayersHealthCheck.CheckName,
                HealthStatus.Degraded,
                DatabaseTags);
        }

        // File upload service health check
        healthChecksBuilder.AddCheck<FileUploadHealthCheck>(
            "file-upload",
            HealthStatus.Degraded,
            UploadTags);

        healthChecksBuilder.AddCheck<TemporaryStorageHealthCheck>(
            TemporaryStorageHealthCheck.CheckName,
            HealthStatus.Degraded,
            UploadTags);

        // Production metrics health check
        healthChecksBuilder.AddCheck<ProductionMetricsHealthCheck>(
            "production-metrics",
            HealthStatus.Degraded,
            MetricsTags);

        if (ServerSurfacePlaneSelection.Resolve(configuration).IncludesAdmin)
        {
            healthChecksBuilder.AddCheck<Honua.Infrastructure.Events.Outbox.OutboxHealthCheck>(
                "feature-change-outbox", HealthStatus.Degraded, OutboxTags);
        }

        // Alert delivery outbox: surfaces dispatch backlog growth and dead-letter
        // accumulation through the HealthCheckService roll-up / ops-health snapshot
        // overallStatus (not the /healthz/ready probe, which uses ReadinessCheckService and
        // does not run registered health checks) so notification-delivery stalls are visible
        // before they become silent loss. Reports Healthy when the pipeline is disabled.
        healthChecksBuilder.AddCheck<Honua.Alerts.AlertDispatchHealthCheck>(
            "alert-dispatch",
            HealthStatus.Degraded,
            AlertsTags);

        // Alert evaluation loop: surfaces a hung leader (stale productive-pass heartbeat) and a
        // fleet-wide no-leader stall (no node can acquire the advisory lease) so a silently-halted
        // evaluation loop is visible on the roll-up and the paged readiness path. Reports Healthy
        // when the pipeline is disabled.
        healthChecksBuilder.AddCheck<Honua.Alerts.AlertEvaluationHealthCheck>(
            "alert-evaluation",
            HealthStatus.Degraded,
            AlertsTags);

        // Real-time feature streams (GA promotion): surfaces backpressure
        // (slow-consumer disconnects, session saturation) and cross-node broadcast backlog
        // loss through the HealthCheckService roll-up so streaming degradation is visible
        // before clients silently miss events. Never Unhealthy — best-effort delivery with
        // durable replay must not fail readiness.
        healthChecksBuilder.AddCheck<Honua.Server.Features.Streaming.FeatureStreamHealthCheck>(
            "feature-streams",
            HealthStatus.Degraded,
            StreamingTags);

        // Plugin/extension SDK: reports loaded plugins and whether the Enterprise
        // entitlement is active. Always healthy — plugins are optional.
        healthChecksBuilder.AddCheck<PluginHealthCheck>(
            "plugins",
            HealthStatus.Healthy,
            PluginTags);

        // Scheduled audit hash-chain verification: surfaces a broken/tampered append-only
        // audit chain through the roll-up / ops-health snapshot as a paged signal, rather than only
        // catching it on a manual /verify. Reads the cached signal; never replays the chain on a
        // probe. Degraded when the chain head is not kept outside the database as configured.
        healthChecksBuilder.AddCheck<Honua.Server.Features.Infrastructure.AuditLog.AuditChainIntegrityHealthCheck>(
            "audit-chain-integrity",
            HealthStatus.Unhealthy,
            AuditTags);

        healthChecksBuilder.AddCheck<Honua.Server.Features.Infrastructure.AuditLog.Export.AuditExportHealthCheck>(
            "audit-export",
            HealthStatus.Degraded,
            AuditTags);

        healthChecksBuilder.AddCheck<LicenseHealthCheck>(
            "licensing",
            HealthStatus.Degraded,
            LicensingTags);

        // Reverse-proxy / external-URL self-check: surfaces forwarded-header trust mismatches
        // and internal-host BaseUrlResolver drift with explicit operator remediation hints.
        healthChecksBuilder.AddCheck<ReverseProxyUrlHealthCheck>(
            ReverseProxyUrlHealthCheck.CheckName,
            HealthStatus.Degraded,
            ProxyTags);

        return services;
    }

    private static bool UsesPostgresProvider(IConfiguration configuration)
    {
        var provider = configuration.GetValue<string>("DataSource:Provider");

        return string.IsNullOrWhiteSpace(provider)
            || provider.Equals("postgres", StringComparison.OrdinalIgnoreCase)
            || provider.Equals("postgresql", StringComparison.OrdinalIgnoreCase)
            || provider.Equals("postgis", StringComparison.OrdinalIgnoreCase);
    }

    internal static string FormatPercentage(double value)
        => value.ToString("0.00%", CultureInfo.InvariantCulture);
}

internal sealed class DatabaseHealthCheck : IHealthCheck
{
    internal const int ProbeCommandTimeoutSeconds = 5;

    private readonly NpgsqlDataSource? _dataSource;
    private readonly ConnectionPoolMetrics _connectionPoolMetrics;
    private readonly IActiveDbConnectionTracker _connectionTracker;
    private readonly ILogger<DatabaseHealthCheck> _logger;

    public DatabaseHealthCheck(
        ConnectionPoolMetrics connectionPoolMetrics,
        IActiveDbConnectionTracker connectionTracker,
        ILogger<DatabaseHealthCheck> logger,
        NpgsqlDataSource? dataSource = null)
    {
        _connectionPoolMetrics = connectionPoolMetrics;
        _connectionTracker = connectionTracker;
        _logger = logger;
        _dataSource = dataSource;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var poolUtilization = _connectionPoolMetrics.GetPoolUtilization();
            var activeConnections = _connectionTracker.GetActiveCount();

            if (_dataSource is null)
            {
                return HealthCheckResult.Degraded(
                    "Database telemetry is unavailable because no PostgreSQL data source is registered",
                    data: new Dictionary<string, object>
                    {
                        ["poolUtilization"] = poolUtilization,
                        ["poolUtilizationPercentage"] = ProductionHealthChecks.FormatPercentage(poolUtilization),
                        ["activeConnections"] = activeConnections,
                        ["connectionFailures"] = _connectionPoolMetrics.GetTotalFailures(),
                        ["connectionTimeouts"] = _connectionPoolMetrics.GetTotalTimeouts(),
                        ["dataSourceRegistered"] = false
                    });
            }

            var startTime = DateTimeOffset.UtcNow;

            // Test database connectivity with a simple query
            await using var connection = _dataSource.CreateConnection();
            await connection.OpenAsync(cancellationToken);

            await using var command = CreateProbeCommand(connection);
            await command.ExecuteScalarAsync(cancellationToken);

            var connectionLatency = DateTimeOffset.UtcNow - startTime;

            var data = new Dictionary<string, object>
            {
                ["connectionLatencyMs"] = connectionLatency.TotalMilliseconds,
                ["poolUtilization"] = poolUtilization,
                ["poolUtilizationPercentage"] = ProductionHealthChecks.FormatPercentage(poolUtilization),
                ["activeConnections"] = activeConnections,
                ["connectionFailures"] = _connectionPoolMetrics.GetTotalFailures(),
                ["connectionTimeouts"] = _connectionPoolMetrics.GetTotalTimeouts()
            };

            // Health is based on current connectivity and latency; cumulative counters are telemetry only.
            if (poolUtilization > 0.9 || connectionLatency.TotalMilliseconds > 5000)
            {
                return HealthCheckResult.Degraded(
                    "Database is experiencing high utilization or latency",
                    data: data);
            }

            if (poolUtilization > 0.8 || connectionLatency.TotalMilliseconds > 2000)
            {
                return HealthCheckResult.Degraded(
                    "Database performance is degraded",
                    data: data);
            }

            return HealthCheckResult.Healthy("Database is healthy", data);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional broad catch: this is the IHealthCheck request boundary; any
            // failure probing the database must be reported as an Unhealthy result below
            // rather than throwing out of the health-check pipeline.
            ProductionHealthChecksLog.DatabaseHealthCheckFailed(_logger, ex);
            return HealthCheckResult.Unhealthy(
                "Database connectivity failed",
                ex,
                new Dictionary<string, object>
                {
                    ["errorType"] = ex.GetType().Name
                });
        }
    }

    internal static NpgsqlCommand CreateProbeCommand(NpgsqlConnection connection)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";
        command.CommandTimeout = ProbeCommandTimeoutSeconds;
        return command;
    }
}

internal sealed class FileUploadHealthCheck : IHealthCheck
{
    private readonly IUploadQueueMetricsProvider _uploadQueueMetricsProvider;
    private readonly ILogger<FileUploadHealthCheck> _logger;

    public FileUploadHealthCheck(
        IUploadQueueMetricsProvider uploadQueueMetricsProvider,
        ILogger<FileUploadHealthCheck> logger)
    {
        _uploadQueueMetricsProvider = uploadQueueMetricsProvider;
        _logger = logger;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var queueSnapshot = _uploadQueueMetricsProvider.GetQueueSnapshot();
            var queueUtilization = GetQueueUtilization(queueSnapshot.QueueDepth, queueSnapshot.MaxQueueDepth);

            var data = new Dictionary<string, object>
            {
                ["queueDepth"] = queueSnapshot.QueueDepth,
                ["maxQueueDepth"] = queueSnapshot.MaxQueueDepth,
                ["activeUploads"] = queueSnapshot.ActiveUploads,
                ["maxConcurrentUploads"] = queueSnapshot.MaxConcurrentUploads,
                ["queueUtilization"] = queueUtilization,
                ["queueUtilizationPercentage"] = ProductionHealthChecks.FormatPercentage(queueUtilization)
            };

            // Determine health status based on queue metrics
            if (queueSnapshot.MaxQueueDepth <= 0)
            {
                return HealthCheckResult.Unhealthy(
                    "Upload queue capacity is misconfigured",
                    data: data);
            }

            if (queueUtilization >= 1.0)
            {
                return HealthCheckResult.Unhealthy(
                    "Upload queue is full",
                    data: data);
            }

            if (queueUtilization > 0.8)
            {
                return HealthCheckResult.Degraded(
                    "Upload queue is at high utilization",
                    data: data);
            }

            return HealthCheckResult.Healthy("File upload service is healthy", data);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional broad catch: this is the IHealthCheck request boundary; any
            // failure reading upload-queue metrics must be reported as an Unhealthy
            // result below rather than throwing out of the health-check pipeline.
            ProductionHealthChecksLog.FileUploadHealthCheckFailed(_logger, ex);
            return HealthCheckResult.Unhealthy(
                "File upload service check failed",
                ex,
                new Dictionary<string, object>
                {
                    ["errorType"] = ex.GetType().Name
                });
        }
    }

    private static double GetQueueUtilization(int queueDepth, int maxQueueDepth)
        => maxQueueDepth > 0 ? (double)queueDepth / maxQueueDepth : 0.0;
}

// PA-065 / PA-162: removed the ExternalServiceHealthCheck no-op stub, which was registered as a
// real health gate ("external-services") but its CheckHealthAsync always returned
// HealthCheckResult.Healthy("No external service probes are configured") — it never actually
// probed anything, so it manufactured false confidence rather than reporting real external
// dependency state. No external-service probe list/config exists to implement a real check
// against, so removing the stub (rather than inventing new probing logic) is the lower-risk fix;
// a follow-up issue should define what external dependencies, if any, need a real health probe.

internal sealed class ProductionMetricsHealthCheck : IHealthCheck
{
    private readonly ProductionMetricsCollector _metricsCollector;
    private readonly ILogger<ProductionMetricsHealthCheck> _logger;

    public ProductionMetricsHealthCheck(
        ProductionMetricsCollector metricsCollector,
        ILogger<ProductionMetricsHealthCheck> logger)
    {
        _metricsCollector = metricsCollector;
        _logger = logger;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var healthMetrics = _metricsCollector.GetHealthMetrics();
            var alertConditions = healthMetrics.GetAlertConditions();

            var data = new Dictionary<string, object>
            {
                ["memoryUsageMB"] = healthMetrics.MemoryUsageBytes / (1024 * 1024),
                ["memoryPressureLevel"] = healthMetrics.MemoryPressureLevel,
                ["cacheLookups"] = healthMetrics.CacheLookups,
                ["cacheSampleStatus"] = healthMetrics.HasEnoughCacheLookups ? "available" : "not enough traffic yet",
                ["errorRateSampleStatus"] = healthMetrics.ErrorRate.HasValue ? "available" : "not enough requests measured yet",
                ["dbPoolUtilization"] = healthMetrics.DatabaseConnectionPoolUtilization,
                ["activeAlerts"] = alertConditions.Count,
                ["isHealthy"] = healthMetrics.IsHealthy()
            };

            if (healthMetrics.HasEnoughCacheLookups)
            {
                data["cacheHitRatio"] = healthMetrics.CacheHitRatio;
            }

            if (healthMetrics.ErrorRate is { } errorRate)
            {
                data["errorRate"] = errorRate;
            }

            if (!healthMetrics.IsHealthy())
            {
                return HealthCheckResult.Degraded(
                    $"Production metrics indicate degraded performance: {string.Join(", ", alertConditions)}",
                    data: data);
            }

            return HealthCheckResult.Healthy(DescribeHealthy(healthMetrics), data);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional broad catch: this is the IHealthCheck request boundary; any
            // failure collecting production metrics must be reported as a Degraded
            // result below rather than throwing out of the health-check pipeline.
            ProductionHealthChecksLog.ProductionMetricsHealthCheckFailed(_logger, ex);
            return HealthCheckResult.Degraded(
                "Production metrics collection failed",
                ex,
                new Dictionary<string, object>
                {
                    ["errorType"] = ex.GetType().Name
                });
        }
    }

    private static string DescribeHealthy(ProductionHealthMetrics metrics)
        => (metrics.HasEnoughCacheLookups, metrics.ErrorRate.HasValue) switch
        {
            (true, true) => "Production metrics are healthy",
            (false, true) => "Production metrics are healthy; the cache has not seen enough traffic to judge yet",
            (true, false) => "Production metrics are healthy; not enough requests measured yet to judge the error rate",
            _ => "Production metrics are healthy; the cache has not seen enough traffic to judge yet, and not enough requests were measured yet to judge the error rate",
        };
}

internal sealed class PluginHealthCheck : IHealthCheck
{
    private readonly PluginCatalog _catalog;
    private readonly ILicenseEntitlementService _licensing;

    public PluginHealthCheck(PluginCatalog catalog, ILicenseEntitlementService licensing)
    {
        _catalog = catalog;
        _licensing = licensing;
    }

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var entitled = _licensing.CheckEntitlement(FeatureCatalog.PluginSdkKey).IsActive;
        var plugins = _catalog.Plugins;

        var data = new Dictionary<string, object>
        {
            ["pluginCount"] = plugins.Count,
            ["entitled"] = entitled,
            ["plugins"] = plugins.Select(p => $"{p.Id}@{p.Version}").ToArray()
        };

        var description = plugins.Count == 0
            ? "No plugins registered"
            : entitled
                ? $"{plugins.Count} plugin(s) active"
                : $"{plugins.Count} plugin(s) registered but inactive (Enterprise plugin.sdk entitlement required)";

        return Task.FromResult(HealthCheckResult.Healthy(description, data));
    }
}
