// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Geoprocessing;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin.Jobs;

internal sealed partial class ConsoleJobService
{
    private sealed record RetryProgressReset(
        IUniversalProgressStore Store,
        GeoprocessingProgress Previous,
        GeoprocessingProgress Reset);

    // The terminal callback leaves an already-terminal progress entry alone, so the previous
    // attempt's entry must be reopened before the job becomes claimable again.
    private async Task<RetryProgressReset?> ReopenRetryProgressAsync(
        ExecutionJobRecord retried,
        CancellationToken cancellationToken)
    {
        if (retried.Spec.Kind != ExecutionJobKind.Geoprocessing
            || serviceProvider.GetService<IUniversalProgressStore>() is not { } progressStore)
        {
            return null;
        }

        try
        {
            var previous = await progressStore
                .GetProgressAsync<GeoprocessingProgress>(retried.OperationId, cancellationToken)
                .ConfigureAwait(false);
            if (previous is null || previous.WorkflowStatus == GeoprocessingWorkflowStatus.AwaitingExecution)
            {
                return null;
            }

            var reset = previous.AwaitingRetry(retried.CurrentPhase);
            var result = await progressStore
                .TryReplaceProgressAsync(ProgressWrite(retried.OperationId, reset), previous, cancellationToken)
                .ConfigureAwait(false);
            return result.Outcome == ProgressCompareAndSetOutcome.Updated
                ? new RetryProgressReset(progressStore, previous, reset)
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RetryProgressResetFailed(logger, retried.OperationId, ex);
            return null;
        }
    }

    private async Task<(bool Admitted, RetryProgressReset? Reopened)> AdmitRetryWithReopenedProgressAsync(
        IExecutionJobStore jobStore,
        (ExecutionJobRecord Terminal, ExecutionJobRecord Retried) attempt,
        CancellationToken cancellationToken)
    {
        var reopened = await ReopenRetryProgressAsync(attempt.Retried, cancellationToken).ConfigureAwait(false);
        var admitted = false;
        try
        {
            admitted = await AdmitRetryAsync(jobStore, attempt.Retried, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!admitted)
            {
                await RestoreRetryProgressUnlessRetriedElsewhereAsync(jobStore, attempt.Terminal, reopened).ConfigureAwait(false);
            }
        }

        return (admitted, reopened);
    }

    // A concurrent retry request may have been admitted instead; its attempt needs the reopened entry.
    private async Task RestoreRetryProgressUnlessRetriedElsewhereAsync(
        IExecutionJobStore jobStore,
        ExecutionJobRecord terminalJob,
        RetryProgressReset? reopened)
    {
        if (reopened is null)
        {
            return;
        }

        try
        {
            var current = await jobStore.GetAsync(terminalJob.OperationId, CancellationToken.None).ConfigureAwait(false);
            if (current is not null
                && (current.ManualRetryGeneration != terminalJob.ManualRetryGeneration || !current.Status.IsTerminal()))
            {
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RetryProgressResetFailed(logger, terminalJob.OperationId, ex);
            return;
        }

        await RestoreRetryProgressAsync(terminalJob.OperationId, reopened).ConfigureAwait(false);
    }

    private async Task RestoreRetryProgressAsync(string jobId, RetryProgressReset? reopened)
    {
        if (reopened is null)
        {
            return;
        }

        try
        {
            await reopened.Store
                .TryReplaceProgressAsync(ProgressWrite(jobId, reopened.Previous), reopened.Reset, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RetryProgressResetFailed(logger, jobId, ex);
        }
    }

    private OperationProgressWrite ProgressWrite(string jobId, GeoprocessingProgress progress)
        => new(
            jobId,
            progress,
            serviceProvider.GetService<IOptionsMonitor<GeoprocessingExecutorOptions>>()?.CurrentValue.ResultRetention);

    [LoggerMessage(117010, LogLevel.Warning, "Manual retry progress reset failed for job {JobId}")]
    private static partial void RetryProgressResetFailed(ILogger logger, string jobId, Exception exception);
}
