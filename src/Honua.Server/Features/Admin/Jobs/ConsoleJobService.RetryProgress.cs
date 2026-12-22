// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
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
        OperationProgressWrite Reset,
        OperationProgressWrite Previous);

    // The terminal callback leaves an already-terminal progress entry alone, so the previous
    // attempt's entry must be reopened before the job becomes claimable again.
    private async Task<RetryProgressReset?> ReopenRetryProgressAsync(
        ExecutionJobRecord retried,
        CancellationToken cancellationToken)
    {
        if (retried.Spec.Kind is not (ExecutionJobKind.Geoprocessing or ExecutionJobKind.LayerPublish)
            || serviceProvider.GetService<IUniversalProgressStore>() is not { } progressStore)
        {
            return null;
        }

        try
        {
            var previous = await progressStore.GetProgressAsync(retried.OperationId, cancellationToken).ConfigureAwait(false);
            if (previous is null || AwaitingRetry(previous, retried.CurrentPhase) is not { } reset)
            {
                return null;
            }

            var retention = ProgressRetention(retried.Spec.Kind);
            var resetWrite = new OperationProgressWrite(retried.OperationId, reset, retention);
            var result = await progressStore
                .TryReplaceProgressAsync(resetWrite, previous, cancellationToken)
                .ConfigureAwait(false);
            return result.Outcome == ProgressCompareAndSetOutcome.Updated
                ? new RetryProgressReset(progressStore, resetWrite, new(retried.OperationId, previous, retention))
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
                .TryReplaceProgressAsync(reopened.Previous, reopened.Reset.Progress, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RetryProgressResetFailed(logger, jobId, ex);
        }
    }

    private static IOperationProgress? AwaitingRetry(IOperationProgress previous, string? currentPhase)
        => previous switch
        {
            GeoprocessingProgress { WorkflowStatus: not GeoprocessingWorkflowStatus.AwaitingExecution } geoprocessing
                => geoprocessing.AwaitingRetry(currentPhase),
            LayerPublishJobProgress { Status: not OperationStatus.Queued } publish => publish.AwaitingRetry(currentPhase),
            _ => null,
        };

    private TimeSpan? ProgressRetention(ExecutionJobKind kind)
        => kind == ExecutionJobKind.LayerPublish
            ? LayerPublishJobWork.ProgressRetention
            : serviceProvider.GetService<IOptionsMonitor<GeoprocessingExecutorOptions>>()?.CurrentValue.ResultRetention;

    [LoggerMessage(117010, LogLevel.Warning, "Manual retry progress reset failed for job {JobId}")]
    private static partial void RetryProgressResetFailed(ILogger logger, string jobId, Exception exception);
}
