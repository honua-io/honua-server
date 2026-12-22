// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Licensing;
using Honua.Server.Features.Protocols.Coverages.Multidimensional.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

using Honua.Core.Features.Raster.ZarrParser;

namespace Honua.Server.Features.Protocols.Coverages.Multidimensional;

internal sealed class MultidimensionalCoverageEndpointsLog;

internal static class MultidimensionalCoverageEndpoints
{
    private const string DuplicateRegistrationMessage =
        "A multidimensional coverage is already registered for this layer / provider / bucket / object key.";

    private const string ReaderNotEnabledStatus = "reader-not-enabled";

    private const string MultidimCoverageEntitlement = "raster.multidim-coverage";

    private const string JobSubstrateUnavailableDetail =
        "The execution-job substrate (PostgreSQL-backed store/queue) is not available, so the GDAL " +
        "metadata scan cannot be dispatched. Configure the job substrate to enable coverage scans.";

    public static void MapMultidimensionalCoverageEndpoints(this IEndpointRouteBuilder endpoints)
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
            logger,
            registration.Name,
            registration.Id,
            registration.LayerId,
            registration.Format,
            registration.Provider,
            registration.Bucket,
            registration.ObjectKey);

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
        var id = Convert.ToInt64(context.Request.RouteValues["id"], System.Globalization.CultureInfo.InvariantCulture);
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
            return ScanUnavailable(JobSubstrateUnavailableDetail);
        }

        // The scan is queued on the local queue, so a native workload on a remote backend cannot run it.
        var availability = context.RequestServices.GetRequiredService<RuntimeProfileAvailability>();
        if (!await availability.LocalQueueServesAsync(RuntimeProfiles.Native, cancellationToken).ConfigureAwait(false))
        {
            return ScanUnavailable(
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

    private static IResult ScanUnavailable(string detail)
        => Results.Problem(
            title: "Coverage scan unavailable",
            detail: detail,
            statusCode: StatusCodes.Status503ServiceUnavailable);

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
            return Results.Problem(
                title: "Coverage scan unavailable",
                detail: JobSubstrateUnavailableDetail,
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var job = await jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job is null || !MultidimCoverageScanJob.IsScanJob(job))
        {
            return TypedResults.NotFound();
        }

        var requestTenantId = TenantScopeHelpers.ResolveRequestTenantId(context);
        var normalizedRequestTenant = string.IsNullOrWhiteSpace(requestTenantId) ? null : requestTenantId;
        var normalizedJobTenant = string.IsNullOrWhiteSpace(job.Audit?.TenantId) ? null : job.Audit!.TenantId;
        if (!string.Equals(normalizedJobTenant, normalizedRequestTenant, StringComparison.Ordinal))
        {
            return TypedResults.NotFound();
        }

        var statusUrl = $"/api/v1/admin/multidim-coverages/jobs/{jobId}";
        var response = new MultidimensionalCoverageScanJobResponse
        {
            JobId = jobId,
            Status = ToStatusString(job.Status),
            StatusUrl = statusUrl,
            Error = job.Status == ExecutionJobStatus.Failed
                ? "Metadata scan failed. Check server logs for details."
                : null,
            Warnings = job.Warnings,
        };

        if (job.Status == ExecutionJobStatus.Succeeded &&
            MultidimCoverageScanJob.TryGetRegistrationId(job, out var registrationId))
        {
            var registration = await MaterializeCompletedScanAsync(context, job, registrationId).ConfigureAwait(false);
            if (registration is not null)
            {
                var derivedLinks = await ResolveDerivedLinksAsync(context, registration, cancellationToken).ConfigureAwait(false);
                response = response with { Coverage = ToResponse(registration, derivedLinks) };
            }
        }

        return Results.Json(response, MultidimensionalCoverageJsonContext.Default.MultidimensionalCoverageScanJobResponse);
    }

    private static async Task<MultidimensionalCoverageRegistration?> MaterializeCompletedScanAsync(
        HttpContext context,
        ExecutionJobRecord job,
        long registrationId)
    {
        var store = context.RequestServices.GetRequiredService<IMultidimensionalCoverageStore>();
        var logger = context.RequestServices.GetRequiredService<ILogger<MultidimensionalCoverageEndpointsLog>>();
        var cancellationToken = context.RequestAborted;

        var registration = await store.GetAsync(registrationId, cancellationToken).ConfigureAwait(false);
        if (registration is null)
        {
            return null;
        }

        var needsMaterialization = registration.MetadataScannedAt is null ||
            (job.CompletedAt is { } completedAt && registration.MetadataScannedAt < completedAt);
        if (!needsMaterialization)
        {
            return registration;
        }

        var artifact = job.ArtifactReferences.Count > 0 ? job.ArtifactReferences[0] : null;
        var metadata = MultidimCoverageScanJob.TryMapArtifact(artifact, registration.Format, registration.Variables);
        if (metadata is not null)
        {
            await store.UpdateMetadataAsync(registrationId, metadata, cancellationToken).ConfigureAwait(false);
            MultidimensionalCoverageLog.MetadataScanCompleted(logger, registrationId, metadata.Variables.Count, metadata.Srid);
            registration = await store.GetAsync(registrationId, cancellationToken).ConfigureAwait(false);
        }

        if (registration is not null)
        {
            await TryRegisterDerivedZarrAsync(context, registration, artifact, logger, cancellationToken).ConfigureAwait(false);
        }

        return registration;
    }

    private static async Task TryRegisterDerivedZarrAsync(
        HttpContext context,
        MultidimensionalCoverageRegistration registration,
        string? artifact,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (!MultidimCoverageScanJob.TryGetZarrRootPath(artifact, out var zarrRootPath))
        {
            return;
        }

        var zarrStore = context.RequestServices.GetService<IZarrStore>();
        var zarrMetadataReader = context.RequestServices.GetService<ZarrMetadataExtractor>();
        if (zarrStore is null || zarrMetadataReader is null)
        {
            return;
        }

        var rangeReaders = context.RequestServices.GetServices<ICloudRangeReader>();

        try
        {
            await MultidimCoverageScanJob.RegisterDerivedZarrAsync(
                zarrStore, zarrMetadataReader, rangeReaders, registration, zarrRootPath, logger, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never fail the status read because derived-Zarr registration hiccuped.
            MultidimensionalCoverageLog.DerivedZarrScanDeferred(logger, registration.Id, ex.Message);
        }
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
        // Registrations are keyed by storage handle, which is what the ImageServer, WCS and Zarr
        // readers look them up by; a publication's LayerIndex is Service-local and names another layer.
        return snapshot.Graph.Publications.Any(publication =>
            snapshot.IsRoutable(publication)
            && snapshot.ResolveStorageLayerId(publication, resource: null) == layerId);
    }

    private static async Task<MultidimensionalCoverageDerivedLinks?> ResolveDerivedLinksAsync(
        HttpContext context,
        MultidimensionalCoverageRegistration registration,
        CancellationToken cancellationToken)
    {
        var zarrStore = context.RequestServices.GetService<IZarrStore>();
        if (zarrStore is null)
        {
            return null;
        }

        var candidates = await zarrStore.ListByLayerAsync(registration.LayerId, cancellationToken).ConfigureAwait(false);
        var derived = MultidimensionalScanDocumentBuilder.FindDerivedZarr(registration, candidates);
        if (derived is null)
        {
            return null;
        }

        string? serviceId = null;
        var graphProvider = context.RequestServices.GetService<IMetadataV2GraphProvider>();
        if (graphProvider is not null)
        {
            var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var publication = snapshot.Graph.Publications.FirstOrDefault(pub =>
                snapshot.IsRoutable(pub)
                && snapshot.ResolveStorageLayerId(pub, resource: null) == registration.LayerId);
            serviceId = publication?.ServiceId;
        }

        return MultidimensionalScanDocumentBuilder.BuildDerivedLinks(registration, derived, serviceId);
    }

    private static MultidimensionalCoverageRegistrationResponse ToResponse(
        MultidimensionalCoverageRegistration reg,
        MultidimensionalCoverageDerivedLinks? derivedLinks = null)
    {
        var status = reg.Metadata is null && reg.MetadataScannedAt is null
            ? ReaderNotEnabledStatus
            : null;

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
            Srid = reg.Metadata?.Srid,
            VariableCount = reg.Metadata?.Variables.Count,
            MetadataScannedAt = reg.MetadataScannedAt,
            Status = status,
            CreatedAt = reg.CreatedAt,
            ScanDocument = MultidimensionalScanDocumentBuilder.BuildDocument(reg.Metadata),
            DerivedLinks = derivedLinks,
        };
    }
}
