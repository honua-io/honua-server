// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Infrastructure;

namespace Honua.ControlPlane;

internal sealed class LocalBatchComputeBackend(
    IUniversalProgressStore progressStore,
    IEnumerable<IJobCancellationNotifier> cancellationNotifiers) : IBatchComputeBackend
{
    internal const string BackendId = "local";

    public string BackendName => BackendId;

    public BatchComputeTargetKind TargetKind => BatchComputeTargetKind.KubernetesJob;

    public Task<BatchComputeBackendCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true,
            SupportsLogStreaming = false,
            SupportsProgressPolling = true,
            SupportsRetry = false,
            SupportsArtifactStaging = false
        });

    public Task<BatchComputeSubmissionResult> StartAsync(
        ExecutionJobRecord job,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new BatchComputeSubmissionResult
        {
            Status = ExecutionJobStatus.Running,
            ProviderOperationId = job.OperationId,
            Message = "Local in-process execution via baseline workers"
        });

    public async Task<BatchComputeObservation> ObserveAsync(
        ExecutionJobRecord job,
        CancellationToken cancellationToken = default)
    {
        // Geoprocessing workers report on the job record; their progress entry is a projection of it.
        if (job.Spec.Kind == ExecutionJobKind.Geoprocessing)
        {
            return ObserveRecord(job);
        }

        var progress = await progressStore.GetProgressAsync(job.OperationId, cancellationToken).ConfigureAwait(false);
        return BuildObservation(job, progress);
    }

    public async Task<BatchComputeObservation> CancelAsync(
        ExecutionJobRecord job,
        CancellationToken cancellationToken = default)
    {
        // A single IJobCancellationNotifier parameter binds only the last DI registration
        // and may never signal the execution-job token.
        ExecutionJobCancellationTokens.CancelAttempt(cancellationNotifiers, job);

        if (job.Status == ExecutionJobStatus.Queued &&
            !ExecutionJobCancellationHelper.RequiresCommitRecovery(job))
        {
            return new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Cancelled,
                ProviderOperationId = job.OperationId,
                PercentComplete = job.PercentComplete,
                Message = "Cancelled before worker pickup"
            };
        }

        return await ObserveAsync(job, cancellationToken).ConfigureAwait(false);
    }

    private static BatchComputeObservation BuildObservation(ExecutionJobRecord job, IOperationProgress? progress)
    {
        if (progress == null)
        {
            return ObserveRecord(job);
        }

        var mappedStatus = job.Spec.Kind is ExecutionJobKind.Export or ExecutionJobKind.TileCache
            or ExecutionJobKind.GeoservicesImport or ExecutionJobKind.GeoServerImport
            or ExecutionJobKind.TileCachePackageImport or ExecutionJobKind.LayerFeatureCleanup
            ? job.Status
            : MapStatus(progress.Status, job.Status);
        return new BatchComputeObservation
        {
            Status = mappedStatus,
            ProviderOperationId = job.OperationId,
            PercentComplete = progress.PercentComplete ?? job.PercentComplete,
            Message = progress.CurrentPhase ?? progress.ErrorMessage ?? job.CurrentPhase
        };
    }

    private static BatchComputeObservation ObserveRecord(ExecutionJobRecord job)
        => new()
        {
            Status = job.Status,
            ProviderOperationId = job.OperationId,
            PercentComplete = job.PercentComplete,
            Message = job.CurrentPhase
        };

    private static ExecutionJobStatus MapStatus(OperationStatus progressStatus, ExecutionJobStatus currentStatus)
        => progressStatus switch
        {
            OperationStatus.Queued => currentStatus == ExecutionJobStatus.Queued
                ? ExecutionJobStatus.Queued
                : currentStatus,
            OperationStatus.Processing => ExecutionJobStatus.Running,
            OperationStatus.Completed => ExecutionJobStatus.Succeeded,
            OperationStatus.Failed => ExecutionJobStatus.Failed,
            OperationStatus.Cancelled => ExecutionJobStatus.Cancelled,
            _ => currentStatus
        };
}
