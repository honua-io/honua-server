// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.AnalysisContent.Abstractions;
using Honua.Core.Features.AnalysisContent.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Validation.Contracts;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Ai.AnalysisContent;

internal static partial class AnalysisContentEndpoints
{
    public static IEndpointRouteBuilder MapAnalysisContentEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var content = endpoints.MapGroup("/api/v{version:apiVersion}/analysis/content")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Analysis", "Content")
            .WithDescription("Durable saved-query and analysis-package content versions.")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthorization();

        _ = content.MapPost("/definitions", HandleCreateItemAsync)
            .WithName("CreateAnalysisContentItem")
            .WithSummary("Create a saved-query or analysis-package content definition.");

        _ = content.MapGet("/definitions", HandleListItemsAsync)
            .WithName("ListAnalysisContentItems")
            .WithSummary("List analysis content definitions in a stable, paged, filterable order.");

        _ = content.MapGet("/definitions/{definitionId}", HandleGetItemAsync)
            .WithName("GetAnalysisContentItem")
            .WithSummary("Open an analysis content definition at its latest version.");

        _ = content.MapGet("/definitions/{definitionId}/versions/latest", HandleGetLatestVersionAsync)
            .WithName("GetLatestAnalysisContentVersion")
            .WithSummary("Open the latest immutable analysis content version.");

        _ = content.MapGet("/definitions/{definitionId}/versions/{contentVersion:int}", HandleGetVersionAsync)
            .WithName("GetAnalysisContentVersion")
            .WithSummary("Open an explicit immutable analysis content version.");

        _ = content.MapPost("/definitions/{definitionId}/versions", HandleCreateVersionAsync)
            .WithName("CreateAnalysisContentVersion")
            .WithSummary("Create a new immutable analysis content version.");

        _ = content.MapPost("/definitions/{definitionId}/versions/{contentVersion:int}/estimate", HandleEstimateAsync)
            .WithName("EstimateAnalysisPackageVersion")
            .WithSummary("Compute a server-side runtime and cost estimate for an analysis-package version.")
            .WithRouteAgentRule("Changes nothing.");

        _ = content.MapPost("/definitions/{definitionId}/versions/{contentVersion:int}/preview", HandlePreviewAsync)
            .WithName("PreviewSavedQueryVersion")
            .WithSummary("Preview a saved-query version through the canonical feature-query pipeline.")
            .WithRouteAgentRule("Changes nothing.");

        _ = content.MapPost("/definitions/{definitionId}/versions/{contentVersion:int}/runs", HandleRunAsync)
            .WithName("RunAnalysisPackageVersion")
            .WithSummary("Submit an analysis-package version to the canonical geoprocessing runtime.");

        _ = content.MapPost("/definitions/{definitionId}/versions/{contentVersion:int}/reruns", HandleRerunAsync)
            .WithName("RerunAnalysisPackageVersion")
            .WithSummary("Rerun an analysis-package version with provenance links.");

        var artifacts = endpoints.MapGroup("/api/v{version:apiVersion}/analysis/artifacts")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Analysis", "Artifacts")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthorization();

        _ = artifacts.MapGet("/{artifactId}", HandleGetArtifactAsync)
            .WithName("GetAnalysisArtifact")
            .WithSummary("Resolve stable artifact metadata for downstream bindings.");

        var jobs = endpoints.MapGroup("/api/v{version:apiVersion}/analysis/jobs")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Analysis", "Jobs")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthorization();

        _ = jobs.MapGet("/{jobId}/logs", HandleGetJobLogsAsync)
            .WithName("GetAnalysisJobLogs")
            .WithSummary("Read bounded safe structured logs for an analysis job.");

        _ = jobs.MapGet("/{jobId}/failure", HandleGetJobFailureAsync)
            .WithName("GetAnalysisJobFailure")
            .WithSummary("Read safe failure classification for a failed analysis job.");

        return endpoints;
    }

    private static async Task<IResult> HandleCreateItemAsync(
        CreateAnalysisContentItemRequest request,
        [FromServices] AnalysisContentService service,
        HttpContext context)
    {
        try
        {
            if (HasRedactedInlineInput(request.AnalysisPackage))
            {
                return RedactedInputProblem(context);
            }

            var result = await service.CreateItemAsync(
                new CreateAnalysisContentItemCommand(
                    request.Kind,
                    request.Name,
                    request.Title,
                    request.SavedQuery,
                    request.AnalysisPackage),
                context.User,
                context.RequestAborted).ConfigureAwait(false);

            var response = ToItemResponse(result);
            return Results.Json(
                response,
                AnalysisContentApiJsonContext.Default.AnalysisContentItemResponse,
                statusCode: StatusCodes.Status201Created);
        }
        catch (Exception ex) when (TryMapException(ex, context, out var problem))
        {
            return problem;
        }
        // Intentionally generic: this is the endpoint's top-level failure boundary;
        // specific domain exceptions are already mapped above, so anything else becomes
        // an opaque 500 rather than leaking internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogEndpointFailed(context, "analysis-content.create", ex);
            return CreateGenericProblem(context);
        }
    }

    private static async Task<IResult> HandleGetItemAsync(
        string definitionId,
        [FromServices] AnalysisContentService service,
        HttpContext context)
    {
        try
        {
            var result = await service.GetItemAsync(definitionId, context.RequestAborted).ConfigureAwait(false);
            result = RedactItemForCaller(context, result);
            return Results.Json(ToItemResponse(result), AnalysisContentApiJsonContext.Default.AnalysisContentItemResponse);
        }
        catch (Exception ex) when (TryMapException(ex, context, out var problem))
        {
            return problem;
        }
        // Intentionally generic: this is the endpoint's top-level failure boundary;
        // specific domain exceptions are already mapped above, so anything else becomes
        // an opaque 500 rather than leaking internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogEndpointFailed(context, "analysis-content.get", ex);
            return CreateGenericProblem(context);
        }
    }

    private static async Task<IResult> HandleListItemsAsync(
        [FromQuery] string? kind,
        [FromQuery] string? lifecycle,
        [FromQuery] int? limit,
        [FromQuery] int? offset,
        [FromServices] AnalysisContentService service,
        HttpContext context)
    {
        try
        {
            if (!TryParseKind(kind, out var parsedKind))
            {
                return ProblemDetailsHelpers.CreateAdminProblem(
                    context,
                    StatusCodes.Status400BadRequest,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                    $"Unknown analysis content kind '{kind}'.");
            }

            if (!TryParseLifecycle(lifecycle, out var parsedLifecycle))
            {
                return ProblemDetailsHelpers.CreateAdminProblem(
                    context,
                    StatusCodes.Status400BadRequest,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                    $"Unknown analysis content lifecycle '{lifecycle}'.");
            }

            var result = await service.ListItemsAsync(
                new ListAnalysisContentItemsQuery(parsedKind, parsedLifecycle, limit, offset),
                context.RequestAborted).ConfigureAwait(false);

            return Results.Json(
                new AnalysisContentItemListResponse
                {
                    Items = result.Items,
                    TotalCount = result.TotalCount,
                    Limit = result.Limit,
                    Offset = result.Offset
                },
                AnalysisContentApiJsonContext.Default.AnalysisContentItemListResponse);
        }
        catch (Exception ex) when (TryMapException(ex, context, out var problem))
        {
            return problem;
        }
        // Intentionally generic: this is the endpoint's top-level failure boundary;
        // specific domain exceptions are already mapped above, so anything else becomes
        // an opaque 500 rather than leaking internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogEndpointFailed(context, "analysis-content.list", ex);
            return CreateGenericProblem(context);
        }
    }

    private static async Task<IResult> HandleEstimateAsync(
        string definitionId,
        int contentVersion,
        [FromServices] AnalysisContentService service,
        HttpContext context)
    {
        try
        {
            var result = await service.EstimateVersionAsync(
                new AnalysisContentVersionAccess(definitionId, contentVersion, context.User),
                context.RequestAborted).ConfigureAwait(false);

            return Results.Json(
                new AnalysisContentEstimateResponse
                {
                    ItemId = result.ItemId,
                    Version = result.Version,
                    VersionId = result.VersionId,
                    Estimate = result.Estimate
                },
                AnalysisContentApiJsonContext.Default.AnalysisContentEstimateResponse);
        }
        catch (Exception ex) when (TryMapException(ex, context, out var problem))
        {
            return problem;
        }
        // Intentionally generic: this is the endpoint's top-level failure boundary;
        // specific domain exceptions are already mapped above, so anything else becomes
        // an opaque 500 rather than leaking internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogEndpointFailed(context, "analysis-content.estimate", ex);
            return CreateGenericProblem(context);
        }
    }

    private static Task<IResult> HandleGetLatestVersionAsync(
        string definitionId,
        [FromServices] AnalysisContentService service,
        HttpContext context)
        => HandleGetVersionCoreAsync(definitionId, null, service, context);

    private static Task<IResult> HandleGetVersionAsync(
        string definitionId,
        int contentVersion,
        [FromServices] AnalysisContentService service,
        HttpContext context)
        => HandleGetVersionCoreAsync(definitionId, contentVersion, service, context);

    private static async Task<IResult> HandleGetVersionCoreAsync(
        string definitionId,
        int? contentVersion,
        AnalysisContentService service,
        HttpContext context)
    {
        try
        {
            var result = await service.GetVersionAsync(
                definitionId,
                contentVersion,
                context.RequestAborted).ConfigureAwait(false);
            result = RedactVersionForCaller(context, result);
            return Results.Json(
                ToVersionResponse(result),
                AnalysisContentApiJsonContext.Default.AnalysisContentVersionResponse);
        }
        catch (Exception ex) when (TryMapException(ex, context, out var problem))
        {
            return problem;
        }
        // Intentionally generic: this is the endpoint's top-level failure boundary;
        // specific domain exceptions are already mapped above, so anything else becomes
        // an opaque 500 rather than leaking internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogEndpointFailed(context, "analysis-content.version.get", ex);
            return CreateGenericProblem(context);
        }
    }

    private static async Task<IResult> HandleCreateVersionAsync(
        string definitionId,
        CreateAnalysisContentVersionRequest request,
        [FromServices] AnalysisContentService service,
        HttpContext context)
    {
        try
        {
            if (HasRedactedInlineInput(request.AnalysisPackage))
            {
                return RedactedInputProblem(context);
            }

            var result = await service.AddVersionAsync(
                definitionId,
                new CreateAnalysisContentVersionCommand(
                    request.SavedQuery,
                    request.AnalysisPackage,
                    request.BasedOnVersionId,
                    request.CreatedFromJobId,
                    request.CreatedFromArtifactIds),
                context.User,
                context.RequestAborted).ConfigureAwait(false);

            return Results.Json(
                ToVersionResponse(result),
                AnalysisContentApiJsonContext.Default.AnalysisContentVersionResponse,
                statusCode: StatusCodes.Status201Created);
        }
        catch (Exception ex) when (TryMapException(ex, context, out var problem))
        {
            return problem;
        }
        // Intentionally generic: this is the endpoint's top-level failure boundary;
        // specific domain exceptions are already mapped above, so anything else becomes
        // an opaque 500 rather than leaking internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogEndpointFailed(context, "analysis-content.version.create", ex);
            return CreateGenericProblem(context);
        }
    }

    private static async Task<IResult> HandlePreviewAsync(
        string definitionId,
        int contentVersion,
        PreviewSavedQueryRequest request,
        [FromServices] AnalysisContentService service,
        HttpContext context)
    {
        try
        {
            var result = await service.PreviewSavedQueryAsync(
                new AnalysisContentVersionAccess(definitionId, contentVersion, context.User),
                request.Limit,
                context.RequestAborted).ConfigureAwait(false);
            return Results.Json(result, AnalysisContentApiJsonContext.Default.SavedQueryPreviewResult);
        }
        catch (Exception ex) when (TryMapException(ex, context, out var problem))
        {
            return problem;
        }
        // Intentionally generic: this is the endpoint's top-level failure boundary;
        // specific domain exceptions are already mapped above, so anything else becomes
        // an opaque 500 rather than leaking internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogEndpointFailed(context, "analysis-content.preview", ex);
            return CreateGenericProblem(context);
        }
    }

    private static async Task<IResult> HandleRunAsync(
        string definitionId,
        int contentVersion,
        RunAnalysisContentVersionRequest request,
        [FromServices] AnalysisContentService service,
        HttpContext context)
    {
        try
        {
            var result = await service.SubmitAnalysisPackageAsync(
                definitionId,
                contentVersion,
                new RunAnalysisContentVersionCommand(request.IdempotencyKey, request.Parameters),
                context.User,
                context.RequestAborted).ConfigureAwait(false);
            return Results.Json(ToJobResponse(result), AnalysisContentApiJsonContext.Default.AnalysisContentJobResponse);
        }
        catch (Exception ex) when (TryMapException(ex, context, out var problem))
        {
            return problem;
        }
        // Intentionally generic: this is the endpoint's top-level failure boundary;
        // specific domain exceptions are already mapped above, so anything else becomes
        // an opaque 500 rather than leaking internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogEndpointFailed(context, "analysis-content.run", ex);
            return CreateGenericProblem(context);
        }
    }

    private static async Task<IResult> HandleRerunAsync(
        string definitionId,
        int contentVersion,
        RerunAnalysisContentVersionRequest request,
        [FromServices] AnalysisContentService service,
        HttpContext context)
    {
        try
        {
            var result = await service.RerunAnalysisPackageAsync(
                definitionId,
                contentVersion,
                new RerunAnalysisContentVersionCommand(
                    request.IdempotencyKey,
                    request.RerunOfJobId,
                    request.RerunOfResultPackageId,
                    request.ParameterOverrides),
                context.User,
                context.RequestAborted).ConfigureAwait(false);
            return Results.Json(ToJobResponse(result), AnalysisContentApiJsonContext.Default.AnalysisContentJobResponse);
        }
        catch (Exception ex) when (TryMapException(ex, context, out var problem))
        {
            return problem;
        }
        // Intentionally generic: this is the endpoint's top-level failure boundary;
        // specific domain exceptions are already mapped above, so anything else becomes
        // an opaque 500 rather than leaking internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogEndpointFailed(context, "analysis-content.rerun", ex);
            return CreateGenericProblem(context);
        }
    }

    private static async Task<IResult> HandleGetArtifactAsync(
        string artifactId,
        [FromServices] AnalysisContentService service,
        HttpContext context)
    {
        try
        {
            var artifact = await service.GetArtifactAsync(artifactId, context.RequestAborted).ConfigureAwait(false);
            if (!await CanReadArtifactUriAsync(context, artifact).ConfigureAwait(false))
            {
                artifact = artifact with { Uri = null };
            }

            var binding = new ArtifactBindingRef
            {
                ArtifactId = artifact.ArtifactId,
                SourceItemId = artifact.SourceItemId,
                SourceVersion = artifact.SourceVersion,
                SourceVersionId = artifact.SourceVersionId,
                Role = "dataSource",
                TargetKind = "content",
                TargetSlot = "source"
            };
            return Results.Json(
                new AnalysisArtifactResponse { Artifact = artifact, Binding = binding },
                AnalysisContentApiJsonContext.Default.AnalysisArtifactResponse);
        }
        catch (Exception ex) when (TryMapException(ex, context, out var problem))
        {
            return problem;
        }
        // Intentionally generic: this is the endpoint's top-level failure boundary;
        // specific domain exceptions are already mapped above, so anything else becomes
        // an opaque 500 rather than leaking internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogEndpointFailed(context, "analysis-content.artifact.get", ex);
            return CreateGenericProblem(context);
        }
    }

    private static async Task<IResult> HandleGetJobLogsAsync(
        string jobId,
        [FromQuery] int? limit,
        [FromServices] AnalysisContentService service,
        HttpContext context)
    {
        try
        {
            var logs = await service.GetJobLogsAsync(jobId, limit, context.User, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(logs, AnalysisContentApiJsonContext.Default.AnalysisJobLogs);
        }
        catch (Exception ex) when (TryMapException(ex, context, out var problem))
        {
            return problem;
        }
        // Intentionally generic: this is the endpoint's top-level failure boundary;
        // specific domain exceptions are already mapped above, so anything else becomes
        // an opaque 500 rather than leaking internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogEndpointFailed(context, "analysis-content.job.logs", ex);
            return CreateGenericProblem(context);
        }
    }

    private static async Task<IResult> HandleGetJobFailureAsync(
        string jobId,
        [FromServices] AnalysisContentService service,
        HttpContext context)
    {
        try
        {
            var failure = await service.GetJobFailureAsync(
                jobId,
                context.User,
                context.RequestAborted).ConfigureAwait(false);
            return Results.Json(failure, AnalysisContentApiJsonContext.Default.AnalysisJobFailure);
        }
        catch (Exception ex) when (TryMapException(ex, context, out var problem))
        {
            return problem;
        }
        // Intentionally generic: this is the endpoint's top-level failure boundary;
        // specific domain exceptions are already mapped above, so anything else becomes
        // an opaque 500 rather than leaking internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogEndpointFailed(context, "analysis-content.job.failure", ex);
            return CreateGenericProblem(context);
        }
    }

    // Query-string enums use the JSON wire names (camelCase, e.g. "savedQuery"). Minimal-API's
    // built-in enum binding only matches the CLR member name, so parse leniently here against both.
    private static bool TryParseKind(string? value, out AnalysisContentKind? kind)
    {
        kind = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        if (string.Equals(value, "savedQuery", StringComparison.OrdinalIgnoreCase))
        {
            kind = AnalysisContentKind.SavedQuery;
            return true;
        }

        if (string.Equals(value, "analysisPackage", StringComparison.OrdinalIgnoreCase))
        {
            kind = AnalysisContentKind.AnalysisPackage;
            return true;
        }

        if (Enum.TryParse(value, ignoreCase: true, out AnalysisContentKind parsed) && Enum.IsDefined(parsed))
        {
            kind = parsed;
            return true;
        }

        return false;
    }

    private static bool TryParseLifecycle(string? value, out AnalysisContentLifecycle? lifecycle)
    {
        lifecycle = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        if (Enum.TryParse(value, ignoreCase: true, out AnalysisContentLifecycle parsed) && Enum.IsDefined(parsed))
        {
            lifecycle = parsed;
            return true;
        }

        return false;
    }

    private const string RedactedDataUriPrefix = "redacted:data-uri:";

    private static IResult RedactedInputProblem(HttpContext context)
        => ProblemDetailsHelpers.CreateAdminProblem(
            context,
            StatusCodes.Status400BadRequest,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
            "Redacted inline data URIs cannot be saved back to an analysis package.");

    private static bool CanReadAnalysisData(HttpContext context, string? ownerId)
        => AdminDataReadAuthority.CoversEveryLayer(context)
            || (!string.IsNullOrWhiteSpace(ownerId) && CanonicalSecurityActor.IsActor(context.User, ownerId));

    private static async Task<bool> CanReadArtifactUriAsync(HttpContext context, ResultArtifactRecord artifact)
    {
        if (AdminDataReadAuthority.CoversEveryLayer(context))
        {
            return true;
        }

        var jobService = context.RequestServices.GetService<GeoprocessingJobService>();
        if (jobService is null)
        {
            return false;
        }

        try
        {
            var job = await jobService.GetJobAsync(artifact.JobId, context.User, context.RequestAborted).ConfigureAwait(false);
            return CanonicalSecurityActor.IsActor(context.User, job.Audit?.SubmitterSecurityContext?.PrincipalId);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            return false;
        }
    }

    private static AnalysisContentItemResult RedactItemForCaller(HttpContext context, AnalysisContentItemResult result)
        => CanReadAnalysisData(context, result.Item.OwnerId ?? result.Item.CreatedBy) || result.Version.AnalysisPackage is null
            ? result
            : result with { Version = RedactVersionInlineInputs(result.Version) };

    private static AnalysisContentVersionResult RedactVersionForCaller(HttpContext context, AnalysisContentVersionResult result)
        => CanReadAnalysisData(context, result.Item.OwnerId ?? result.Item.CreatedBy) || result.Version.AnalysisPackage is null
            ? result
            : result with { Version = RedactVersionInlineInputs(result.Version) };

    private static AnalysisContentVersion RedactVersionInlineInputs(AnalysisContentVersion version)
    {
        var package = version.AnalysisPackage!;
        var parameters = package.Parameters.ToDictionary(static p => p.Key, static p => RedactInlineValue(p.Value), StringComparer.Ordinal);
        var steps = package.Plan.Steps.Select(static step => step with
        {
            Inputs = step.Inputs.ToDictionary(static p => p.Key, static p => RedactInlineValue(p.Value), StringComparer.Ordinal),
        }).ToArray();
        return version with
        {
            AnalysisPackage = package with { Parameters = parameters, Plan = package.Plan with { Steps = steps } },
        };
    }

    private static string RedactInlineValue(string value)
    {
        if (!value.TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        return $"{RedactedDataUriPrefix}bytes={bytes.Length}:sha256={Convert.ToHexStringLower(SHA256.HashData(bytes))}";
    }

    private static bool HasRedactedInlineInput(AnalysisPackageContent? package)
        => package is not null
            && (package.Parameters.Values.Any(IsRedactedValue)
                || package.Plan.Steps.Any(static step => step.Inputs.Values.Any(IsRedactedValue)));

    private static bool IsRedactedValue(string value)
        => value.StartsWith(RedactedDataUriPrefix, StringComparison.OrdinalIgnoreCase);

    private static AnalysisContentItemResponse ToItemResponse(AnalysisContentItemResult result)
        => new() { Item = result.Item, Version = result.Version };

    private static AnalysisContentVersionResponse ToVersionResponse(AnalysisContentVersionResult result)
        => new() { Item = result.Item, Version = result.Version };

    private static AnalysisContentJobResponse ToJobResponse(AnalysisContentJobResult result)
        => new()
        {
            JobId = result.Job.OperationId,
            Status = result.Job.Status,
            Version = result.Version
        };

    private static bool TryMapException(Exception ex, HttpContext context, out IResult problem)
    {
        switch (ex)
        {
            case AnalysisContentValidationException validationEx:
                // Surface the field-addressable RFC-7807 ProblemDetails errors[] of FieldValidationError so
                // console clients can bind the finding onto the offending input rather than a flat message.
                var validationError = FieldValidationError.Create(
                    validationEx.Code,
                    validationEx.Message,
                    ValidationSeverity.Error,
                    validationEx.Path);
                problem = ProblemDetailsHelpers.CreateValidationProblem(
                    context,
                    StatusCodes.Status400BadRequest,
                    [validationError],
                    validationEx.Message);
                return true;
            case AnalysisContentNotFoundException notFoundEx:
                problem = ProblemDetailsHelpers.CreateAdminProblem(
                    context,
                    StatusCodes.Status404NotFound,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status404NotFound),
                    notFoundEx.Message);
                return true;
            case AnalysisContentConflictException conflictEx:
                problem = ProblemDetailsHelpers.CreateAdminProblem(
                    context,
                    StatusCodes.Status409Conflict,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status409Conflict),
                    conflictEx.Message);
                return true;
            case AnalysisContentStoreUnavailableException storeEx:
                problem = ProblemDetailsHelpers.CreateAdminProblem(
                    context,
                    StatusCodes.Status503ServiceUnavailable,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status503ServiceUnavailable),
                    storeEx.Message);
                return true;
            case GeoprocessingAuthorizationException authEx when authEx.RequiresAuthentication:
                problem = ProblemDetailsHelpers.CreateAdminProblem(
                    context,
                    StatusCodes.Status401Unauthorized,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status401Unauthorized),
                    authEx.Message);
                return true;
            case GeoprocessingAuthorizationException authEx:
                problem = ProblemDetailsHelpers.CreateAdminProblem(
                    context,
                    StatusCodes.Status403Forbidden,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status403Forbidden),
                    authEx.Message);
                return true;
            case GeoprocessingNotFoundException notFoundEx:
                problem = ProblemDetailsHelpers.CreateAdminProblem(
                    context,
                    StatusCodes.Status404NotFound,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status404NotFound),
                    notFoundEx.Message);
                return true;
            case GeoprocessingPreconditionFailedException preconditionEx:
                problem = ProblemDetailsHelpers.CreateAdminProblem(
                    context,
                    StatusCodes.Status409Conflict,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status409Conflict),
                    preconditionEx.Message);
                return true;
            case PublishedLayerNotNamedException layerNotNamed:
                problem = ProblemDetailsHelpers.CreateAdminProblem(
                    context,
                    StatusCodes.Status400BadRequest,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                    layerNotNamed.Message);
                return true;
            case GeoprocessingValidationException validationEx:
                problem = ProblemDetailsHelpers.CreateAdminProblem(
                    context,
                    StatusCodes.Status400BadRequest,
                    ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                    validationEx.Message);
                return true;
            case GeoprocessingStoreUnavailableException storeEx:
                problem = GeoprocessingProblemDetailsHelpers.StoreUnavailable(context, storeEx);
                return true;
            case GeoprocessingIdempotencyConflictException idempotencyEx:
                problem = GeoprocessingProblemDetailsHelpers.IdempotencyConflict(context, idempotencyEx);
                return true;
            case GeoprocessingAdmissionException admissionEx:
                problem = GeoprocessingProblemDetailsHelpers.Admission(context, admissionEx);
                return true;
            case GeoprocessingApprovalRequiredException approvalEx:
                problem = GeoprocessingProblemDetailsHelpers.ApprovalRequired(context, approvalEx);
                return true;
            default:
                problem = Results.Empty;
                return false;
        }
    }

    private static IResult CreateGenericProblem(HttpContext context)
        => ProblemDetailsHelpers.CreateAdminProblem(
            context,
            StatusCodes.Status500InternalServerError,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status500InternalServerError),
            "An internal error occurred while processing the analysis content request.");

    private static void LogEndpointFailed(HttpContext context, string operation, Exception exception)
    {
        var logger = context.RequestServices.GetRequiredService<ILogger<AnalysisContentEndpointsLog>>();
        Log.EndpointFailed(logger, operation, exception);
    }

    internal sealed class AnalysisContentEndpointsLog;

    private static partial class Log
    {
        [LoggerMessage(12020, LogLevel.Error, "Analysis content endpoint {Operation} failed")]
        public static partial void EndpointFailed(
            ILogger logger,
            string operation,
            Exception exception);
    }
}
