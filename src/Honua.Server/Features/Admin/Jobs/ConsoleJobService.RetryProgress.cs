// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Progress;
using Honua.Migration;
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
        if (retried.Spec.Kind is not (ExecutionJobKind.Geoprocessing or ExecutionJobKind.LayerPublish
                or ExecutionJobKind.GeoServerImport or ExecutionJobKind.GeoservicesImport
                or ExecutionJobKind.TileCachePackageImport)
            || serviceProvider.GetService<IUniversalProgressStore>() is not { } progressStore)
        {
            return null;
        }

        try
        {
            return await TryReopenProgressLoopAsync(progressStore, retried, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ConsoleJobConflictException)
        {
            RetryProgressResetFailed(logger, retried.OperationId, ex);
            if (IsImportKind(retried.Spec.Kind))
            {
                throw new ConsoleJobServiceUnavailableException("Import progress could not be reopened for retry.");
            }
        }

        return null;
    }

    private async Task<RetryProgressReset?> TryReopenProgressLoopAsync(
        IUniversalProgressStore progressStore,
        ExecutionJobRecord retried,
        CancellationToken cancellationToken)
    {
        // Another retry can put its entry back between the read and the write.
        while (await progressStore.GetProgressAsync(retried.OperationId, cancellationToken).ConfigureAwait(false) is { } previous)
        {
            if (retried.Spec.Kind == ExecutionJobKind.GeoservicesImport
                && previous is GeoservicesImportProgress { DataCommitted: true })
            {
                throw new ConsoleJobConflictException("This import already committed data; start a new import instead.");
            }

            if (AwaitingRetry(previous, retried) is not { } reset)
            {
                return null;
            }

            var retention = ProgressRetention(retried.Spec.Kind);
            var resetWrite = new OperationProgressWrite(retried.OperationId, reset, retention);
            var result = await progressStore
                .TryReplaceProgressAsync(resetWrite, previous, cancellationToken)
                .ConfigureAwait(false);
            if (result.Outcome == ProgressCompareAndSetOutcome.Updated)
            {
                return new RetryProgressReset(progressStore, resetWrite, new(retried.OperationId, previous, retention));
            }
        }

        return null;
    }

    private static bool IsImportKind(ExecutionJobKind kind)
        => kind is ExecutionJobKind.GeoServerImport
            or ExecutionJobKind.GeoservicesImport
            or ExecutionJobKind.TileCachePackageImport;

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
            if (!admitted && reopened is not null && await IsStillTerminalAsync(jobStore, attempt.Terminal).ConfigureAwait(false))
            {
                await RestoreRetryProgressAsync(attempt.Terminal.OperationId, reopened).ConfigureAwait(false);
            }
        }

        return (admitted, reopened);
    }

    // Admission can fail after it was stored; that attempt needs the reopened entry.
    private async Task<bool> IsStillTerminalAsync(IExecutionJobStore jobStore, ExecutionJobRecord terminalJob)
    {
        try
        {
            var current = await jobStore.GetAsync(terminalJob.OperationId, CancellationToken.None).ConfigureAwait(false);
            return current is null
                || (current.ManualRetryGeneration == terminalJob.ManualRetryGeneration && current.Status.IsTerminal());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RetryProgressResetFailed(logger, terminalJob.OperationId, ex);
            return false;
        }
    }

    // Every retry stores an entry of its own, so this cannot replace the one that another retry reopened.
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

    // The start time makes the entry of each retry distinct.
    private static IOperationProgress? AwaitingRetry(IOperationProgress previous, ExecutionJobRecord retried)
        => previous switch
        {
            GeoprocessingProgress geoprocessing
                => geoprocessing.AwaitingRetry(retried.CurrentPhase) with { StartedAt = retried.UpdatedAt },
            LayerPublishJobProgress publish
                => publish.AwaitingRetry(retried.CurrentPhase) with { StartedAt = retried.UpdatedAt },
            GeoServerImportProgress geoServer when retried.Spec.Kind == ExecutionJobKind.GeoServerImport
                => geoServer.AwaitingRetry(retried.CurrentPhase) with { StartedAt = retried.UpdatedAt },
            GeoservicesImportProgress geoservices
                when retried.Spec.Kind == ExecutionJobKind.GeoservicesImport && !geoservices.DataCommitted
                => geoservices.AwaitingRetry(retried.CurrentPhase) with { StartedAt = retried.UpdatedAt },
            TileOperationProgress tile when retried.Spec.Kind == ExecutionJobKind.TileCachePackageImport
                => tile.AwaitingRetry(retried.CurrentPhase) with { StartedAt = retried.UpdatedAt },
            _ => null,
        };

    private TimeSpan? ProgressRetention(ExecutionJobKind kind)
        => kind switch
        {
            ExecutionJobKind.LayerPublish => LayerPublishJobWork.ProgressRetention,
            ExecutionJobKind.GeoServerImport or ExecutionJobKind.GeoservicesImport or ExecutionJobKind.TileCachePackageImport
                => ImportExecutionJobQueue<GeoServerImportRequest, GeoServerImportProgress>.Retention,
            _ => serviceProvider.GetService<IOptionsMonitor<GeoprocessingExecutorOptions>>()?.CurrentValue.ResultRetention,
        };

    [LoggerMessage(117010, LogLevel.Warning, "Manual retry progress reset failed for job {JobId}")]
    private static partial void RetryProgressResetFailed(ILogger logger, string jobId, Exception exception);
}
