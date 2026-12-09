// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;
using Honua.Server.Features.Infrastructure.Validation;
using Honua.Core.Exceptions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Admin.Services;
using Honua.Server.Features.Operations;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static class LayerPublishingEndpoints
{
    private const int MaxSafeLayerPublishingMessageLength = 240;
    private const string LayerPublishingValidationMessage = "Layer publishing request is invalid.";
    private const string LayerPublishingConflictMessage = "Layer publishing operation conflicted with existing data.";
    private const string LayerPublishingNotFoundMessage = "The requested resource was not found.";
    private const string LayerPublishingConcurrencyMessage = "The catalog was updated concurrently. Retry the request.";

    internal sealed class LayerPublishingEndpointsLog;

    public static void MapLayerPublishingEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/connections/{id}/layers")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Layers")
            .RequireAdminAuthorization();

        var listLayers = AdminHttpOperationRouteBinding.ForConnectImport("admin.connections.layers.list", "/connections/{id}/layers");
        group.MapMethods(listLayers.RoutePattern, listLayers.Methods, HandleListLayers)
            .WithAdminOperation(listLayers.Definition)
            .WithDisplayName("List Published Layers");

        var publishLayer = AdminHttpOperationRouteBinding.ForApi("admin.layer.publish", "/connections/{id}/layers");
        group.MapMethods(publishLayer.RoutePattern, publishLayer.Methods, HandlePublishLayer)
            .WithAdminOperation(publishLayer.Definition)
            .WithDisplayName("Publish Layer")
            .Produces<ApiResponse<PublishedLayerSummary>>(StatusCodes.Status201Created)
            .Produces<ApiResponse<LayerPublishAcceptedResponse>>(StatusCodes.Status202Accepted)
            .Produces<ApiResponse<object>>(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .Produces<ApiResponse<object>>(StatusCodes.Status404NotFound)
            .Produces<ApiResponse<object>>(StatusCodes.Status409Conflict)
            .Produces<ApiResponse<object>>(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status500InternalServerError)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .AddAgentApprovalFilter(AgentApprovalFilter.Publish);

        group.MapGet("/jobs/{jobId}", HandleGetLayerPublishJob)
            .WithDisplayName("Get Layer Publish Job")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<ApiResponse<LayerPublishJobStatusResponse>>(StatusCodes.Status200OK)
            .Produces<ApiResponse<object>>(StatusCodes.Status404NotFound);

        var setEnabled = AdminHttpOperationRouteBinding.ForApi("admin.layer.set-enabled", "/connections/{id}/layers", "/{storageLayerId:int}/enabled");
        group.MapMethods(setEnabled.RoutePattern, setEnabled.Methods, HandleSetLayerEnabled)
            .WithAdminOperation(setEnabled.Definition)
            .WithDisplayName("Set Layer Enabled")
            .AddAgentApprovalFilter(AgentApprovalFilter.LayerState);

        group.MapPut("/enabled", HandleSetServiceLayersEnabled)
            .WithDisplayName("Set Service Layers Enabled")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Put }))
            .AddAgentApprovalFilter(AgentApprovalFilter.LayerState);

        var refreshExtents = AdminHttpOperationRouteBinding.ForConnectImport(
            "admin.connections.extents.refresh", "/connections/{id}/layers");
        group.MapMethods(refreshExtents.RoutePattern, refreshExtents.Methods, HandleRefreshLayerExtents)
            .WithAdminOperation(refreshExtents.Definition)
            .WithDisplayName("Refresh Layer Extents")
            .AddAgentApprovalFilter(AgentApprovalFilter.LayerState)
            .Produces<ApiResponse<LayerExtentRefreshResult>>(StatusCodes.Status200OK)
            .Produces<ApiResponse<object>>(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .Produces<ApiResponse<object>>(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        var refreshFeatures = AdminHttpOperationRouteBinding.ForConnectImport(
            "admin.connections.features.refresh", "/connections/{id}/layers", "/{storageLayerId:int}/features/refresh");
        group.MapMethods(refreshFeatures.RoutePattern, refreshFeatures.Methods, HandleRefreshLayerFeatures)
            .WithAdminOperation(refreshFeatures.Definition)
            .WithDisplayName("Refresh Layer Feature Snapshot")
            .AddAgentApprovalFilter(AgentApprovalFilter.LayerState)
            .Produces<ApiResponse<MaterializedFeatureRefreshResult>>(StatusCodes.Status200OK)
            .Produces<ApiResponse<object>>(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .Produces<ApiResponse<object>>(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        var tableGroup = endpoints.MapGroup("/api/v{version:apiVersion}/admin/connections/{id}/tables")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Layers")
            .RequireAdminAuthorization();

        var validateTable = AdminHttpOperationRouteBinding.ForConnectImport(
            "admin.connections.tables.validate", "/connections/{id}/tables");
        tableGroup.MapMethods(validateTable.RoutePattern, validateTable.Methods, HandleValidateTableForPublish)
            .WithAdminOperation(validateTable.Definition)
            .WithDisplayName("Validate Table For Layer Publishing")
            .Produces<ApiResponse<TablePublishValidationResult>>(StatusCodes.Status200OK)
            .Produces<ApiResponse<object>>(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .Produces<ApiResponse<object>>(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status500InternalServerError)
            .WithRouteAgentRule("Changes nothing.");
    }

    private static async Task<Results<Ok<ApiResponse<PublishedLayerPage>>, NotFound<ApiResponse<object>>, BadRequest<ApiResponse<object>>, Conflict<ApiResponse<object>>, ProblemHttpResult, ForbidHttpResult>>
        HandleListLayers(
            string id,
            string? serviceName,
            [FromServices] ISecureConnectionResolver resolver,
            [FromServices] ILayerPublishingService publishingService,
            HttpContext context,
            [FromServices] ILogger<LayerPublishingEndpointsLog> logger)
    {
        if (!AdminListQueryParser.TryParse(context.Request.Query, out var listQuery, out var queryError))
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(queryError));
        }

        try
        {
            var page = await ReadLayerPageAsync(
                new LayerListRequest(id, serviceName, listQuery),
                resolver,
                publishingService,
                context).ConfigureAwait(false);
            return TypedResults.Ok(ApiResponse<PublishedLayerPage>.CreateSuccess(page));
        }
        catch (LayerPublishingException ex) when (ex.ErrorKind == LayerPublishingErrorKind.NotFound)
        {
            return TypedResults.NotFound(ApiResponse<object>.Failure("The requested resource was not found."));
        }
        catch (LayerPublishingException ex)
        {
            LayerPublishingLog.LayerListFailed(logger, ex.Message, ex);
            return TypedResults.BadRequest(ApiResponse<object>.Failure(GetSafeLayerPublishingMessage(ex)));
        }
        catch (ArgumentException ex)
        {
            LayerPublishingLog.LayerListInvalidRequest(logger, ex);
            return TypedResults.BadRequest(ApiResponse<object>.Failure("Invalid request parameters."));
        }
        catch (ResourceNotFoundException ex)
        {
            LayerPublishingLog.LayerListConnectionNotFound(logger, ex);
            return TypedResults.NotFound(ApiResponse<object>.Failure("The requested resource was not found."));
        }
        catch (MetadataV2GraphConcurrencyException ex)
        {
            return CatalogConcurrencyConflict(logger, LayerPublishingLog.LayerListInvalidOperation, ex);
        }
        catch (InvalidOperationException ex)
        {
            LayerPublishingLog.LayerListInvalidOperation(logger, ex);
            return TypedResults.Problem(
                title: "Layer list failed",
                detail: "An internal error occurred while retrieving layers.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
        catch (UnauthorizedAccessException ex)
        {
            LayerPublishingLog.LayerListForbidden(logger, ex);
            return TypedResults.Forbid();
        }
    }

    private readonly record struct LayerListRequest(string Id, string? ServiceName, AdminListQuery Query);

    private static async Task<PublishedLayerPage> ReadLayerPageAsync(
        LayerListRequest request,
        ISecureConnectionResolver resolver,
        ILayerPublishingService publishingService,
        HttpContext context)
    {
        var connectionId = await ResolveConnectionIdAsync(request.Id, context).ConfigureAwait(false);
        var connectionString = await resolver.ResolveConnectionStringAsync(connectionId, context.RequestAborted);
        return await publishingService.ListPublishedLayersPageAsync(
            connectionString,
            new PublishedLayerPageQuery(
                request.ServiceName ?? "default",
                connectionId,
                request.Query.Page,
                request.Query.PageSize,
                request.Query.NameQuery)
            {
                ManagedConnectionId = await ManagedImportConnection.ResolveOwnerAsync(
                    context.RequestServices, context.RequestAborted).ConfigureAwait(false)
            },
            context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task<IResult>
        HandlePublishLayer(
            string id,
            PublishLayerRequest request,
            [FromServices] ISecureConnectionResolver resolver,
            [FromServices] ILayerPublishJobs jobs,
            [FromServices] IDatabaseMigrationRunner migrationRunner,
            HttpContext context,
            [FromServices] ILogger<LayerPublishingEndpointsLog> logger)
    {
        var gate = context.RequestServices.GetRequiredService<OperatorApprovalGate>();
        var approvalResult = gate.EvaluateApproval(
            context, OperatorResourceType.Catalog, OperatorOperation.Publish);
        if (approvalResult != null) return approvalResult;

        var validationResults = new List<ValidationResult>();
        if (!TrimSafeDataAnnotationValidator.TryValidate(request, validationResults))
        {
            var errors = string.Join(", ", validationResults.Select(r => r.ErrorMessage));
            return TypedResults.BadRequest(ApiResponse<object>.Failure($"Validation failed: {errors}"));
        }

        if (!LayerPublicationNamespace.IsValid(request.Namespace))
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(
                "Validation failed: namespace must contain 1-128 ASCII letters, digits, '.', '_' or '-'."));
        }

        if (request.Namespace is not null && string.IsNullOrWhiteSpace(context.RequestServices
                .GetService<Honua.Core.Features.MultiTenancy.Abstractions.ITenantContext>()?.TenantId))
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(
                "Validation failed: namespaced publication requires a resolved tenant."));
        }

        if (!LayerSourceGovernance.TryCreate(
                request.License,
                request.Attribution,
                request.Publisher,
                request.LicenseUrl,
                request.SourceUrl,
                out _,
                out var governanceError))
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure($"Validation failed: {governanceError}"));
        }

        if (!TryParseStorageMode(request.StorageMode, out _))
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(
                "Validation failed: storageMode must be 'source' or 'managed'."));
        }

        // Captured source metadata is held to the import capture caps before any database work.
        if (!LayerPublishSourceMetadataBounds.TryValidate(
                request.FieldDomains,
                request.Subtypes,
                request.AttributeRules,
                out var sourceMetadataError))
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure($"Validation failed: {sourceMetadataError}"));
        }

        try
        {
            var connectionId = await ResolveConnectionIdAsync(id, context).ConfigureAwait(false);
            var connectionString = await resolver.ResolveConnectionStringAsync(
                connectionId,
                context.RequestAborted).ConfigureAwait(false);
            var migrationResult = await migrationRunner.RunMigrationsAsync(
                connectionString,
                typeof(Program).Assembly,
                context.RequestAborted);

            if (!migrationResult.Successful)
            {
                LayerPublishingLog.LayerPublishMigrationFailed(logger, migrationResult.ErrorMessage, migrationResult.Error);
                return TypedResults.BadRequest(ApiResponse<object>.Failure(LayerCatalogMigrationFailure.Describe(migrationResult)));
            }

            var tenantId = context.RequestServices
                .GetService<Honua.Core.Features.MultiTenancy.Abstractions.ITenantContext>()?.TenantId;
            var publishRequest = LayerPublishRequestMapper.CreateDomain(request, connectionId, tenantId);
            var admission = await jobs.SubmitAsync(
                connectionString,
                connectionId,
                publishRequest,
                id,
                context.RequestAborted).ConfigureAwait(false);
            if (admission.Kind == LayerPublishAdmissionKind.Unavailable)
            {
                return LayerPublishRefusals.ToResult(context);
            }

            if (admission.Kind == LayerPublishAdmissionKind.Queued)
            {
                return TypedResults.Accepted(
                    admission.StatusUrl,
                    ApiResponse<LayerPublishAcceptedResponse>.CreateSuccess(new LayerPublishAcceptedResponse
                    {
                        JobId = admission.JobId!,
                        StatusUrl = admission.StatusUrl!,
                        RowsTotal = admission.RowsTotal,
                        Status = "Queued",
                    }));
            }

            var result = admission.Layer!;
            await InvalidateServiceCatalogCacheAsync(
                context,
                result.ServiceName,
                [result.StorageLayerId],
                logger).ConfigureAwait(false);
            await LayerPublishCatalogNotifications.BroadcastAsync(
                context.RequestServices,
                exception => LayerPublishingLog.LayerPublishNotificationFailed(logger, result.StorageLayerId, exception))
                .ConfigureAwait(false);

            var location = $"/api/v1/admin/connections/{id}/layers/{result.StorageLayerId}";
            return TypedResults.Created(location, ApiResponse<PublishedLayerSummary>.CreateSuccess(result));
        }
        catch (LayerPublishingException ex) when (ex.ErrorKind == LayerPublishingErrorKind.Conflict)
        {
            LayerPublishingLog.LayerPublishConflict(logger, ex);
            return TypedResults.Conflict(ApiResponse<object>.Failure(GetSafeLayerPublishingMessage(ex)));
        }
        catch (LayerPublishingException ex) when (ex.ErrorKind == LayerPublishingErrorKind.NotFound)
        {
            LayerPublishingLog.LayerPublishNotFound(logger, ex);
            return TypedResults.NotFound(ApiResponse<object>.Failure(GetSafeLayerPublishingMessage(ex)));
        }
        catch (LayerPublishingException ex) when (ex.ErrorKind == LayerPublishingErrorKind.Unprocessable)
        {
            LayerPublishingLog.LayerPublishValidationFailed(logger, ex);
            return TypedResults.UnprocessableEntity(ApiResponse<object>.Failure(GetSafeLayerPublishingMessage(ex)));
        }
        catch (LayerPublishingException ex)
        {
            LayerPublishingLog.LayerPublishValidationFailed(logger, ex);
            return TypedResults.BadRequest(ApiResponse<object>.Failure(GetSafeLayerPublishingMessage(ex)));
        }
        catch (ArgumentException ex)
        {
            LayerPublishingLog.LayerPublishInvalidRequest(logger, ex);
            return TypedResults.BadRequest(ApiResponse<object>.Failure("Invalid request parameters."));
        }
        catch (ResourceNotFoundException ex)
        {
            LayerPublishingLog.LayerPublishConnectionNotFound(logger, ex);
            return TypedResults.NotFound(ApiResponse<object>.Failure("The requested resource was not found."));
        }
        catch (MetadataV2GraphConcurrencyException ex)
        {
            return CatalogConcurrencyConflict(logger, LayerPublishingLog.LayerPublishInvalidOperation, ex);
        }
        catch (InvalidOperationException ex)
        {
            LayerPublishingLog.LayerPublishInvalidOperation(logger, ex);
            return TypedResults.Problem(
                title: "Layer publish failed",
                detail: "An internal error occurred while publishing the layer.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
        catch (UnauthorizedAccessException)
        {
            return TypedResults.Forbid();
        }
    }

    private static bool TryParseStorageMode(string? value, out LayerStorageMode storageMode)
        => LayerPublishRequestMapper.TryParseStorageMode(value, out storageMode);

    private static async Task<IResult> HandleGetLayerPublishJob(
        string id,
        string jobId,
        [FromServices] ILayerPublishJobs jobs,
        HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return TypedResults.NotFound(ApiResponse<object>.Failure("The requested resource was not found."));
        }

        try
        {
            var connectionId = await ResolveConnectionIdAsync(id, context).ConfigureAwait(false);
            var progress = await jobs.GetAsync(jobId, context.RequestAborted).ConfigureAwait(false);
            if (progress is null
                || (progress.ConnectionId != connectionId
                    && !string.Equals(progress.ConnectionKey, id, StringComparison.OrdinalIgnoreCase)))
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("The requested resource was not found."));
            }

            return TypedResults.Ok(ApiResponse<LayerPublishJobStatusResponse>.CreateSuccess(new LayerPublishJobStatusResponse
            {
                JobId = progress.OperationId,
                Status = progress.Status.ToString(),
                RowsMaterialized = progress.RowsMaterialized,
                RowsTotal = progress.RowsTotal,
                StorageLayerId = progress.LayerId,
                ServiceLayerIndex = progress.ServiceLayerIndex,
                ErrorMessage = progress.ErrorMessage,
            }));
        }
        catch (ResourceNotFoundException)
        {
            return TypedResults.NotFound(ApiResponse<object>.Failure("The requested resource was not found."));
        }
    }

    private static async Task<IResult>
        HandleValidateTableForPublish(
            string id,
            ValidateTablePublishRequest request,
            [FromServices] ISecureConnectionResolver resolver,
            [FromServices] ILayerPublishingService publishingService,
            HttpContext context,
            [FromServices] ILogger<LayerPublishingEndpointsLog> logger)
    {
        var validationResults = new List<ValidationResult>();
        if (!TrimSafeDataAnnotationValidator.TryValidate(request, validationResults))
        {
            var errors = string.Join(", ", validationResults.Select(r => r.ErrorMessage));
            return TypedResults.BadRequest(ApiResponse<object>.Failure($"Validation failed: {errors}"));
        }

        if (!TryParseStorageMode(request.StorageMode, out var storageMode))
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(
                "Validation failed: storageMode must be 'source' or 'managed'."));
        }

        try
        {
            var connectionId = await ResolveConnectionIdAsync(id, context).ConfigureAwait(false);
            var connectionString = await resolver.ResolveConnectionStringAsync(connectionId, context.RequestAborted);
            var validationRequest = new TablePublishValidationRequest
            {
                ManagedStore = storageMode == LayerStorageMode.Managed,
                Schema = request.Schema,
                Table = request.Table,
                LayerName = request.LayerName,
                ServiceName = request.ServiceName,
                PublicName = request.PublicName,
                TargetSrid = request.TargetSrid,
                GeometryColumn = request.GeometryColumn,
                GeometryType = request.GeometryType,
                PrimaryKey = request.PrimaryKey,
                ExactTypes = request.ExactTypes,
                Fields = request.Fields ?? Array.Empty<string>()
            };

            var result = await publishingService.ValidateTableForPublishAsync(
                connectionString,
                validationRequest,
                context.RequestAborted);

            return Results.Json(
                ApiResponse<TablePublishValidationResult>.CreateSuccess(result),
                LayerPublishingJsonContext.Default.ApiResponseTablePublishValidationResult);
        }
        catch (LayerPublishingException ex) when (ex.ErrorKind == LayerPublishingErrorKind.NotFound)
        {
            LayerPublishingLog.LayerPublishNotFound(logger, ex);
            return TypedResults.NotFound(ApiResponse<object>.Failure(GetSafeLayerPublishingMessage(ex)));
        }
        catch (LayerPublishingException ex)
        {
            LayerPublishingLog.LayerPublishValidationFailed(logger, ex);
            return TypedResults.BadRequest(ApiResponse<object>.Failure(GetSafeLayerPublishingMessage(ex)));
        }
        catch (ArgumentException ex)
        {
            LayerPublishingLog.LayerPublishInvalidRequest(logger, ex);
            return TypedResults.BadRequest(ApiResponse<object>.Failure("Invalid request parameters."));
        }
        catch (ResourceNotFoundException ex)
        {
            LayerPublishingLog.LayerListConnectionNotFound(logger, ex);
            return TypedResults.NotFound(ApiResponse<object>.Failure("The requested resource was not found."));
        }
        catch (MetadataV2GraphConcurrencyException ex)
        {
            return CatalogConcurrencyConflict(logger, LayerPublishingLog.LayerPublishInvalidOperation, ex);
        }
        catch (InvalidOperationException ex)
        {
            LayerPublishingLog.LayerPublishInvalidOperation(logger, ex);
            return TypedResults.Problem(
                title: "Layer validation failed",
                detail: "An internal error occurred while validating the layer.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
        catch (UnauthorizedAccessException)
        {
            return TypedResults.Forbid();
        }
    }

    private static async Task<IResult>
        HandleRefreshLayerExtents(
            string id,
            string? serviceName,
            [FromServices] ISecureConnectionResolver resolver,
            [FromServices] ILayerPublishingService publishingService,
            [FromServices] IDatabaseMigrationRunner migrationRunner,
            HttpContext context,
            [FromServices] ILogger<LayerPublishingEndpointsLog> logger)
    {
        var gate = context.RequestServices.GetRequiredService<OperatorApprovalGate>();
        var approvalResult = gate.EvaluateApproval(
            context, OperatorResourceType.Catalog, OperatorOperation.Publish);
        if (approvalResult != null) return approvalResult;

        try
        {
            var connectionId = await ResolveConnectionIdAsync(id, context).ConfigureAwait(false);
            var connectionString = await resolver.ResolveConnectionStringAsync(connectionId, context.RequestAborted);
            var migrationResult = await migrationRunner.RunMigrationsAsync(
                connectionString,
                typeof(Program).Assembly,
                context.RequestAborted);

            if (!migrationResult.Successful)
            {
                LayerPublishingLog.LayerExtentRefreshMigrationFailed(
                    logger,
                    migrationResult.ErrorMessage,
                    migrationResult.Error);
                return TypedResults.BadRequest(ApiResponse<object>.Failure(LayerCatalogMigrationFailure.Describe(migrationResult)));
            }

            var result = await publishingService.RefreshLayerExtentsAsync(
                connectionString,
                serviceName ?? "default",
                connectionId,
                context.RequestAborted);

            if (result == null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("Service not found."));
            }

            await InvalidateServiceCatalogCacheAsync(
                context,
                result.ServiceName,
                result.Layers.Select(layer => layer.StorageLayerId),
                logger).ConfigureAwait(false);

            return Results.Json(
                ApiResponse<LayerExtentRefreshResult>.CreateSuccess(result),
                LayerPublishingJsonContext.Default.ApiResponseLayerExtentRefreshResult);
        }
        catch (LayerPublishingException ex) when (ex.ErrorKind == LayerPublishingErrorKind.NotFound)
        {
            LayerPublishingLog.LayerExtentRefreshNotFound(logger, ex);
            return TypedResults.NotFound(ApiResponse<object>.Failure(GetSafeLayerPublishingMessage(ex)));
        }
        catch (LayerPublishingException ex)
        {
            LayerPublishingLog.LayerExtentRefreshFailed(logger, ex);
            return TypedResults.BadRequest(ApiResponse<object>.Failure(GetSafeLayerPublishingMessage(ex)));
        }
        catch (ArgumentException ex)
        {
            LayerPublishingLog.LayerExtentRefreshInvalidRequest(logger, ex);
            return TypedResults.BadRequest(ApiResponse<object>.Failure("Invalid request parameters."));
        }
        catch (ResourceNotFoundException ex)
        {
            LayerPublishingLog.LayerExtentRefreshConnectionNotFound(logger, ex);
            return TypedResults.NotFound(ApiResponse<object>.Failure("The requested resource was not found."));
        }
        catch (MetadataV2GraphConcurrencyException ex)
        {
            return CatalogConcurrencyConflict(logger, LayerPublishingLog.LayerExtentRefreshInvalidOperation, ex);
        }
        catch (InvalidOperationException ex)
        {
            LayerPublishingLog.LayerExtentRefreshInvalidOperation(logger, ex);
            return TypedResults.Problem(
                title: "Layer extent refresh failed",
                detail: "An internal error occurred while refreshing layer extents.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
        catch (UnauthorizedAccessException)
        {
            return TypedResults.Forbid();
        }
    }

    private static Task<IResult> HandleRefreshLayerFeatures(string id, int storageLayerId, HttpContext context)
        => RefreshLayerFeaturesAsync(new LayerFeatureRefreshTarget(id, storageLayerId), context, RefreshedLayerResultAsync);

    // The one path that brings a source-backed layer's fields, catalog graph and feature snapshot back in line
    // with its table; schema sync answers with its own body through the same refresh.
    internal static async Task<IResult> RefreshLayerFeaturesAsync(
        LayerFeatureRefreshTarget target,
        HttpContext context,
        Func<HttpContext, MaterializedFeatureRefreshResult, Task<IResult>> respond)
    {
        var gate = context.RequestServices.GetRequiredService<OperatorApprovalGate>();
        var approvalResult = gate.EvaluateApproval(
            context, OperatorResourceType.Catalog, OperatorOperation.Publish);
        if (approvalResult != null) return approvalResult;

        var logger = context.RequestServices.GetRequiredService<ILogger<LayerPublishingEndpointsLog>>();
        try
        {
            var result = await RefreshTargetAsync(target, context, logger).ConfigureAwait(false);
            return result.Problem ?? await respond(context, result.Refreshed!).ConfigureAwait(false);
        }
        catch (Exception ex) when (MapRefreshFailure(RefreshFailureCause(ex), logger) is { } problem)
        {
            return problem;
        }
    }

    private static async Task<LayerFeatureRefreshOutcome> RefreshTargetAsync(
        LayerFeatureRefreshTarget target, HttpContext context, ILogger<LayerPublishingEndpointsLog> logger)
    {
        var connectionId = await ResolveConnectionIdAsync(target.ConnectionKey, context).ConfigureAwait(false);
        var connectionString = await context.RequestServices.GetRequiredService<ISecureConnectionResolver>()
            .ResolveConnectionStringAsync(connectionId, context.RequestAborted).ConfigureAwait(false);
        var migrationResult = await context.RequestServices.GetRequiredService<IDatabaseMigrationRunner>()
            .RunMigrationsAsync(connectionString, typeof(Program).Assembly, context.RequestAborted).ConfigureAwait(false);
        if (!migrationResult.Successful)
        {
            LayerPublishingLog.LayerFeatureRefreshMigrationFailed(logger, migrationResult.ErrorMessage, migrationResult.Error);
            return new(Problem: TypedResults.BadRequest(ApiResponse<object>.Failure(LayerCatalogMigrationFailure.Describe(migrationResult))));
        }

        MaterializedFeatureRefreshResult? result;
        try
        {
            result = await context.RequestServices.GetRequiredService<ILayerPublishingService>()
                .RefreshMaterializedFeaturesAsync(
                    new SourceLayerRefreshRequest(connectionString, target.StorageLayerId, connectionId) { ColumnsToPublish = target.ColumnsToPublish },
                    context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (SnapshotRefreshIncompleteException partial)
        {
            await ImportedSnapshotRefresher.InvalidateRefreshedLayersAsync(context.RequestServices, partial.Committed, CancellationToken.None)
                .ConfigureAwait(false);
            partial.ThrowIfCanceled();
            throw;
        }

        if (result == null)
        {
            return new(Problem: TypedResults.NotFound(ApiResponse<object>.Failure("Published layer not found.")));
        }

        await ImportedSnapshotRefresher.InvalidateRefreshedLayersAsync(context.RequestServices, [result], context.RequestAborted)
            .ConfigureAwait(false);
        return new(Refreshed: result);
    }

    private static Exception RefreshFailureCause(Exception exception)
        => exception is SnapshotRefreshIncompleteException { InnerException: { } cause } ? cause : exception;

    private static IResult? MapRefreshFailure(Exception exception, ILogger<LayerPublishingEndpointsLog> logger)
    {
        switch (exception)
        {
            case LayerPublishingException { ErrorKind: LayerPublishingErrorKind.NotFound } notFound:
                LayerPublishingLog.LayerFeatureRefreshNotFound(logger, notFound);
                return TypedResults.NotFound(ApiResponse<object>.Failure(GetSafeLayerPublishingMessage(notFound)));
            case LayerPublishingException failed:
                LayerPublishingLog.LayerFeatureRefreshFailed(logger, failed);
                return TypedResults.BadRequest(ApiResponse<object>.Failure(GetSafeLayerPublishingMessage(failed)));
            case ArgumentException invalid:
                LayerPublishingLog.LayerFeatureRefreshInvalidRequest(logger, invalid);
                return TypedResults.BadRequest(ApiResponse<object>.Failure("Invalid request parameters."));
            case ResourceNotFoundException missing:
                LayerPublishingLog.LayerFeatureRefreshConnectionNotFound(logger, missing);
                return TypedResults.NotFound(ApiResponse<object>.Failure("The requested resource was not found."));
            case MetadataV2GraphConcurrencyException conflict:
                return CatalogConcurrencyConflict(logger, LayerPublishingLog.LayerFeatureRefreshInvalidOperation, conflict);
            case InvalidOperationException invalidOperation:
                LayerPublishingLog.LayerFeatureRefreshInvalidOperation(logger, invalidOperation);
                return TypedResults.Problem(
                    title: "Layer feature refresh failed",
                    detail: "An internal error occurred while refreshing layer features.",
                    statusCode: StatusCodes.Status500InternalServerError);
            case UnauthorizedAccessException:
                return TypedResults.Forbid();
            default:
                return null;
        }
    }

    // Only a refresh that finished resyncs the layer, so the recorded source change is cleared after it, through the
    // log the failing reads wrote it to.
    private static async Task<IResult> RefreshedLayerResultAsync(HttpContext context, MaterializedFeatureRefreshResult result)
    {
        await ClearRecordedSourceChangeAsync(context, result).ConfigureAwait(false);
        return Results.Json(
            ApiResponse<MaterializedFeatureRefreshResult>.CreateSuccess(result),
            LayerPublishingJsonContext.Default.ApiResponseMaterializedFeatureRefreshResult);
    }

    internal static async Task ClearRecordedSourceChangeAsync(HttpContext context, MaterializedFeatureRefreshResult result)
    {
        if (context.RequestServices.GetService<ILayerSourceChangeLog>() is { } sourceChanges)
        {
            await sourceChanges.ClearAsync(result.StorageLayerId, context.RequestAborted).ConfigureAwait(false);
        }
    }

    private static async Task<Results<Ok<ApiResponse<PublishedLayerSummary>>, NotFound<ApiResponse<object>>, BadRequest<ApiResponse<object>>, Conflict<ApiResponse<object>>, ProblemHttpResult, ForbidHttpResult>>
        HandleSetLayerEnabled(
            string id,
            int storageLayerId,
            LayerEnabledRequest request,
            string? serviceName,
            [FromServices] ISecureConnectionResolver resolver,
            [FromServices] ILayerPublishingService publishingService,
            [FromServices] IDatabaseMigrationRunner migrationRunner,
            HttpContext context,
            [FromServices] ILogger<LayerPublishingEndpointsLog> logger)
    {
        try
        {
            var connectionId = await ResolveConnectionIdAsync(id, context).ConfigureAwait(false);
            var connectionString = await resolver.ResolveConnectionStringAsync(connectionId, context.RequestAborted);
            var migrationResult = await migrationRunner.RunMigrationsAsync(
                connectionString,
                typeof(Program).Assembly,
                context.RequestAborted);

            if (!migrationResult.Successful)
            {
                LayerPublishingLog.LayerEnableMigrationFailed(logger, migrationResult.ErrorMessage, migrationResult.Error);
                return TypedResults.BadRequest(ApiResponse<object>.Failure(LayerCatalogMigrationFailure.Describe(migrationResult)));
            }

            var result = await publishingService.SetLayerEnabledAsync(
                connectionString,
                storageLayerId,
                serviceName ?? "default",
                request.Enabled,
                connectionId,
                context.RequestAborted);

            if (result == null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("Layer not found."));
            }

            await InvalidateServiceCatalogCacheAsync(
                context,
                result.ServiceName,
                [result.StorageLayerId],
                logger).ConfigureAwait(false);
            await LayerPublishCatalogNotifications.BroadcastAsync(
                context.RequestServices,
                exception => LayerPublishingLog.LayerStateNotificationFailed(logger, exception))
                .ConfigureAwait(false);

            return TypedResults.Ok(ApiResponse<PublishedLayerSummary>.CreateSuccess(result));
        }
        catch (LayerPublishingException ex) when (ex.ErrorKind == LayerPublishingErrorKind.NotFound)
        {
            return TypedResults.NotFound(ApiResponse<object>.Failure("The requested resource was not found."));
        }
        catch (LayerPublishingException ex)
        {
            LayerPublishingLog.LayerToggleFailed(logger, ex);
            return TypedResults.BadRequest(ApiResponse<object>.Failure(GetSafeLayerPublishingMessage(ex)));
        }
        catch (ArgumentException ex)
        {
            LayerPublishingLog.LayerToggleInvalidRequest(logger, ex);
            return TypedResults.BadRequest(ApiResponse<object>.Failure("Invalid request parameters."));
        }
        catch (ResourceNotFoundException ex)
        {
            LayerPublishingLog.LayerToggleConnectionNotFound(logger, ex);
            return TypedResults.NotFound(ApiResponse<object>.Failure("The requested resource was not found."));
        }
        catch (MetadataV2GraphConcurrencyException ex)
        {
            return CatalogConcurrencyConflict(logger, LayerPublishingLog.LayerToggleInvalidOperation, ex);
        }
        catch (InvalidOperationException ex)
        {
            LayerPublishingLog.LayerToggleInvalidOperation(logger, ex);
            return TypedResults.Problem(
                title: "Layer toggle failed",
                detail: "An internal error occurred while updating layer state.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
        catch (UnauthorizedAccessException)
        {
            return TypedResults.Forbid();
        }
    }

    private static async Task<Results<Ok<ApiResponse<IReadOnlyList<PublishedLayerSummary>>>, NotFound<ApiResponse<object>>, BadRequest<ApiResponse<object>>, Conflict<ApiResponse<object>>, ProblemHttpResult, ForbidHttpResult>>
        HandleSetServiceLayersEnabled(
            string id,
            LayerEnabledRequest request,
            string? serviceName,
            [FromServices] ISecureConnectionResolver resolver,
            [FromServices] ILayerPublishingService publishingService,
            [FromServices] IDatabaseMigrationRunner migrationRunner,
            HttpContext context,
            [FromServices] ILogger<LayerPublishingEndpointsLog> logger)
    {
        try
        {
            var connectionId = await ResolveConnectionIdAsync(id, context).ConfigureAwait(false);
            var connectionString = await resolver.ResolveConnectionStringAsync(connectionId, context.RequestAborted);
            var migrationResult = await migrationRunner.RunMigrationsAsync(
                connectionString,
                typeof(Program).Assembly,
                context.RequestAborted);

            if (!migrationResult.Successful)
            {
                LayerPublishingLog.LayerBulkEnableMigrationFailed(logger, migrationResult.ErrorMessage, migrationResult.Error);
                return TypedResults.BadRequest(ApiResponse<object>.Failure(LayerCatalogMigrationFailure.Describe(migrationResult)));
            }

            var result = await publishingService.SetServiceLayersEnabledAsync(
                connectionString,
                serviceName ?? "default",
                request.Enabled,
                connectionId,
                context.RequestAborted);

            var cacheServiceName = !string.IsNullOrWhiteSpace(serviceName)
                ? serviceName
                : result.Count > 0 ? result[0].ServiceName : null;
            await InvalidateServiceCatalogCacheAsync(
                context,
                cacheServiceName,
                result.Select(layer => layer.StorageLayerId),
                logger).ConfigureAwait(false);
            await LayerPublishCatalogNotifications.BroadcastAsync(
                context.RequestServices,
                exception => LayerPublishingLog.LayerStateNotificationFailed(logger, exception))
                .ConfigureAwait(false);

            return TypedResults.Ok(ApiResponse<IReadOnlyList<PublishedLayerSummary>>.CreateSuccess(result));
        }
        catch (LayerPublishingException ex) when (ex.ErrorKind == LayerPublishingErrorKind.NotFound)
        {
            return TypedResults.NotFound(ApiResponse<object>.Failure("The requested resource was not found."));
        }
        catch (LayerPublishingException ex)
        {
            LayerPublishingLog.LayerBulkToggleFailed(logger, ex);
            return TypedResults.BadRequest(ApiResponse<object>.Failure(GetSafeLayerPublishingMessage(ex)));
        }
        catch (ArgumentException ex)
        {
            LayerPublishingLog.LayerBulkToggleInvalidRequest(logger, ex);
            return TypedResults.BadRequest(ApiResponse<object>.Failure("Invalid request parameters."));
        }
        catch (ResourceNotFoundException ex)
        {
            LayerPublishingLog.LayerBulkToggleConnectionNotFound(logger, ex);
            return TypedResults.NotFound(ApiResponse<object>.Failure("The requested resource was not found."));
        }
        catch (MetadataV2GraphConcurrencyException ex)
        {
            return CatalogConcurrencyConflict(logger, LayerPublishingLog.LayerBulkToggleInvalidOperation, ex);
        }
        catch (InvalidOperationException ex)
        {
            LayerPublishingLog.LayerBulkToggleInvalidOperation(logger, ex);
            return TypedResults.Problem(
                title: "Layer bulk toggle failed",
                detail: "An internal error occurred while updating service layer state.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
        catch (UnauthorizedAccessException)
        {
            return TypedResults.Forbid();
        }
    }

    private static Conflict<ApiResponse<object>> CatalogConcurrencyConflict(
        ILogger<LayerPublishingEndpointsLog> logger,
        Action<ILogger, Exception> log,
        MetadataV2GraphConcurrencyException exception)
    {
        log(logger, exception);
        return TypedResults.Conflict(ApiResponse<object>.Failure(LayerPublishingConcurrencyMessage));
    }

    internal static async Task<Guid> ResolveConnectionIdAsync(string id, HttpContext context)
    {
        if (Guid.TryParse(id, out var parsedId))
        {
            return parsedId;
        }

        var registry = context.RequestServices.GetRequiredService<ISecureConnectionRegistry>();
        var connection = await registry.GetConnectionByNameAsync(id, context.RequestAborted).ConfigureAwait(false);
        return connection?.ConnectionId
            ?? throw new ResourceNotFoundException($"Connection configuration '{id}' not found");
    }

    private static async Task InvalidateServiceCatalogCacheAsync(
        HttpContext context,
        string? serviceName,
        IEnumerable<int> layerIds,
        ILogger<LayerPublishingEndpointsLog> logger)
    {
        try
        {
            await ServiceCatalogCacheEviction.EvictAsync(
                    context.RequestServices, new ServiceCatalogChange(serviceName, layerIds), context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LayerPublishingLog.InvalidateServiceCatalogCacheFailed(logger, serviceName, ex);
        }
    }

    private static string GetSafeLayerPublishingMessage(LayerPublishingException exception)
    {
        var fallback = exception.ErrorKind switch
        {
            LayerPublishingErrorKind.Conflict => LayerPublishingConflictMessage,
            LayerPublishingErrorKind.NotFound => LayerPublishingNotFoundMessage,
            _ => LayerPublishingValidationMessage
        };

        return SanitizeLayerPublishingMessage(exception.Message, fallback);
    }

    private static string SanitizeLayerPublishingMessage(string? message, string fallback)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return fallback;
        }

        var trimmed = message.Trim();
        if (trimmed.Length > MaxSafeLayerPublishingMessageLength || ContainsUnsafeMessagePattern(trimmed))
        {
            return fallback;
        }

        return trimmed;
    }

    private static bool ContainsUnsafeMessagePattern(string message)
    {
        return message.Contains('\r') ||
               message.Contains('\n') ||
               message.Contains("BytePositionInLine", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("LineNumber", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("System.", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Exception", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("StackTrace", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("SQLSTATE", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("ConnectionString", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("password", StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed record LayerFeatureRefreshTarget(string ConnectionKey, int StorageLayerId)
{
    public IReadOnlyList<string> ColumnsToPublish { get; init; } = [];
}

internal sealed record LayerFeatureRefreshOutcome(MaterializedFeatureRefreshResult? Refreshed = null, IResult? Problem = null);
