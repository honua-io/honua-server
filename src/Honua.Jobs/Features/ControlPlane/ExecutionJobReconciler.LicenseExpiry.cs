// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class ExecutionJobReconciler
{
    internal static readonly TimeSpan ExpiredCancelRetryLimit = TimeSpan.FromMinutes(30);

    private enum LateSuccessHandling
    {
        Preserve,
        Replace
    }

    private async Task FailExpiredJobAsync(string operationId, LateSuccessHandling lateSuccess)
    {
        var job = await jobStore.GetAsync(operationId, CancellationToken.None).ConfigureAwait(false);
        if (ShouldSkipExpiredWrite(job, lateSuccess))
        {
            return;
        }

        var cancelConfirmed = await TryCancelExpiredProviderJobAsync(job!).ConfigureAwait(false);
        if (!cancelConfirmed && MayRetryExpiredCancel(job!))
        {
            await RecordLicenseExpiryPendingCancelAsync(operationId).ConfigureAwait(false);
            return;
        }

        await RecordLicenseExpiredFailedAsync(operationId, lateSuccess).ConfigureAwait(false);
    }

    // A finished job has no provider work left to stop, and a provider that keeps refusing the cancel
    // must not hold the job open indefinitely.
    private static bool MayRetryExpiredCancel(ExecutionJobRecord job)
        => !job.Status.IsTerminal()
            && (job.CancellationRequestedAt is not { } requestedAt
                || DateTimeOffset.UtcNow - requestedAt < ExpiredCancelRetryLimit);

    private static bool ShouldSkipExpiredWrite(ExecutionJobRecord? job, LateSuccessHandling lateSuccess)
        => job is null
            || (job.Status.IsTerminal()
                && !(lateSuccess == LateSuccessHandling.Replace && job.Status == ExecutionJobStatus.Succeeded));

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

    private async Task RecordLicenseExpiryPendingCancelAsync(string operationId)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var current = await jobStore.GetAsync(operationId, CancellationToken.None).ConfigureAwait(false);
            if (ShouldSkipExpiredWrite(current, LateSuccessHandling.Preserve))
            {
                break;
            }

            var now = DateTimeOffset.UtcNow;
            var pending = current! with
            {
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

    private async Task RecordLicenseExpiredFailedAsync(string operationId, LateSuccessHandling lateSuccess)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var current = await jobStore.GetAsync(operationId, CancellationToken.None).ConfigureAwait(false);
            if (ShouldSkipExpiredWrite(current, lateSuccess))
            {
                break;
            }

            var now = DateTimeOffset.UtcNow;
            var failed = current! with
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
}
