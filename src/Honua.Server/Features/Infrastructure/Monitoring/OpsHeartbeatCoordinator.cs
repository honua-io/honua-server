// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Infrastructure.Health;
using Honua.Core.Features.Observability.Abstractions;

namespace Honua.Server.Features.Infrastructure.Monitoring;

// Ready and not-ready tasks report under separate leases, so neither can use up the other's reporting window.
internal sealed class OpsHeartbeatCoordinator(
    IExecutionJobStore jobStore,
    IOpsHeartbeatPublisher publisher,
    IServiceScopeFactory? scopeFactory = null)
{
    // Short enough that an alarm period of one minute always holds a report from a task that speaks for itself.
    internal static readonly TimeSpan OwnReportInterval = TimeSpan.FromSeconds(30);

    // Wait long enough that normal startup or rolling replacement does not emit TaskNotReady.
    internal static readonly TimeSpan SustainedNotReadyThreshold = TimeSpan.FromMinutes(3);

    private const string ReadyMarkerOwner = "ready";
    private const int ReadyMarkerAttempts = 3;
    private static readonly TimeSpan ReportWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReportTimeout = TimeSpan.FromSeconds(10);

    // Outlasts the gap between two reports of ready tasks.
    private static readonly TimeSpan ReadyMarkerValidity = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan ReadyMarkerProbeHold = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReadyMarkerRetryDelay = TimeSpan.FromMilliseconds(250);

    private readonly string _owner = Guid.NewGuid().ToString("N");
    private DateTimeOffset? _notReadyReportedAt;
    private DateTimeOffset? _notReadySince;

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    internal TimeSpan ReadinessTimeout { get; init; } = TimeSpan.FromSeconds(10);

    internal TimeSpan NotReadyLeaseTimeout { get; init; } = TimeSpan.FromSeconds(3);

    public async Task PublishAsync(string stackName, CancellationToken cancellationToken)
    {
        var (readiness, sampler) = await InspectHostAsync(cancellationToken).ConfigureAwait(false);
        var leaseKey = $"ops-heartbeat:{stackName}";
        if (readiness is null || readiness.IsReady)
        {
            _notReadySince = null;
            await ReportReadyAsync(new(stackName, leaseKey), sampler, cancellationToken).ConfigureAwait(false);
        }
        else if (sampler is not null)
        {
            await ReportNotReadyAsync(
                new NotReadyReport { Target = new(stackName, $"{leaseKey}:not-ready"), Sampler = sampler, Readiness = readiness },
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<(ReadinessResult? Readiness, OpsHeartbeatHealthMetricsSampler? Sampler)> InspectHostAsync(
        CancellationToken cancellationToken)
    {
        if (scopeFactory is null)
        {
            return (null, null);
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var sampler = scope.ServiceProvider.GetService<OpsHeartbeatHealthMetricsSampler>();
        var readiness = scope.ServiceProvider.GetService<IReadinessCheckService>();
        return (readiness is null ? null : await CheckReadinessAsync(readiness, cancellationToken).ConfigureAwait(false), sampler);
    }

    private async Task<ReadinessResult> CheckReadinessAsync(IReadinessCheckService readiness, CancellationToken cancellationToken)
    {
        using var limit = LimitedTo(ReadinessTimeout, cancellationToken);
        try
        {
            return await readiness.CheckReadinessAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsOwnFailure(ex, cancellationToken))
        {
            return ReadinessResult.NotReady(ex.GetType().Name, "readiness_check_failed", ex);
        }
    }

    private async Task ReportReadyAsync(
        ReportTarget target,
        OpsHeartbeatHealthMetricsSampler? sampler,
        CancellationToken cancellationToken)
    {
        using var limit = LimitedTo(ReportTimeout, cancellationToken);
        if (!await jobStore.TryAcquireLeaseAsync(target.LeaseKey, _owner, ReportWindow, limit.Token).ConfigureAwait(false))
        {
            return;
        }

        await ReleaseLeaseOnFailureAsync(target.LeaseKey, async () =>
        {
            await MarkReadyTaskAsync(target.StackName, limit.Token).ConfigureAwait(false);
            if (sampler is null)
            {
                await publisher.PublishAsync(target.StackName, limit.Token).ConfigureAwait(false);
                return;
            }

            var metrics = await sampler.SampleReadyAsync(limit.Token).ConfigureAwait(false);
            await publisher.PublishAsync(target.StackName, metrics, limit.Token).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private sealed class NotReadyReport
    {
        public required ReportTarget Target { get; init; }
        public required OpsHeartbeatHealthMetricsSampler Sampler { get; init; }
        public required ReadinessResult Readiness { get; init; }
    }

    private async Task ReportNotReadyAsync(NotReadyReport report, CancellationToken cancellationToken)
    {
        _notReadySince ??= Clock.GetUtcNow();
        using var limit = LimitedTo(NotReadyLeaseTimeout + ReportTimeout, cancellationToken);
        switch (await ChooseNotReadyScopeAsync(report.Target, cancellationToken).ConfigureAwait(false))
        {
            case NotReadyScope.Stack:
                await ReleaseLeaseOnFailureAsync(report.Target.LeaseKey, async () =>
                    await PublishNotReadyAsync(report.Target.StackName, report.Sampler, limit.Token).ConfigureAwait(false)).ConfigureAwait(false);
                break;
            case NotReadyScope.TaskWithoutDatabase when IsOwnReportDue():
                await PublishNotReadyAsync(report.Target.StackName, report.Sampler, limit.Token).ConfigureAwait(false);
                break;
            case NotReadyScope.TaskOnly when IsOwnReportDue():
                var notReadyDuration = Clock.GetUtcNow() - _notReadySince.Value;
                var sustained = notReadyDuration >= SustainedNotReadyThreshold;
                if (sustained)
                {
                    report.Sampler.LogSustainedNotReady(notReadyDuration, report.Readiness);
                }

                var metrics = sustained
                    ? report.Sampler.SampleThisTaskOnly() with { TaskNotReady = true }
                    : report.Sampler.SampleThisTaskOnly();
                await publisher.PublishAsync(report.Target.StackName, metrics, limit.Token).ConfigureAwait(false);
                _notReadyReportedAt = Clock.GetUtcNow();
                break;
        }
    }

    private async Task<NotReadyScope> ChooseNotReadyScopeAsync(ReportTarget target, CancellationToken cancellationToken)
    {
        using var limit = LimitedTo(NotReadyLeaseTimeout, cancellationToken);
        var holdsLease = false;
        try
        {
            holdsLease = await jobStore.TryAcquireLeaseAsync(target.LeaseKey, _owner, ReportWindow, limit.Token).ConfigureAwait(false);
            if (!holdsLease)
            {
                return NotReadyScope.TaskOnly;
            }

            if (!await HasReadyTaskAsync(target.StackName, limit.Token).ConfigureAwait(false))
            {
                return NotReadyScope.Stack;
            }

            await ReleaseLeaseBestEffortAsync(target.LeaseKey).ConfigureAwait(false);
            return NotReadyScope.TaskOnly;
        }
        catch (Exception ex) when (IsOwnFailure(ex, cancellationToken))
        {
            if (holdsLease)
            {
                await ReleaseLeaseBestEffortAsync(target.LeaseKey).ConfigureAwait(false);
            }

            return NotReadyScope.TaskWithoutDatabase;
        }
    }

    private async Task PublishNotReadyAsync(
        string stackName,
        OpsHeartbeatHealthMetricsSampler sampler,
        CancellationToken cancellationToken)
    {
        var metrics = await sampler.SampleNotReadyAsync(cancellationToken).ConfigureAwait(false);
        await publisher.PublishAsync(stackName, metrics, cancellationToken).ConfigureAwait(false);
        _notReadyReportedAt = Clock.GetUtcNow();
    }

    private bool IsOwnReportDue() => !(Clock.GetUtcNow() - _notReadyReportedAt < OwnReportInterval);

    // Every ready task marks under one shared owner, so any of them can extend the marker.
    // A task that is not ready can hold it for a moment while it looks for a ready one.
    private async Task MarkReadyTaskAsync(string stackName, CancellationToken cancellationToken)
    {
        var markerKey = ReadyMarkerKey(stackName);
        for (var attempt = 1; ; attempt++)
        {
            if (await jobStore.RenewLeaseAsync(markerKey, ReadyMarkerOwner, ReadyMarkerValidity, cancellationToken).ConfigureAwait(false)
                || await jobStore.TryAcquireLeaseAsync(markerKey, ReadyMarkerOwner, ReadyMarkerValidity, cancellationToken).ConfigureAwait(false)
                || attempt == ReadyMarkerAttempts)
            {
                return;
            }

            await Task.Delay(ReadyMarkerRetryDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    // The marker can be taken only when no ready task holds it; it is given back at once for the next ready task.
    private async Task<bool> HasReadyTaskAsync(string stackName, CancellationToken cancellationToken)
    {
        var markerKey = ReadyMarkerKey(stackName);
        if (!await jobStore.TryAcquireLeaseAsync(markerKey, _owner, ReadyMarkerProbeHold, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        await jobStore.ReleaseLeaseAsync(markerKey, _owner, cancellationToken).ConfigureAwait(false);
        return false;
    }

    private static string ReadyMarkerKey(string stackName) => $"ops-heartbeat:{stackName}:ready-task";

    private async Task ReleaseLeaseOnFailureAsync(string leaseKey, Func<Task> report)
    {
        try
        {
            await report().ConfigureAwait(false);
        }
        catch
        {
            await ReleaseLeaseBestEffortAsync(leaseKey).ConfigureAwait(false);
            throw;
        }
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

    private static CancellationTokenSource LimitedTo(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        return limit;
    }

    private static bool IsOwnFailure(Exception exception, CancellationToken cancellationToken)
        => exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested;

    private enum NotReadyScope
    {
        Stack,
        TaskOnly,

        // Tasks cannot take turns or see each other, so each one reports that it is not ready.
        TaskWithoutDatabase,
    }

    private sealed record ReportTarget(string StackName, string LeaseKey);
}
