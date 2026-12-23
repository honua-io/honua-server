// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Alerts;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Infrastructure.Monitoring;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Infrastructure.Monitoring;

internal enum OpsReadinessStatus
{
    NotReady,
    Ready,
}

internal sealed partial class OpsHeartbeatHealthMetricsSampler(
    IServiceProvider services,
    TimeProvider timeProvider,
    ILogger<OpsHeartbeatHealthMetricsSampler> logger)
{
    public Task<OpsHeartbeatHealthMetrics> SampleReadyAsync(CancellationToken cancellationToken)
        => SampleAsync(OpsReadinessStatus.Ready, cancellationToken);

    public Task<OpsHeartbeatHealthMetrics> SampleNotReadyAsync(CancellationToken cancellationToken)
        => SampleAsync(OpsReadinessStatus.NotReady, cancellationToken);

    private async Task<OpsHeartbeatHealthMetrics> SampleAsync(
        OpsReadinessStatus readiness,
        CancellationToken cancellationToken)
    {
        var migrationState = services.GetService<MigrationState>();
        var alertHealth = services.GetService<IAlertDispatchHealth>();
        var findingsOptions = services.GetService<IOptionsMonitor<OpsFindingsOptions>>()?.CurrentValue
            ?? new OpsFindingsOptions();
        var jobStore = services.GetService<IExecutionJobStore>();
        var selfChecks = services.GetService<OpsSelfChecks>();

        var (alertDegraded, alertFailedCount) = SampleAlertDelivery(alertHealth, findingsOptions);
        var (failedJobsCount, queueBacklogDepth) = await SampleJobStoreAsync(jobStore, cancellationToken)
            .ConfigureAwait(false);

        return new OpsHeartbeatHealthMetrics
        {
            ReadinessHealthy = readiness == OpsReadinessStatus.Ready,
            MigrationFailed = migrationState?.IsFailed,
            AlertDeliveryDegraded = alertDegraded,
            AlertDeliveryFailedCount = alertFailedCount,
            FailedJobsCount = failedJobsCount,
            QueueBacklogDepth = queueBacklogDepth,
            SelfCheckFailures = selfChecks?.LastFailureCount,
        };
    }

    private static (bool? Degraded, long? FailedCount) SampleAlertDelivery(
        IAlertDispatchHealth? alertHealth,
        OpsFindingsOptions options)
    {
        if (alertHealth is not { IsDispatcherEnabled: true })
        {
            return (null, null);
        }

        var backlog = alertHealth.LastObservation?.Backlog;
        var degraded = alertHealth.IsStoragePollFailing
            || !alertHealth.IsDispatcherRunning
            || (backlog is not null
                && (backlog.DeadLetteredCount >= options.AlertDispatchDeadLetterThreshold
                    || backlog.PendingCount >= options.AlertDispatchPendingBacklogThreshold));
        return (degraded, backlog?.DeadLetteredCount);
    }

    private async Task<(long? FailedJobsCount, long? QueueBacklogDepth)> SampleJobStoreAsync(
        IExecutionJobStore? jobStore,
        CancellationToken cancellationToken)
    {
        if (jobStore is null)
        {
            return (null, null);
        }

        try
        {
            var activeJobs = await jobStore.ListActiveAsync(kind: null, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var recentFailures = await OpsFindingsService
                .QueryRecentFailedJobsAsync(jobStore, timeProvider.GetUtcNow(), cancellationToken)
                .ConfigureAwait(false);
            return (recentFailures.Jobs.Count, activeJobs.Count);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            JobStoreMetricsUnavailable(logger, ex.GetType().Name);
            return (null, null);
        }
    }

    [LoggerMessage(
        EventId = 8433,
        Level = LogLevel.Warning,
        Message = "Job store health metrics omitted from operations heartbeat ({FailureClass}).")]
    private static partial void JobStoreMetricsUnavailable(ILogger logger, string failureClass);
}
