// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Admin.Services;

namespace Honua.Server.Features.Admin;

// Hard delete of a published layer or a service. A map, app or relationship that still references
// it refuses the delete with 409 naming each one.
internal static partial class LayerDeletionEndpoints
{
    internal sealed class LayerDeletionEndpointsLog;

    private sealed record DeletionCall(string ConnectionKey, LayerDeletionTarget Target);

    public static void MapLayerDeletionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/connections/{id}")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Layers")
            .RequireAdminAuthorization();

        group.MapDelete("/layers/{storageLayerId:int}", HandleDeleteLayer)
            .WithDisplayName("Delete Layer")
            .AddAgentApprovalFilter(AgentApprovalFilter.LayerState);

        group.MapDelete("/services/{serviceName}", HandleDeleteService)
            .WithDisplayName("Delete Service")
            .AddAgentApprovalFilter(AgentApprovalFilter.LayerState);
    }

    private static Task<IResult> HandleDeleteLayer(string id, int storageLayerId, HttpContext context)
        => DeleteAsync(new DeletionCall(id, LayerDeletionTarget.Layer(storageLayerId)), context);

    private static Task<IResult> HandleDeleteService(string id, string serviceName, HttpContext context)
        => string.IsNullOrWhiteSpace(serviceName)
            ? Task.FromResult<IResult>(TypedResults.BadRequest(ApiResponse<object>.Failure("serviceName is required.")))
            : DeleteAsync(new DeletionCall(id, LayerDeletionTarget.Service(serviceName)), context);

    private static async Task<IResult> DeleteAsync(DeletionCall call, HttpContext context)
    {
        var approvalResult = context.RequestServices.GetRequiredService<OperatorApprovalGate>()
            .EvaluateApproval(context, OperatorResourceType.Catalog, OperatorOperation.Delete, isDestructive: true);
        if (approvalResult != null)
        {
            return approvalResult;
        }

        var logger = context.RequestServices.GetRequiredService<ILogger<LayerDeletionEndpointsLog>>();
        try
        {
            var (connectionId, result) = await ExecuteAsync(call, context).ConfigureAwait(false);
            if (result is null)
            {
                var recentCleanup = await LayerFeatureCleanupDispatcher
                    .TryFindRecentCleanupAsync(connectionId, call.Target, context)
                    .ConfigureAwait(false);
                if (recentCleanup is not null)
                {
                    return Results.Json(
                        ApiResponse<LayerDeletionResult>.CreateSuccess(recentCleanup),
                        LayerPublishingJsonContext.Default.ApiResponseLayerDeletionResult);
                }

                return TypedResults.NotFound(ApiResponse<object>.Failure("The requested resource was not found."));
            }

            result = await AfterCommitAsync(new(connectionId, call, result), context, logger).ConfigureAwait(false);
            return Results.Json(
                ApiResponse<LayerDeletionResult>.CreateSuccess(result),
                LayerPublishingJsonContext.Default.ApiResponseLayerDeletionResult);
        }
        catch (Exception ex) when (MapFailure(ex, logger) is { } failure)
        {
            return failure;
        }
    }

    private sealed record CommittedDeletion(Guid ConnectionId, DeletionCall Call, LayerDeletionResult Result);

    private static async Task<(Guid ConnectionId, LayerDeletionResult? Result)> ExecuteAsync(DeletionCall call, HttpContext context)
    {
        var services = context.RequestServices;
        var connectionId = await LayerPublishingEndpoints.ResolveConnectionIdAsync(call.ConnectionKey, context).ConfigureAwait(false);
        var connectionString = await services.GetRequiredService<ISecureConnectionResolver>()
            .ResolveConnectionStringAsync(connectionId, context.RequestAborted).ConfigureAwait(false);
        var migrationResult = await services.GetRequiredService<IDatabaseMigrationRunner>()
            .RunMigrationsAsync(connectionString, typeof(Program).Assembly, context.RequestAborted).ConfigureAwait(false);
        if (!migrationResult.Successful)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation, LayerCatalogMigrationFailure.Describe(migrationResult));
        }

        var result = await services.GetRequiredService<ILayerPublishingService>().DeleteAsync(
            connectionString,
            new LayerDeletionRequest
            {
                Target = call.Target,
                ConnectionId = connectionId,
                ManagedConnectionId = await ManagedImportConnection.ResolveOwnerAsync(services, context.RequestAborted)
                    .ConfigureAwait(false),
                StudioReferences = services.GetService<IStudioSourceReferenceIndex>()
            },
            context.RequestAborted).ConfigureAwait(false);
        return (connectionId, result);
    }

    // The delete has committed, so cleanup runs to the end even if the caller disconnects.
    // Cache, notification, export, attachment and audit failures are logged, never returned.
    private static async Task<LayerDeletionResult> AfterCommitAsync(
        CommittedDeletion committed,
        HttpContext context,
        ILogger<LayerDeletionEndpointsLog> logger)
    {
        var result = committed.Result;
        if (result.PendingFeatureCleanupLayerIds.Count > 0)
        {
            result = await EnqueueFeatureCleanupAsync(committed, context, logger).ConfigureAwait(false);
        }

        await EvictCachesAsync(result, context, logger).ConfigureAwait(false);
        await LayerPublishCatalogNotifications.BroadcastAsync(
                context.RequestServices, exception => LayerDeletionLog.NotificationFailed(logger, exception))
            .ConfigureAwait(false);
        result = result with
        {
            UnpublishedExportIds = await UnpublishExportsAsync(result, context, logger).ConfigureAwait(false)
        };
        await DeleteAttachmentsAsync(result, context, logger).ConfigureAwait(false);
        await RecordAuditAsync(result, context, logger).ConfigureAwait(false);
        return result;
    }

    private static async Task<LayerDeletionResult> EnqueueFeatureCleanupAsync(
        CommittedDeletion committed,
        HttpContext context,
        ILogger<LayerDeletionEndpointsLog> logger)
    {
        try
        {
            var dispatch = await LayerFeatureCleanupDispatcher.EnqueueAsync(
                new LayerFeatureCleanupEnqueueRequest
                {
                    ConnectionId = committed.ConnectionId,
                    ConnectionKey = committed.Call.ConnectionKey,
                    Target = committed.Call.Target,
                    Result = committed.Result,
                },
                context,
                logger).ConfigureAwait(false);
            return committed.Result with
            {
                FeatureCleanupJobId = dispatch.JobId,
                FeatureCleanupStatusUrl = dispatch.StatusUrl,
                FeatureCleanupStatus = dispatch.Status,
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LayerDeletionLog.FeatureCleanupEnqueueFailed(logger, ex);
            return committed.Result;
        }
    }

    private static async Task EvictCachesAsync(
        LayerDeletionResult result,
        HttpContext context,
        ILogger<LayerDeletionEndpointsLog> logger)
    {
        var layerIds = result.DeletedStorageLayerIds.Concat(result.UnlinkedStorageLayerIds).ToArray();
        string?[] serviceNames = result.ServiceNames.Count > 0 ? [.. result.ServiceNames] : [null];
        foreach (var serviceName in serviceNames)
        {
            try
            {
                await ServiceCatalogCacheEviction.EvictAsync(
                        context.RequestServices, new ServiceCatalogChange(serviceName, layerIds), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LayerDeletionLog.CacheEvictionFailed(logger, serviceName, ex);
            }
        }
    }

    private static async Task DeleteAttachmentsAsync(
        LayerDeletionResult result,
        HttpContext context,
        ILogger<LayerDeletionEndpointsLog> logger)
    {
        if (context.RequestServices.GetService<IFeatureAttachmentCleanup>() is not PostgresAttachmentStore attachments)
        {
            return;
        }

        try
        {
            await attachments.DeleteLayerAttachmentsAsync(result.DeletedStorageLayerIds, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LayerDeletionLog.AttachmentCleanupFailed(logger, ex);
        }
    }

    private static async Task<IReadOnlyList<string>> UnpublishExportsAsync(
        LayerDeletionResult result,
        HttpContext context,
        ILogger<LayerDeletionEndpointsLog> logger)
    {
        if (context.RequestServices.GetService<ExportCatalog>() is not { } exports)
        {
            return [];
        }

        try
        {
            return await exports.UnpublishDeletedSourcesAsync(result.DeletedExportSources, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LayerDeletionLog.ExportUnpublishFailed(logger, ex);
            return [];
        }
    }

    private static async Task RecordAuditAsync(
        LayerDeletionResult result,
        HttpContext context,
        ILogger<LayerDeletionEndpointsLog> logger)
    {
        var actor = AuditContextResolver.ResolveActor(context, out var actorType);
        var isService = result.DeletedServiceName is not null;
        var auditEvent = new AuditEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            EventType = AuditEventType.DataDelete,
            Actor = actor,
            ActorType = actorType,
            ResourceType = isService ? "service" : "layer",
            ResourceId = isService ? result.DeletedServiceName : string.Join(",", result.DeletedStorageLayerIds),
            Action = isService ? "service.delete" : "layer.delete",
            Outcome = AuditOutcome.Success,
            CorrelationId = context.TraceIdentifier,
            Details = DeletionDetails(result, context),
        };
        try
        {
            await context.RequestServices.GetRequiredService<IAuditLog>()
                .RecordAsync(auditEvent, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LayerDeletionLog.AuditFailed(logger, ex);
        }
    }

    private static string DeletionDetails(LayerDeletionResult result, HttpContext context)
    {
        var details = JsonSerializer.SerializeToNode(result, LayerPublishingJsonContext.Default.LayerDeletionResult)!.AsObject();
        AuditActorIdentity.AddTo(details, context.User);
        return details.ToJsonString();
    }

    private static IResult? MapFailure(Exception exception, ILogger<LayerDeletionEndpointsLog> logger)
    {
        switch (exception)
        {
            case LayerInUseException inUse:
                return Results.Json(
                    ApiResponse<LayerDeletionConflict>.Failure(
                        inUse.Message, new LayerDeletionConflict { References = inUse.References }),
                    LayerPublishingJsonContext.Default.ApiResponseLayerDeletionConflict,
                    statusCode: StatusCodes.Status409Conflict);
            case LayerPublishingException { ErrorKind: LayerPublishingErrorKind.NotFound }:
            case ResourceNotFoundException:
                return TypedResults.NotFound(ApiResponse<object>.Failure("The requested resource was not found."));
            case LayerPublishingException or ArgumentException:
                LayerDeletionLog.DeleteRefused(logger, exception);
                return TypedResults.BadRequest(ApiResponse<object>.Failure("Layer deletion request is invalid."));
            case MetadataV2GraphConcurrencyException conflict:
                LayerDeletionLog.DeleteRefused(logger, conflict);
                return TypedResults.Conflict(ApiResponse<object>.Failure("The catalog was updated concurrently. Retry the request."));
            case UnauthorizedAccessException:
                return TypedResults.Forbid();
            case InvalidOperationException failed:
                LayerDeletionLog.DeleteFailed(logger, failed);
                return TypedResults.Problem(
                    title: "Layer deletion failed",
                    detail: "An internal error occurred while deleting.",
                    statusCode: StatusCodes.Status500InternalServerError);
            default:
                return null;
        }
    }

    private static partial class LayerDeletionLog
    {
        [LoggerMessage(EventId = 9660, Level = LogLevel.Warning, Message = "Layer deletion refused")]
        public static partial void DeleteRefused(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 9661, Level = LogLevel.Error, Message = "Layer deletion failed")]
        public static partial void DeleteFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 9662, Level = LogLevel.Warning, Message = "Cache eviction after deleting from service {ServiceName} failed")]
        public static partial void CacheEvictionFailed(ILogger logger, string? serviceName, Exception exception);

        [LoggerMessage(EventId = 9663, Level = LogLevel.Warning, Message = "Layer deleted but the MCP catalog notification failed")]
        public static partial void NotificationFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 9664, Level = LogLevel.Error, Message = "Layer deleted but the audit record failed")]
        public static partial void AuditFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 9665, Level = LogLevel.Warning, Message = "Layer deleted but unpublishing its Exports failed")]
        public static partial void ExportUnpublishFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 9666, Level = LogLevel.Warning, Message = "Layer deleted but removing its attachments failed")]
        public static partial void AttachmentCleanupFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 9667, Level = LogLevel.Error, Message = "Layer deleted but enqueueing background feature cleanup failed")]
        public static partial void FeatureCleanupEnqueueFailed(ILogger logger, Exception exception);
    }
}
