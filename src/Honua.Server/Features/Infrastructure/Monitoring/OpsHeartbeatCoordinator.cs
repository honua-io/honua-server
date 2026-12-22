// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Health;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Infrastructure.Monitoring;

namespace Honua.Server.Features.Infrastructure.Monitoring;

internal sealed class OpsHeartbeatCoordinator(
    IExecutionJobStore jobStore,
    IOpsHeartbeatPublisher publisher,
    IServiceScopeFactory? scopeFactory = null)
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PublishDeadline = TimeSpan.FromSeconds(10);

    private readonly string _owner = Guid.NewGuid().ToString("N");
    private long _lastUnleasedPublishUtcTicks;

    public async Task PublishAsync(string stackName, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(PublishDeadline);

        var signals = await ReadLocalSignalsAsync(deadline.Token).ConfigureAwait(false);
        var leaseKey = $"ops-heartbeat:{stackName}";
        bool acquired;
        try
        {
            acquired = await jobStore.TryAcquireLeaseAsync(leaseKey, _owner,
                LeaseDuration, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            using var fallbackDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            fallbackDeadline.CancelAfter(PublishDeadline);
            await PublishDegradedWithoutLeaseAsync(stackName, signals, fallbackDeadline.Token).ConfigureAwait(false);
            return;
        }

        if (!acquired)
        {
            return;
        }

        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            var snapshot = await BuildSampledSnapshotAsync(signals, deadline.Token)
                .ConfigureAwait(false);
            await publisher.PublishAsync(stackName, snapshot, deadline.Token).ConfigureAwait(false);
        }
        catch
        {
            await ReleaseLeaseBestEffortAsync(leaseKey).ConfigureAwait(false);
            throw;
        }
    }

    private async Task PublishDegradedWithoutLeaseAsync(
        string stackName,
        LocalSignals signals,
        CancellationToken cancellationToken)
    {
        if (!TryClaimUnleasedWindow(signals.Now))
        {
            return;
        }

        var degraded = signals with { IsReady = false };
        var snapshot = BuildLocalOnlySnapshot(degraded);
        await publisher.PublishAsync(stackName, snapshot, cancellationToken).ConfigureAwait(false);
    }

    private bool TryClaimUnleasedWindow(DateTimeOffset now)
    {
        var nowTicks = now.UtcTicks;
        var previousTicks = Interlocked.Read(ref _lastUnleasedPublishUtcTicks);
        if (previousTicks != 0 && nowTicks - previousTicks < LeaseDuration.Ticks)
        {
            return false;
        }

        return Interlocked.CompareExchange(ref _lastUnleasedPublishUtcTicks, nowTicks, previousTicks) == previousTicks;
    }

    private async Task<LocalSignals> ReadLocalSignalsAsync(CancellationToken cancellationToken)
    {
        if (scopeFactory is null)
        {
            return new LocalSignals { IsReady = true, Now = DateTimeOffset.UtcNow };
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        var isReady = await CheckReadinessAsync(services.GetService<IReadinessCheckService>(), cancellationToken)
            .ConfigureAwait(false);
        var migrationFailed = services.GetService<MigrationState>()?.IsFailed == true;
        var selfCheckFailures = services.GetService<OpsSelfChecks>()?.CurrentFailureCount;
        var alertSummary = services.GetService<IAlertDeliveryHealthTracker>()?.GetSummary()
            ?? AlertDeliveryHealthSummary.Healthy;

        return new LocalSignals
        {
            IsReady = isReady,
            MigrationFailed = migrationFailed,
            SelfCheckFailures = selfCheckFailures,
            AlertDeliveryDegraded = alertSummary.IsDegraded,
            AlertDeliveryFailedCount = alertSummary.TotalFailureCount,
            Now = now,
        };
    }

    private static async Task<bool> CheckReadinessAsync(
        IReadinessCheckService? readiness,
        CancellationToken cancellationToken)
    {
        if (readiness is null)
        {
            return true;
        }

        try
        {
            var result = await readiness.CheckReadinessAsync(cancellationToken).ConfigureAwait(false);
            return result.IsReady;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<OpsHeartbeatSnapshot> BuildSampledSnapshotAsync(
        LocalSignals signals,
        CancellationToken cancellationToken)
    {
        var (failedJobsCount, queueBacklogDepth) = await SampleJobCountsAsync(signals.Now, cancellationToken)
            .ConfigureAwait(false);

        return BuildLocalOnlySnapshot(signals) with
        {
            FailedJobsCount = failedJobsCount,
            QueueBacklogDepth = queueBacklogDepth,
        };
    }

    private static OpsHeartbeatSnapshot BuildLocalOnlySnapshot(LocalSignals signals)
        => new()
        {
            IsReady = signals.IsReady,
            MigrationFailed = signals.MigrationFailed,
            SelfCheckFailures = signals.SelfCheckFailures,
            AlertDeliveryDegraded = signals.AlertDeliveryDegraded,
            AlertDeliveryFailedCount = signals.AlertDeliveryFailedCount,
            Timestamp = signals.Now,
        };

    private async Task<(long? FailedJobs, long? BacklogDepth)> SampleJobCountsAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        long? failedJobs = null;
        long? backlogDepth = null;
        try
        {
            var failed = await OpsFindingsService.QueryRecentFailedJobsAsync(jobStore, now, cancellationToken)
                .ConfigureAwait(false);
            failedJobs = failed.Count;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            // Leave unsampled rather than fabricating a zero count or blocking other health metrics.
        }

        try
        {
            var active = await jobStore.ListActiveAsync(kind: null, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            backlogDepth = active is null ? null : ControlPlaneTelemetry.ComputeQueueDepth(active).Sum(static e => e.Count);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            // Leave unsampled rather than fabricating a zero count or blocking other health metrics.
        }

        return (failedJobs, backlogDepth);
    }

    private async Task ReleaseLeaseBestEffortAsync(string leaseKey)
    {
        try
        {
            using var releaseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await jobStore.ReleaseLeaseAsync(leaseKey, _owner, releaseTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Best-effort release so another replica can publish promptly after a transient failure.
        }
    }

    private sealed record LocalSignals
    {
        public bool IsReady { get; init; }

        public bool MigrationFailed { get; init; }

        public int? SelfCheckFailures { get; init; }

        public bool AlertDeliveryDegraded { get; init; }

        public long AlertDeliveryFailedCount { get; init; }

        public DateTimeOffset Now { get; init; }
    }
}
