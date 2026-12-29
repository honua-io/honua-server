// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.StagedUploads;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Geoprocessing;

internal sealed partial class StagedRasterImportCoordinator(
    IServiceScopeFactory scopeFactory,
    IOptionsMonitor<GeoprocessingOutputStagingOptions> stagingOptions,
    ILogger<StagedRasterImportCoordinator> logger) : IStagedRasterImportCoordinator
{
    public async Task<StagedRasterImportJobStatus> SubmitAsync(
        StagedRasterImportSubmitRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var normalizedTarget = ValidateSubmitRequest(request);

        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await EnsureLayerExistsAsync(services, request.LayerId, cancellationToken).ConfigureAwait(false);

        var (jobStore, jobQueue, outputStore) = RequireDurableSubstrate(services);
        var operationId = ComputeOperationId(request);
        if (await TryGetExistingIdempotentJobAsync(jobStore, new StagedRasterImportStatusQuery(operationId, request.TenantId), cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return await BuildStatusAsync(services, existing, cancellationToken).ConfigureAwait(false);
        }

        var source = await ResolveSourceAsync(services, (operationId, request, outputStore), cancellationToken)
            .ConfigureAwait(false);
        return await CreateAndDispatchJobAsync(
            new DispatchJobInput
            {
                Services = services,
                JobStore = jobStore,
                JobQueue = jobQueue,
                OutputStore = outputStore,
                OperationId = operationId,
                NormalizedTarget = normalizedTarget,
                Request = request,
                Source = source,
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<StagedRasterImportJobStatus?> GetStatusAsync(
        StagedRasterImportStatusQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var scope = scopeFactory.CreateAsyncScope();
        var jobStore = scope.ServiceProvider.GetService<IExecutionJobStore>()
            ?? throw new StagedRasterImportException(
                StagedRasterImportErrorKind.ServiceUnavailable,
                "Execution job store is not configured on this server.");

        var job = await jobStore.GetAsync(query.JobId, cancellationToken).ConfigureAwait(false);
        if (!IsVisibleRasterImportJob(job, query.TenantId))
        {
            return null;
        }

        return await BuildStatusAsync(scope.ServiceProvider, job!, cancellationToken).ConfigureAwait(false);
    }

    public async Task<StagedRasterImportJobStatus?> CancelAsync(
        StagedRasterImportCancelRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var jobStore = services.GetService<IExecutionJobStore>()
            ?? throw new StagedRasterImportException(
                StagedRasterImportErrorKind.ServiceUnavailable,
                "Execution job store is not configured on this server.");

        var job = await jobStore.GetAsync(request.JobId, cancellationToken).ConfigureAwait(false);
        if (!IsVisibleRasterImportJob(job, request.TenantId))
        {
            return null;
        }

        if (job!.Status.IsTerminal())
        {
            return await BuildStatusAsync(services, job, cancellationToken).ConfigureAwait(false);
        }

        var updated = await RequestJobCancellationAsync(new CancelJobInput(services, jobStore, job), cancellationToken).ConfigureAwait(false);
        return await BuildStatusAsync(services, updated, cancellationToken).ConfigureAwait(false);
    }

    private async Task<StagedRasterImportJobStatus> CreateAndDispatchJobAsync(
        DispatchJobInput input,
        CancellationToken cancellationToken)
    {
        try
        {
            var workload = await ResolveNativeWorkloadAsync(input.Services, cancellationToken).ConfigureAwait(false);
            var record = BuildExecutionJobRecord(input, workload);
            var created = await input.JobStore.TryCreateAsync(record, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!created)
            {
                await CleanupStagingOnAbortAsync(input).ConfigureAwait(false);
                var winner = await input.JobStore.GetAsync(input.OperationId, cancellationToken).ConfigureAwait(false);
                if (IsVisibleRasterImportJob(winner, input.Request.TenantId))
                {
                    return await BuildStatusAsync(input.Services, winner!, cancellationToken).ConfigureAwait(false);
                }

                throw new StagedRasterImportException(StagedRasterImportErrorKind.Conflict, "A staged raster import with this idempotency key already exists.");
            }

            if (string.Equals(record.Spec.Backend, LocalBatchComputeBackend.BackendId, StringComparison.Ordinal))
            {
                await input.JobQueue.EnqueueAsync(record.OperationId, OperationPriority.Normal, cancellationToken).ConfigureAwait(false);
            }

            Log.JobSubmitted(logger, record.OperationId, input.Request.LayerId, input.NormalizedTarget);
            return ProjectJobStatus(record, null);
        }
        catch
        {
            await CleanupStagingOnAbortAsync(input).ConfigureAwait(false);
            throw;
        }
    }

    private Task<StagedRasterSourceResult> ResolveSourceAsync(
        IServiceProvider services,
        (string OperationId, StagedRasterImportSubmitRequest Request, IGeoprocessingOutputObjectStore OutputStore) target,
        CancellationToken cancellationToken)
        => !string.IsNullOrWhiteSpace(target.Request.StagedReference)
            ? StageUploadSourceAsync(services, target, cancellationToken)
            : ResolveRegisteredCatalogSourceAsync(services, target.Request, cancellationToken);

    private Task<StagedRasterSourceResult> StageUploadSourceAsync(
        IServiceProvider services,
        (string OperationId, StagedRasterImportSubmitRequest Request, IGeoprocessingOutputObjectStore OutputStore) target,
        CancellationToken cancellationToken)
    {
        var leases = services.GetService<IStagedArtifactLeases>()
            ?? throw new StagedRasterImportException(
                StagedRasterImportErrorKind.ServiceUnavailable,
                "Staged uploads are not enabled on this server.");
        return StagedRasterImportStagingHelper.StageFromUploadAsync(
            new StagedUploadStageRequest
            {
                OperationId = target.OperationId,
                Submit = target.Request,
                Leases = leases,
                OutputStore = target.OutputStore,
                StagingOptions = stagingOptions.CurrentValue,
                CloudRangeReaders = services.GetServices<ICloudRangeReader>().ToArray(),
                MaxUploadLeaseDuration = services.GetService<IOptions<StagedUploadOptions>>()?.Value.MaxLeaseDuration ?? TimeSpan.FromMinutes(30),
            },
            cancellationToken);
    }

    private static async Task<StagedRasterSourceResult> ResolveRegisteredCatalogSourceAsync(
        IServiceProvider services,
        StagedRasterImportSubmitRequest request,
        CancellationToken cancellationToken)
    {
        var resolver = services.GetService<IGeoprocessingRasterSourceResolver>()
            ?? throw new StagedRasterImportException(
                StagedRasterImportErrorKind.ServiceUnavailable,
                "Registered cloud raster source resolution is not configured on this server.");
        var resolved = await resolver.ResolveAsync(
            new RasterSourceReference(request.SourceLayerId, request.SourceCogRasterId),
            cancellationToken).ConfigureAwait(false);
        if (!resolved.Found || resolved.Descriptor is null)
        {
            throw new StagedRasterImportException(
                StagedRasterImportErrorKind.NotFound,
                $"Registered raster source could not be resolved: {resolved.FailureReason ?? "not found"}.");
        }

        return new StagedRasterSourceResult { Descriptor = resolved.Descriptor };
    }

    private async Task<StagedRasterImportJobStatus> BuildStatusAsync(
        IServiceProvider services,
        ExecutionJobRecord job,
        CancellationToken cancellationToken)
    {
        AnalysisResultPackage? package = null;
        if (job.Status == ExecutionJobStatus.Succeeded)
        {
            package = await EnsureRegistrationVisibleAsync(services, job, cancellationToken).ConfigureAwait(false);
        }

        return ProjectJobStatus(job, package);
    }

    private async Task<AnalysisResultPackage?> EnsureRegistrationVisibleAsync(
        IServiceProvider services,
        ExecutionJobRecord job,
        CancellationToken cancellationToken)
    {
        var packageStore = services.GetService<IGeoprocessingResultPackageStore>();
        var package = packageStore is null
            ? null
            : await packageStore.GetAsync(job.OperationId, cancellationToken).ConfigureAwait(false);

        if (HasRegisteredRasterId(package))
        {
            return package;
        }

        var registrar = services.GetService<GeoprocessingRasterOutputRegistrar>();
        if (registrar is null || !GeoprocessingRasterOutputRegistrar.HasRegistrationIntents(job))
        {
            return package;
        }

        package ??= BuildFallbackPackage(services, job);
        var registered = await registrar.EnsureRegisteredAsync(job, package, cancellationToken).ConfigureAwait(false);
        if (packageStore is not null)
        {
            await packageStore.SetAsync(job.OperationId, registered, TimeSpan.FromHours(24), cancellationToken)
                .ConfigureAwait(false);
        }

        return registered;
    }

    private sealed record CancelJobInput(IServiceProvider Services, IExecutionJobStore JobStore, ExecutionJobRecord Job);

    private async Task<ExecutionJobRecord> RequestJobCancellationAsync(
        CancelJobInput input,
        CancellationToken cancellationToken)
    {
        var updated = BuildCancellationTransition(input.Job, DateTimeOffset.UtcNow);
        if (!await input.JobStore.TrySetAsync(updated, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            updated = await input.JobStore.GetAsync(input.Job.OperationId, cancellationToken).ConfigureAwait(false) ?? updated;
        }

        if (updated.Status == ExecutionJobStatus.Cancelled)
        {
            await CleanupCancelledJobAsync(input.Services, updated, cancellationToken).ConfigureAwait(false);
        }

        Log.JobCancelled(logger, input.Job.OperationId, updated.Status.ToString());
        return updated;
    }

    private static ExecutionJobRecord BuildCancellationTransition(ExecutionJobRecord job, DateTimeOffset now)
        => job.Status == ExecutionJobStatus.Queued
            ? job with
            {
                Status = ExecutionJobStatus.Cancelled,
                CancellationRequestedAt = now,
                CompletedAt = now,
                UpdatedAt = now,
                CurrentPhase = "Cancelled",
                ErrorMessage = "Cancelled by caller.",
            }
            : job with
            {
                CancellationRequestedAt = now,
                UpdatedAt = now,
                CurrentPhase = "Cancelling",
            };

    private static async Task CleanupCancelledJobAsync(
        IServiceProvider services,
        ExecutionJobRecord job,
        CancellationToken cancellationToken)
    {
        if (services.GetService<IJobQueue>() is { } queue)
        {
            await queue.RemoveAsync(job.OperationId, cancellationToken).ConfigureAwait(false);
        }

        await ReleaseStagedLeaseFromJobAsync(services, job).ConfigureAwait(false);
    }

    private static async Task ReleaseStagedLeaseFromJobAsync(IServiceProvider services, ExecutionJobRecord job)
    {
        var p = job.Spec.Parameters;
        if (!p.TryGetValue(StagedRasterImportConstants.ParamStagedUploadReference, out var reference)
            || !p.TryGetValue(StagedRasterImportConstants.ParamStagedUploadOwner, out var owner)
            || !p.TryGetValue(StagedRasterImportConstants.ParamStagedUploadHolderId, out var holderId))
        {
            return;
        }

        await StagedRasterImportStagingHelper
            .SafeReleaseLeaseAsync(services.GetService<IStagedArtifactLeases>(), new StagedArtifactClaim(reference, owner, holderId))
            .ConfigureAwait(false);
    }

    private static async Task CleanupStagingOnAbortAsync(DispatchJobInput input)
    {
        await StagedRasterImportStagingHelper
            .SafeDeleteStagingObjectAsync(input.OutputStore, input.Source.StagedInputObjectKey)
            .ConfigureAwait(false);
        await StagedRasterImportStagingHelper
            .SafeReleaseLeaseAsync(input.Services.GetService<IStagedArtifactLeases>(), input.Source.Claim)
            .ConfigureAwait(false);
    }

    private sealed class DispatchJobInput
    {
        public required IServiceProvider Services { get; init; }
        public required IExecutionJobStore JobStore { get; init; }
        public required IJobQueue JobQueue { get; init; }
        public required IGeoprocessingOutputObjectStore OutputStore { get; init; }
        public required string OperationId { get; init; }
        public required string NormalizedTarget { get; init; }
        public required StagedRasterImportSubmitRequest Request { get; init; }
        public required StagedRasterSourceResult Source { get; init; }
    }

    private static partial class Log
    {
        [LoggerMessage(8048, LogLevel.Information,
            "Submitted staged raster import job {OperationId} for layer {LayerId} (target={Target})")]
        public static partial void JobSubmitted(ILogger logger, string operationId, int layerId, string target);

        [LoggerMessage(8049, LogLevel.Information,
            "Cancellation requested for staged raster import job {OperationId} (status={Status})")]
        public static partial void JobCancelled(ILogger logger, string operationId, string status);
    }
}
