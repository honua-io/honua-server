// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal enum ExecutionJobCancellationState
{
    Cancelled,
    CancellationRequested,
    TerminalConflict,
    Missing,
    Unconfirmed
}

internal readonly record struct ExecutionJobCancellationResult(
    ExecutionJobCancellationState State,
    ExecutionJobRecord? Job)
{
    public ExecutionJobRecord? TerminalTransition { get; init; }
}

internal enum PreSubmissionCancelOutcome
{
    Cancelled,
    TerminalConflict,
    Missing,
    Unconfirmed
}

internal readonly record struct PreSubmissionCancelResult(
    PreSubmissionCancelOutcome Outcome,
    ExecutionJobRecord? Job)
{
    public ExecutionJobRecord? TerminalTransition { get; init; }
}

internal enum BackendCancelApplyOutcome
{
    Applied,
    Missing,
    TerminalConflict,
    Unconfirmed
}

internal readonly record struct BackendCancelApplyResult(
    BackendCancelApplyOutcome Outcome,
    ExecutionJobRecord? Job,
    ExecutionJobStatus? TerminalStatus = null)
{
    public ExecutionJobRecord? TerminalTransition { get; init; }
}

internal enum RemoteCancelStampOutcome
{
    Stamped,
    AlreadyStamped,
    TerminalConflict,
    Missing,
    Unconfirmed
}

internal readonly record struct RemoteCancelStampResult(
    RemoteCancelStampOutcome Outcome,
    ExecutionJobRecord? Job,
    ExecutionJobStatus? TerminalStatus = null);

internal static class ExecutionJobCancellationHelper
{
    internal static bool RequiresCommitRecovery(ExecutionJobRecord job)
        => job.Spec.Kind == ExecutionJobKind.GeoservicesImport && job.AttemptCount > 0;

    internal static readonly TimeSpan ProviderCancelRetryLimit = TimeSpan.FromMinutes(30);
    internal const string LicenseExpiredError = "license expired";
    internal const string TimeoutErrorPrefix = "Job exceeded maximum execution duration of ";

    // A provider that keeps refusing the cancel must not hold the job open indefinitely.
    internal static bool MayRetryProviderCancel(ExecutionJobRecord job, DateTimeOffset now)
        => !job.Status.IsTerminal()
            && (job.CancellationRequestedAt is not { } requestedAt || now - requestedAt < ProviderCancelRetryLimit);

    // A timeout or an expired license requested this cancel, so the finished job is a failure.
    internal static bool WasCancelledByPolicy(ExecutionJobRecord job)
        => string.Equals(job.ErrorMessage, LicenseExpiredError, StringComparison.Ordinal)
            || job.ErrorMessage?.StartsWith(TimeoutErrorPrefix, StringComparison.Ordinal) == true;

    // A provisional raster summary must not outlive the job it describes.
    internal static ExecutionJobRecord SettleTerminal(ExecutionJobRecord job, ExecutionJobRecord settled)
    {
        var outcome = KeepPolicyFailure(job, settled);
        return outcome with
        {
            RasterExecutionJson = RasterBatchSummaryMerger.Merge(outcome.RasterExecutionJson, outcome.Status, null)
        };
    }

    private static ExecutionJobRecord KeepPolicyFailure(ExecutionJobRecord job, ExecutionJobRecord settled)
    {
        if (settled.Status is not (ExecutionJobStatus.Cancelled or ExecutionJobStatus.Failed) || job.CommittedEffectReferences.Count > 0 || !WasCancelledByPolicy(job))
        {
            return settled;
        }

        var licenseExpired = string.Equals(job.ErrorMessage, LicenseExpiredError, StringComparison.Ordinal);
        return settled with
        {
            Status = ExecutionJobStatus.Failed,
            ErrorMessage = job.ErrorMessage,
            CurrentPhase = settled.Status == ExecutionJobStatus.Failed ? settled.CurrentPhase : "Failed",
            ArtifactReferences = licenseExpired ? [] : settled.ArtifactReferences,
            PercentComplete = licenseExpired ? null : settled.PercentComplete
        };
    }

    internal static BatchComputeObservation SettlePolicyCancellation(
        ExecutionJobRecord job,
        BatchComputeObservation observation,
        DateTimeOffset now)
        => WasCancelledByPolicy(job) && (observation.Status.IsTerminal() || !MayRetryProviderCancel(job, now))
            ? observation with { Status = ExecutionJobStatus.Failed, Message = job.ErrorMessage }
            : observation;

    public static bool HasSubmittedProviderMarker(ExecutionJobRecord job)
        => !string.IsNullOrEmpty(job.ProviderOperationId)
            || (job.AttemptCount > 0 && !job.NextRetryAt.HasValue);

    public static async Task<PreSubmissionCancelResult> TryCancelPreSubmissionAsync(
        IExecutionJobStore jobStore,
        ExecutionJobRecord job,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobStore);

        var cancelNow = DateTimeOffset.UtcNow;
        var cancelled = job with
        {
            Status = ExecutionJobStatus.Cancelled,
            UpdatedAt = cancelNow,
            CompletedAt = cancelNow,
            CurrentPhase = "Cancelled before submission"
        };

        if (await jobStore.TrySetAsync(cancelled, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            ControlPlaneTelemetry.RecordExecutionTransition(job, cancelled);
            return new(PreSubmissionCancelOutcome.Cancelled, cancelled) { TerminalTransition = cancelled };
        }

        var fresh = await jobStore.GetAsync(job.OperationId, cancellationToken).ConfigureAwait(false);
        if (fresh == null)
        {
            return new(PreSubmissionCancelOutcome.Missing, null);
        }

        if (fresh.Status == ExecutionJobStatus.Cancelled)
        {
            return new(PreSubmissionCancelOutcome.Cancelled, fresh);
        }

        if (fresh.Status.IsTerminal())
        {
            return new(PreSubmissionCancelOutcome.TerminalConflict, fresh);
        }

        return new(PreSubmissionCancelOutcome.Unconfirmed, fresh);
    }

    public static async Task<ExecutionJobCancellationResult> TryApplyAsync(
        IExecutionJobStore jobStore,
        string operationId,
        ExecutionJobRecord initialJob,
        string cancelledPhase,
        int maxAttempts = 3,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobStore);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);

        var current = initialJob;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (current.Status == ExecutionJobStatus.Cancelled)
            {
                return new(ExecutionJobCancellationState.Cancelled, current);
            }

            if (current.Status.IsTerminal())
            {
                return new(ExecutionJobCancellationState.TerminalConflict, current);
            }

            var now = DateTimeOffset.UtcNow;
            if (current.ClaimedBy != null || RequiresCommitRecovery(current))
            {
                if (current.CancellationRequestedAt.HasValue)
                {
                    return new(ExecutionJobCancellationState.CancellationRequested, current);
                }

                var requested = current with
                {
                    CancellationRequestedAt = now,
                    UpdatedAt = now
                };

                if (await jobStore.TrySetAsync(requested, cancellationToken: cancellationToken).ConfigureAwait(false))
                {
                    ControlPlaneTelemetry.RecordExecutionTransition(current, requested);
                    return new(ExecutionJobCancellationState.CancellationRequested, requested);
                }
            }
            else
            {
                var cancelled = current with
                {
                    Status = ExecutionJobStatus.Cancelled,
                    UpdatedAt = now,
                    CompletedAt = now,
                    CurrentPhase = cancelledPhase,
                    RasterExecutionJson = RasterBatchSummaryMerger.Merge(
                        current.RasterExecutionJson, ExecutionJobStatus.Cancelled, null)
                };

                if (await jobStore.TrySetAsync(cancelled, cancellationToken: cancellationToken).ConfigureAwait(false))
                {
                    ControlPlaneTelemetry.RecordExecutionTransition(current, cancelled);
                    return new(ExecutionJobCancellationState.Cancelled, cancelled) { TerminalTransition = cancelled };
                }
            }

            current = await jobStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
            if (current == null)
            {
                return new(ExecutionJobCancellationState.Missing, null);
            }

            if (!IsSameExecutionAttempt(initialJob, current))
            {
                return new(ExecutionJobCancellationState.Unconfirmed, current);
            }
        }

        if (current.Status == ExecutionJobStatus.Cancelled)
        {
            return new(ExecutionJobCancellationState.Cancelled, current);
        }

        if (current.Status.IsTerminal())
        {
            return new(ExecutionJobCancellationState.TerminalConflict, current);
        }

        if ((current.ClaimedBy != null || RequiresCommitRecovery(current)) && current.CancellationRequestedAt.HasValue)
        {
            return new(ExecutionJobCancellationState.CancellationRequested, current);
        }

        return new(ExecutionJobCancellationState.Unconfirmed, current);
    }

    // CancellationRequestedAt is stamped before the first remote cancel so a NotFound race is recorded as cancelled rather than failed.
    public static async Task<RemoteCancelStampResult> TryStampRemoteCancelRequestedAtAsync(
        IExecutionJobStore jobStore,
        ExecutionJobRecord job,
        int maxAttempts = 3,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobStore);
        ArgumentNullException.ThrowIfNull(job);

        var current = job;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (current.Status.IsTerminal())
            {
                return new(RemoteCancelStampOutcome.TerminalConflict, current, current.Status);
            }

            if (current.CancellationRequestedAt.HasValue)
            {
                return new(RemoteCancelStampOutcome.AlreadyStamped, current);
            }

            var now = DateTimeOffset.UtcNow;
            var stamped = current with
            {
                CancellationRequestedAt = now,
                UpdatedAt = now
            };

            if (await jobStore.TrySetAsync(stamped, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                return new(RemoteCancelStampOutcome.Stamped, stamped);
            }

            var fresh = await jobStore.GetAsync(job.OperationId, cancellationToken).ConfigureAwait(false);
            if (fresh == null)
            {
                return new(RemoteCancelStampOutcome.Missing, null);
            }
            if (!IsSameExecutionAttempt(job, fresh))
            {
                return new(RemoteCancelStampOutcome.Unconfirmed, fresh);
            }
            current = fresh;
        }

        if (current.Status.IsTerminal())
        {
            return new(RemoteCancelStampOutcome.TerminalConflict, current, current.Status);
        }

        if (current.CancellationRequestedAt.HasValue)
        {
            return new(RemoteCancelStampOutcome.AlreadyStamped, current);
        }

        return new(RemoteCancelStampOutcome.Unconfirmed, current);
    }

    // An unchanged cancel observation keeps the original record so UpdatedAt does not extend the missing-registration grace window.
    public static ExecutionJobRecord MergeBackendCancelObservation(
        ExecutionJobRecord job,
        BatchComputeObservation observation,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(observation);

        observation = SettlePolicyCancellation(job, observation, now);
        var status = observation.Status;
        var providerId = observation.ProviderOperationId ?? job.ProviderOperationId;
        var percent = observation.PercentComplete ?? job.PercentComplete;
        var phase = observation.Message ?? job.CurrentPhase;
        var errorMessage = status == ExecutionJobStatus.Failed
            ? observation.Message ?? job.ErrorMessage
            : job.ErrorMessage;
        var rasterExecutionJson = RasterBatchSummaryMerger.Merge(
            job.RasterExecutionJson, status, observation.BatchTelemetry);
        var terminal = status.IsTerminal();
        var newCancellationRequestedAt = terminal
            ? job.CancellationRequestedAt
            : (job.CancellationRequestedAt ?? now);

        var candidate = job with
        {
            Status = status,
            UpdatedAt = now,
            CompletedAt = terminal ? now : job.CompletedAt,
            ProviderOperationId = providerId,
            RasterExecutionJson = rasterExecutionJson,
            PercentComplete = percent,
            CurrentPhase = phase,
            ErrorMessage = errorMessage,
            CancellationRequestedAt = newCancellationRequestedAt
        };

        return HasUnchangedCancelObservation(job, candidate)
            ? job
            : SettleTerminal(job, candidate);
    }

    private static bool HasUnchangedCancelObservation(ExecutionJobRecord existing, ExecutionJobRecord candidate)
        => candidate.Status == existing.Status
            && string.Equals(candidate.ProviderOperationId, existing.ProviderOperationId, StringComparison.Ordinal)
            && Math.Abs((candidate.PercentComplete ?? 0d) - (existing.PercentComplete ?? 0d)) < 0.0001
            && string.Equals(candidate.CurrentPhase, existing.CurrentPhase, StringComparison.Ordinal)
            && string.Equals(candidate.ErrorMessage, existing.ErrorMessage, StringComparison.Ordinal)
            && string.Equals(candidate.RasterExecutionJson, existing.RasterExecutionJson, StringComparison.Ordinal)
            && candidate.CancellationRequestedAt == existing.CancellationRequestedAt;

    public static async Task<BackendCancelApplyResult> TryApplyBackendCancelAsync(
        IExecutionJobStore jobStore,
        (ExecutionJobRecord Job, BatchComputeObservation Observation) cancellation,
        CancellationToken cancellationToken = default)
    {
        var (job, observation) = cancellation;
        ArgumentNullException.ThrowIfNull(jobStore);
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(observation);

        var now = DateTimeOffset.UtcNow;
        var merged = MergeBackendCancelObservation(job, observation, now);

        if (ReferenceEquals(merged, job))
        {
            return new(BackendCancelApplyOutcome.Applied, job);
        }

        if (await jobStore.TrySetAsync(merged, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            return AppliedBackendCancel(job, merged);
        }

        return await RetryBackendCancelAsync(jobStore, new BackendCancelRetry(job, observation), cancellationToken).ConfigureAwait(false);
    }

    private sealed record BackendCancelRetry(ExecutionJobRecord Job, BatchComputeObservation Observation);

    private static async Task<BackendCancelApplyResult> RetryBackendCancelAsync(
        IExecutionJobStore jobStore, BackendCancelRetry retry, CancellationToken cancellationToken)
    {
        var (job, observation) = retry;
        var fresh = await jobStore.GetAsync(job.OperationId, cancellationToken).ConfigureAwait(false);
        if (fresh == null)
        {
            return new(BackendCancelApplyOutcome.Missing, null);
        }

        if (fresh.Status == ExecutionJobStatus.Cancelled)
        {
            return new(BackendCancelApplyOutcome.Applied, fresh);
        }

        if (fresh.Status.IsTerminal())
        {
            return new(BackendCancelApplyOutcome.TerminalConflict, fresh, fresh.Status);
        }

        // Delayed backend responses must still match the requested execution attempt.
        if (!IsSameExecutionAttempt(job, fresh)
            || fresh.CancellationRequestedAt != job.CancellationRequestedAt)
        {
            return new(BackendCancelApplyOutcome.Unconfirmed, fresh);
        }

        var retryNow = DateTimeOffset.UtcNow;
        var retryMerged = MergeBackendCancelObservation(fresh, observation, retryNow);

        if (ReferenceEquals(retryMerged, fresh))
        {
            return new(BackendCancelApplyOutcome.Applied, fresh);
        }

        if (!await jobStore.TrySetAsync(retryMerged, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            return new(BackendCancelApplyOutcome.Unconfirmed, fresh);
        }

        return AppliedBackendCancel(fresh, retryMerged);
    }

    private static BackendCancelApplyResult AppliedBackendCancel(ExecutionJobRecord previous, ExecutionJobRecord current)
    {
        ControlPlaneTelemetry.RecordExecutionTransition(previous, current);
        RasterBatchSummaryMerger.RecordCommittedObservation(previous, current);
        return new(BackendCancelApplyOutcome.Applied, current)
        {
            TerminalTransition = !previous.Status.IsTerminal() && current.Status.IsTerminal() ? current : null
        };
    }

    private static bool IsSameExecutionAttempt(ExecutionJobRecord original, ExecutionJobRecord current)
    {
        var acquiredClaim = original.ClaimedBy == null && current.ClaimedBy != null;
        var claimedScheduledRetry = acquiredClaim
            && current.AttemptCount == original.AttemptCount + 1
            && original.NextRetryAt.HasValue
            && current.NextRetryAt == null;
        return original.ManualRetryGeneration == current.ManualRetryGeneration
            && (original.AttemptCount == current.AttemptCount
                || (acquiredClaim && current.AttemptCount == original.AttemptCount + 1))
            && (acquiredClaim || (original.ClaimedBy == current.ClaimedBy && original.ClaimedAt == current.ClaimedAt))
            && original.ProviderOperationId == current.ProviderOperationId
            && (original.NextRetryAt == current.NextRetryAt || claimedScheduledRetry);
    }
}
