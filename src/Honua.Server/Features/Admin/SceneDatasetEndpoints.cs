// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Catalog;
using Honua.Core.Features.Scene.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Admin.Scene;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Admin;

internal static partial class SceneDatasetEndpoints
{
    private const string ScenesAdminTagAdmin = "Admin";
    private const string ScenesAdminTagScenes = "Scene Datasets";

    public static IEndpointRouteBuilder MapSceneDatasetEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        // Registration is inspected through IServiceProviderIsService so the scoped service is not constructed from the root provider during mapping.
        var serviceInspector = endpoints.ServiceProvider.GetService<IServiceProviderIsService>();
        if (serviceInspector is not null && !serviceInspector.IsService(typeof(ISceneRegistrationService)))
        {
            return endpoints;
        }

        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/scenes")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags(ScenesAdminTagAdmin, ScenesAdminTagScenes)
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority()
            .ProducesProblem(StatusCodes.Status403Forbidden);

        _ = group.MapPost("/", HandleRegisterScene)
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants)
            .WithName("RegisterSceneDataset")
            .WithSummary("Register a new scene dataset.")
            .Accepts<RegisterSceneDatasetRequest>("application/json")
            .Produces<SceneDatasetDetail>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);

        _ = group.MapPut("/{id:guid}", HandleUpdateScene)
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants)
            .WithName("UpdateSceneDataset")
            .WithSummary("Update mutable fields of a scene dataset.")
            .Accepts<UpdateSceneDatasetRequest>("application/json")
            .Produces<SceneDatasetDetail>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        _ = group.MapDelete("/{id:guid}", HandleDeactivateScene)
            .WithName("DeactivateSceneDataset")
            .WithSummary("Deactivate a scene dataset (soft delete).")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound);

        MapSceneReadEndpoints(group);
        return endpoints;
    }

    private static void MapSceneReadEndpoints(IEndpointRouteBuilder group)
    {
        _ = group.MapGet("/", HandleListScenes)
            .WithName("ListSceneDatasets")
            .WithSummary("List registered scene datasets.")
            .Produces<SceneDatasetSummary[]>(StatusCodes.Status200OK);

        _ = group.MapGet("/{id:guid}", HandleGetScene)
            .WithName("GetSceneDataset")
            .WithSummary("Get the full record of a scene dataset.")
            .Produces<SceneDatasetDetail>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        _ = group.MapGet("/{id:guid}/resolve", HandleResolveScene)
            .WithName("ResolveSceneDataset")
            .WithSummary("Resolve a scene dataset to embed snippets and serving metadata.")
            .Produces<SceneDatasetResolveResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> HandleListScenes(
        HttpContext context,
        [FromServices] ISceneRegistrationService service,
        [FromServices] ILogger<SceneDatasetEndpointsLogCategory> logger,
        [FromQuery] bool? includeInactive,
        CancellationToken cancellationToken)
    {
        try
        {
            var include = includeInactive ?? false;
            var records = await service.ListAsync(include, cancellationToken).ConfigureAwait(false);

            var summaries = new SceneDatasetSummary[records.Count];
            for (var i = 0; i < records.Count; i++)
            {
                summaries[i] = ToSummary(records[i]);
            }

            SceneDatasetEndpointsLog.ListedScenes(logger, summaries.Length, include);
            return Results.Json(summaries, SceneDatasetJsonContext.Default.SceneDatasetSummaryArray);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all request-handling boundary: logs and returns a generic
            // admin problem-details response below.
            SceneDatasetEndpointsLog.OperationFailed(logger, "list", ex);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status500InternalServerError,
                "Failed to list scene datasets.");
        }
    }

    private static async Task<IResult> HandleRegisterScene(
        HttpContext context,
        [FromBody] RegisterSceneDatasetRequest request,
        [FromServices] ISceneRegistrationService service,
        [FromServices] ILogger<SceneDatasetEndpointsLogCategory> logger,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest,
                "Request body is required.");
        }

        if (!TryBuildRecord(request, context, out var record, out var validationError))
        {
            SceneDatasetEndpointsLog.RegisterValidationFailed(logger, request.Id ?? "<unknown>", validationError);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, validationError);
        }

        if (!SceneAssetRootPolicy.Allows(context.RequestServices, record.AssetRoot))
        {
            SceneDatasetEndpointsLog.RegisterValidationFailed(logger, request.Id ?? "<unknown>", SceneAssetRootPolicy.Refusal);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, SceneAssetRootPolicy.Refusal);
        }

        if (ValidateCopcSource(record) is { } copcFailure)
        {
            SceneDatasetEndpointsLog.RegisterValidationFailed(logger, request.Id ?? "<unknown>", copcFailure.Error);
            return ProblemDetailsHelpers.CreateAdminProblem(context, copcFailure.StatusCode, copcFailure.Error);
        }

        try
        {
            var saved = await service.RegisterAsync(record, cancellationToken).ConfigureAwait(false);
            await InvalidateSceneCacheAsync(context, saved.Id, cancellationToken).ConfigureAwait(false);
            var detail = ToDetail(saved);

            SceneDatasetEndpointsLog.SceneRegistered(logger, saved.Id, saved.DatasetId);

            return Results.Json(
                detail,
                SceneDatasetJsonContext.Default.SceneDatasetDetail,
                statusCode: StatusCodes.Status201Created);
        }
        catch (SceneDatasetAlreadyExistsException ex)
        {
            SceneDatasetEndpointsLog.SceneRegistrationConflict(logger, request.Id, ex.Message);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status409Conflict,
                "A scene dataset with this id or name is already registered.");
        }
        catch (SceneStorageReclaimedException ex)
        {
            SceneDatasetEndpointsLog.SceneRegistrationConflict(logger, request.Id, ex.Message);
            return ReclaimedStorageProblem(context);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all request-handling boundary: logs and returns a generic
            // admin problem-details response below.
            SceneDatasetEndpointsLog.OperationFailed(logger, "register", ex);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status500InternalServerError,
                "Failed to register scene dataset.");
        }
    }

    private static async Task<IResult> HandleGetScene(
        Guid id,
        HttpContext context,
        [FromServices] ISceneRegistrationService service,
        [FromServices] ILogger<SceneDatasetEndpointsLogCategory> logger,
        CancellationToken cancellationToken)
    {
        try
        {
            var record = await service.GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (record is null)
            {
                return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status404NotFound,
                    "Scene dataset not found.");
            }

            return Results.Json(ToDetail(record), SceneDatasetJsonContext.Default.SceneDatasetDetail);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all request-handling boundary: logs and returns a generic
            // admin problem-details response below.
            SceneDatasetEndpointsLog.OperationFailed(logger, "get", ex);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status500InternalServerError,
                "Failed to retrieve scene dataset.");
        }
    }

    private static async Task<IResult> HandleUpdateScene(
        Guid id,
        HttpContext context,
        [FromBody] UpdateSceneDatasetRequest request,
        [FromServices] ISceneRegistrationService service,
        [FromServices] ILogger<SceneDatasetEndpointsLogCategory> logger,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest,
                "Request body is required.");
        }

        SceneDatasetRecord? existing;
        try
        {
            existing = await service.GetAsync(id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all request-handling boundary: logs and returns a generic
            // admin problem-details response below.
            SceneDatasetEndpointsLog.OperationFailed(logger, "update.lookup", ex);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status500InternalServerError,
                "Failed to load scene dataset for update.");
        }

        if (existing is null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status404NotFound,
                "Scene dataset not found.");
        }

        if (!TryApplyUpdate(existing, request, out var updated, out var validationError))
        {
            SceneDatasetEndpointsLog.UpdateValidationFailed(logger, existing.Id, validationError);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, validationError);
        }

        if (request.AssetRoot is not null && !SceneAssetRootPolicy.Allows(context.RequestServices, updated.AssetRoot))
        {
            SceneDatasetEndpointsLog.UpdateValidationFailed(logger, existing.Id, SceneAssetRootPolicy.Refusal);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, SceneAssetRootPolicy.Refusal);
        }

        if (!SceneAssetRootPolicy.IsSameDirectory(context.RequestServices, existing.AssetRoot, updated.AssetRoot))
        {
            // Stored assets are a copy of the previous directory, not of the new one.
            updated = updated with { AssetStoragePrefix = null };
        }

        if ((request.ServingFormat is not null || request.AssetRoot is not null || request.TilesetFileName is not null)
            && ValidateCopcSource(updated) is { } copcFailure)
        {
            SceneDatasetEndpointsLog.UpdateValidationFailed(logger, existing.Id, copcFailure.Error);
            return ProblemDetailsHelpers.CreateAdminProblem(context, copcFailure.StatusCode, copcFailure.Error);
        }

        try
        {
            var saved = await service.UpdateAsync(updated, cancellationToken).ConfigureAwait(false);
            var affectedSceneIds = new[] { saved.Id, existing.Id }.Distinct(StringComparer.OrdinalIgnoreCase);
            await Task.WhenAll(affectedSceneIds.Select(sceneId => InvalidateSceneCacheAsync(context, sceneId, cancellationToken)))
                .ConfigureAwait(false);
            SceneDatasetEndpointsLog.SceneUpdated(logger, saved.Id, saved.DatasetId, saved.Revision);
            return Results.Json(ToDetail(saved), SceneDatasetJsonContext.Default.SceneDatasetDetail);
        }
        catch (SceneDatasetAlreadyExistsException ex)
        {
            SceneDatasetEndpointsLog.SceneUpdateConflict(logger, existing.Id, ex.Message);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status409Conflict,
                "Another scene dataset with this name already exists.");
        }
        catch (SceneDatasetConcurrencyException ex)
        {
            SceneDatasetEndpointsLog.SceneUpdateConflict(logger, existing.Id, ex.Message);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status409Conflict,
                "Scene dataset was modified by another request. Reload and retry with the latest revision.");
        }
        catch (SceneStorageReclaimedException ex)
        {
            SceneDatasetEndpointsLog.SceneUpdateConflict(logger, existing.Id, ex.Message);
            return ReclaimedStorageProblem(context);
        }
        catch (InvalidOperationException ex)
        {
            SceneDatasetEndpointsLog.OperationFailed(logger, "update", ex);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status404NotFound,
                "Scene dataset not found.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all request-handling boundary: logs and returns a generic
            // admin problem-details response below.
            SceneDatasetEndpointsLog.OperationFailed(logger, "update", ex);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status500InternalServerError,
                "Failed to update scene dataset.");
        }
    }

    private static async Task<IResult> HandleDeactivateScene(
        Guid id,
        HttpContext context,
        [FromServices] ISceneRegistrationService service,
        [FromServices] ILogger<SceneDatasetEndpointsLogCategory> logger,
        CancellationToken cancellationToken)
    {
        try
        {
            // Resolve the slug before deactivation so we can target the
            // per-scene cache tag; soft-delete returns only a boolean.
            var existing = await service.GetAsync(id, cancellationToken).ConfigureAwait(false);
            var deactivated = await service.DeactivateAsync(id, cancellationToken).ConfigureAwait(false);
            if (!deactivated)
            {
                return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status404NotFound,
                    "Scene dataset not found.");
            }

            await InvalidateSceneCacheAsync(context, existing?.Id, cancellationToken).ConfigureAwait(false);
            SceneDatasetEndpointsLog.SceneDeactivated(logger, id);
            return Results.NoContent();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all request-handling boundary: logs and returns a generic
            // admin problem-details response below.
            SceneDatasetEndpointsLog.OperationFailed(logger, "deactivate", ex);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status500InternalServerError,
                "Failed to deactivate scene dataset.");
        }
    }

    private static IResult ReclaimedStorageProblem(HttpContext context)
        => ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status409Conflict,
            "The stored output this scene names has been deleted; publish the scene again.");

    private static async Task InvalidateSceneCacheAsync(HttpContext context, string? sceneId, CancellationToken cancellationToken)
    {
        var invalidator = context.RequestServices.GetService<OutputCacheInvalidationService>();
        if (invalidator is null)
        {
            return;
        }

        await invalidator.InvalidateSceneAsync(sceneId, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> HandleResolveScene(
        Guid id,
        HttpContext context,
        [FromServices] ISceneRegistrationService service,
        [FromServices] ILogger<SceneDatasetEndpointsLogCategory> logger,
        CancellationToken cancellationToken)
    {
        try
        {
            var record = await service.GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (record is null || record.Status != SceneDatasetStatus.Active)
            {
                return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status404NotFound,
                    "Scene dataset not found or not active.");
            }

            var baseUrl = BaseUrlResolver.GetBaseUrl(context);
            var canonical = SceneCatalog.ResolveEndpoints(SceneCatalog.ToEntry(record), baseUrl);
            var tilesetUrl = canonical.TilesetUrl ?? string.Empty;
            var copcUrl = canonical.Endpoints
                .FirstOrDefault(e => string.Equals(e.EndpointFormat, SceneServingProjection.CopcWireFormat, StringComparison.Ordinal))
                ?.Url;

            var response = new SceneDatasetResolveResponse
            {
                DatasetId = record.DatasetId,
                Id = record.Id,
                Name = record.Name,
                ServingFormat = SceneServingProjection.ToWireValue(canonical.ServingFormat),
                ContentKind = SceneServingProjection.ToWireValue(canonical.ContentKind),
                TilesetUrl = tilesetUrl,
                CopcUrl = copcUrl,
                Endpoints = canonical.Endpoints
                    .Select(static e => new SceneDatasetResolvedEndpointDto
                    {
                        Kind = e.Kind,
                        EndpointFormat = e.EndpointFormat,
                        Url = e.Url,
                        MediaType = e.MediaType,
                        RequiresAuthentication = e.RequiresAuthentication,
                        AccessSession = e.AccessSession is { } session
                            ? new SceneDatasetAccessSessionDto { Href = session.Href, Method = session.Method }
                            : null
                    })
                    .ToArray(),
                Extent = SceneIngestRequestHelpers.ToExtentDto(record.Extent),
                Crs = record.Crs,
                CachePolicy = ToDto(record.CachePolicy),
                IsPublic = record.IsPublic,
                RequiresAuth = record.RequiresAuth,
                Status = StatusToWire(record.Status),
                CesiumJsSnippet = string.IsNullOrEmpty(tilesetUrl) ? string.Empty : SceneSnippetGenerator.BuildCesiumJs(tilesetUrl),
                HonuaSceneSnippet = string.IsNullOrEmpty(tilesetUrl) ? string.Empty : SceneSnippetGenerator.BuildHonuaSceneTag(tilesetUrl)
            };

            return Results.Json(response, SceneDatasetJsonContext.Default.SceneDatasetResolveResponse);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all request-handling boundary: logs and returns a generic
            // admin problem-details response below.
            SceneDatasetEndpointsLog.OperationFailed(logger, "resolve", ex);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status500InternalServerError,
                "Failed to resolve scene dataset.");
        }
    }

    private static SceneCachePolicyDto ToDto(SceneCachePolicy? policy)
    {
        var resolved = policy ?? SceneCachePolicy.Default;
        return new SceneCachePolicyDto
        {
            MaxAgeSeconds = resolved.MaxAgeSeconds,
            NoStore = resolved.NoStore
        };
    }

    private static string DatasetTypeToWire(SceneDatasetType type) => type switch
    {
        SceneDatasetType.HostedTiles => "hosted_tiles",
        SceneDatasetType.Terrain => "terrain",
        SceneDatasetType.Building => "building",
        SceneDatasetType.PointCloud => "point_cloud",
        _ => "hosted_tiles"
    };

    private static string StatusToWire(SceneDatasetStatus status) => status switch
    {
        SceneDatasetStatus.Active => "active",
        SceneDatasetStatus.Inactive => "inactive",
        SceneDatasetStatus.ValidationFailed => "validation_failed",
        _ => "active"
    };

    private static SceneDatasetSummary ToSummary(SceneDatasetRecord record) => new()
    {
        DatasetId = record.DatasetId,
        Id = record.Id,
        Name = record.Name,
        Description = record.Description,
        DatasetType = DatasetTypeToWire(record.DatasetType),
        ServingFormat = SceneServingProjection.ToWireValue(SceneServingProjection.ResolveServingFormat(record)),
        ContentKind = SceneServingProjection.ToWireValue(SceneServingProjection.ResolveContentKind(record)),
        IsPublic = record.IsPublic,
        RequiresAuth = record.RequiresAuth,
        Status = StatusToWire(record.Status),
        Revision = record.Revision,
        CreatedAt = record.CreatedAt,
        UpdatedAt = record.UpdatedAt
    };

    private static SceneDatasetDetail ToDetail(SceneDatasetRecord record) => new()
    {
        DatasetId = record.DatasetId,
        Id = record.Id,
        Name = record.Name,
        Description = record.Description,
        DatasetType = DatasetTypeToWire(record.DatasetType),
        ServingFormat = SceneServingProjection.ToWireValue(SceneServingProjection.ResolveServingFormat(record)),
        ContentKind = SceneServingProjection.ToWireValue(SceneServingProjection.ResolveContentKind(record)),
        AssetRoot = record.AssetRoot,
        TilesetFileName = record.TilesetFileName,
        Extent = SceneIngestRequestHelpers.ToExtentDto(record.Extent),
        Crs = record.Crs,
        SourceLayerId = record.SourceLayerId,
        CachePolicy = ToDto(record.CachePolicy),
        EditionGate = record.EditionGate,
        RequiresAuth = record.RequiresAuth,
        IsPublic = record.IsPublic,
        AllowedRoles = record.AllowedRoles?.ToArray(),
        Status = StatusToWire(record.Status),
        ValidationMessage = record.ValidationMessage,
        Revision = record.Revision,
        CreatedAt = record.CreatedAt,
        CreatedBy = record.CreatedBy,
        UpdatedAt = record.UpdatedAt
    };

    internal sealed class SceneDatasetEndpointsLogCategory;

    internal static partial class SceneDatasetEndpointsLog
    {
        [LoggerMessage(EventId = 4500, Level = LogLevel.Information,
            Message = "Registered scene dataset '{SceneId}' ({DatasetId})")]
        public static partial void SceneRegistered(ILogger logger, string sceneId, Guid datasetId);

        [LoggerMessage(EventId = 4501, Level = LogLevel.Warning,
            Message = "Scene dataset registration validation failed for '{SceneId}': {Error}")]
        public static partial void RegisterValidationFailed(ILogger logger, string sceneId, string error);

        [LoggerMessage(EventId = 4502, Level = LogLevel.Warning,
            Message = "Scene dataset registration conflict for '{SceneId}': {Reason}")]
        public static partial void SceneRegistrationConflict(ILogger logger, string? sceneId, string reason);

        [LoggerMessage(EventId = 4503, Level = LogLevel.Information,
            Message = "Updated scene dataset '{SceneId}' ({DatasetId}) revision {Revision}")]
        public static partial void SceneUpdated(ILogger logger, string sceneId, Guid datasetId, int revision);

        [LoggerMessage(EventId = 4504, Level = LogLevel.Warning,
            Message = "Scene dataset update validation failed for '{SceneId}': {Error}")]
        public static partial void UpdateValidationFailed(ILogger logger, string sceneId, string error);

        [LoggerMessage(EventId = 4505, Level = LogLevel.Warning,
            Message = "Scene dataset update conflict for '{SceneId}': {Reason}")]
        public static partial void SceneUpdateConflict(ILogger logger, string sceneId, string reason);

        [LoggerMessage(EventId = 4506, Level = LogLevel.Information,
            Message = "Deactivated scene dataset {DatasetId}")]
        public static partial void SceneDeactivated(ILogger logger, Guid datasetId);

        [LoggerMessage(EventId = 4507, Level = LogLevel.Debug,
            Message = "Listed {Count} scene datasets (includeInactive={IncludeInactive})")]
        public static partial void ListedScenes(ILogger logger, int count, bool includeInactive);

        [LoggerMessage(EventId = 4508, Level = LogLevel.Error,
            Message = "Scene dataset admin operation '{Operation}' failed.")]
        public static partial void OperationFailed(ILogger logger, string operation, Exception exception);
    }
}
