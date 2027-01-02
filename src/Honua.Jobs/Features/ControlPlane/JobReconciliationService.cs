// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed class JobReconciliationScheduledTickHandler(JobReconciliationService service)
    : Honua.Core.Features.ControlPlane.Abstractions.IScheduledTickHandler
{
    public Honua.Core.Features.ControlPlane.Abstractions.ScheduledTickKind Kind
        => Honua.Core.Features.ControlPlane.Abstractions.ScheduledTickKind.JobReconciliation;

    public Task RunTickAsync(CancellationToken cancellationToken = default)
        => service.SweepActiveJobsAsync(cancellationToken);
}

internal sealed partial class JobReconciliationService(
    IExecutionJobStore jobStore,
    IJobQueue jobQueue,
    IQueueClaimReconciler claimReconciler,
    ExecutionJobCancellationTokens cancellationTokens,
    IEnumerable<IJobTerminalCallback> terminalCallbacks,
    IExecutionLogStore? logStore,
    ILogger<JobReconciliationService> logger,
    JobReconciliationContext? context = null) : BackgroundService
{
    private readonly IJobStoreClock _storeClock = context?.StoreClock ?? jobStore as IJobStoreClock ?? NodeJobStoreClock.Instance;
    private readonly IReconcilableJobSource _reconcilableJobs = context?.ReconcilableJobs ?? jobStore as IReconcilableJobSource ?? new ActiveJobsReconcilableJobSource(jobStore);
    private readonly IReadOnlyList<IBatchComputeBackend> _backends = (context?.Backends ?? []).ToArray();
    private long? _lastStoreInterruptionTimestamp;

    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StaleClaimThreshold = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StoreStallThreshold = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LogRetention = TimeSpan.FromDays(7);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Log.ReconciliationStarted(logger);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepActiveJobsAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Deliberately broad: a single failed sweep must not crash this background
                // service; log and retry on the next sweep interval.
                Log.ReconciliationSweepFailed(logger, ex);
            }

            try
            {
                await Task.Delay(SweepInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        Log.ReconciliationStopped(logger);
    }

    internal async Task SweepActiveJobsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await SweepCandidatesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            _lastStoreInterruptionTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            throw;
        }
    }

    // After a store outage every stored heartbeat is older than the outage, whether or not its
    // worker is alive. Workers get one heartbeat timeout of uninterrupted store access to beat
    // again before a heartbeat is treated as expired. A read that stalls counts as an outage: the
    // store retries through a short one and then answers as if nothing happened.
    private bool WorkersHadTimeToHeartbeatSinceLastStoreInterruption(ExecutionJobRecord job)
        => _lastStoreInterruptionTimestamp is not { } interruptedAt
            || System.Diagnostics.Stopwatch.GetElapsedTime(interruptedAt) >= (job.HeartbeatPolicy ?? JobHeartbeatPolicy.Default).Timeout;

    private async Task SweepCandidatesAsync(CancellationToken cancellationToken)
    {
        var readsStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var activeJobs = await _reconcilableJobs.ListExpiryAndDispatchCandidatesAsync(cancellationToken).ConfigureAwait(false);
        var now = await _storeClock.GetUtcNowAsync(cancellationToken).ConfigureAwait(false);
        if (System.Diagnostics.Stopwatch.GetElapsedTime(readsStarted) > StoreStallThreshold)
        {
            _lastStoreInterruptionTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        var reconciled = 0;

        foreach (var job in activeJobs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (job.Status is ExecutionJobStatus.Queued)
            {
                // Creation can commit just before request cancellation or process loss.
                // Queued initial local records are dispatch intent, even if no pending
                // queue membership was ever written. Re-read to avoid repairing a stale
                // snapshot; atomic enqueue refuses deliveries already in the claimed set.
                if (ExecutionJobSubmissionHelper.NeedsLocalDispatchRepair(job))
                {
                    var current = await jobStore.GetAsync(job.OperationId, cancellationToken).ConfigureAwait(false);
                    if (current != null && ExecutionJobSubmissionHelper.NeedsLocalDispatchRepair(current))
                    {
                        await jobQueue.EnqueueAsync(current.OperationId, current.Priority, cancellationToken).ConfigureAwait(false);
                    }
                }
                continue;
            }

            // Timeout takes precedence: timed-out jobs must fail terminally
            // even when the heartbeat has also expired and retries remain.
            if (ShouldExpireTimeout(job, now))
            {
                if (await HandleTimeoutExpiryAsync(job, now, cancellationToken).ConfigureAwait(false))
                {
                    reconciled++;
                }

                continue;
            }

            // A record submitted to an external provider (AWS/Azure Batch, a Kubernetes Job, the local
            // process pool) is claimed by the execution worker that provider launched, not by this
            // host's queue. Its liveness belongs to the provider: the execution-job reconciler observes
            // the provider job and owns its retry. Requeueing it on heartbeat expiry would push a remote
            // attempt into this host's local queue. The terminal timeout above still applies.
            if (IsProviderOwned(job))
            {
                continue;
            }

            if (ShouldExpireHeartbeat(job, now)
                && WorkersHadTimeToHeartbeatSinceLastStoreInterruption(job)
                && await HandleHeartbeatExpiryAsync(job, now, cancellationToken).ConfigureAwait(false))
            {
                reconciled++;
            }
        }

        if (reconciled > 0)
        {
            Log.ReconciliationSweepCompleted(logger, reconciled, activeJobs.Count);
        }

        // Repair queued jobs the queue cannot deliver.
        await claimReconciler.ReconcileStaleClaimsAsync(StaleClaimThreshold, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static bool IsProviderOwned(ExecutionJobRecord job)
        => !string.Equals(job.Spec.Backend, LocalBatchComputeBackend.BackendId, StringComparison.Ordinal)
            && !string.IsNullOrEmpty(job.ProviderOperationId)
            && !string.Equals(job.ProviderOperationId, job.OperationId, StringComparison.Ordinal);

    private static bool ShouldExpireHeartbeat(ExecutionJobRecord job, DateTimeOffset now)
    {
        if (job.Status is not (ExecutionJobStatus.Provisioning or ExecutionJobStatus.Running))
        {
            return false;
        }

        var lastHeartbeat = job.LastHeartbeatAt ?? job.ClaimedAt;
        if (!lastHeartbeat.HasValue)
        {
            return false;
        }

        var policy = job.HeartbeatPolicy ?? JobHeartbeatPolicy.Default;
        return policy.IsExpired(lastHeartbeat.Value, now);
    }

    private static bool ShouldExpireTimeout(ExecutionJobRecord job, DateTimeOffset now)
    {
        if (job.Status is not (ExecutionJobStatus.Provisioning or ExecutionJobStatus.Running))
        {
            return false;
        }

        var startedAt = job.ClaimedAt ?? (IsProviderOwned(job) ? job.CreatedAt : null);
        if (!startedAt.HasValue)
        {
            return false;
        }

        var policy = job.TimeoutPolicy ?? JobTimeoutPolicy.Default;
        return policy.IsExpired(startedAt.Value, now);
    }

    private async Task<bool> HandleHeartbeatExpiryAsync(
        ExecutionJobRecord snapshot,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // Re-read the current record to avoid overwriting a job that completed
        // between the sweep snapshot and this handler invocation.
        var current = await jobStore.GetAsync(snapshot.OperationId, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (IsStaleSnapshot(snapshot, current))
        {
            Log.ReconciliationSkippedStale(logger, snapshot.OperationId, current?.Status.ToString() ?? "deleted");
            return false;
        }

        // Re-validate heartbeat expiry against the fresh record. A heartbeat
        // landing between the sweep snapshot and this handler means the worker
        // is still alive — skip the transition to avoid duplicate execution.
        var freshNow = await _storeClock.GetUtcNowAsync(cancellationToken).ConfigureAwait(false);
        if (!ShouldExpireHeartbeat(current!, freshNow))
        {
            Log.ReconciliationSkippedHeartbeatRefreshed(logger, snapshot.OperationId);
            return false;
        }

        if (ExecutionJobCancellationHelper.RequiresCommitRecovery(current!))
        {
            return await RequeueLostImportRecoveryAsync(current!, freshNow, cancellationToken).ConfigureAwait(false);
        }

        // If cancellation was durably requested before the heartbeat expired,
        // honour it with a terminal Cancelled state instead of retrying. The
        // worker either never observed the signal or crashed before acting on it.
        if (current!.CancellationRequestedAt.HasValue)
        {
            return await TransitionToCancelledFromDurableSignalAsync(current, snapshot.ClaimedBy!, cancellationToken).ConfigureAwait(false);
        }

        var retryPolicy = current.RetryPolicy ?? JobRetryPolicy.Default;

        if (retryPolicy.ShouldRetry(current.AttemptCount))
        {
            // Re-read before the retry write to catch cancellation signals
            // that arrived between the initial check and this write.
            var preRetry = await jobStore.GetAsync(current!.OperationId, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (IsStaleSnapshot(snapshot, preRetry))
            {
                return false;
            }

            if (preRetry!.CancellationRequestedAt.HasValue)
            {
                return await TransitionToCancelledFromDurableSignalAsync(preRetry, snapshot.ClaimedBy!, cancellationToken).ConfigureAwait(false);
            }

            // The cancellation read above also observes concurrent heartbeat writes.
            // Validate that exact CAS version: an earlier expiry check cannot authorize
            // recovery of a worker that has since reported it is alive.
            if (!ShouldExpireHeartbeat(preRetry, await _storeClock.GetUtcNowAsync(cancellationToken).ConfigureAwait(false)))
            {
                Log.ReconciliationSkippedHeartbeatRefreshed(logger, snapshot.OperationId);
                return false;
            }

            Log.HeartbeatExpiredRetrying(logger, preRetry.OperationId, preRetry.AttemptCount, retryPolicy.MaxAttempts);

            var delay = retryPolicy.ComputeDelay(preRetry.AttemptCount + 1);
            var abandoned = preRetry with
            {
                Status = ExecutionJobStatus.Queued,
                ClaimedBy = null,
                ClaimedAt = null,
                LastHeartbeatAt = null,
                UpdatedAt = now,
                CurrentPhase = $"Retrying (attempt {preRetry.AttemptCount + 1}/{retryPolicy.MaxAttempts})",
                PercentComplete = null,
                ErrorMessage = null,
                ErrorCode = null,
                ProviderOperationId = null,
                RasterExecutionJson = null,
                CompletedAt = null,
                ArtifactReferences = preRetry.CommittedEffectReferences,
                NextRetryAt = delay > TimeSpan.Zero ? now.Add(delay) : null
            };
            if (!await jobStore.TrySetAsync(abandoned, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            ControlPlaneTelemetry.RecordExecutionTransition(preRetry, abandoned);

            // Revoke the stale CTS immediately after the authoritative store
            // transition to Queued, before the queue write. If RequeueAsync
            // fails, cancel paths will not delegate to the dead worker and
            // the stale-claim reconciler will repair the queue state.
            cancellationTokens.Revoke(preRetry.OperationId, snapshot.ClaimedBy!);

            // The store transition committed, so the lost attempt is recorded even if the queue write fails.
            try
            {
                await jobQueue.RequeueAsync(
                    preRetry.OperationId,
                    preRetry.Priority,
                    delay > TimeSpan.Zero ? delay : null,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await RecordLostAttemptAsync(preRetry, now, retryPolicy.MaxAttempts).ConfigureAwait(false);
            }
        }
        else
        {
            // Re-read before the fail write to catch late cancellation signals.
            var preFail = await jobStore.GetAsync(current!.OperationId, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (IsStaleSnapshot(snapshot, preFail))
            {
                return false;
            }

            if (preFail!.CancellationRequestedAt.HasValue)
            {
                return await TransitionToCancelledFromDurableSignalAsync(preFail, snapshot.ClaimedBy!, cancellationToken).ConfigureAwait(false);
            }

            // The cancellation read above also observes concurrent heartbeat writes.
            // Validate that exact CAS version: an earlier expiry check cannot authorize
            // recovery of a worker that has since reported it is alive.
            if (!ShouldExpireHeartbeat(preFail, await _storeClock.GetUtcNowAsync(cancellationToken).ConfigureAwait(false)))
            {
                Log.ReconciliationSkippedHeartbeatRefreshed(logger, snapshot.OperationId);
                return false;
            }

            Log.HeartbeatExpiredFailed(logger, preFail.OperationId, preFail.AttemptCount);

            var failed = ExecutionJobCancellationHelper.SettleTerminal(preFail, preFail with
            {
                Status = ExecutionJobStatus.Failed,
                UpdatedAt = now,
                CompletedAt = now,
                ErrorMessage = $"Worker heartbeat expired after {preFail.AttemptCount} attempt(s).",
                CurrentPhase = "Failed (heartbeat expired)"
            });
            if (!await jobStore.TrySetAsync(failed, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            ControlPlaneTelemetry.RecordExecutionTransition(preFail, failed);

            cancellationTokens.Revoke(preFail.OperationId, snapshot.ClaimedBy!);

            // Both catches below are deliberately broad: the durable job record already
            // transitioned to Failed above, so a queue/log-store failure here is
            // best-effort cleanup that must not fail the sweep — the stale-claim
            // reconciler and log TTL cover the recovery path.
            try
            {
                await jobQueue.RemoveAsync(preFail.OperationId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.QueueRemovalFailed(logger, preFail.OperationId, ex);
            }

            await RecordLostAttemptAsync(preFail, now, retryPolicy.MaxAttempts).ConfigureAwait(false);

            if (logStore != null)
            {
                try
                {
                    await logStore.SetRetentionAsync(preFail.OperationId, LogRetention, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Log.LogRetentionFailed(logger, preFail.OperationId, ex);
                }
            }

            await NotifyTerminalAsync(failed, CancellationToken.None).ConfigureAwait(false);
        }

        return true;
    }

    private async Task<bool> HandleTimeoutExpiryAsync(
        ExecutionJobRecord snapshot,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // Re-read the current record to avoid overwriting a job that completed
        // between the sweep snapshot and this handler invocation.
        var current = await jobStore.GetAsync(snapshot.OperationId, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (IsStaleSnapshot(snapshot, current))
        {
            Log.ReconciliationSkippedStale(logger, snapshot.OperationId, current?.Status.ToString() ?? "deleted");
            return false;
        }

        // Re-validate timeout expiry against the fresh record. A requeued-and-
        // reclaimed job (possibly by the same worker) will have a fresh ClaimedAt
        // that resets the timeout window — skip the transition to avoid failing
        // a new attempt that has not actually timed out.
        var freshNow = await _storeClock.GetUtcNowAsync(cancellationToken).ConfigureAwait(false);
        if (!ShouldExpireTimeout(current!, freshNow))
        {
            Log.ReconciliationSkippedTimeoutRefreshed(logger, snapshot.OperationId);
            return false;
        }

        if (ExecutionJobCancellationHelper.RequiresCommitRecovery(current!))
        {
            var recovered = await RequeueExpiredImportRecoveryAsync(current!, freshNow, cancellationToken).ConfigureAwait(false);
            if (recovered && IsProviderOwned(current!))
            {
                await TryCancelRemoteProviderAsync(current!, CancellationToken.None).ConfigureAwait(false);
            }

            return recovered;
        }

        Log.TimeoutExpired(logger, current!.OperationId);

        if (IsProviderOwned(current))
        {
            if (await CancelTimedOutProviderAsync(snapshot, current, freshNow).ConfigureAwait(false) is not { } stopped)
            {
                return false;
            }

            current = stopped;
        }

        var failed = ExecutionJobCancellationHelper.SettleTerminal(current, current with
        {
            Status = ExecutionJobStatus.Failed,
            UpdatedAt = now,
            CompletedAt = now,
            ErrorMessage = $"{ExecutionJobCancellationHelper.TimeoutErrorPrefix}{(current.TimeoutPolicy ?? JobTimeoutPolicy.Default).MaxDuration}.",
            CurrentPhase = "Failed (timeout)"
        });
        if (!await jobStore.TrySetAsync(failed, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        ControlPlaneTelemetry.RecordExecutionTransition(current, failed);

        // Signal and remove the stale CTS immediately after the authoritative
        // store transition, before the queue write.
        cancellationTokens.Revoke(current.OperationId, snapshot.ClaimedBy!);

        // Both catches below are deliberately broad — see HandleHeartbeatExpiryAsync
        // above for the same best-effort cleanup rationale.
        try
        {
            await jobQueue.RemoveAsync(current.OperationId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.QueueRemovalFailed(logger, current.OperationId, ex);
        }

        if (logStore != null)
        {
            try
            {
                await logStore.SetRetentionAsync(current.OperationId, LogRetention, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.LogRetentionFailed(logger, current.OperationId, ex);
            }
        }

        await NotifyTerminalAsync(failed, CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    // Returns the job once nothing is left to wait for, or null while the cancel is pending.
    private async Task<ExecutionJobRecord?> CancelTimedOutProviderAsync(
        ExecutionJobRecord snapshot,
        ExecutionJobRecord current,
        DateTimeOffset freshNow)
    {
        using var cancelTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // The timeout is on record before the provider call, so whoever sees the job end keeps it as the cause.
        var stamped = await StampTimeoutCancelAsync(current, freshNow, cancelTimeout.Token).ConfigureAwait(false);
        if (IsStaleSnapshot(snapshot, stamped))
        {
            return null;
        }

        var stopped = await TryCancelRemoteProviderAsync(stamped!, cancelTimeout.Token).ConfigureAwait(false);
        return stopped || !ExecutionJobCancellationHelper.MayRetryProviderCancel(stamped!, freshNow) ? stamped : null;
    }

    private async Task<ExecutionJobRecord?> StampTimeoutCancelAsync(
        ExecutionJobRecord current,
        DateTimeOffset freshNow,
        CancellationToken cancellationToken)
    {
        if (current.CancellationRequestedAt.HasValue && ExecutionJobCancellationHelper.WasCancelledByPolicy(current))
        {
            return current;
        }

        var pending = current with
        {
            CancellationRequestedAt = current.CancellationRequestedAt ?? freshNow,
            UpdatedAt = freshNow,
            ErrorMessage = $"{ExecutionJobCancellationHelper.TimeoutErrorPrefix}{(current.TimeoutPolicy ?? JobTimeoutPolicy.Default).MaxDuration}.",
            CurrentPhase = "Cancelling (timeout; waiting for the remote provider)"
        };
        return await jobStore.TrySetAsync(pending, cancellationToken: cancellationToken).ConfigureAwait(false)
            ? await jobStore.GetAsync(current.OperationId, cancellationToken).ConfigureAwait(false)
            : null;
    }

    private async Task<bool> TryCancelRemoteProviderAsync(ExecutionJobRecord job, CancellationToken cancellationToken)
    {
        var backend = _backends.Resolve(job.Spec.Backend, job.Spec.TargetKind);
        if (backend is null)
        {
            return false;
        }

        try
        {
            var observation = await backend.CancelAsync(job, cancellationToken).ConfigureAwait(false);
            return observation.Status.IsTerminal();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.QueueRemovalFailed(logger, job.OperationId, ex);
            return false;
        }
    }

    private async Task NotifyTerminalAsync(ExecutionJobRecord job, CancellationToken cancellationToken)
    {
        foreach (var callback in terminalCallbacks)
        {
            try
            {
                await callback.OnTerminalAsync(job, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Deliberately broad: one misbehaving terminal callback must not stop the
                // remaining callbacks from running, and the job's own terminal transition
                // already persisted before this notification fan-out.
                Log.TerminalCallbackFailed(logger, job.OperationId, ex);
            }
        }
    }

    private async Task<bool> TransitionToCancelledFromDurableSignalAsync(
        ExecutionJobRecord job,
        string claimedBy,
        CancellationToken cancellationToken)
    {
        Log.HeartbeatExpiredCancellationHonoured(logger, job.OperationId);

        var now = DateTimeOffset.UtcNow;
        var cancelledJob = job with
        {
            Status = ExecutionJobStatus.Cancelled,
            UpdatedAt = now,
            CompletedAt = now,
            ErrorMessage = job.CommittedEffectReferences.Count > 0
                ? JobExecutionService.CommittedCancellationWarning : "Cancelled by operator (durable signal honoured by reconciler).",
            Warnings = job.CommittedEffectReferences.Count > 0
                ? [.. job.Warnings, JobExecutionService.CommittedCancellationWarning] : job.Warnings,
            CurrentPhase = job.CommittedEffectReferences.Count > 0 ? "Cancelled after committed effects" : "Cancelled"
        };
        cancelledJob = ExecutionJobCancellationHelper.SettleTerminal(job, cancelledJob);
        if (!await jobStore.TrySetAsync(cancelledJob, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        ControlPlaneTelemetry.RecordExecutionTransition(job, cancelledJob);

        cancellationTokens.Revoke(job.OperationId, claimedBy);

        // Both catches below are deliberately broad — see HandleHeartbeatExpiryAsync
        // above for the same best-effort cleanup rationale.
        try
        {
            await jobQueue.RemoveAsync(job.OperationId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.QueueRemovalFailed(logger, job.OperationId, ex);
        }

        // Only a heartbeat expiry reaches this path: the running attempt was lost with its worker.
        await RecordLostAttemptAsync(job, now, (job.RetryPolicy ?? JobRetryPolicy.Default).MaxAttempts).ConfigureAwait(false);

        if (logStore != null)
        {
            try
            {
                await logStore.SetRetentionAsync(job.OperationId, LogRetention, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.LogRetentionFailed(logger, job.OperationId, ex);
            }
        }

        await NotifyTerminalAsync(cancelledJob, CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    private static bool IsStaleSnapshot(ExecutionJobRecord snapshot, ExecutionJobRecord? current)
        => current is null
           || current.Status is not (ExecutionJobStatus.Provisioning or ExecutionJobStatus.Running)
           || string.IsNullOrWhiteSpace(current.ClaimedBy)
           || !string.Equals(current.ClaimedBy, snapshot.ClaimedBy, StringComparison.Ordinal);

    private static partial class Log
    {
        [LoggerMessage(9040, LogLevel.Information, "Job reconciliation service started")]
        public static partial void ReconciliationStarted(ILogger logger);

        [LoggerMessage(9041, LogLevel.Information, "Job reconciliation service stopped")]
        public static partial void ReconciliationStopped(ILogger logger);

        [LoggerMessage(9042, LogLevel.Debug, "Reconciliation sweep completed: {Reconciled} reconciled out of {Total} active")]
        public static partial void ReconciliationSweepCompleted(ILogger logger, int reconciled, int total);

        [LoggerMessage(9043, LogLevel.Error, "Reconciliation sweep failed")]
        public static partial void ReconciliationSweepFailed(ILogger logger, Exception exception);

        [LoggerMessage(9044, LogLevel.Warning, "Heartbeat expired for job {OperationId}: retrying (attempt {AttemptCount}/{MaxAttempts})")]
        public static partial void HeartbeatExpiredRetrying(ILogger logger, string operationId, int attemptCount, int maxAttempts);

        [LoggerMessage(9045, LogLevel.Error, "Heartbeat expired for job {OperationId}: no retries remaining after {AttemptCount} attempts")]
        public static partial void HeartbeatExpiredFailed(ILogger logger, string operationId, int attemptCount);

        [LoggerMessage(9046, LogLevel.Error, "Job {OperationId} exceeded maximum execution duration")]
        public static partial void TimeoutExpired(ILogger logger, string operationId);

        [LoggerMessage(9047, LogLevel.Information, "Reconciliation skipped for job {OperationId}: current status is {Status} (state changed since sweep snapshot)")]
        public static partial void ReconciliationSkippedStale(ILogger logger, string operationId, string status);

        [LoggerMessage(9048, LogLevel.Information, "Reconciliation skipped for job {OperationId}: heartbeat refreshed since sweep snapshot")]
        public static partial void ReconciliationSkippedHeartbeatRefreshed(ILogger logger, string operationId);

        [LoggerMessage(9049, LogLevel.Information, "Reconciliation skipped for job {OperationId}: timeout no longer expired since sweep snapshot")]
        public static partial void ReconciliationSkippedTimeoutRefreshed(ILogger logger, string operationId);

        [LoggerMessage(9067, LogLevel.Information, "Heartbeat expired for job {OperationId}: honouring durable cancellation signal")]
        public static partial void HeartbeatExpiredCancellationHonoured(ILogger logger, string operationId);

        [LoggerMessage(9070, LogLevel.Warning, "Terminal callback failed for job {OperationId}; admin progress may be stale")]
        public static partial void TerminalCallbackFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9072, LogLevel.Warning, "Queue removal failed for terminal job {OperationId}; stale-claim reconciler will repair")]
        public static partial void QueueRemovalFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9074, LogLevel.Warning, "Log retention set failed for terminal job {OperationId}; execution logs may expire early")]
        public static partial void LogRetentionFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9079, LogLevel.Warning, "Lost-attempt event could not be written for job {OperationId}; the attempt history omits it")]
        public static partial void LostAttemptLogFailed(ILogger logger, string operationId, Exception exception);
    }
}
