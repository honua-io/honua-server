// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Alerts;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Infrastructure.Health;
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
    internal TimeSpan JobStoreSampleTimeout { get; init; } = TimeSpan.FromSeconds(3);

    public Task<OpsHeartbeatHealthMetrics> SampleReadyAsync(CancellationToken cancellationToken)
        => SampleAsync(OpsReadinessStatus.Ready, cancellationToken);

    public Task<OpsHeartbeatHealthMetrics> SampleNotReadyAsync(CancellationToken cancellationToken)
        => SampleAsync(OpsReadinessStatus.NotReady, cancellationToken);

    // What another task cannot report on behalf of this one.
    public OpsHeartbeatHealthMetrics SampleThisTaskOnly()
        => new() { MigrationFailed = services.GetService<MigrationState>() is { IsFailed: true } ? true : null };

    public void LogSustainedNotReady(TimeSpan duration, ReadinessResult readiness)
        => TaskSustainedNotReady(
            logger,
            Environment.MachineName,
            (int)Math.Max(0, duration.TotalSeconds),
            readiness.ReasonCode ?? "unspecified",
            readiness.Message);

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
        if (alertHealth.IsStoragePollFailing || !alertHealth.IsDispatcherRunning)
        {
            return (true, backlog?.DeadLetteredCount);
        }

        if (backlog is null)
        {
            return (null, null);
        }

        var degraded = backlog.DeadLetteredCount >= options.AlertDispatchDeadLetterThreshold
            || backlog.PendingCount >= options.AlertDispatchPendingBacklogThreshold;
        return (degraded, backlog.DeadLetteredCount);
    }

    private async Task<(long? FailedJobsCount, long? QueueBacklogDepth)> SampleJobStoreAsync(
        IExecutionJobStore? jobStore,
        CancellationToken cancellationToken)
    {
        if (jobStore is null)
        {
            return (null, null);
        }

        using var sampleTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        sampleTimeout.CancelAfter(JobStoreSampleTimeout);

        try
        {
            return await QueryJobStoreCountsAsync(jobStore, sampleTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            JobStoreMetricsUnavailable(logger, nameof(TimeoutException));
            return (null, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            JobStoreMetricsUnavailable(logger, ex.GetType().Name);
            return (null, null);
        }
    }

    private async Task<(long? FailedJobsCount, long? QueueBacklogDepth)> QueryJobStoreCountsAsync(
        IExecutionJobStore jobStore,
        CancellationToken cancellationToken)
    {
        var activeJobs = await jobStore.ListActiveAsync(kind: null, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var recentFailures = await OpsFindingsService
            .QueryRecentFailedJobsAsync(jobStore, timeProvider.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);
        if (recentFailures.HasUnreadPages)
        {
            JobStoreFailedCountTruncated(logger, recentFailures.Jobs.Count);
        }

        return (recentFailures.Jobs.Count, activeJobs.Count);
    }

    [LoggerMessage(
        EventId = 8433,
        Level = LogLevel.Warning,
        Message = "Job store health metrics omitted from operations heartbeat ({FailureClass}).")]
    private static partial void JobStoreMetricsUnavailable(ILogger logger, string failureClass);

    [LoggerMessage(
        EventId = 8435,
        Level = LogLevel.Warning,
        Message = "FailedJobsCount heartbeat metric reached the scan cap after {Count} recent failed job(s); value is a lower bound.")]
    private static partial void JobStoreFailedCountTruncated(ILogger logger, int count);

    [LoggerMessage(
        EventId = 8437,
        Level = LogLevel.Warning,
        Message = "Task {HostName} has stayed not ready for {DurationSeconds}s while another task is ready (reasonCode={ReasonCode}, reason={Reason}).")]
    private static partial void TaskSustainedNotReady(
        ILogger logger,
        string hostName,
        int durationSeconds,
        string reasonCode,
        string reason);
}
