// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.Licensing.Abstractions;
using Microsoft.Extensions.Hosting;

namespace Honua.ControlPlane;

internal sealed partial class ExecutionJobReconciler(
    IExecutionJobStore jobStore,
    IEnumerable<IBatchComputeBackend> backends,
    IUniversalProgressStore progressStore,
    ILogger<ExecutionJobReconciler> logger,
    ILicenseOperationPolicy? licensePolicy = null,
    IEnumerable<IJobTerminalCallback>? terminalCallbacks = null,
    IEnumerable<IExecutionJobRetryGuard>? retryGuards = null,
    IJobStoreClock? storeClock = null) : IExecutionJobReconciler
{
    private readonly IJobStoreClock _storeClock = storeClock ?? NodeJobStoreClock.Instance;

    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);
    internal TimeSpan LeaseRenewInterval { get; init; } = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LeaseCleanupTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ProgressRetention = TimeSpan.FromDays(7);

    private readonly IReadOnlyList<IBatchComputeBackend> _backends = backends.ToArray();
    private readonly IReadOnlyList<IJobTerminalCallback> _terminalCallbacks = terminalCallbacks?.ToArray() ?? [];
    private readonly IReadOnlyList<IExecutionJobRetryGuard> _retryGuards = retryGuards?.ToArray() ?? [];
    private readonly string _ownerId = $"{Environment.MachineName}:{Guid.NewGuid():N}";

    public async Task ReconcileExecutionJobAsync(
        string operationId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(operationId))
        {
            return;
        }

        var leaseAcquired = await jobStore
            .TryAcquireLeaseAsync(operationId, _ownerId, LeaseDuration, cancellationToken)
            .ConfigureAwait(false);
        if (!leaseAcquired)
        {
            return;
        }

        // Count every reconciliation attempt that acquires the lease: the metric reflects
        // how often this job is actually processed by the reconciler, not merely how often
        // the background service surfaces it in the active list. Tagged with job kind and
        // outcome so cycles can be sliced instead of only totaled.
        var reconcileJobKind = "unknown";
        var reconcileOutcome = "error";

        var licenseCancellation = licensePolicy?.OperationCancellation ?? CancellationToken.None;
        var persistedSuccess = false;
        using var reconciliationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, licenseCancellation);
        var renewalTask = RenewLeaseUntilCancelledAsync(operationId, reconciliationCancellation);

        try
        {
            var job = await jobStore.GetAsync(operationId, reconciliationCancellation.Token).ConfigureAwait(false);
            if (job == null)
            {
                reconcileOutcome = "not_found";
                return;
            }

            reconcileJobKind = job.Spec.Kind.ToString();

            if (job.Status.IsTerminal())
            {
                reconcileOutcome = "terminal";
                return;
            }

            licenseCancellation.ThrowIfCancellationRequested();
            var backend = _backends.Resolve(job.Spec.Backend, job.Spec.TargetKind);
            if (backend == null)
            {
                reconcileOutcome = "backend_missing";
                Log.BackendMissing(logger, operationId, job.Spec.Backend, job.Spec.TargetKind.ToString());
                var failedAt = DateTimeOffset.UtcNow;
                var missing = job with
                {
                    Status = ExecutionJobStatus.Failed,
                    UpdatedAt = failedAt,
                    CompletedAt = failedAt,
                    CurrentPhase = "No batch compute backend is registered for this job.",
                    ErrorMessage = $"No batch compute backend registered for '{job.Spec.Backend}' ({job.Spec.TargetKind})."
                };
                if (await jobStore.TrySetAsync(missing, cancellationToken: reconciliationCancellation.Token).ConfigureAwait(false))
                {
                    ControlPlaneTelemetry.RecordExecutionTransition(job, missing);
                    await BridgeProgressAsync(job, missing, reconciliationCancellation.Token).ConfigureAwait(false);
                    await NotifyTerminalAsync(missing).ConfigureAwait(false);
                }

                return;
            }

            var retryIsNotDue = job is { Status: ExecutionJobStatus.Queued, NextRetryAt: { } nextRetryAt }
                && nextRetryAt > await _storeClock.GetUtcNowAsync(reconciliationCancellation.Token).ConfigureAwait(false);
            var updated = job.Status switch
            {
                ExecutionJobStatus.Queued when string.Equals(job.Spec.Backend, LocalBatchComputeBackend.BackendId, StringComparison.Ordinal)
                    && job.CancellationRequestedAt.HasValue
                    => await CancelJobAsync(job, backend, reconciliationCancellation.Token).ConfigureAwait(false),
                ExecutionJobStatus.Queued when string.Equals(job.Spec.Backend, LocalBatchComputeBackend.BackendId, StringComparison.Ordinal)
                    && job.AttemptCount > 0 && job.ClaimedBy == null
                    => await ResetStaleRetryProgressAsync(job, reconciliationCancellation.Token).ConfigureAwait(false),
                ExecutionJobStatus.Queued when string.Equals(job.Spec.Backend, LocalBatchComputeBackend.BackendId, StringComparison.Ordinal)
                    && job.AttemptCount > 0
                    => await ObserveLocalRetryAsync(job, backend, reconciliationCancellation.Token).ConfigureAwait(false),
                ExecutionJobStatus.Queued when string.Equals(job.Spec.Backend, LocalBatchComputeBackend.BackendId, StringComparison.Ordinal)
                    => await ObserveJobAsync(job, backend, reconciliationCancellation.Token).ConfigureAwait(false),
                ExecutionJobStatus.Queued when job.CancellationRequestedAt.HasValue
                    && ExecutionJobCancellationHelper.HasSubmittedProviderMarker(job)
                    => await CancelJobAsync(job, backend, reconciliationCancellation.Token).ConfigureAwait(false),
                ExecutionJobStatus.Queued when ExecutionJobCancellationHelper.HasSubmittedProviderMarker(job)
                    => await ObserveJobAsync(job, backend, reconciliationCancellation.Token).ConfigureAwait(false),
                ExecutionJobStatus.Queued when job.CancellationRequestedAt.HasValue
                    => CancelQueuedJob(job),
                ExecutionJobStatus.Queued when retryIsNotDue
                    => job,
                ExecutionJobStatus.Queued => await StartJobAsync(job, backend, reconciliationCancellation.Token).ConfigureAwait(false),
                ExecutionJobStatus.Provisioning or ExecutionJobStatus.Running when job.CancellationRequestedAt.HasValue
                    => await CancelJobAsync(job, backend, reconciliationCancellation.Token).ConfigureAwait(false),
                ExecutionJobStatus.Provisioning or ExecutionJobStatus.Running
                    => await ObserveJobAsync(job, backend, reconciliationCancellation.Token).ConfigureAwait(false),
                _ => job
            };

            licenseCancellation.ThrowIfCancellationRequested();
            if (!ReferenceEquals(updated, job))
            {
                var persisted = await jobStore.TrySetAsync(updated, cancellationToken: reconciliationCancellation.Token).ConfigureAwait(false);
                persistedSuccess = persisted && updated.Status == ExecutionJobStatus.Succeeded;
                licenseCancellation.ThrowIfCancellationRequested();
                if (!persisted)
                {
                    reconcileOutcome = "cas_conflict";
                    Log.ExecutionJobCasConflict(logger, operationId);
                    return;
                }

                reconcileOutcome = "changed";
                ControlPlaneTelemetry.RecordExecutionTransition(job, updated);
                await BridgeProgressAsync(job, updated, reconciliationCancellation.Token).ConfigureAwait(false);
                if (updated.Status.IsTerminal())
                {
                    await NotifyTerminalAsync(updated).ConfigureAwait(false);
                }

                Log.ExecutionJobReconciled(logger, operationId, updated.Status.ToString(), updated.PercentComplete ?? double.NaN);
            }
            else
            {
                reconcileOutcome = "unchanged";
                if (job.Spec.Kind == ExecutionJobKind.Geoprocessing
                    && string.Equals(job.Spec.Backend, LocalBatchComputeBackend.BackendId, StringComparison.Ordinal))
                {
                    await ProjectCurrentRecordOntoProgressStoreAsync(job, reconciliationCancellation.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (licenseCancellation.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            reconcileOutcome = "license_expired";
            await FailExpiredJobAsync(operationId, persistedSuccess).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A serving-task switch does not fail or cancel the independent provider job.
            reconcileOutcome = "host_stopping";
        }
        catch (OperationCanceledException) when (reconciliationCancellation.IsCancellationRequested)
        {
            reconcileOutcome = "lease_lost";
            Log.ExecutionJobLeaseLost(logger, operationId);
            return;
        }
        catch (Exception) when (reconciliationCancellation.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            // A lease-lost or stopping reconciler may see a non-OCE wrapper around cancellation;
            // never re-read and overwrite the record as terminal Failed.
            reconcileOutcome = cancellationToken.IsCancellationRequested ? "host_stopping" : "lease_lost";
            Log.ExecutionJobLeaseLost(logger, operationId);
            throw;
        }
        catch (Exception ex) when (IsTransientInfrastructureFailure(ex))
        {
            // A database timeout while observing says nothing about the job. A running
            // worker keeps heartbeating, and stamping the record terminal Failed here makes that
            // worker lose its lease and cancel a healthy attempt. Leave the
            // record as it is and let the next sweep observe it again.
            reconcileOutcome = "transient_error";
            Log.ExecutionJobReconciliationDeferred(logger, operationId, ex.GetType().Name);
            throw;
        }
        catch (Exception ex)
        {
            reconcileOutcome = "error";
            var job = await jobStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
            if (job != null && !job.Status.IsTerminal())
            {
                var failedAt = DateTimeOffset.UtcNow;
                var failed = job with
                {
                    Status = ExecutionJobStatus.Failed,
                    UpdatedAt = failedAt,
                    CompletedAt = failedAt,
                    CurrentPhase = "Execution-job reconciliation failed.",
                    ErrorMessage = $"Execution-job reconciliation failed due to {ex.GetType().Name}."
                };
                if (await jobStore.TrySetAsync(failed, cancellationToken: cancellationToken).ConfigureAwait(false))
                {
                    ControlPlaneTelemetry.RecordExecutionTransition(job, failed);
                    await BridgeProgressAsync(job, failed, cancellationToken).ConfigureAwait(false);
                    await NotifyTerminalAsync(failed).ConfigureAwait(false);
                }
            }

            throw;
        }
        finally
        {
            ControlPlaneTelemetry.ExecutionReconcileCycles.Add(1, new TagList
            {
                { ControlPlaneTelemetry.Tags.ExecutionJobKind, reconcileJobKind },
                { ControlPlaneTelemetry.Tags.ExecutionReconcileOutcome, reconcileOutcome }
            });

            await StopAndReleaseLeaseAsync(operationId, reconciliationCancellation, renewalTask).ConfigureAwait(false);
        }
    }

    private async Task StopAndReleaseLeaseAsync(
        string operationId,
        CancellationTokenSource reconciliationCancellation,
        Task renewalTask)
    {
        try
        {
            reconciliationCancellation.Cancel();
            await renewalTask.WaitAsync(LeaseCleanupTimeout).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.ExecutionJobLeaseCleanupFailed(logger, operationId, exception.GetType().Name);
        }
        finally
        {
            using var releasing = new CancellationTokenSource(LeaseCleanupTimeout);
            try
            {
                await jobStore.ReleaseLeaseAsync(operationId, _ownerId, releasing.Token)
                    .WaitAsync(releasing.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Log.ExecutionJobLeaseCleanupFailed(logger, operationId, exception.GetType().Name);
            }
        }
    }

    private async Task FailExpiredJobAsync(string operationId, bool replaceLateSuccess)
    {
        var job = await jobStore.GetAsync(operationId, CancellationToken.None).ConfigureAwait(false);
        if (job is null || (job.Status.IsTerminal() && !(replaceLateSuccess && job.Status == ExecutionJobStatus.Succeeded)))
        {
            return;
        }

        var cancelConfirmed = await TryCancelExpiredProviderJobAsync(job).ConfigureAwait(false);
        if (!cancelConfirmed)
        {
            await RecordLicenseExpiryPendingCancelAsync(operationId, replaceLateSuccess).ConfigureAwait(false);
            return;
        }

        await RecordLicenseExpiredFailedAsync(operationId, replaceLateSuccess).ConfigureAwait(false);
    }

    private async Task<bool> TryCancelExpiredProviderJobAsync(ExecutionJobRecord job)
    {
        var backend = _backends.Resolve(job.Spec.Backend, job.Spec.TargetKind);
        if (backend is null || (job.Status == ExecutionJobStatus.Queued
            && !ExecutionJobCancellationHelper.HasSubmittedProviderMarker(job)
            && !string.Equals(job.Spec.Backend, LocalBatchComputeBackend.BackendId, StringComparison.Ordinal)))
        {
            return true;
        }

        try
        {
            // Cancellation of the provider workload must use a token independent of the expired license.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await backend.CancelAsync(job, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.ExecutionJobReconcileFailed(logger, job.OperationId, ex);
            return false;
        }
    }

    private async Task RecordLicenseExpiryPendingCancelAsync(string operationId, bool replaceLateSuccess)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var current = await jobStore.GetAsync(operationId, CancellationToken.None).ConfigureAwait(false);
            if (current is null || (current.Status.IsTerminal() &&
                !(replaceLateSuccess && current.Status == ExecutionJobStatus.Succeeded)))
            {
                break;
            }

            var now = DateTimeOffset.UtcNow;
            var pending = current with
            {
                Status = current.Status.IsTerminal() ? ExecutionJobStatus.Running : current.Status,
                ErrorMessage = "license expired",
                CurrentPhase = "Cancelling: license expired (provider cancel pending retry)",
                UpdatedAt = now,
                CompletedAt = null,
                CancellationRequestedAt = current.CancellationRequestedAt ?? now,
                ArtifactReferences = [],
                PercentComplete = null,
                NextRetryAt = null
            };
            if (await jobStore.TrySetAsync(pending, cancellationToken: CancellationToken.None).ConfigureAwait(false))
            {
                break;
            }
        }
    }

    private async Task RecordLicenseExpiredFailedAsync(string operationId, bool replaceLateSuccess)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var current = await jobStore.GetAsync(operationId, CancellationToken.None).ConfigureAwait(false);
            if (current is null || (current.Status.IsTerminal() &&
                !(replaceLateSuccess && current.Status == ExecutionJobStatus.Succeeded)))
            {
                break;
            }

            var now = DateTimeOffset.UtcNow;
            var failed = current with
            {
                Status = ExecutionJobStatus.Failed,
                ErrorMessage = "license expired",
                CurrentPhase = "Failed: license expired",
                UpdatedAt = now,
                CompletedAt = now,
                CancellationRequestedAt = current.CancellationRequestedAt ?? now,
                ArtifactReferences = [],
                PercentComplete = null,
                NextRetryAt = null
            };
            if (await jobStore.TrySetAsync(failed, cancellationToken: CancellationToken.None).ConfigureAwait(false))
            {
                ControlPlaneTelemetry.RecordExecutionTransition(current, failed);
                await BridgeProgressAsync(current, failed, CancellationToken.None).ConfigureAwait(false);
                await NotifyTerminalAsync(failed).ConfigureAwait(false);
                break;
            }
        }
    }

    private static ExecutionJobRecord CancelQueuedJob(ExecutionJobRecord job)
    {
        var now = DateTimeOffset.UtcNow;
        return job with
        {
            Status = ExecutionJobStatus.Cancelled,
            UpdatedAt = now,
            CompletedAt = now,
            CurrentPhase = "Cancelled before submission",
            NextRetryAt = null
        };
    }

    private async Task<ExecutionJobRecord> StartJobAsync(
        ExecutionJobRecord job,
        IBatchComputeBackend backend,
        CancellationToken cancellationToken)
    {
        // Delegate to the shared helper which CAS-gates the Provisioning transition
        // before calling backend.StartAsync. Without that gate, a concurrent operator
        // cancel (setting CancellationRequestedAt) would lose the post-start CAS race
        // after the backend already launched the provider job, leaving the durable
        // record as Queued with no provider marker and tricking a later poll into
        // treating the job as "not submitted" (including pre-submission cancel).
        var updated = await ExecutionJobSubmissionHelper.StartOnRemoteBackendAsync(
                job, backend, jobStore, progressStore, ProgressRetention, logger, cancellationToken)
            .ConfigureAwait(false);

        // The helper owns the CAS and returns the original job to the outer loop, so a
        // terminal record it already persisted is notified here and only here.
        if (!ReferenceEquals(updated, job) && updated.Status.IsTerminal())
        {
            await NotifyTerminalAsync(updated).ConfigureAwait(false);
        }

        // Bridge nonterminal phase/percent changes too, so polled progress
        // picks up "Queued on provider" etc. without waiting a full reconciler interval.
        if (!ReferenceEquals(updated, job) && !updated.Status.IsTerminal())
        {
            await ExecutionJobSubmissionHelper.BridgeExecutionJobProgressAsync(
                    progressStore, updated, ProgressRetention, logger, cancellationToken)
                .ConfigureAwait(false);
            Log.ExecutionJobReconciled(logger, job.OperationId, updated.Status.ToString(), updated.PercentComplete ?? double.NaN);
        }

        // StartOnRemoteBackendAsync owns the CAS. Return the original reference so the
        // outer reconciler skips another CAS attempt against the now-stale record.
        return job;
    }

    private async Task NotifyTerminalAsync(ExecutionJobRecord job)
    {
        foreach (var callback in _terminalCallbacks)
        {
            try
            {
                await callback.OnTerminalAsync(job, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.TerminalCallbackFailed(logger, job.OperationId, ex);
            }
        }
    }

    private async Task<ExecutionJobRecord> CancelJobAsync(
        ExecutionJobRecord job,
        IBatchComputeBackend backend,
        CancellationToken cancellationToken)
    {
        var capabilities = await backend.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        if (!capabilities.SupportsCancellation)
        {
            return await ObserveJobAsync(job, backend, cancellationToken).ConfigureAwait(false);
        }

        var observation = await backend.CancelAsync(job, cancellationToken).ConfigureAwait(false);
        return ApplyObservation(job, observation);
    }

    private async Task<ExecutionJobRecord> ObserveJobAsync(
        ExecutionJobRecord job,
        IBatchComputeBackend backend,
        CancellationToken cancellationToken)
    {
        var observation = await backend.ObserveAsync(job, cancellationToken).ConfigureAwait(false);
        if (observation.RecoveredAttemptCount is { } recoveredAttempt && recoveredAttempt > job.AttemptCount)
        {
            job = job with { AttemptCount = recoveredAttempt };
        }
        var retried = await TryRequeueFailedRemoteJobAsync(job, backend, observation, cancellationToken).ConfigureAwait(false);
        if (retried != null)
        {
            return retried;
        }

        return ApplyObservation(job, observation);
    }

    private static ExecutionJobRecord ApplyObservation(ExecutionJobRecord job, BatchComputeObservation observation)
    {
        var newAttemptCount = Math.Max(job.AttemptCount, observation.RecoveredAttemptCount ?? job.AttemptCount);
        var newProviderOpId = observation.ProviderOperationId ?? job.ProviderOperationId;
        var newPercent = observation.PercentComplete ?? job.PercentComplete;
        var newPhase = observation.Message ?? job.CurrentPhase;
        var newError = observation.Status == ExecutionJobStatus.Failed
            ? observation.Message ?? job.ErrorMessage
            : job.ErrorMessage;

        if (newAttemptCount == job.AttemptCount && observation.Status == job.Status &&
            string.Equals(newProviderOpId, job.ProviderOperationId, StringComparison.Ordinal) &&
            Math.Abs((newPercent ?? 0d) - (job.PercentComplete ?? 0d)) < 0.0001 &&
            string.Equals(newPhase, job.CurrentPhase, StringComparison.Ordinal) &&
            string.Equals(newError, job.ErrorMessage, StringComparison.Ordinal))
        {
            return job;
        }

        var now = DateTimeOffset.UtcNow;
        return job with
        {
            Status = observation.Status,
            AttemptCount = newAttemptCount,
            UpdatedAt = now,
            CompletedAt = observation.Status.IsTerminal() ? now : job.CompletedAt,
            ProviderOperationId = newProviderOpId,
            PercentComplete = newPercent,
            CurrentPhase = newPhase,
            ErrorMessage = newError,
            NextRetryAt = null
        };
    }

    private async Task<ExecutionJobRecord?> TryRequeueFailedRemoteJobAsync(
        ExecutionJobRecord job,
        IBatchComputeBackend backend,
        BatchComputeObservation observation,
        CancellationToken cancellationToken)
    {
        if (observation.Status != ExecutionJobStatus.Failed || !observation.IsRetryable)
        {
            return null;
        }

        var capabilities = await backend.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        if (!capabilities.SupportsRetry)
        {
            return null;
        }

        var retryPolicy = job.RetryPolicy ?? JobRetryPolicy.Default;
        if (!retryPolicy.ShouldRetry(job.AttemptCount))
        {
            return null;
        }

        IReadOnlyList<string> retainedArtifacts = [];
        foreach (var guard in _retryGuards)
        {
            var decision = guard.EvaluateRetry(job);
            if (decision is null)
            {
                continue;
            }
            if (!decision.Allowed)
            {
                return ApplyObservation(job, observation) with
                {
                    CurrentPhase = "Failed (retry budget exhausted)",
                    ErrorMessage = decision.RefusalReason ?? "The durable resource budget does not permit another attempt.",
                    ArtifactReferences = job.ArtifactReferences
                };
            }
            retainedArtifacts = retainedArtifacts.Concat(decision.ArtifactReferences).Distinct(StringComparer.Ordinal).ToArray();
        }
        var now = DateTimeOffset.UtcNow;
        var delay = retryPolicy.ComputeDelay(job.AttemptCount + 1);
        return job with
        {
            Status = ExecutionJobStatus.Queued,
            ClaimedBy = null,
            ClaimedAt = null,
            LastHeartbeatAt = null,
            UpdatedAt = now,
            CompletedAt = null,
            ProviderOperationId = null,
            PercentComplete = null,
            CurrentPhase = $"Retrying (attempt {job.AttemptCount + 1}/{retryPolicy.MaxAttempts})",
            ErrorMessage = null,
            ArtifactReferences = retainedArtifacts,
            NextRetryAt = now.Add(delay)
        };
    }

    private async Task<ExecutionJobRecord> ObserveLocalRetryAsync(
        ExecutionJobRecord job,
        IBatchComputeBackend backend,
        CancellationToken cancellationToken)
    {
        var observed = await ObserveJobAsync(job, backend, cancellationToken).ConfigureAwait(false);
        if (!ReferenceEquals(observed, job) && observed.Status.IsTerminal())
        {
            return job;
        }

        return observed;
    }

    private async Task<ExecutionJobRecord> ResetStaleRetryProgressAsync(
        ExecutionJobRecord job,
        CancellationToken cancellationToken)
    {
        try
        {
            var existing = await progressStore
                .GetProgressAsync<GeoprocessingProgress>(job.OperationId, cancellationToken)
                .ConfigureAwait(false);

            if (existing != null && existing.WorkflowStatus != GeoprocessingWorkflowStatus.AwaitingExecution)
            {
                await progressStore
                    .SetProgressAsync(job.OperationId, existing.AwaitingRetry(job.CurrentPhase), ProgressRetention, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Deliberately broad: a progress-store failure here must not fail the retry
            // reset itself — the job record still needs to be requeued for another attempt.
            Log.ExecutionJobProgressBridgeFailed(logger, job.OperationId, ex);
        }

        return job;
    }

    private async Task BridgeProgressAsync(
        ExecutionJobRecord previous,
        ExecutionJobRecord updated,
        CancellationToken cancellationToken)
    {
        if (Math.Abs((previous.PercentComplete ?? 0d) - (updated.PercentComplete ?? 0d)) < 0.0001 &&
            string.Equals(previous.CurrentPhase, updated.CurrentPhase, StringComparison.Ordinal) &&
            previous.Status == updated.Status)
        {
            return;
        }

        await ProjectOntoProgressStoreAsync(updated, cancellationToken).ConfigureAwait(false);
    }

    private async Task ProjectOntoProgressStoreAsync(ExecutionJobRecord job, CancellationToken cancellationToken)
    {
        try
        {
            var existing = await progressStore
                .GetProgressAsync<GeoprocessingProgress>(job.OperationId, cancellationToken)
                .ConfigureAwait(false);

            var bridged = BuildProgress(job, existing);
            if (bridged != null && bridged != existing)
            {
                await progressStore
                    .SetProgressAsync(job.OperationId, bridged, ProgressRetention, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Deliberately broad: bridging progress is a best-effort side effect of
            // reconciliation and must not fail the reconcile cycle that already persisted
            // the durable job-status transition.
            Log.ExecutionJobProgressBridgeFailed(logger, job.OperationId, ex);
        }
    }

    private async Task ProjectCurrentRecordOntoProgressStoreAsync(ExecutionJobRecord snapshot, CancellationToken cancellationToken)
    {
        try
        {
            var existing = await progressStore
                .GetProgressAsync<GeoprocessingProgress>(snapshot.OperationId, cancellationToken)
                .ConfigureAwait(false);
            if (BuildProgress(snapshot, existing) == existing)
            {
                return;
            }

            // The worker ends the record before its terminal callback writes progress, so a
            // record that is still live after the progress read proves the entry predates that callback.
            var current = await jobStore.GetAsync(snapshot.OperationId, cancellationToken).ConfigureAwait(false);
            if (current == null || current.Status.IsTerminal())
            {
                return;
            }

            var projected = BuildProgress(current, existing);
            if (projected != null && projected != existing)
            {
                await progressStore
                    .TryReplaceProgressAsync(new OperationProgressWrite(current.OperationId, projected, ProgressRetention), existing, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Deliberately broad: projecting live progress is best effort and must not fail the reconcile pass.
            Log.ExecutionJobProgressBridgeFailed(logger, snapshot.OperationId, ex);
        }
    }

    internal static GeoprocessingProgress? BuildProgress(ExecutionJobRecord job, GeoprocessingProgress? existing)
    {
        if (existing == null && job.Spec.Kind != ExecutionJobKind.Geoprocessing)
        {
            return null;
        }

        var workflowStatus = MapWorkflowStatus(job.Status);
        var stageStatus = MapStageStatus(job.Status);
        var jobIsTerminal = job.Status.IsTerminal();
        var (stepsCompleted, totalSteps) = ResolveSyntheticSteps(existing, job.PercentComplete, jobIsTerminal);
        var planId = existing?.PlanId
            ?? job.Spec.Parameters.GetValueOrDefault(ExecutionJobParameterKeys.GeoprocessingPlanId)
            ?? job.Spec.WorkloadId;

        if (existing != null)
        {
            return existing with
            {
                WorkflowStatus = workflowStatus,
                CurrentStageStatus = stageStatus,
                StepsCompleted = stepsCompleted,
                TotalSteps = totalSteps,
                CurrentPhase = job.CurrentPhase ?? existing.CurrentPhase,
                ErrorMessage = jobIsTerminal ? job.ErrorMessage ?? existing.ErrorMessage : null,
                CompletedAt = jobIsTerminal ? job.CompletedAt ?? existing.CompletedAt : null
            };
        }

        return new GeoprocessingProgress
        {
            OperationId = job.OperationId,
            WorkflowStatus = workflowStatus,
            CurrentStage = GeoprocessingStageKind.Execute,
            CurrentStageStatus = stageStatus,
            PlanId = planId,
            StepsCompleted = stepsCompleted,
            TotalSteps = totalSteps,
            StartedAt = job.CreatedAt,
            CompletedAt = job.CompletedAt,
            CurrentPhase = job.CurrentPhase,
            ErrorMessage = job.ErrorMessage
        };
    }

    internal static (int StepsCompleted, int? TotalSteps) ResolveSyntheticSteps(
        GeoprocessingProgress? existing,
        double? percentComplete,
        bool jobIsTerminal = true)
    {
        if (!percentComplete.HasValue)
        {
            // On a nonterminal transition, treat a prior terminal observation's
            // step counters as stale (a Completed projection carries StepsCompleted==TotalSteps
            // even though the job is now Running/AwaitingExecution again).
            if (!jobIsTerminal && existing is { CompletedAt: not null })
            {
                return (0, existing.TotalSteps);
            }

            return (existing?.StepsCompleted ?? 0, existing?.TotalSteps);
        }

        var clampedPercent = Math.Clamp(percentComplete.Value, 0d, 100d);
        var totalSteps = existing?.TotalSteps is int existingTotalSteps and > 0
            ? existingTotalSteps
            : 100;
        var stepsCompleted = (int)Math.Round(clampedPercent / 100d * totalSteps, MidpointRounding.AwayFromZero);
        stepsCompleted = Math.Clamp(stepsCompleted, 0, totalSteps);
        return (stepsCompleted, totalSteps);
    }

    internal static GeoprocessingWorkflowStatus MapWorkflowStatus(ExecutionJobStatus status)
        => status switch
        {
            ExecutionJobStatus.Queued => GeoprocessingWorkflowStatus.AwaitingExecution,
            ExecutionJobStatus.Provisioning => GeoprocessingWorkflowStatus.AwaitingExecution,
            ExecutionJobStatus.Running => GeoprocessingWorkflowStatus.Running,
            ExecutionJobStatus.Succeeded => GeoprocessingWorkflowStatus.Completed,
            ExecutionJobStatus.Failed => GeoprocessingWorkflowStatus.Failed,
            ExecutionJobStatus.Cancelled => GeoprocessingWorkflowStatus.Cancelled,
            _ => GeoprocessingWorkflowStatus.AwaitingExecution
        };

    internal static GeoprocessingStageStatus MapStageStatus(ExecutionJobStatus status)
        => status switch
        {
            ExecutionJobStatus.Queued => GeoprocessingStageStatus.Pending,
            ExecutionJobStatus.Provisioning => GeoprocessingStageStatus.Pending,
            ExecutionJobStatus.Running => GeoprocessingStageStatus.Pending,
            ExecutionJobStatus.Succeeded => GeoprocessingStageStatus.Completed,
            ExecutionJobStatus.Failed => GeoprocessingStageStatus.Failed,
            ExecutionJobStatus.Cancelled => GeoprocessingStageStatus.Cancelled,
            _ => GeoprocessingStageStatus.Pending
        };

    private async Task RenewLeaseUntilCancelledAsync(
        string operationId,
        CancellationTokenSource reconciliationCancellation)
    {
        var cancellationToken = reconciliationCancellation.Token;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(LeaseRenewInterval, cancellationToken).ConfigureAwait(false);
                var renewed = await jobStore.RenewLeaseAsync(
                    operationId,
                    _ownerId,
                    LeaseDuration,
                    cancellationToken).ConfigureAwait(false);
                if (!renewed)
                {
                    if (!cancellationToken.IsCancellationRequested)
                        reconciliationCancellation.Cancel();
                    return;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Log.ExecutionJobLeaseRenewalFailed(logger, operationId, exception.GetType().Name);
                if (!cancellationToken.IsCancellationRequested)
                    reconciliationCancellation.Cancel();
                return;
            }
        }
    }

    internal static bool IsTransientInfrastructureFailure(Exception exception)
        => exception switch
        {
            TimeoutException => true,
            System.Net.Sockets.SocketException => true,
            HttpRequestException => true,
            IOException => true,
            OperationCanceledException => true,
            System.Data.Common.DbException => true,
            Honua.Infrastructure.Progress.DistributedProgressStateUnavailableException => true,
            AggregateException aggregate => aggregate.InnerExceptions.Any(IsTransientInfrastructureFailure),
            _ => exception.InnerException is { } inner && IsTransientInfrastructureFailure(inner)
        };

    internal static partial class Log
    {
        [LoggerMessage(9090, LogLevel.Warning, "Execution-job lease renewal failed for operation {OperationId} ({ExceptionType}); reconciliation is cancelled")]
        public static partial void ExecutionJobLeaseRenewalFailed(ILogger logger, string operationId, string exceptionType);

        [LoggerMessage(9091, LogLevel.Warning, "Execution-job lease cleanup failed for operation {OperationId} ({ExceptionType})")]
        public static partial void ExecutionJobLeaseCleanupFailed(ILogger logger, string operationId, string exceptionType);

        [LoggerMessage(9039, LogLevel.Warning, "Execution-job reconciliation for operation {OperationId} hit a transient infrastructure failure ({ExceptionType}); the job is left as it is for the next sweep")]
        public static partial void ExecutionJobReconciliationDeferred(ILogger logger, string operationId, string exceptionType);

        [LoggerMessage(9030, LogLevel.Debug, "Reconciled execution job {OperationId} to status {Status} ({PercentComplete}%)")]
        public static partial void ExecutionJobReconciled(ILogger logger, string operationId, string status, double percentComplete);

        [LoggerMessage(9031, LogLevel.Warning, "Execution-job reconciliation failed for operation {OperationId}")]
        public static partial void ExecutionJobReconcileFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9032, LogLevel.Warning, "Execution-job reconciliation poll loop failed")]
        public static partial void ExecutionJobPollLoopFailed(ILogger logger, Exception exception);

        [LoggerMessage(9033, LogLevel.Debug, "Execution-job reconciliation lease was lost for operation {OperationId}; another node may continue processing.")]
        public static partial void ExecutionJobLeaseLost(ILogger logger, string operationId);

        [LoggerMessage(9034, LogLevel.Warning, "No batch compute backend registered for execution job {OperationId} ({Backend}/{TargetKind})")]
        public static partial void BackendMissing(ILogger logger, string operationId, string backend, string targetKind);

        [LoggerMessage(9035, LogLevel.Warning, "Failed to bridge execution-job progress for {OperationId}")]
        public static partial void ExecutionJobProgressBridgeFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9037, LogLevel.Debug, "Execution-job reconciliation CAS conflict for {OperationId}; deferring to next sweep")]
        public static partial void ExecutionJobCasConflict(ILogger logger, string operationId);

        [LoggerMessage(9038, LogLevel.Warning, "Terminal callback failed for execution job {OperationId}")]
        public static partial void TerminalCallbackFailed(ILogger logger, string operationId, Exception exception);
    }

    internal static partial class BackgroundLog
    {
        [LoggerMessage(9036, LogLevel.Information, "Started execution-job reconciliation background service")]
        public static partial void BackgroundServiceStarted(ILogger logger);
    }
}

internal sealed class ExecutionJobReconcilerBackgroundService(
    IExecutionJobStore jobStore,
    IExecutionJobReconciler reconciler,
    ILogger<ExecutionJobReconcilerBackgroundService> logger,
    IReconcilableJobSource? reconcilableJobs = null,
    PollWakeSignal<IExecutionJobStore>? wake = null) : BackgroundService
{
    private readonly IReconcilableJobSource _reconcilableJobs = reconcilableJobs ?? new ActiveJobsReconcilableJobSource(jobStore);

    private readonly IdlePollPacer _pacer = new(wake);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ExecutionJobReconciler.BackgroundLog.BackgroundServiceStarted(logger);

        while (!stoppingToken.IsCancellationRequested)
        {
            _pacer.BeginPoll();
            var idle = false;
            try
            {
                var operationIds = await _reconcilableJobs
                    .ListBackendReconciliationCandidateIdsAsync(stoppingToken)
                    .ConfigureAwait(false);
                idle = operationIds.Count == 0;
                foreach (var operationId in operationIds)
                {
                    stoppingToken.ThrowIfCancellationRequested();

                    try
                    {
                        await reconciler.ReconcileExecutionJobAsync(operationId, stoppingToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // Deliberately broad: one job's reconciliation failure must not stop
                        // the sweep from reconciling the remaining active jobs in this batch.
                        ExecutionJobReconciler.Log.ExecutionJobReconcileFailed(logger, operationId, ex);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Deliberately broad: a failure while listing/dispatching active jobs must not
                // crash this background service; log and retry on the next poll interval.
                ExecutionJobReconciler.Log.ExecutionJobPollLoopFailed(logger, ex);
            }

            try
            {
                await (idle ? _pacer.WaitIdleAsync(stoppingToken) : _pacer.WaitAfterWorkAsync(stoppingToken)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
