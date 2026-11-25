// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;

namespace Honua.ControlPlane;

internal static partial class ExecutionJobSubmissionHelper
{
    internal const string SubmissionFailurePhase = "Failed (submission)";
    internal const string SubmissionFailureMessage = "Submission failed.";
    internal const string LocalDispatchAcceptedPhase = "Queued for execution";

    // A persisted initial local Queued record is durable dispatch intent. Both replay
    // and the background sweep repair it after a cancelled request or process loss.
    public static bool NeedsLocalDispatchRepair(ExecutionJobRecord job)
        => job.Status == ExecutionJobStatus.Queued
            && job.Spec.Kind is ExecutionJobKind.Geoprocessing or ExecutionJobKind.Export or ExecutionJobKind.TileCache
                or ExecutionJobKind.GeoservicesImport or ExecutionJobKind.GeoServerImport
            && job.AttemptCount == 0
            && job.ClaimedBy == null
            && !job.CancellationRequestedAt.HasValue
            && string.Equals(job.Spec.Backend, LocalBatchComputeBackend.BackendId, StringComparison.Ordinal);

    public static async Task TryRollbackCreatedJobAsync(
        IExecutionJobStore jobStore,
        string operationId,
        IUniversalProgressStore? progressStore = null,
        TimeSpan? progressRetention = null,
        string? failureMessage = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobStore);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);

        try
        {
            var current = await jobStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
            if (current == null || current.Status is not (ExecutionJobStatus.Queued or ExecutionJobStatus.Provisioning)
                || ((current.AttemptCount > 0 || current.ClaimedBy != null
                    || current.CurrentPhase == LocalDispatchAcceptedPhase)
                    && string.Equals(current.Spec.Backend, LocalBatchComputeBackend.BackendId, StringComparison.Ordinal)))
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            var failedJob = current with
            {
                Status = ExecutionJobStatus.Failed,
                UpdatedAt = now,
                CompletedAt = now,
                ErrorMessage = failureMessage ?? SubmissionFailureMessage,
                CurrentPhase = SubmissionFailurePhase
            };

            var committed = await jobStore.TrySetAsync(failedJob, cancellationToken: cancellationToken).ConfigureAwait(false);

            if (committed)
            {
                ControlPlaneTelemetry.RecordExecutionTransition(current, failedJob);
            }

            if (progressStore != null && committed)
            {
                await BridgeTerminalSubmissionProgressAsync(
                    progressStore, failedJob, progressRetention ?? TimeSpan.FromDays(7), cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Best-effort compensation; the active-job sweep repairs remaining local
            // Queued dispatch intent if the store was unavailable. Still log so
            // the failure is diagnosable instead of silently swallowed.
            if (logger != null)
            {
                Log.RollbackFailed(logger, operationId, ex);
            }
        }
    }

    public static bool IsSubmissionRollback(ExecutionJobRecord job)
        => job.Status == ExecutionJobStatus.Failed
            && string.Equals(job.CurrentPhase, SubmissionFailurePhase, StringComparison.Ordinal);

    public static async Task<ExecutionJobRecord> StartOnRemoteBackendAsync(
        ExecutionJobRecord job,
        IBatchComputeBackend backend,
        IExecutionJobStore jobStore,
        IUniversalProgressStore progressStore,
        TimeSpan progressRetention,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        var prepared = backend is IBatchComputeSubmissionPreparer preparer
            ? await preparer.PrepareSubmissionAsync(job, cancellationToken).ConfigureAwait(false)
            : null;
        var provisioning = job with
        {
            Spec = MergeResolvedParameters(job.Spec, prepared),
            Status = ExecutionJobStatus.Provisioning,
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = "Submitting to backend"
        };
        if (!await jobStore.TrySetAsync(provisioning, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            var current = await jobStore.GetAsync(job.OperationId, cancellationToken).ConfigureAwait(false);
            if (current != null)
            {
                await BridgeTerminalSubmissionProgressAsync(progressStore, current, progressRetention, logger, cancellationToken)
                    .ConfigureAwait(false);
            }

            return current ?? job;
        }

        ControlPlaneTelemetry.RecordExecutionTransition(job, provisioning);
        if (backend is IBatchComputeSubmissionPreparer committedPreparer)
        {
            await committedPreparer.OnPreparationCommittedAsync(job, provisioning, cancellationToken).ConfigureAwait(false);
        }

        var submission = await backend.StartAsync(provisioning, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var mergedSpec = MergeResolvedParameters(provisioning.Spec, submission.ResolvedParameters);
        var submittedAttemptCount = provisioning.AttemptCount + 1;
        var updated = provisioning with
        {
            // TrySetAsync increments the durable version, not this immutable record.
            // Use the version just committed above; otherwise every durable submission
            // takes the conflict path and leaves its own Provisioning state behind.
            Version = provisioning.Version + 1,
            Status = submission.Status,
            UpdatedAt = now,
            CompletedAt = submission.Status.IsTerminal() ? now : provisioning.CompletedAt,
            ProviderOperationId = submission.ProviderOperationId ?? provisioning.ProviderOperationId,
            CurrentPhase = submission.Message ?? provisioning.CurrentPhase,
            ErrorMessage = submission.Status == ExecutionJobStatus.Failed
                ? submission.Message ?? provisioning.ErrorMessage
                : provisioning.ErrorMessage,
            AttemptCount = submittedAttemptCount,
            NextRetryAt = null,
            Spec = mergedSpec
        };

        var (write, currentSubmission) = await WriteBackendSubmissionAsync(updated, submission, new(jobStore, logger, cancellationToken)
        {
            LocalProcessPool = backend as LocalProcessPoolBatchComputeBackend
        }).ConfigureAwait(false);
        if (write == SubmissionWrite.Deferred)
        {
            return provisioning with { Version = updated.Version };
        }

        if (write == SubmissionWrite.Conflict)
        {
            if (currentSubmission != null)
            {
                await BridgeTerminalSubmissionProgressAsync(progressStore, currentSubmission, progressRetention, logger, cancellationToken)
                    .ConfigureAwait(false);
            }

            return currentSubmission ?? updated;
        }

        ControlPlaneTelemetry.RecordExecutionTransition(provisioning, updated);

        await BridgeTerminalSubmissionProgressAsync(progressStore, updated, progressRetention, logger, cancellationToken)
            .ConfigureAwait(false);
        return updated;
    }

    private static async Task<(SubmissionWrite Status, ExecutionJobRecord? Current)> WriteBackendSubmissionAsync(
        ExecutionJobRecord submitted,
        BatchComputeSubmissionResult submission,
        SubmissionStore store)
    {
        try
        {
            if (await store.Jobs.TrySetAsync(submitted, cancellationToken: store.CancellationToken).ConfigureAwait(false))
            {
                return (SubmissionWrite.Committed, null);
            }

            if (store.Logger != null)
            {
                Log.PostStartCasConflict(store.Logger, submitted.OperationId);
            }

            // The provider job already exists. Preserve its resolved coordinates,
            // provider identifier and attempt number even if a concurrent write won
            // the CAS so later observe and cancel calls can find the correct attempt.
            var current = await MergeSubmissionProvenanceOnCasConflictAsync(
                store.Jobs, submitted.OperationId, submission, submitted.AttemptCount, store.Logger, store.CancellationToken)
                .ConfigureAwait(false);
            return (SubmissionWrite.Conflict, current);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
            && store.LocalProcessPool?.HasLaunchedAttempt(submitted) == true)
        {
            // The worker has started. Leave the durable provisioning record for reconciliation.
            if (store.Logger != null)
            {
                Log.LocalProcessSubmissionWriteDeferred(store.Logger, submitted.OperationId, exception);
            }

            return (SubmissionWrite.Deferred, null);
        }
    }

    private enum SubmissionWrite
    {
        Committed,
        Conflict,
        Deferred
    }

    private readonly record struct SubmissionStore(
        IExecutionJobStore Jobs,
        ILogger? Logger,
        CancellationToken CancellationToken)
    {
        public LocalProcessPoolBatchComputeBackend? LocalProcessPool { get; init; }
    }

    public static Task BridgeTerminalSubmissionProgressAsync(
        IUniversalProgressStore progressStore,
        ExecutionJobRecord job,
        TimeSpan retention,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        if (!job.Status.IsTerminal())
        {
            return Task.CompletedTask;
        }

        return BridgeExecutionJobProgressAsync(progressStore, job, retention, logger, cancellationToken);
    }

    public static async Task BridgeExecutionJobProgressAsync(
        IUniversalProgressStore progressStore,
        ExecutionJobRecord job,
        TimeSpan retention,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var existing = await progressStore
                .GetProgressAsync<GeoprocessingProgress>(job.OperationId, cancellationToken)
                .ConfigureAwait(false);

            var bridged = ExecutionJobReconciler.BuildProgress(job, existing);
            if (bridged != null)
            {
                await progressStore
                    .SetProgressAsync(job.OperationId, bridged, retention, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Deliberately broad: progress bridging is a best-effort projection and must
            // not fail the submission/reconciliation flow that already persisted the
            // durable job record.
            if (logger != null)
            {
                Log.ExecutionJobProgressBridgeFailed(logger, job.OperationId, ex);
            }
        }
    }

    private static ExecutionJobSpec MergeResolvedParameters(
        ExecutionJobSpec spec,
        IReadOnlyDictionary<string, string>? resolved)
    {
        if (resolved == null || resolved.Count == 0)
        {
            return spec;
        }

        var merged = new Dictionary<string, string>(spec.Parameters, StringComparer.Ordinal);
        foreach (var pair in resolved)
        {
            merged[pair.Key] = pair.Value;
        }

        return spec with { Parameters = merged };
    }

    // Bounded CAS loop that re-reads the authoritative record after a post-start
    // conflict and re-persists only the submission provenance the winner could not
    // have known about: resolved spec parameters, ProviderOperationId, and the
    // submitted AttemptCount with its NextRetryAt cleared. The submitted attempt
    // number identifies the "...-aN" Job name just created, so later observe/cancel
    // calls must resolve coordinates against this value rather than the winner's
    // pre-submission AttemptCount. The winner's status, cancellation request, and
    // other mutable fields are preserved. Terminal records short-circuit: no future
    // observe/cancel/retry will consult the pinned coordinates, so there is nothing
    // to fix.
    private static async Task<ExecutionJobRecord?> MergeSubmissionProvenanceOnCasConflictAsync(
        IExecutionJobStore jobStore,
        string operationId,
        BatchComputeSubmissionResult submission,
        int submittedAttemptCount,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;
        ExecutionJobRecord? current = null;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            current = await jobStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
            if (current == null || current.Status.IsTerminal())
            {
                return current;
            }

            if (!NeedsProvenanceMerge(current, submission, submittedAttemptCount))
            {
                return current;
            }

            var mergedSpec = MergeResolvedParameters(current.Spec, submission.ResolvedParameters);
            var mergedProviderId = string.IsNullOrEmpty(current.ProviderOperationId)
                ? submission.ProviderOperationId ?? current.ProviderOperationId
                : current.ProviderOperationId;
            // Never reduce AttemptCount: another writer that legitimately advanced
            // past our submission must win. In practice the helper is the sole writer
            // of AttemptCount, so the max degenerates to submittedAttemptCount.
            var mergedAttemptCount = Math.Max(current.AttemptCount, submittedAttemptCount);
            var merged = current with
            {
                Spec = mergedSpec,
                ProviderOperationId = mergedProviderId,
                AttemptCount = mergedAttemptCount,
                NextRetryAt = null,
                UpdatedAt = DateTimeOffset.UtcNow
            };

            if (await jobStore.TrySetAsync(merged, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                return merged;
            }
        }

        if (logger != null)
        {
            Log.PostStartProvenanceMergeExhausted(logger, operationId);
        }

        return current;
    }

    private static bool NeedsProvenanceMerge(
        ExecutionJobRecord current,
        BatchComputeSubmissionResult submission,
        int submittedAttemptCount)
    {
        if (!string.IsNullOrEmpty(submission.ProviderOperationId)
            && string.IsNullOrEmpty(current.ProviderOperationId))
        {
            return true;
        }

        if (current.AttemptCount < submittedAttemptCount)
        {
            return true;
        }

        if (current.NextRetryAt.HasValue)
        {
            return true;
        }

        if (submission.ResolvedParameters == null || submission.ResolvedParameters.Count == 0)
        {
            return false;
        }

        return submission.ResolvedParameters.Any(pair =>
            !current.Spec.Parameters.TryGetValue(pair.Key, out var existing)
                || !string.Equals(existing, pair.Value, StringComparison.Ordinal));
    }

    internal static partial class Log
    {
        [LoggerMessage(9040, LogLevel.Warning, "Post-start CAS conflict for execution job {OperationId}: returning authoritative store record")]
        public static partial void PostStartCasConflict(ILogger logger, string operationId);

        [LoggerMessage(9041, LogLevel.Warning, "Failed to bridge execution-job progress for {OperationId}")]
        public static partial void ExecutionJobProgressBridgeFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9042, LogLevel.Warning, "Exhausted provenance-merge retries for execution job {OperationId}; resolved parameters may not be pinned on the authoritative record")]
        public static partial void PostStartProvenanceMergeExhausted(ILogger logger, string operationId);

        [LoggerMessage(9043, LogLevel.Warning, "Best-effort compensation of execution job {OperationId} failed")]
        public static partial void RollbackFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9044, LogLevel.Warning, "Deferring submission write for launched local process {OperationId} to reconciliation")]
        public static partial void LocalProcessSubmissionWriteDeferred(ILogger logger, string operationId, Exception exception);
    }
}
