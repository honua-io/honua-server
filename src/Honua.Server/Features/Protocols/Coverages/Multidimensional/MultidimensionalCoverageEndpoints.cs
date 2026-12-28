// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.ControlPlane;
using Honua.Core.Configuration;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Protocols.Coverages.Multidimensional.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Protocols.Coverages.Multidimensional;

internal sealed class MultidimensionalCoverageEndpointsLog;

internal static partial class MultidimensionalCoverageEndpoints
{
    private const string DuplicateRegistrationMessage =
        "A multidimensional coverage is already registered for this layer / provider / bucket / object key.";

    private const string ReaderNotEnabledStatus = "reader-not-enabled";

    private const string ScanFailedStatus = "scan-failed";

    private const string MultidimCoverageEntitlement = "raster.multidim-coverage";

    private const string JobSubstrateUnavailableDetail =
        "The execution-job substrate (PostgreSQL-backed store/queue) is not available, so the GDAL " +
        "metadata scan cannot be dispatched. Configure the job substrate to enable coverage scans.";

    public static void MapMultidimensionalCoverageEndpoints(
        this IEndpointRouteBuilder endpoints,
        ServerSurfacePlaneSelection? surfacePlane = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var plane = surfacePlane ?? ServerSurfacePlaneSelection.All;

        if (plane.IncludesAdmin)
        {
            MapAdminMultidimensionalCoverageEndpoints(endpoints);
        }

        if (plane.IncludesPublic)
        {
            MapPublicMultidimensionalCoverageEndpoints(endpoints);
        }
    }

    private static void MapAdminMultidimensionalCoverageEndpoints(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/multidim-coverages")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Multidimensional Coverages")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthorization();

        group.MapPost("/", HandleRegister)
            .WithDisplayName("Register Multidim Coverage")
            .WithSummary("Register a cloud-hosted HDF5 / NetCDF4 coverage source");

        group.MapGet("/", HandleList)
            .WithDisplayName("List Multidim Coverages")
            .WithSummary("List registered HDF5 / NetCDF4 coverage sources for a layer");

        group.MapGet("/{id:long}", HandleGet)
            .WithDisplayName("Get Multidim Coverage")
            .WithSummary("Get registration details for an HDF5 / NetCDF4 coverage source");

        group.MapDelete("/{id:long}", HandleDelete)
            .WithDisplayName("Unregister Multidim Coverage")
            .WithSummary("Unregister an HDF5 / NetCDF4 coverage source");

        group.MapPost("/{id:long}/refresh", HandleRefresh)
            .WithDisplayName("Refresh Multidim Coverage Metadata")
            .WithSummary("Dispatch a GDAL metadata scan job (202; poll the returned status URL)");

        group.MapGet("/jobs/{jobId}", HandleScanJobStatus)
            .WithDisplayName("Get Multidim Coverage Scan Job")
            .WithSummary("Get the status of a metadata scan job; materializes metadata on success");
    }

    private static async Task<IResult> HandleRegister(
        RegisterMultidimensionalCoverageRequest request,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        [FromServices] IMultidimensionalCoverageStore store,
        ILogger<MultidimensionalCoverageEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var validation = new MultidimensionalCoverageRegistrationRequest
        {
            LayerId = request.LayerId,
            Name = request.Name,
            Description = request.Description,
            Format = request.Format,
            Provider = request.Provider,
            Bucket = request.Bucket,
            ObjectKey = request.ObjectKey,
            Variables = request.Variables ?? Array.Empty<string>()
        };

        if (!MultidimensionalCoverageValidation.TryValidate(validation, out var error))
        {
            return TypedResults.BadRequest(error);
        }

        if (!await LayerPublicationExistsAsync(graphProvider, request.LayerId, cancellationToken).ConfigureAwait(false))
        {
            return TypedResults.NotFound("Layer not found.");
        }

        MultidimensionalCoverageRegistration registration;
        try
        {
            registration = await store.RegisterAsync(validation, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (
            ex.InnerException is not null &&
            ex.Message.Contains("already registered", StringComparison.Ordinal))
        {
            return TypedResults.Conflict(DuplicateRegistrationMessage);
        }

        MultidimensionalCoverageLog.Registered(
            logger, registration.Name, registration.Id, registration.LayerId,
            registration.Format, registration.Provider, registration.Bucket, registration.ObjectKey);

        return Results.Json(
            ToResponse(registration),
            MultidimensionalCoverageJsonContext.Default.MultidimensionalCoverageRegistrationResponse,
            statusCode: 201);
    }

    private static async Task<IResult> HandleList(
        [FromServices] IMultidimensionalCoverageStore store,
        ILogger<MultidimensionalCoverageEndpointsLog> logger,
        int? layerId = null,
        CancellationToken cancellationToken = default)
    {
        if (!layerId.HasValue)
        {
            return TypedResults.BadRequest("Query parameter 'layerId' is required.");
        }

        var registrations = await store.ListByLayerAsync(layerId.Value, cancellationToken).ConfigureAwait(false);
        MultidimensionalCoverageLog.Listed(logger, registrations.Length, layerId.Value);

        var responses = registrations.Select(static r => ToResponse(r)).ToArray();
        return Results.Json(
            responses,
            MultidimensionalCoverageJsonContext.Default.MultidimensionalCoverageRegistrationResponseArray);
    }

    private static async Task<IResult> HandleGet(
        HttpContext context,
        [FromServices] IMultidimensionalCoverageStore store,
        CancellationToken cancellationToken)
    {
        var id = Convert.ToInt64(context.Request.RouteValues["id"], CultureInfo.InvariantCulture);
        var registration = await store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (registration is null)
        {
            return TypedResults.NotFound();
        }

        var derivedLinks = await ResolveDerivedLinksAsync(context, registration, cancellationToken).ConfigureAwait(false);
        return Results.Json(
            ToResponse(registration, derivedLinks),
            MultidimensionalCoverageJsonContext.Default.MultidimensionalCoverageRegistrationResponse);
    }

    private static async Task<IResult> HandleDelete(
        long id,
        [FromServices] IMultidimensionalCoverageStore store,
        ILogger<MultidimensionalCoverageEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        var deleted = await store.UnregisterAsync(id, cancellationToken).ConfigureAwait(false);
        if (!deleted)
        {
            return TypedResults.NotFound();
        }

        MultidimensionalCoverageLog.Unregistered(logger, id);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> HandleRefresh(
        long id,
        HttpContext context,
        [FromServices] IMultidimensionalCoverageStore store,
        ILogger<MultidimensionalCoverageEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        var registration = await store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (registration is null)
        {
            return TypedResults.NotFound();
        }

        var gate = LicenseGate.RequireEntitlement(
            context, MultidimCoverageEntitlement, "Multidimensional Coverage", logger);
        if (gate is not null)
        {
            return gate;
        }

        var jobStore = context.RequestServices.GetService<IExecutionJobStore>();
        var jobQueue = context.RequestServices.GetService<IJobQueue>();
        if (jobStore is null || jobQueue is null)
        {
            return ScanUnavailable(context, JobSubstrateUnavailableDetail);
        }

        var availability = context.RequestServices.GetRequiredService<RuntimeProfileAvailability>();
        if (!await availability.LocalQueueServesAsync(RuntimeProfiles.Native, cancellationToken).ConfigureAwait(false))
        {
            return ScanUnavailable(
                context,
                RuntimeProfileAvailability.DescribeMissingWorker(MultidimCoverageScanJob.ProcessId, RuntimeProfiles.Native));
        }

        var submission = new MultidimCoverageScanSubmission
        {
            JobStore = jobStore,
            JobQueue = jobQueue,
            Registration = registration,
            TenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId
        };
        var jobId = await MultidimCoverageScanJob.SubmitAsync(submission, cancellationToken).ConfigureAwait(false);
        MultidimensionalCoverageLog.ScanJobSubmitted(logger, id, jobId);

        var response = new MultidimensionalCoverageScanJobResponse
        {
            JobId = jobId,
            Status = ToStatusString(ExecutionJobStatus.Queued),
            StatusUrl = $"/api/v1/admin/multidim-coverages/jobs/{jobId}",
        };
        return Results.Json(
            response,
            MultidimensionalCoverageJsonContext.Default.MultidimensionalCoverageScanJobResponse,
            statusCode: StatusCodes.Status202Accepted);
    }

    private static IResult ScanUnavailable(HttpContext context, string detail)
        => ProblemDetailsHelpers.CreateProblem(
            context,
            MultidimensionalCoverageProblemCodes.ProblemTypeUri,
            StatusCodes.Status503ServiceUnavailable,
            "Coverage scan unavailable",
            detail,
            MultidimensionalCoverageProblemCodes.ScanUnavailable);

    private static async Task<IResult> HandleScanJobStatus(
        string jobId,
        HttpContext context,
        [FromServices] IMultidimensionalCoverageStore store,
        ILogger<MultidimensionalCoverageEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        var gate = LicenseGate.RequireEntitlement(
            context, MultidimCoverageEntitlement, "Multidimensional Coverage", logger);
        if (gate is not null)
        {
            return gate;
        }

        var jobStore = context.RequestServices.GetService<IExecutionJobStore>();
        if (jobStore is null)
        {
            return ScanUnavailable(context, JobSubstrateUnavailableDetail);
        }

        var job = await jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job is null || !MultidimCoverageScanJob.IsScanJob(job) || !IsSameTenant(context, job))
        {
            return TypedResults.NotFound();
        }

        var response = await BuildJobStatusResponseAsync(context, job, cancellationToken).ConfigureAwait(false);
        return Results.Json(response, MultidimensionalCoverageJsonContext.Default.MultidimensionalCoverageScanJobResponse);
    }

    private static bool IsSameTenant(HttpContext context, ExecutionJobRecord job)
    {
        var requestTenantId = TenantScopeHelpers.ResolveRequestTenantId(context);
        var normalizedRequestTenant = string.IsNullOrWhiteSpace(requestTenantId) ? null : requestTenantId;
        var normalizedJobTenant = string.IsNullOrWhiteSpace(job.Audit?.TenantId) ? null : job.Audit!.TenantId;
        return string.Equals(normalizedJobTenant, normalizedRequestTenant, StringComparison.Ordinal);
    }

    private static async Task<MultidimensionalCoverageScanJobResponse> BuildJobStatusResponseAsync(
        HttpContext context,
        ExecutionJobRecord job,
        CancellationToken cancellationToken)
    {
        var statusUrl = $"/api/v1/admin/multidim-coverages/jobs/{job.OperationId}";
        if (job.Status == ExecutionJobStatus.Failed)
        {
            return await BuildFailedJobResponseAsync(context, job, cancellationToken).ConfigureAwait(false);
        }

        var response = new MultidimensionalCoverageScanJobResponse
        {
            JobId = job.OperationId,
            Status = ToStatusString(job.Status),
            StatusUrl = statusUrl,
            Warnings = job.Warnings,
        };

        if (job.Status != ExecutionJobStatus.Succeeded
            || !MultidimCoverageScanJob.TryGetRegistrationId(job, out var registrationId))
        {
            return response;
        }

        var outcome = await MaterializeCompletedScanAsync(context, job, registrationId).ConfigureAwait(false);
        return await ProjectMaterializationOutcomeAsync(context, (response, outcome), cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<MultidimensionalCoverageScanJobResponse> BuildFailedJobResponseAsync(
        HttpContext context,
        ExecutionJobRecord job,
        CancellationToken cancellationToken)
    {
        var problemCode = string.IsNullOrWhiteSpace(job.ErrorCode)
            ? MultidimensionalCoverageProblemCodes.ScanFailed
            : job.ErrorCode;
        var problem = MultidimCoverageScanJob.BuildProblem(problemCode);

        if (MultidimCoverageScanJob.TryGetRegistrationId(job, out var registrationId))
        {
            await RecordScanProblemAsync(
                    context,
                    new ScanFailureRecord { RegistrationId = registrationId, JobId = job.OperationId, Problem = problem },
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return new MultidimensionalCoverageScanJobResponse
        {
            JobId = job.OperationId,
            Status = ToStatusString(ExecutionJobStatus.Failed),
            StatusUrl = $"/api/v1/admin/multidim-coverages/jobs/{job.OperationId}",
            Error = problem.Detail,
            ProblemCode = problem.Code,
            Problem = MultidimensionalScanDocumentBuilder.MapProblem(problem),
            Warnings = job.Warnings,
        };
    }

    private static async Task<MultidimensionalCoverageScanJobResponse> ProjectMaterializationOutcomeAsync(
        HttpContext context,
        (MultidimensionalCoverageScanJobResponse Response, ScanMaterializationOutcome Outcome) projection,
        CancellationToken cancellationToken)
    {
        var (response, outcome) = projection;
        if (outcome.ScanProblem is { } scanProblem)
        {
            return response with
            {
                Status = ToStatusString(ExecutionJobStatus.Failed),
                Error = scanProblem.Detail,
                ProblemCode = scanProblem.Code,
                Problem = MultidimensionalScanDocumentBuilder.MapProblem(scanProblem),
            };
        }

        if (outcome.Registration is not { } registration)
        {
            return response;
        }

        var derivedLinks = await ResolveDerivedLinksAsync(context, registration, cancellationToken).ConfigureAwait(false);
        var updated = response with { Coverage = ToResponse(registration, derivedLinks) };
        if (registration.Metadata?.DerivedZarrProblem is not { } zarrProblem)
        {
            return updated;
        }

        var warnings = updated.Warnings.Append($"{zarrProblem.Code}: {zarrProblem.Detail}").ToArray();
        return updated with
        {
            ProblemCode = zarrProblem.Code,
            Problem = MultidimensionalScanDocumentBuilder.MapProblem(zarrProblem),
            Warnings = warnings,
        };
    }

    private static async Task<ScanMaterializationOutcome> MaterializeCompletedScanAsync(
        HttpContext context,
        ExecutionJobRecord job,
        long registrationId)
    {
        var store = context.RequestServices.GetRequiredService<IMultidimensionalCoverageStore>();
        var cancellationToken = context.RequestAborted;
        var registration = await store.GetAsync(registrationId, cancellationToken).ConfigureAwait(false);
        if (registration is null)
        {
            return default;
        }

        if (!NeedsMaterialization(registration, job))
        {
            return new ScanMaterializationOutcome(registration, registration.Metadata?.LastScanProblem);
        }

        var artifact = job.ArtifactReferences.Count > 0 ? job.ArtifactReferences[0] : null;
        var mapped = MultidimCoverageScanJob.MapArtifact(artifact, registration.Format, registration.Variables);
        if (mapped.Metadata is null)
        {
            var problem = mapped.Problem ?? MultidimCoverageScanJob.BuildProblem(MultidimensionalCoverageProblemCodes.UnsupportedLayout);
            await RecordScanProblemAsync(
                    context,
                    new ScanFailureRecord { RegistrationId = registrationId, JobId = job.OperationId, Problem = problem },
                    cancellationToken)
                .ConfigureAwait(false);
            return new ScanMaterializationOutcome(registration, problem);
        }

        var refreshed = await PersistMaterializedScanAsync(
                context,
                new MaterializePersistInput { Registration = registration, JobId = job.OperationId, Artifact = artifact, Mapped = mapped },
                cancellationToken)
            .ConfigureAwait(false);
        return new ScanMaterializationOutcome(refreshed, ScanProblem: null);
    }

    private static async Task<MultidimensionalCoverageRegistration?> PersistMaterializedScanAsync(
        HttpContext context,
        MaterializePersistInput input,
        CancellationToken cancellationToken)
    {
        var store = context.RequestServices.GetRequiredService<IMultidimensionalCoverageStore>();
        var logger = context.RequestServices.GetRequiredService<ILogger<MultidimensionalCoverageEndpointsLog>>();
        var derivedOutcome = await TryRegisterDerivedZarrAsync(
                context,
                new DerivedZarrMaterializeInput
                {
                    Registration = input.Registration,
                    Metadata = input.Mapped.Metadata!,
                    Artifact = input.Artifact,
                    ConversionProblem = input.Mapped.ZarrConversionProblem,
                    Logger = logger,
                },
                cancellationToken)
            .ConfigureAwait(false);

        var finalMetadata = input.Mapped.Metadata! with
        {
            DerivedZarr = derivedOutcome.Reference ?? input.Registration.Metadata?.DerivedZarr,
            DerivedZarrProblem = derivedOutcome.Problem,
            LastScanProblem = null,
            LastScanJobId = input.JobId,
        };
        await store.UpdateMetadataAsync(input.Registration.Id, finalMetadata, cancellationToken).ConfigureAwait(false);
        MultidimensionalCoverageLog.MetadataScanCompleted(logger, input.Registration.Id, finalMetadata.Variables.Count, finalMetadata.Srid);
        return await store.GetAsync(input.Registration.Id, cancellationToken).ConfigureAwait(false);
    }

    private static bool NeedsMaterialization(MultidimensionalCoverageRegistration registration, ExecutionJobRecord job)
    {
        if (string.Equals(registration.Metadata?.LastScanJobId, job.OperationId, StringComparison.Ordinal))
        {
            return false;
        }

        if (registration.MetadataScannedAt is null)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(registration.Metadata?.LastScanJobId))
        {
            return true;
        }

        return job.CompletedAt is { } completedAt && registration.MetadataScannedAt < completedAt;
    }

    private static async Task RecordScanProblemAsync(
        HttpContext context,
        ScanFailureRecord failure,
        CancellationToken cancellationToken)
    {
        var store = context.RequestServices.GetRequiredService<IMultidimensionalCoverageStore>();
        var registration = await store.GetAsync(failure.RegistrationId, cancellationToken).ConfigureAwait(false);
        if (registration is null
            || string.Equals(registration.Metadata?.LastScanJobId, failure.JobId, StringComparison.Ordinal))
        {
            return;
        }

        var updated = registration.Metadata is { } existing
            ? existing with { LastScanProblem = failure.Problem, LastScanJobId = failure.JobId }
            : new MultidimensionalCoverageMetadata
            {
                Format = registration.Format,
                Srid = 0,
                Variables = [],
                LastScanProblem = failure.Problem,
                LastScanJobId = failure.JobId,
            };

        await store.UpdateMetadataAsync(failure.RegistrationId, updated, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<DerivedZarrRegistrationResult> TryRegisterDerivedZarrAsync(
        HttpContext context,
        DerivedZarrMaterializeInput input,
        CancellationToken cancellationToken)
    {
        var registrationContext = TryBuildDerivedZarrContext(context, input);
        if (registrationContext is null)
        {
            return new DerivedZarrRegistrationResult(Reference: null, Problem: input.ConversionProblem);
        }

        try
        {
            return await MultidimCoverageScanJob.RegisterDerivedZarrAsync(registrationContext, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            MultidimensionalCoverageLog.DerivedZarrScanDeferred(input.Logger, input.Registration.Id, ex.Message);
            return new DerivedZarrRegistrationResult(
                Reference: null,
                Problem: MultidimCoverageScanJob.BuildDerivedZarrExceptionProblem(ex));
        }
    }

    private static DerivedZarrRegistrationContext? TryBuildDerivedZarrContext(
        HttpContext context,
        DerivedZarrMaterializeInput input)
    {
        if (!MultidimCoverageScanJob.TryGetZarrRootPath(input.Artifact, out var zarrRootPath))
        {
            return null;
        }

        var zarrStore = context.RequestServices.GetService<IZarrStore>();
        var zarrMetadataReader = context.RequestServices.GetService<ZarrMetadataExtractor>();
        if (zarrStore is null || zarrMetadataReader is null)
        {
            return null;
        }

        return new DerivedZarrRegistrationContext
        {
            ZarrStore = zarrStore,
            ZarrMetadataReader = zarrMetadataReader,
            RangeReaders = context.RequestServices.GetServices<ICloudRangeReader>(),
            Registration = input.Registration,
            ZarrRootPath = zarrRootPath,
            SourceMetadata = input.Metadata,
            ExistingDerivedZarr = input.Registration.Metadata?.DerivedZarr,
            Logger = input.Logger,
        };
    }

    private static string ToStatusString(ExecutionJobStatus status) => status switch
    {
        ExecutionJobStatus.Queued => "queued",
        ExecutionJobStatus.Provisioning => "provisioning",
        ExecutionJobStatus.Running => "running",
        ExecutionJobStatus.Succeeded => "succeeded",
        ExecutionJobStatus.Failed => "failed",
        ExecutionJobStatus.Cancelled => "cancelled",
        _ => status.ToString().ToLowerInvariant(),
    };

    private static async Task<bool> LayerPublicationExistsAsync(
        IMetadataV2GraphProvider graphProvider,
        int layerId,
        CancellationToken cancellationToken)
    {
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        return snapshot.Graph.Publications.Any(publication =>
            snapshot.IsRoutable(publication)
            && snapshot.ResolveStorageLayerId(publication, resource: null) == layerId);
    }

    private static async Task<MultidimensionalCoverageDerivedLinks?> ResolveDerivedLinksAsync(
        HttpContext context,
        MultidimensionalCoverageRegistration registration,
        CancellationToken cancellationToken)
    {
        var recordedId = registration.Metadata?.DerivedZarr?.ZarrStoreId;
        var zarrStore = context.RequestServices.GetService<IZarrStore>();
        if (recordedId is not > 0 || zarrStore is null)
        {
            return null;
        }

        var candidate = await zarrStore.GetAsync(recordedId.Value, cancellationToken).ConfigureAwait(false);
        var derived = MultidimensionalScanDocumentBuilder.MatchRecordedDerivedZarr(registration, candidate);
        if (derived is null)
        {
            return null;
        }

        var serviceId = await ResolveLayerServiceIdAsync(context, registration.LayerId, cancellationToken)
            .ConfigureAwait(false);
        return MultidimensionalScanDocumentBuilder.BuildDerivedLinks(registration, derived, serviceId);
    }

    private static async Task<string?> ResolveLayerServiceIdAsync(
        HttpContext context,
        int layerId,
        CancellationToken cancellationToken)
    {
        var graphProvider = context.RequestServices.GetService<IMetadataV2GraphProvider>();
        if (graphProvider is null)
        {
            return null;
        }

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var publication = snapshot.Graph.Publications.FirstOrDefault(pub =>
            snapshot.IsRoutable(pub)
            && snapshot.ResolveStorageLayerId(pub, resource: null) == layerId);
        return publication?.ServiceId;
    }

    private static MultidimensionalCoverageRegistrationResponse ToResponse(
        MultidimensionalCoverageRegistration reg,
        MultidimensionalCoverageDerivedLinks? derivedLinks = null)
    {
        var hasValidMetadata = reg.Metadata is { Variables.Count: > 0 };
        var status = ResolveRegistrationStatus(reg);

        return new MultidimensionalCoverageRegistrationResponse
        {
            Id = reg.Id,
            LayerId = reg.LayerId,
            Name = reg.Name,
            Description = reg.Description,
            Format = reg.Format.ToString(),
            Provider = reg.Provider.ToString(),
            Bucket = reg.Bucket,
            ObjectKey = reg.ObjectKey,
            Variables = reg.Variables,
            Srid = hasValidMetadata ? reg.Metadata!.Srid : null,
            VariableCount = hasValidMetadata ? reg.Metadata!.Variables.Count : null,
            MetadataScannedAt = reg.MetadataScannedAt,
            Status = status,
            CreatedAt = reg.CreatedAt,
            ScanDocumentUrl = MultidimensionalScanDocumentBuilder.BuildPublicScanUrl(reg),
            ScanDocument = MultidimensionalScanDocumentBuilder.BuildDocument(reg.Metadata),
            DerivedLinks = derivedLinks,
            LastProblem = MultidimensionalScanDocumentBuilder.MapProblem(
                reg.Metadata?.LastScanProblem ?? reg.Metadata?.DerivedZarrProblem),
        };
    }

    private static string? ResolveRegistrationStatus(MultidimensionalCoverageRegistration reg)
    {
        if (reg.Metadata is { Variables.Count: > 0 })
        {
            return null;
        }

        if (reg.Metadata?.LastScanProblem is not null)
        {
            return ScanFailedStatus;
        }

        return reg.Metadata is null && reg.MetadataScannedAt is null
            ? ReaderNotEnabledStatus
            : null;
    }

    private readonly record struct ScanMaterializationOutcome(
        MultidimensionalCoverageRegistration? Registration,
        MultidimensionalCoverageProblem? ScanProblem);

    private sealed record ScanFailureRecord
    {
        public required long RegistrationId { get; init; }
        public required string JobId { get; init; }
        public required MultidimensionalCoverageProblem Problem { get; init; }
    }

    private sealed record MaterializePersistInput
    {
        public required MultidimensionalCoverageRegistration Registration { get; init; }
        public required string JobId { get; init; }
        public string? Artifact { get; init; }
        public required MultidimArtifactMappingResult Mapped { get; init; }
    }

    private sealed record DerivedZarrMaterializeInput
    {
        public required MultidimensionalCoverageRegistration Registration { get; init; }
        public required MultidimensionalCoverageMetadata Metadata { get; init; }
        public string? Artifact { get; init; }
        public MultidimensionalCoverageProblem? ConversionProblem { get; init; }
        public required ILogger Logger { get; init; }
    }
}
