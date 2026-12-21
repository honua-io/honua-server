// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Progress;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin.TileOperations;

internal static class TileOperationsEndpoints
{
    private const string InvalidStartRequestMessage = "The tile operation request is invalid.";

    public static void MapTileOperationsEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v{version:apiVersion}/admin/tile-operations")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Tile Operations")
            .WithDescription("Tile cache seed/warm/invalidate/purge/archive/publish job control")
            .RequireAdminAuthorization();

        _ = group.MapPost("/jobs", HandleStartJob)
            .WithName("StartTileOperationJob")
            .WithSummary("Start a tile operation job")
            .WithDescription("Queues a tile operation (seed, warm, invalidate, purge, archive, publish) for asynchronous execution");

        _ = group.MapGet("/jobs/{jobId}", HandleGetJobStatus)
            .WithName("GetTileOperationJobStatus")
            .WithSummary("Get tile operation job status")
            .WithDescription("Returns progress and status details for a tile operation job");

        _ = group.MapGet("/jobs", HandleListJobs)
            .WithName("ListTileOperationJobs")
            .WithSummary("List tile operation jobs")
            .WithDescription("Lists tile operation jobs, optionally including completed jobs");

        _ = group.MapPost("/jobs/{jobId}/cancel", HandleCancelJob)
            .WithName("CancelTileOperationJob")
            .WithSummary("Cancel tile operation job")
            .WithDescription("Attempts to cancel a queued or running tile operation job");

        _ = group.MapPost("/jobs/{jobId}/retry", HandleRetryJob)
            .WithName("RetryTileOperationJob")
            .WithSummary("Retry tile operation job")
            .WithDescription("Queues a retry of a failed or cancelled tile operation job");
    }

    internal static async Task<Results<JsonHttpResult<TileOperationStartResponse>, JsonHttpResult<ProblemDetailsResponse>>> HandleStartJob(
        TileOperationStartRequest request,
        HttpContext context,
        [FromServices] ITileCacheJobService jobService,
        CancellationToken cancellationToken)
    {
        var preSubmitError = await ValidateAndAuthorizeStartAsync(context, request, cancellationToken)
            .ConfigureAwait(false);
        if (preSubmitError is not null)
        {
            return preSubmitError;
        }

        try
        {
            var submission = TileOperationSubmission.FromRequest(context, request);
            var jobId = await jobService.SubmitAsync(submission, cancellationToken).ConfigureAwait(false);
            var response = new TileOperationStartResponse
            {
                JobId = jobId,
                Message = "Tile operation queued.",
                StatusUrl = $"/api/v1/admin/tile-operations/jobs/{jobId}",
                CancelUrl = $"/api/v1/admin/tile-operations/jobs/{jobId}/cancel"
            };
            context.Response.Headers.Location = response.StatusUrl;

            return TypedResults.Json(
                response,
                TileOperationsJsonContext.Default.TileOperationStartResponse,
                statusCode: StatusCodes.Status202Accepted);
        }
        catch (ArgumentException)
        {
            return ProblemJson(
                ProblemDetailsHelpers.CreateAdminProblemDetails(context, StatusCodes.Status400BadRequest, InvalidStartRequestMessage));
        }
        catch (InvalidOperationException ex) when (string.Equals(
            ex.Message,
            TileCacheJobService.JobStoreUnavailableMessage,
            StringComparison.Ordinal))
        {
            return ProblemJson(
                ProblemDetailsHelpers.CreateAdminProblemDetails(context, StatusCodes.Status503ServiceUnavailable, ex.Message));
        }
    }

    private static async Task<JsonHttpResult<ProblemDetailsResponse>?> ValidateAndAuthorizeStartAsync(
        HttpContext context,
        TileOperationStartRequest request,
        CancellationToken cancellationToken)
    {
        var validationError = ValidateStartRequest(context, request);
        if (validationError is not null)
        {
            return ProblemJson(validationError);
        }

        var tenantError = await TileOperationTenantAuthorization.AuthorizeStartAsync(context, request, cancellationToken)
            .ConfigureAwait(false);
        return tenantError is null ? null : ProblemJson(tenantError);
    }

    private static JsonHttpResult<ProblemDetailsResponse> ProblemJson(ProblemDetailsResponse problem)
        => TypedResults.Json(
            problem,
            ProblemJsonContext.Default.ProblemDetailsResponse,
            statusCode: problem.Status,
            contentType: ProblemDetailsHelpers.ContentType);

    private static async Task<IResult> HandleGetJobStatus(
        string jobId,
        HttpContext context,
        [FromServices] ITileCacheJobService jobService,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Job ID is required.");
        }

        var progress = await jobService.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (progress == null || !await OperationTenantAuthorization.CanAccessJobAsync(context, jobId, cancellationToken).ConfigureAwait(false))
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Tile job '{jobId}' not found.");
        }

        var signed = await ProgressDownloadLinks.SignAsync(
            ProgressLinkSigner.From(context.RequestServices), progress, cancellationToken).ConfigureAwait(false);
        return Results.Json(signed, TileOperationsJsonContext.Default.TileOperationProgress);
    }

    private static async Task<IResult> HandleListJobs(
        HttpContext context,
        bool activeOnly = true,
        CancellationToken cancellationToken = default)
    {
        var jobService = context.RequestServices.GetRequiredService<ITileCacheJobService>();
        var listed = await jobService.ListAsync(activeOnly ? TileOperationListScope.Active : TileOperationListScope.All, cancellationToken).ConfigureAwait(false);
        var signer = ProgressLinkSigner.From(context.RequestServices);
        var jobs = new List<TileOperationProgress>(listed.Count);
        foreach (var job in listed)
        {
            if (await OperationTenantAuthorization.CanAccessJobAsync(context, job.JobId, cancellationToken).ConfigureAwait(false))
            {
                jobs.Add(await ProgressDownloadLinks.SignAsync(signer, job, cancellationToken).ConfigureAwait(false));
            }
        }

        var response = new TileOperationListResponse
        {
            Jobs = jobs.ToArray(),
            TotalCount = jobs.Count
        };

        return Results.Json(response, TileOperationsJsonContext.Default.TileOperationListResponse);
    }

    private static async Task<IResult> HandleCancelJob(
        string jobId,
        HttpContext context,
        [FromServices] ITileCacheJobService jobService,
        CancellationToken cancellationToken)
    {
        var progress = await jobService.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (progress == null || !await OperationTenantAuthorization.CanAccessJobAsync(context, jobId, cancellationToken).ConfigureAwait(false))
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Tile job '{jobId}' not found.");
        }

        var cancelled = await jobService.CancelAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (!cancelled)
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Tile job cannot be cancelled in its current state.");
        }

        var response = new TileOperationCancelResponse
        {
            JobId = jobId,
            Message = "Cancellation requested."
        };
        return Results.Json(response, TileOperationsJsonContext.Default.TileOperationCancelResponse);
    }

    private static async Task<IResult> HandleRetryJob(
        string jobId,
        HttpContext context,
        [FromServices] ITileCacheJobService jobService,
        CancellationToken cancellationToken)
    {
        string? retryJobId = null;
        try
        {
            if (await OperationTenantAuthorization.CanAccessJobAsync(context, jobId, cancellationToken).ConfigureAwait(false))
            {
                retryJobId = await jobService.RetryAsync(jobId, JobOwnershipSecurity.ResolveOwner(context.User), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (ExportRetryConflictException ex)
        {
            return StandardErrorHelpers.CreateConflict(context, ex.Message);
        }

        if (retryJobId == null)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "Tile job cannot be retried. Ensure the job exists and is in failed/cancelled state.");
        }

        var response = new TileOperationRetryResponse
        {
            OriginalJobId = jobId,
            RetryJobId = retryJobId,
            StatusUrl = $"/api/v1/admin/tile-operations/jobs/{retryJobId}"
        };
        context.Response.Headers.Location = response.StatusUrl;
        return Results.Json(
            response,
            TileOperationsJsonContext.Default.TileOperationRetryResponse,
            statusCode: StatusCodes.Status202Accepted);
    }

    private static ProblemDetailsResponse? ValidateTileCompression(
        HttpContext context,
        string? tileCompression,
        string operation)
    {
        if (string.IsNullOrWhiteSpace(tileCompression))
        {
            return null;
        }

        var detail = operation is not ("archive" or "publish" or TileCacheExecutionSpecBuilder.ExportOperation)
            ? "Property 'tileCompression' applies only to archive, publish and export operations."
            : !TileArchiveCompression.IsSupported(tileCompression)
                ? $"Property 'tileCompression' must be one of: {TileArchiveCompression.SupportedValues}."
                : null;
        return detail is null
            ? null
            : ProblemDetailsHelpers.CreateAdminProblemDetails(
                context,
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                detail);
    }

    private static ProblemDetailsResponse? ValidateExtent(HttpContext context, TileOperationStartRequest request)
    {
        var tileLimits = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value.Tiles;
        return TileOperationRequestBounds.FindViolation(request, tileLimits) is { } violation
            ? ProblemDetailsHelpers.CreateAdminProblemDetails(
                context,
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                violation)
            : null;
    }

    internal static ProblemDetailsResponse? ValidateStartRequest(HttpContext context, TileOperationStartRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Operation))
        {
            return ProblemDetailsHelpers.CreateAdminProblemDetails(
                context,
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                "Property 'operation' is required.");
        }

        if (request.Bbox != null && request.Bbox.Length != 4)
        {
            return ProblemDetailsHelpers.CreateAdminProblemDetails(
                context,
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                "Property 'bbox' must contain exactly four values: [minLon, minLat, maxLon, maxLat].");
        }

        if (request.MinZoom.HasValue && request.MaxZoom.HasValue && request.MinZoom > request.MaxZoom)
        {
            return ProblemDetailsHelpers.CreateAdminProblemDetails(
                context,
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                "Property 'minZoom' must be less than or equal to 'maxZoom'.");
        }

        if (ValidateExtent(context, request) is { } extentError)
        {
            return extentError;
        }

        var operation = request.Operation.Trim().ToLowerInvariant();
        if (ValidateTileCompression(context, request.TileCompression, operation) is { } compressionError)
        {
            return compressionError;
        }

        if (operation is "seed" or "warm" && !request.LayerId.HasValue && string.IsNullOrWhiteSpace(request.ServiceId))
        {
            return ProblemDetailsHelpers.CreateAdminProblemDetails(
                context,
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                "Seed/warm operations require either 'layerId' or 'serviceId'.");
        }

        if (operation is "archive" && !request.LayerId.HasValue)
        {
            return ProblemDetailsHelpers.CreateAdminProblemDetails(
                context,
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                "Archive operations require 'layerId'.");
        }

        if (operation is "publish" && !request.LayerId.HasValue)
        {
            return ProblemDetailsHelpers.CreateAdminProblemDetails(
                context,
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                "Publish operations require 'layerId'.");
        }

        if (operation is TileCacheExecutionSpecBuilder.ExportOperation or "paired-publish")
        {
            return ProblemDetailsHelpers.CreateAdminProblemDetails(
                context,
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                "Export a Layer as files with POST /api/v1/admin/exports.");
        }

        return TileCacheExecutionSpecBuilder.IsKnownOperation(operation)
            ? null
            : ProblemDetailsHelpers.CreateAdminProblemDetails(
                context,
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                TileCacheExecutionSpecBuilder.KnownOperationsMessage);
    }
}

internal sealed record TileOperationStartResponse
{
    public required string JobId { get; init; }
    public required string Message { get; init; }
    public required string StatusUrl { get; init; }
    public required string CancelUrl { get; init; }
}

internal sealed record TileOperationCancelResponse
{
    public required string JobId { get; init; }
    public required string Message { get; init; }
}

internal sealed record TileOperationRetryResponse
{
    public required string OriginalJobId { get; init; }
    public required string RetryJobId { get; init; }
    public required string StatusUrl { get; init; }
}

internal sealed record TileOperationListResponse
{
    public required TileOperationProgress[] Jobs { get; init; }
    public required int TotalCount { get; init; }
}

[System.Text.Json.Serialization.JsonSourceGenerationOptions(System.Text.Json.JsonSerializerDefaults.Web)]
[System.Text.Json.Serialization.JsonSerializable(typeof(TileOperationStartRequest))]
[System.Text.Json.Serialization.JsonSerializable(typeof(TileOperationProgress))]
[System.Text.Json.Serialization.JsonSerializable(typeof(TileOperationProgress[]))]
[System.Text.Json.Serialization.JsonSerializable(typeof(TileOperationStartResponse))]
[System.Text.Json.Serialization.JsonSerializable(typeof(TileOperationCancelResponse))]
[System.Text.Json.Serialization.JsonSerializable(typeof(TileOperationRetryResponse))]
[System.Text.Json.Serialization.JsonSerializable(typeof(TileOperationListResponse))]
[System.Text.Json.Serialization.JsonSerializable(typeof(Honua.Core.Features.Tiles.PMTiles.PMTilesArtifactDescriptor))]
[System.Text.Json.Serialization.JsonSerializable(typeof(Honua.Core.Features.Tiles.PMTiles.PMTilesUrlStrategy))]
internal sealed partial class TileOperationsJsonContext : System.Text.Json.Serialization.JsonSerializerContext
{
}
