// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class ExecutionJobReconciler
{
    private async Task HandleReconciliationErrorAsync(
        string operationId,
        (IBatchComputeBackend? Backend, Exception Error) failure,
        CancellationToken cancellationToken)
    {
        var job = await jobStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
        if (job is null || job.Status.IsTerminal())
        {
            return;
        }

        var failedAt = DateTimeOffset.UtcNow;
        var providerStopped = await TryCancelProviderOnErrorAsync(job, failure.Backend, cancellationToken).ConfigureAwait(false);
        var updated = providerStopped
            ? ExecutionJobCancellationHelper.KeepPolicyFailure(job, job with
            {
                Status = ExecutionJobStatus.Failed,
                UpdatedAt = failedAt,
                CompletedAt = failedAt,
                CurrentPhase = "Execution-job reconciliation failed.",
                ErrorMessage = $"Execution-job reconciliation failed due to {failure.Error.GetType().Name}.",
                RasterExecutionJson = RasterBatchSummaryMerger.Merge(job.RasterExecutionJson, ExecutionJobStatus.Failed, null)
            })
            : job with
            {
                CancellationRequestedAt = job.CancellationRequestedAt ?? failedAt,
                UpdatedAt = failedAt,
                CurrentPhase = "Cancelling after execution-job reconciliation error.",
                ErrorMessage = $"Execution-job reconciliation failed due to {failure.Error.GetType().Name}; awaiting remote cancellation."
            };
        if (await jobStore.TrySetAsync(updated, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            ControlPlaneTelemetry.RecordExecutionTransition(job, updated);
            await BridgeProgressAsync(job, updated, cancellationToken).ConfigureAwait(false);
            if (updated.Status.IsTerminal())
            {
                await NotifyTerminalAsync(updated).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> TryCancelProviderOnErrorAsync(
        ExecutionJobRecord job,
        IBatchComputeBackend? backend,
        CancellationToken cancellationToken)
    {
        if (backend is null || !ExecutionJobCancellationHelper.HasSubmittedProviderMarker(job))
        {
            return true;
        }

        try
        {
            var capabilities = await backend.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
            if (!capabilities.SupportsCancellation)
            {
                return true;
            }

            using var cancelTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cancelTimeout.CancelAfter(LeaseCleanupTimeout);
            var observation = await backend.CancelAsync(job, cancelTimeout.Token).ConfigureAwait(false);
            return observation.Status.IsTerminal();
        }
        catch (Exception cancelEx) when (cancelEx is not OutOfMemoryException)
        {
            Log.ExecutionJobReconcileFailed(logger, job.OperationId, cancelEx);
            return false;
        }
    }
}
