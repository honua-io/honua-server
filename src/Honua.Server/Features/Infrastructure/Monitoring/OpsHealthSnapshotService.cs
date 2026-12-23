// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Alerts;
using Honua.ControlPlane;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.ServiceDefaults;
using Honua.Server.Features.Admin.Models;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Monitoring;

internal interface IOpsHealthSnapshotService
{
    Task<OpsHealthSnapshotResponse> GetAsync(CancellationToken cancellationToken = default);
}

internal sealed class OpsHealthSnapshotService : IOpsHealthSnapshotService
{
    private readonly HealthCheckService _healthCheckService;
    private readonly IDeployPreflightProbe _deployProbe;
    private readonly IOptionsMonitor<ControlPlaneOptions> _controlPlaneOptions;
    private readonly IAlertDispatchHealth _alertHealth;
    private readonly ProductionMetricsCollector _metricsCollector;
    private readonly IOptions<OpsHealthRollupOptions> _rollupOptions;
    private readonly IExecutionJobStore? _jobStore;
    private readonly IOpsHealthRollupStore? _rollupStore;
    private readonly TimeProvider _timeProvider;
    private readonly IManagedComposeObserver? _managedComposeObserver;

    public OpsHealthSnapshotService(
        HealthCheckService healthCheckService,
        IDeployPreflightProbe deployProbe,
        IOptionsMonitor<ControlPlaneOptions> controlPlaneOptions,
        IAlertDispatchHealth alertHealth,
        ProductionMetricsCollector metricsCollector,
        IOptions<OpsHealthRollupOptions> rollupOptions,
        TimeProvider timeProvider,
        IExecutionJobStore? jobStore = null,
        IOpsHealthRollupStore? rollupStore = null,
        IManagedComposeObserver? managedComposeObserver = null)
    {
        _managedComposeObserver = managedComposeObserver;
        _healthCheckService = healthCheckService;
        _deployProbe = deployProbe;
        _controlPlaneOptions = controlPlaneOptions;
        _alertHealth = alertHealth;
        _metricsCollector = metricsCollector;
        _rollupOptions = rollupOptions;
        _timeProvider = timeProvider;
        _jobStore = jobStore;
        _rollupStore = rollupStore;
    }

    public async Task<OpsHealthSnapshotResponse> GetAsync(CancellationToken cancellationToken = default)
    {
        var healthReport = await _healthCheckService.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
        var deploySnapshot = await _deployProbe
            .ProbeAsync(DeployPreflightProbe.BackgroundMigrationPlanMaxAge, cancellationToken)
            .ConfigureAwait(false);
        var generatedAt = _timeProvider.GetUtcNow();
        var gpQueue = await BuildGpQueueViewAsync(generatedAt, cancellationToken).ConfigureAwait(false);
        var healthMetrics = _metricsCollector.GetHealthMetrics();
        var servingLatencyResult = await BuildServingLatencyViewAsync(cancellationToken).ConfigureAwait(false);
        var servingLatency = servingLatencyResult.View;

        var managedTargets = _managedComposeObserver is null ? []
            : await _managedComposeObserver.ReadAsync(cancellationToken).ConfigureAwait(false);
        var release = ManagedComposeObserver.ProjectRelease(_controlPlaneOptions.CurrentValue, managedTargets,
            EvidencePostureVocabulary.SourceIds.DeployRelease, generatedAt);
        var alertDispatch = BuildAlertDispatchView();
        var database = new OpsDatabaseView
        {
            ConnectionPoolUtilization = healthMetrics.HasDatabaseConnectionPoolUtilization
                ? healthMetrics.DatabaseConnectionPoolUtilization
                : null,
            HasConnectionPoolData = healthMetrics.HasDatabaseConnectionPoolUtilization,
            ActiveConnections = healthMetrics.ActiveConnections,
            ConnectionAcquisitionTimeouts = healthMetrics.ConnectionAcquisitionTimeouts,
            ConnectionAcquisitionFailures = healthMetrics.ConnectionAcquisitionFailures,
            CacheHitRatio = healthMetrics.CacheHitRatio,
            CacheLookups = healthMetrics.CacheLookups,
            ErrorRate = healthMetrics.ErrorRate,
        };

        var sectionSources = new List<EvidenceSourceEnvelope>
        {
            EvidencePostureFactory.Complete(
                EvidencePostureVocabulary.SourceIds.OpsHealthChecks,
                EvidencePostureVocabulary.BackendKinds.InProcess,
                "aspnet-health-checks",
                generatedAt,
                SectionValidity),
            BuildServingLatencySource(servingLatencyResult, generatedAt),
            gpQueue.Available
                ? EvidencePostureFactory.Complete(
                    EvidencePostureVocabulary.SourceIds.GpQueue,
                    EvidencePostureVocabulary.BackendKinds.DurableStore,
                    "execution-job-store",
                    generatedAt,
                    SectionValidity)
                : EvidencePostureFactory.NotConfigured(
                    EvidencePostureVocabulary.SourceIds.GpQueue,
                    EvidencePostureVocabulary.BackendKinds.DurableStore,
                    "execution-job-store"),
            BuildAlertDispatchSource(alertDispatch),
            release.EvidencePosture!.Sources.Single(source => source.SourceId == EvidencePostureVocabulary.SourceIds.DeployRelease),
            database.HasConnectionPoolData
                ? EvidencePostureFactory.Complete(
                    EvidencePostureVocabulary.SourceIds.DatabaseCache,
                    EvidencePostureVocabulary.BackendKinds.InProcess,
                    "production-metrics",
                    generatedAt,
                    SectionValidity)
                : EvidencePostureFactory.Unavailable(
                    EvidencePostureVocabulary.SourceIds.DatabaseCache,
                    EvidencePostureVocabulary.BackendKinds.InProcess,
                    "production-metrics",
                    EvidencePostureVocabulary.ReasonCodes.SourceUnavailable,
                    maximumAge: SectionValidity),
        };

        if (managedTargets.Count > 0) sectionSources.Add(ManagedComposeObserver.Source(managedTargets));

        // Validate the sections first so the documented top-level `honua_ops_health` source can
        // summarize them truthfully: it is complete only when every section is individually
        // actionable, and it publishes which section ids it actually covered.
        var validatedSections = sectionSources
            .Select(source => EvidencePostureFactory.Validate(source, generatedAt))
            .ToArray();
        var aggregate = EvidencePostureFactory.Aggregate(
            EvidencePostureVocabulary.SourceIds.OpsHealth,
            "ops-health-composer",
            SectionValidity,
            validatedSections);

        return new OpsHealthSnapshotResponse
        {
            EvidencePosture = EvidencePostureFactory.Build(generatedAt, [aggregate, .. validatedSections]),
            GeneratedAt = generatedAt,
            OverallStatus = managedTargets.Any(target => target.Status == "Unhealthy") ? "Unhealthy"
                : (managedTargets.Any(target => target.Status == "Unknown") || gpQueue.FailedLast24h > 0)
                    && healthReport.Status == HealthStatus.Healthy
                    ? "Degraded" : healthReport.Status.ToString(),
            ManagedTargets = managedTargets,
            Health = BuildHealthView(healthReport),
            ServingLatency = servingLatency,
            Geoprocessing = gpQueue,
            AlertDispatch = alertDispatch,
            Deploy = BuildDeployView(deploySnapshot, release),
            Database = database,
        };
    }

    private static readonly TimeSpan SectionValidity = TimeSpan.FromMinutes(2);

    // A failed cluster read leaves this replica reporting only its own samples, never a complete cluster posture.
    private static EvidenceSourceEnvelope BuildServingLatencySource(
        ServingLatencyReadResult result,
        DateTimeOffset generatedAt)
    {
        var coverage = new EvidenceSourceCoverage
        {
            ObservedReplicaCount = result.View.ClusterReplicaCount ?? 1,
            ExpectedReplicaCount = result.RollupDegraded ? null : result.View.ClusterReplicaCount ?? 1,
        };

        return result.RollupDegraded
            ? EvidencePostureFactory.Partial(
                EvidencePostureVocabulary.SourceIds.ServingLatency,
                EvidencePostureVocabulary.BackendKinds.InProcess,
                "honua-telemetry",
                generatedAt,
                SectionValidity,
                EvidencePostureVocabulary.ReasonCodes.IncompleteCoverage,
                coverage)
            : EvidencePostureFactory.Complete(
                EvidencePostureVocabulary.SourceIds.ServingLatency,
                EvidencePostureVocabulary.BackendKinds.InProcess,
                "honua-telemetry",
                generatedAt,
                SectionValidity,
                coverage);
    }

    // A dispatcher that has not completed a poll leaves its observation time missing.
    private static EvidenceSourceEnvelope BuildAlertDispatchSource(OpsAlertDispatchView alertDispatch)
    {
        if (!alertDispatch.DispatcherEnabled)
        {
            return EvidencePostureFactory.NotConfigured(
                EvidencePostureVocabulary.SourceIds.AlertDispatch,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                "alert-dispatch-store");
        }

        if (alertDispatch.StoragePollFailing)
        {
            return EvidencePostureFactory.Unavailable(
                EvidencePostureVocabulary.SourceIds.AlertDispatch,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                "alert-dispatch-store",
                EvidencePostureVocabulary.ReasonCodes.SourceUnavailable,
                observedAt: alertDispatch.BacklogObservedAt,
                lastSuccessfulAt: alertDispatch.BacklogObservedAt,
                maximumAge: SectionValidity);
        }

        return alertDispatch.BacklogObservedAt is { } lastPollAt
            ? EvidencePostureFactory.Complete(
                EvidencePostureVocabulary.SourceIds.AlertDispatch,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                "alert-dispatch-store",
                lastPollAt,
                SectionValidity)
            : EvidencePostureFactory.Unavailable(
                EvidencePostureVocabulary.SourceIds.AlertDispatch,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                "alert-dispatch-store",
                EvidencePostureVocabulary.ReasonCodes.NeverSucceeded,
                maximumAge: SectionValidity);
    }

    private readonly record struct ServingLatencyReadResult(OpsServingLatencyView View, bool RollupDegraded);

    private static OpsHealthChecksView BuildHealthView(HealthReport report)
    {
        var entries = report.Entries
            .Select(entry => new OpsHealthCheckEntryView
            {
                Name = entry.Key,
                Status = entry.Value.Status.ToString(),
                Description = entry.Value.Description,
                DurationMs = entry.Value.Duration.TotalMilliseconds,
                OutputStoreAttestation = entry.Key == "gp-output-store"
                    ? entry.Value.Data.Where(item => item.Value is string)
                        .ToDictionary(item => item.Key, item => (string)item.Value, StringComparer.Ordinal)
                    : null,
            })
            .OrderBy(entry => entry.Name, StringComparer.Ordinal)
            .ToList();

        return new OpsHealthChecksView
        {
            Status = report.Status.ToString(),
            TotalDurationMs = report.TotalDuration.TotalMilliseconds,
            Entries = entries,
        };
    }

    // Builds the serving-latency view. On a multi-node deployment the responding instance's live in-process
    // window is merged with peers' most-recent persisted rollup flushes so the snapshot reports whole-cluster
    // health, not just the instance that served the request. Fail-open: a rollup-store outage or a
    // missing store (non-Postgres) transparently degrades to the local-only view.
    private async Task<ServingLatencyReadResult> BuildServingLatencyViewAsync(CancellationToken cancellationToken)
    {
        var snapshot = HonuaTelemetry.GetServingLatencySnapshot();

        // Seed the per-protocol accumulator with this replica's live points.
        var local = new Dictionary<string, List<OpsHealthLatencyPoint>>(StringComparer.Ordinal);
        foreach (var protocol in snapshot.Protocols)
        {
            local[protocol.Protocol] = new List<OpsHealthLatencyPoint>
            {
                new()
                {
                    Protocol = protocol.Protocol,
                    RequestCount = protocol.RequestCount,
                    ErrorCount = protocol.ErrorCount,
                    P50Ms = protocol.P50Ms,
                    P95Ms = protocol.P95Ms,
                    P99Ms = protocol.P99Ms,
                    MaxMs = protocol.MaxMs,
                },
            };
        }

        var clusterReplicaCount = 1;
        var rollupDegraded = false;
        if (_rollupStore is not null)
        {
            try
            {
                var options = _rollupOptions.Value;
                var since = DateTimeOffset.UtcNow.AddSeconds(-options.LiveMergeRecencyWindowSeconds);
                var selfReplicaId = options.ResolveReplicaId();
                var recent = await _rollupStore.ReadRecentLatencyAsync(since, selfReplicaId, cancellationToken).ConfigureAwait(false);

                // Keep only the most recent bucket per (replica, protocol) so overlapping rolling-window
                // flushes are not double-counted.
                var latestPerReplicaProtocol = recent
                    .GroupBy(row => (row.ReplicaId, row.Point.Protocol))
                    .Select(group => group.OrderByDescending(row => row.BucketStart).First());

                var peerReplicas = new HashSet<string>(StringComparer.Ordinal);
                foreach (var row in latestPerReplicaProtocol)
                {
                    peerReplicas.Add(row.ReplicaId);
                    if (!local.TryGetValue(row.Point.Protocol, out var list))
                    {
                        list = new List<OpsHealthLatencyPoint>();
                        local[row.Point.Protocol] = list;
                    }

                    list.Add(row.Point);
                }

                clusterReplicaCount += peerReplicas.Count;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Fail-open for the diagnostic view: report the responding instance only. The
                // evidence envelope still records that cluster coverage is incomplete.
                clusterReplicaCount = 1;
                rollupDegraded = true;
            }
        }

        var protocols = local
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair =>
            {
                var merged = OpsHealthRollupAggregation.MergeAcrossReplicas(pair.Key, pair.Value);
                return new OpsServingLatencyProtocolView
                {
                    Protocol = merged.Protocol,
                    RequestCount = merged.RequestCount,
                    ErrorCount = merged.ErrorCount,
                    ErrorRate = merged.ErrorRate,
                    P50Ms = merged.P50Ms,
                    P95Ms = merged.P95Ms,
                    P99Ms = merged.P99Ms,
                    MaxMs = merged.MaxMs,
                };
            })
            .ToList();

        return new ServingLatencyReadResult(
            new OpsServingLatencyView
            {
                WindowSeconds = snapshot.WindowSeconds,
                Protocols = protocols,
                ClusterReplicaCount = clusterReplicaCount,
            },
            rollupDegraded);
    }

    private async Task<OpsGpQueueView> BuildGpQueueViewAsync(DateTimeOffset generatedAt, CancellationToken cancellationToken)
    {
        if (_jobStore is null)
        {
            return new OpsGpQueueView { TotalActive = 0, Available = false, Buckets = [] };
        }

        var activeJobs = await _jobStore.ListActiveAsync(kind: null, cancellationToken: cancellationToken).ConfigureAwait(false);
        var queueDepth = ControlPlaneTelemetry.ComputeQueueDepth(activeJobs);
        var buckets = queueDepth
            .Select(entry => new OpsGpQueueBucketView
            {
                Status = entry.Status,
                Backend = entry.Backend,
                Count = entry.Count,
            })
            .OrderBy(bucket => bucket.Status, StringComparer.Ordinal)
            .ThenBy(bucket => bucket.Backend, StringComparer.Ordinal)
            .ToList();

        var recentFailures = (await OpsFindingsService
            .QueryRecentFailedJobsAsync(_jobStore, generatedAt, cancellationToken)
            .ConfigureAwait(false)).Jobs;
        var failedByKind = recentFailures
            .GroupBy(static job => job.Spec.Kind.ToString(), StringComparer.Ordinal)
            .OrderBy(static group => group.Key, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Count(), StringComparer.Ordinal);

        return new OpsGpQueueView
        {
            TotalActive = buckets.Sum(bucket => bucket.Count),
            Available = true,
            Buckets = buckets,
            FailedLast24h = recentFailures.Count,
            FailedByKindLast24h = failedByKind,
        };
    }

    private OpsAlertDispatchView BuildAlertDispatchView()
    {
        var observation = _alertHealth.LastObservation;
        var backlog = observation?.Backlog;
        var now = _timeProvider.GetUtcNow();
        return new OpsAlertDispatchView
        {
            DispatcherRunning = _alertHealth.IsDispatcherRunning,
            DispatcherEnabled = _alertHealth.IsDispatcherEnabled,
            StoragePollFailing = _alertHealth.IsStoragePollFailing,
            LastPollAt = _alertHealth.LastPollAt,
            BacklogObservedAt = observation?.ObservedAt,
            PendingCount = backlog?.PendingCount,
            DeadLetteredCount = backlog?.DeadLetteredCount,
            RetryingCount = backlog?.RetryingCount,
            OldestItemAgeSeconds = backlog?.OldestItemAt is { } oldestItemAt
                ? Math.Max(0, (long)(now - oldestItemAt).TotalSeconds)
                : null,
            Channels = backlog?.Channels
                .OrderBy(static channel => channel.ChannelType)
                .Select(channel => new OpsAlertDispatchChannelView
                {
                    Channel = channel.ChannelType.ToExternalName(),
                    Paused = channel.IsPaused,
                    PendingCount = channel.PendingCount,
                    RetryingCount = channel.RetryingCount,
                    DeadLetteredCount = channel.DeadLetteredCount,
                    OldestItemAgeSeconds = Math.Max(0, (long)(now - channel.OldestItemAt).TotalSeconds),
                })
                .ToList() ?? [],
        };
    }

    private static OpsDeployReadinessView BuildDeployView(DeployPreflightSnapshot snapshot, DeployPreflightPlatformRelease skew)
    {
        return new OpsDeployReadinessView
        {
            Status = snapshot.Status,
            ReadyForCoordinatedDeploy = snapshot.ReadyForCoordinatedDeploy,
            PendingMigrationsCount = snapshot.Migration.PendingScripts.Count,
            PendingContractScriptsCount = snapshot.Migration.PendingContractScripts.Count,
            PlatformRelease = new OpsPlatformReleaseView
            {
                ReleaseVersion = skew.ReleaseVersion,
                ReleaseDeclared = skew.ReleaseDeclared,
                IsCoVersioned = skew.IsCoVersioned,
                SkewedIds = skew.SkewedIds,
            },
        };
    }
}
