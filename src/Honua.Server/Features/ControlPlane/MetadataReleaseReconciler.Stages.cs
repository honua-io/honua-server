// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class MetadataReleaseReconciler
{
    private async Task<WorkflowOperationRecord> RunServicePublicationAsync(
        WorkflowOperationRecord operation,
        MetadataReleaseExecutionPlan plan,
        CancellationToken cancellationToken)
    {
        var release = operation.MetadataRelease!;
        // Include RebaseCount so a rebase after an activation conflict starts a fresh ETL job.
        var dispatchKey = release.RebaseCount > 0
            ? $"{operation.OperationId}-r{release.RebaseCount}"
            : operation.OperationId;
        bool dispatched;
        try
        {
            dispatched = await dataJobDispatcher.DispatchAndAwaitAsync(plan, dispatchKey, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ex is not MetadataReleaseDataJobTimeoutException && ReleaseReconciliationTransientErrors.MayRetry(ex, operation))
            {
                throw;
            }

            Log.MetadataReleaseDataJobFailed(logger, operation.OperationId, ex);
            return await AbandonCandidateAsync(
                operation,
                $"Data-populate job failed before activation ({ex.GetType().Name}).",
                "metadata-release-etl-failed",
                cancellationToken).ConfigureAwait(false);
        }

        return Advance(
            operation,
            MetadataReleaseStage.Smoke,
            dispatched
                ? $"Data-populate job '{plan.DataPopulateWorkloadId}' completed before activation."
                : "No data-populate workload declared; skipping ETL populate.");
    }

    private async Task<WorkflowOperationRecord> RunCandidateSmokeAsync(
        WorkflowOperationRecord operation,
        MetadataReleaseExecutionPlan plan,
        CancellationToken cancellationToken)
    {
        var release = operation.MetadataRelease!;
        var request = BuildSmokeRequest(MetadataReleaseSmokePhase.Candidate, release.CandidateRevision!.Value, release.PriorRevision);
        MetadataReleaseSmokeResult smoke;
        try
        {
            smoke = await smokeChecker.RunAsync(plan, request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ReleaseReconciliationTransientErrors.MayRetry(ex, operation))
        {
            Log.MetadataReleaseCandidateSmokeFailed(logger, operation.OperationId, ex);
            return await AbandonCandidateAsync(
                WithEvidence(operation, "smoke-candidate"),
                $"Candidate smoke check threw {ex.GetType().Name}.",
                "metadata-release-candidate-smoke-failed",
                cancellationToken).ConfigureAwait(false);
        }

        var withEvidence = WithEvidence(operation, "smoke-candidate");
        if (!smoke.Passed)
        {
            return await AbandonCandidateAsync(
                withEvidence,
                $"Candidate smoke check failed: {smoke.Message}",
                "metadata-release-candidate-smoke-failed",
                cancellationToken).ConfigureAwait(false);
        }

        return Advance(
            withEvidence,
            MetadataReleaseStage.MetadataApply,
            $"Candidate revision {release.CandidateRevision} passed smoke before activation: {smoke.Message}");
    }

    private async Task<WorkflowOperationRecord> RunSloWatchAsync(
        WorkflowOperationRecord operation,
        MetadataReleaseExecutionPlan plan,
        CancellationToken cancellationToken)
    {
        var release = operation.MetadataRelease!;
        var live = await activator.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var request = BuildSmokeRequest(MetadataReleaseSmokePhase.Activated, live.Revision, release.PriorRevision);
        MetadataReleaseSmokeResult smoke;
        try
        {
            smoke = await smokeChecker.RunAsync(plan, request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ReleaseReconciliationTransientErrors.MayRetry(ex, operation))
        {
            var message = $"Smoke check threw {ex.GetType().Name} after activation of revision {live.Revision}.";
            Log.MetadataReleaseSmokeThrew(logger, operation.OperationId, live.Revision, ex);
            return RequestRollback(WithEvidence(operation, "smoke"), message);
        }

        var withEvidence = WithEvidence(operation, "smoke");
        if (smoke.Passed)
        {
            return Complete(withEvidence, $"Smoke check passed on live revision {live.Revision}: {smoke.Message}");
        }

        Log.MetadataReleaseSmokeFailed(logger, operation.OperationId, smoke.Message);
        return RequestRollback(withEvidence, $"Smoke check failed after activation of revision {live.Revision}: {smoke.Message}");
    }

    private static MetadataReleaseSmokeRequest BuildSmokeRequest(
        MetadataReleaseSmokePhase phase,
        long revision,
        long? baselineRevision)
        => new()
        {
            Phase = phase,
            Revision = revision,
            BaselineRevision = baselineRevision,
            ExpectNewField = true
        };
}
