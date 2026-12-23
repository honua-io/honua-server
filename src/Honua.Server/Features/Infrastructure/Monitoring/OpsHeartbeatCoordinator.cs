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
    IServiceScopeFactory? scopeFactory = null,
    TimeProvider? timeProvider = null)
{
    // Short enough that an alarm period of one minute always holds a report from a task without a database.
    internal static readonly TimeSpan ReportIntervalWithoutDatabase = TimeSpan.FromSeconds(30);

    private const string ReadyMarkerOwner = "ready";
    private static readonly TimeSpan ReportWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReportTimeout = TimeSpan.FromSeconds(10);

    // Outlasts the gap between two reports of ready tasks.
    private static readonly TimeSpan ReadyMarkerValidity = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan ReadyMarkerProbeHold = TimeSpan.FromSeconds(5);

    private readonly string _owner = Guid.NewGuid().ToString("N");
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private DateTimeOffset? _reportedWithoutDatabaseAt;

    internal TimeSpan ReadinessTimeout { get; init; } = TimeSpan.FromSeconds(10);

    internal TimeSpan NotReadyLeaseTimeout { get; init; } = TimeSpan.FromSeconds(3);

    public async Task PublishAsync(string stackName, CancellationToken cancellationToken)
    {
        var (isReady, sampler) = await InspectHostAsync(cancellationToken).ConfigureAwait(false);
        var leaseKey = $"ops-heartbeat:{stackName}";
        if (isReady)
        {
            await ReportReadyAsync(new(stackName, leaseKey), sampler, cancellationToken).ConfigureAwait(false);
        }
        else if (sampler is not null)
        {
            await ReportNotReadyAsync(new(stackName, $"{leaseKey}:not-ready"), sampler, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<(bool IsReady, OpsHeartbeatHealthMetricsSampler? Sampler)> InspectHostAsync(
        CancellationToken cancellationToken)
    {
        if (scopeFactory is null)
        {
            return (true, null);
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var sampler = scope.ServiceProvider.GetService<OpsHeartbeatHealthMetricsSampler>();
        var readiness = scope.ServiceProvider.GetService<IReadinessCheckService>();
        return (readiness is null || await IsReadyAsync(readiness, cancellationToken).ConfigureAwait(false), sampler);
    }

    private async Task<bool> IsReadyAsync(IReadinessCheckService readiness, CancellationToken cancellationToken)
    {
        using var limit = LimitedTo(ReadinessTimeout, cancellationToken);
        try
        {
            return (await readiness.CheckReadinessAsync(limit.Token).ConfigureAwait(false)).IsReady;
        }
        catch (Exception ex) when (IsOwnFailure(ex, cancellationToken))
        {
            return false;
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

    private async Task ReportNotReadyAsync(
        ReportTarget target,
        OpsHeartbeatHealthMetricsSampler sampler,
        CancellationToken cancellationToken)
    {
        bool anotherTaskIsReady;
        try
        {
            using var leaseLimit = LimitedTo(NotReadyLeaseTimeout, cancellationToken);
            if (!await jobStore.TryAcquireLeaseAsync(target.LeaseKey, _owner, ReportWindow, leaseLimit.Token).ConfigureAwait(false))
            {
                return;
            }

            anotherTaskIsReady = await HasReadyTaskAsync(target.StackName, leaseLimit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsOwnFailure(ex, cancellationToken))
        {
            await ReportWithoutDatabaseAsync(target.StackName, sampler, cancellationToken).ConfigureAwait(false);
            return;
        }

        await ReleaseLeaseOnFailureAsync(target.LeaseKey, async () =>
        {
            using var limit = LimitedTo(ReportTimeout, cancellationToken);
            var metrics = anotherTaskIsReady
                ? sampler.SampleFailureOfThisTask()
                : await sampler.SampleNotReadyAsync(limit.Token).ConfigureAwait(false);
            if (metrics is not null)
            {
                await publisher.PublishAsync(target.StackName, metrics, limit.Token).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
    }

    // Without the database the tasks cannot take turns or see each other, so each one reports its own state.
    private async Task ReportWithoutDatabaseAsync(
        string stackName,
        OpsHeartbeatHealthMetricsSampler sampler,
        CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        if (now - _reportedWithoutDatabaseAt < ReportIntervalWithoutDatabase)
        {
            return;
        }

        using var limit = LimitedTo(ReportTimeout, cancellationToken);
        var metrics = await sampler.SampleNotReadyAsync(limit.Token).ConfigureAwait(false);
        await publisher.PublishAsync(stackName, metrics, limit.Token).ConfigureAwait(false);
        _reportedWithoutDatabaseAt = now;
    }

    // Every ready task marks under one shared owner, so any of them can extend the marker.
    private async Task MarkReadyTaskAsync(string stackName, CancellationToken cancellationToken)
    {
        var markerKey = ReadyMarkerKey(stackName);
        if (!await jobStore.RenewLeaseAsync(markerKey, ReadyMarkerOwner, ReadyMarkerValidity, cancellationToken).ConfigureAwait(false))
        {
            await jobStore.TryAcquireLeaseAsync(markerKey, ReadyMarkerOwner, ReadyMarkerValidity, cancellationToken).ConfigureAwait(false);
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

    private sealed record ReportTarget(string StackName, string LeaseKey);
}
