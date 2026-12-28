// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Hosting;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Import.RasterImport;

internal static partial class RasterImportEndpoints
{
    private sealed record StagedRouteFallback(string OperationId, string RoutePattern, string Method);

    private readonly record struct ResolvedStagedRoute(
        string RoutePattern,
        string[] Methods,
        IAdminHttpOperationDefinition? Definition);

    private static void MapStagedRasterImportEndpoints(
        IEndpointRouteBuilder v1Group,
        IReadOnlyList<IAdminHttpOperationDefinition>? definitions)
    {
        var lookup = definitions?.ToDictionary(static d => d.OperationId, StringComparer.Ordinal);
        var staged = ResolveStagedBinding(lookup, new("admin.import.raster.staged", "/staged", HttpMethods.Post));
        ApplyStagedMetadata(
            v1Group.MapMethods(staged.RoutePattern, staged.Methods, HandleSubmitStagedRasterImport)
                .RequireAdminAuthorization()
                .RequirePlatformAdminAuthorization()
                .WithSummary("Submit a durable staged raster import job from a completed upload session or registered object source")
                .DisableAntiforgery(),
            staged.Definition,
            "SubmitStagedRasterImportV1");

        var getJob = ResolveStagedBinding(lookup, new("admin.import.raster.jobs.get", "/jobs/{jobId}", HttpMethods.Get));
        ApplyStagedMetadata(
            v1Group.MapMethods(getJob.RoutePattern, getJob.Methods, HandleGetStagedRasterImportJob)
                .RequireAdminAuthorization()
                .RequirePlatformAdminAuthorization()
                .WithSummary("Get the status and published catalog result of a durable staged raster import job"),
            getJob.Definition,
            "GetStagedRasterImportJobV1");

        var cancelJob = ResolveStagedBinding(lookup, new("admin.import.raster.jobs.cancel", "/jobs/{jobId}/cancel", HttpMethods.Post));
        ApplyStagedMetadata(
            v1Group.MapMethods(cancelJob.RoutePattern, cancelJob.Methods, HandleCancelStagedRasterImportJob)
                .RequireAdminAuthorization()
                .RequirePlatformAdminAuthorization()
                .WithSummary("Cancel an in-flight durable staged raster import job")
                .DisableAntiforgery(),
            cancelJob.Definition,
            "CancelStagedRasterImportJobV1");
    }

    private static ResolvedStagedRoute ResolveStagedBinding(
        Dictionary<string, IAdminHttpOperationDefinition>? definitions,
        StagedRouteFallback fallback)
    {
        if (definitions is null)
        {
            return new(fallback.RoutePattern, [fallback.Method], null);
        }

        if (!definitions.TryGetValue(fallback.OperationId, out var definition))
        {
            throw new InvalidOperationException(
                $"Staged raster import operation '{fallback.OperationId}' is missing from the admin operation catalog.");
        }

        var binding = AdminHttpOperationBinding.ForDefinition(definition, "/import/raster");
        return new(binding.RoutePattern, binding.Methods, binding.Definition);
    }

    private static void ApplyStagedMetadata(
        RouteHandlerBuilder builder,
        IAdminHttpOperationDefinition? definition,
        string fallbackEndpointName)
    {
        _ = definition is not null
            ? AdminHttpOperationBinding.ApplyOperationMetadata(builder, definition)
            : builder.WithName(fallbackEndpointName);
    }

    private static async Task<IResult> HandleSubmitStagedRasterImport(
        SubmitStagedRasterImportRequest request,
        HttpContext context,
        [FromServices] IStagedRasterImportCoordinator? coordinator = null)
    {
        if (request is null)
            return CreateStagedImportProblem(context, StatusCodes.Status400BadRequest, "Request body is required.");
        if (coordinator is null)
            return CreateStagedImportProblem(context, StatusCodes.Status503ServiceUnavailable, "Durable staged raster import is not configured on this server.");

        var acquisitionDate = ParseOptionalAcquisitionDate(request.AcquisitionDate);
        if (acquisitionDate.Error is not null)
            return CreateStagedImportProblem(context, StatusCodes.Status400BadRequest, acquisitionDate.Error);

        var domainRequest = BuildStagedSubmitDomainRequest(request, context, acquisitionDate.Value);
        try
        {
            var status = await coordinator.SubmitAsync(domainRequest, context.RequestAborted).ConfigureAwait(false);
            context.Response.Headers.Location = status.StatusUrl;
            return Results.Json(status, RasterImportJsonContext.Default.StagedRasterImportJobStatus, statusCode: StatusCodes.Status202Accepted);
        }
        catch (StagedRasterImportException ex)
        {
            return CreateStagedImportProblem(context, MapErrorStatusCode(ex.Kind), ex.Message);
        }
    }

    private static StagedRasterImportSubmitRequest BuildStagedSubmitDomainRequest(
        SubmitStagedRasterImportRequest request,
        HttpContext context,
        DateTimeOffset? acquisitionDate)
    {
        var idempotencyKey = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? request.IdempotencyKey.Trim()
            : context.Request.Headers["Idempotency-Key"].FirstOrDefault()?.Trim();
        return new StagedRasterImportSubmitRequest
        {
            LayerId = request.LayerId,
            Name = request.Name ?? string.Empty,
            Description = request.Description,
            AcquisitionDate = acquisitionDate,
            StagedReference = request.StagedReference,
            SourceLayerId = request.SourceLayerId,
            SourceCogRasterId = request.SourceCogRasterId,
            Srid = request.Srid,
            NoData = request.NoData,
            OverviewFactors = request.OverviewFactors,
            TileZoomLevels = request.TileZoomLevels,
            WorldFileContent = request.WorldFileContent,
            PrjFileContent = request.PrjFileContent,
            Target = string.IsNullOrWhiteSpace(request.Target)
                ? StagedRasterImportConstants.PostgisTarget
                : request.Target,
            IdempotencyKey = idempotencyKey,
            CallerOwner = IdempotencyCaller.Resolve(context)?.Fingerprint(),
            TenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId,
        };
    }

    private static async Task<IResult> HandleGetStagedRasterImportJob(
        string jobId,
        HttpContext context,
        [FromServices] IStagedRasterImportCoordinator? coordinator = null)
    {
        if (coordinator is null)
        {
            return CreateStagedImportProblem(
                context,
                StatusCodes.Status503ServiceUnavailable,
                "Durable staged raster import is not configured on this server.");
        }

        var tenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId;
        try
        {
            var status = await coordinator
                .GetStatusAsync(new StagedRasterImportStatusQuery(jobId, tenantId), context.RequestAborted)
                .ConfigureAwait(false);
            return status is null
                ? CreateStagedImportProblem(context, StatusCodes.Status404NotFound, "Staged raster import job was not found.")
                : Results.Json(status, RasterImportJsonContext.Default.StagedRasterImportJobStatus);
        }
        catch (StagedRasterImportException ex)
        {
            return CreateStagedImportProblem(context, MapErrorStatusCode(ex.Kind), ex.Message);
        }
    }

    private static async Task<IResult> HandleCancelStagedRasterImportJob(
        string jobId,
        HttpContext context,
        [FromServices] IStagedRasterImportCoordinator? coordinator = null)
    {
        if (coordinator is null)
        {
            return CreateStagedImportProblem(
                context,
                StatusCodes.Status503ServiceUnavailable,
                "Durable staged raster import is not configured on this server.");
        }

        var tenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId;
        try
        {
            var status = await coordinator
                .CancelAsync(new StagedRasterImportCancelRequest(jobId, tenantId), context.RequestAborted)
                .ConfigureAwait(false);
            return status is null
                ? CreateStagedImportProblem(context, StatusCodes.Status404NotFound, "Staged raster import job was not found.")
                : Results.Json(status, RasterImportJsonContext.Default.StagedRasterImportJobStatus);
        }
        catch (StagedRasterImportException ex)
        {
            return CreateStagedImportProblem(context, MapErrorStatusCode(ex.Kind), ex.Message);
        }
    }

    private readonly record struct ParsedAcquisitionDate(DateTimeOffset? Value, string? Error);

    private static ParsedAcquisitionDate ParseOptionalAcquisitionDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new(null, null);
        }

        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)
            ? new(value, null)
            : new(null, "'acquisitionDate' must be a valid ISO 8601 timestamp.");
    }

    private static int MapErrorStatusCode(StagedRasterImportErrorKind kind) => kind switch
    {
        StagedRasterImportErrorKind.Forbidden => StatusCodes.Status403Forbidden,
        StagedRasterImportErrorKind.NotFound => StatusCodes.Status404NotFound,
        StagedRasterImportErrorKind.Conflict => StatusCodes.Status409Conflict,
        StagedRasterImportErrorKind.TooLarge => StatusCodes.Status413PayloadTooLarge,
        StagedRasterImportErrorKind.UnsupportedContent => StatusCodes.Status415UnsupportedMediaType,
        StagedRasterImportErrorKind.ServiceUnavailable => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status400BadRequest,
    };

    private static IResult CreateStagedImportProblem(HttpContext context, int statusCode, string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(context, statusCode, detail);

    public sealed record SubmitStagedRasterImportRequest
    {
        public int LayerId { get; init; }

        public string? Name { get; init; }

        public string? Description { get; init; }

        public string? AcquisitionDate { get; init; }

        public string? StagedReference { get; init; }

        public int? SourceLayerId { get; init; }

        public long? SourceCogRasterId { get; init; }

        public int? Srid { get; init; }

        public double? NoData { get; init; }

        public int[]? OverviewFactors { get; init; }

        public int[]? TileZoomLevels { get; init; }

        public string? WorldFileContent { get; init; }

        public string? PrjFileContent { get; init; }

        public string? Target { get; init; }

        public string? IdempotencyKey { get; init; }
    }
}
