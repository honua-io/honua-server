// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Features.Admin;

internal static partial class AdminLayerAuthoringEndpoints
{
    private static async Task<IResult> HandleGetStatus(int storageLayerId, HttpContext context)
    {
        var (resource, problem) = await FindLayerServedOrNotAsync(storageLayerId, context).ConfigureAwait(false);
        return problem ?? StatusResponse(storageLayerId, resource!);
    }

    private static async Task<IResult> HandleSetStatus(int storageLayerId, LayerStatusUpdateRequest request, HttpContext context)
    {
        if (StatusRequestError(request) is { } error)
            return ProblemDetailsHelpers.CreateAdminProblem(context, 400, error);
        var (resource, problem) = await FindLayerServedOrNotAsync(storageLayerId, context).ConfigureAwait(false);
        if (problem is not null)
            return problem;

        var change = new LayerStatusChange
        {
            ResourceId = resource!.Metadata.Id,
            Lifecycle = ParseLifecycle(request.Lifecycle),
            State = ParseState(request.State)
        };
        return await WriteStatusAsync(change, context).ConfigureAwait(false)
            ?? await ChangedStatusResponseAsync(storageLayerId, change.ResourceId, context).ConfigureAwait(false);
    }

    private static async Task<IResult> ChangedStatusResponseAsync(int storageLayerId, string resourceId, HttpContext context)
    {
        var store = context.RequestServices.GetRequiredService<IMetadataV2GraphStore>();
        var snapshot = await store.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        return snapshot.Index.ResourcesById.TryGetValue(resourceId, out var resource)
            ? StatusResponse(storageLayerId, resource)
            : ProblemDetailsHelpers.CreateAdminProblem(context, 404, "Layer not found.");
    }

    private static async Task<IResult?> WriteStatusAsync(LayerStatusChange change, HttpContext context)
    {
        var services = context.RequestServices;
        try
        {
            if (!await services.GetRequiredService<ILayerStatusWriter>()
                    .SetLayerStatusAsync(change, context.RequestAborted).ConfigureAwait(false))
                return ProblemDetailsHelpers.CreateAdminProblem(context, 404, "Layer not found.");
        }
        catch (MetadataV2GraphConcurrencyException)
        {
            return ConcurrentChangeProblem(context);
        }
        catch (LayerPublishingException refused) when (refused.ErrorKind == LayerPublishingErrorKind.Validation)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, 400, refused.Message);
        }

        await services.GetRequiredService<OutputCacheInvalidationService>()
            .InvalidateServiceCatalogAsync(null, null, context.RequestAborted).ConfigureAwait(false);
        var logger = services.GetRequiredService<ILogger<AdminLayerAuthoringEndpointsLog>>();
        await LayerPublishCatalogNotifications.BroadcastAsync(
            services, exception => LayerPublishingLog.LayerStateNotificationFailed(logger, exception)).ConfigureAwait(false);
        return null;
    }

    private static async Task<(MetadataV2Object? Resource, IResult? Problem)> FindLayerServedOrNotAsync(int storageLayerId, HttpContext context)
    {
        var store = context.RequestServices.GetRequiredService<IMetadataV2GraphStore>();
        var snapshot = await store.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        var target = AdminLayerConfigurationTargets.ResolveServedOrNot(snapshot, storageLayerId);
        return (target.Resource, TargetProblem(context, snapshot, target));
    }

    private static string? StatusRequestError(LayerStatusUpdateRequest request)
    {
        if (request.Lifecycle is null && request.State is null)
            return "Send lifecycle, state or both.";
        if (request.Lifecycle is not null && ParseLifecycle(request.Lifecycle) is null)
            return "lifecycle must be one of draft, active, deprecated, retired, archived.";
        return request.State is not null && ParseState(request.State) is null
            ? "state must be one of unknown, ready, pending, degraded, failed."
            : null;
    }

    private static MetadataV2LifecycleStatus? ParseLifecycle(string? name) => name switch
    {
        "draft" => MetadataV2LifecycleStatus.Draft,
        "active" => MetadataV2LifecycleStatus.Active,
        "deprecated" => MetadataV2LifecycleStatus.Deprecated,
        "retired" => MetadataV2LifecycleStatus.Retired,
        "archived" => MetadataV2LifecycleStatus.Archived,
        _ => null
    };

    private static MetadataV2OperationalState? ParseState(string? name) => name switch
    {
        "unknown" => MetadataV2OperationalState.Unknown,
        "ready" => MetadataV2OperationalState.Ready,
        "pending" => MetadataV2OperationalState.Pending,
        "degraded" => MetadataV2OperationalState.Degraded,
        "failed" => MetadataV2OperationalState.Failed,
        _ => null
    };

    private static IResult StatusResponse(int storageLayerId, MetadataV2Object resource)
        => Results.Json(ApiResponse<LayerStatusResponse>.CreateSuccess(new()
        {
            StorageLayerId = storageLayerId,
            Lifecycle = resource.Status.Lifecycle,
            State = resource.Status.State
        }), LayerStatusJsonContext.Default.ApiResponseLayerStatusResponse);
}
