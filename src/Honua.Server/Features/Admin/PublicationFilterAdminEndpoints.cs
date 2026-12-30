// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Admin.Models;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin;

public sealed record PublicationFilterConfigurationResponse
{
    public required string LayerId { get; init; }

    public required string ResourceId { get; init; }

    public required string ServiceId { get; init; }

    public LayerPermanentFilterConfiguration? PermanentFilter { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PublicationFilterConfigurationResponse))]
[JsonSerializable(typeof(ApiResponse<PublicationFilterConfigurationResponse>))]
internal sealed partial class PublicationFilterJsonContext : JsonSerializerContext
{
}

internal static class PublicationFilterAdminEndpoints
{
    private const int MaxLayerIdLength = 256;

    private sealed record PersistTarget
    {
        public required IMetadataV2GraphStore Store { get; init; }

        public required MetadataV2GraphSnapshot Snapshot { get; init; }

        public required string LayerId { get; init; }

        public MetadataV2PermanentFilter? Filter { get; init; }
    }

    public static void MapPublicationFilterAdminEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/metadata/published-layers")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Metadata", "Filters")
            .RequireAdminAuthorization();

        group.MapGet("/{layerId}/filter", HandleGetFilterAsync)
            .WithName("GetAdminPublishedLayerFilter")
            .WithSummary("Get persisted permanent filter for a published layer")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Get]))
            .Produces<ApiResponse<PublicationFilterConfigurationResponse>>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPut("/{layerId}/filter", HandleUpdateFilterAsync)
            .WithName("UpdateAdminPublishedLayerFilter")
            .WithSummary("Update persisted permanent filter for a published layer")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Put]))
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants)
            .Produces<ApiResponse<PublicationFilterConfigurationResponse>>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> HandleGetFilterAsync(string layerId, HttpContext context)
    {
        if (!IsValidLayerId(layerId))
        {
            return InvalidLayerIdProblem(context);
        }

        var graphProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await graphProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        return snapshot.Index.PublicationsById.TryGetValue(layerId, out var layer)
            && IsPublicationAdminVisible(context, snapshot, layer)
            ? JsonOk(BuildResponse(layer))
            : ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status404NotFound, "Layer not found");
    }

    private static async Task<IResult> HandleUpdateFilterAsync(
        string layerId,
        LayerFilterConfigurationUpdateRequest request,
        HttpContext context)
    {
        if (!IsValidLayerId(layerId))
        {
            return InvalidLayerIdProblem(context);
        }

        var prepared = await PrepareUpdateAsync(layerId, request, context).ConfigureAwait(false);
        return prepared.Error is not null
            ? prepared.Error
            : await PersistAndRespondAsync(context, prepared.Target!).ConfigureAwait(false);
    }

    private static async Task<(PersistTarget? Target, IResult? Error)> PrepareUpdateAsync(
        string layerId,
        LayerFilterConfigurationUpdateRequest request,
        HttpContext context)
    {
        var graphStore = context.RequestServices.GetRequiredService<IMetadataV2GraphStore>();
        var filterExpressionService = context.RequestServices.GetRequiredService<IFilterExpressionService>();
        var snapshot = await graphStore.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        var (resource, targetError) = ValidateTargetLayer(layerId, request, snapshot, context);
        if (targetError is not null)
        {
            return (null, targetError);
        }

        var validation = AdminLayerFilterConfigurationEndpoints.ValidateAndBuildPermanentFilter(
            resource!,
            request.PermanentFilter,
            filterExpressionService);
        if (validation.Error is not null)
        {
            return (null, ProblemDetailsHelpers.CreateAdminProblem(
                context, StatusCodes.Status400BadRequest, "Invalid layer filter", validation.Error));
        }

        return (new PersistTarget
        {
            Store = graphStore,
            Snapshot = snapshot,
            LayerId = layerId,
            Filter = validation.Filter,
        }, null);
    }

    private static (MetadataV2Object? Resource, IResult? Error) ValidateTargetLayer(
        string layerId,
        LayerFilterConfigurationUpdateRequest request,
        MetadataV2GraphSnapshot snapshot,
        HttpContext context)
    {
        if (!snapshot.Index.PublicationsById.TryGetValue(layerId, out var layer)
            || snapshot.ResolveResource(layer) is not { } resource
            || !IsPublicationAdminVisible(context, snapshot, layer))
        {
            return (null, ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status404NotFound, "Layer not found"));
        }

        if (request.PermanentFilter is not null
            && resource.Type is not (MetadataV2ObjectType.FeatureDataset or MetadataV2ObjectType.Table))
        {
            return (null, ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status400BadRequest,
                "Invalid layer filter",
                $"Permanent filters are only supported on feature datasets and tables, not '{resource.Type}'."));
        }

        return (resource, null);
    }

    internal static bool IsPublicationAdminVisible(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer layer)
    {
        var tenantOptions = context.RequestServices?.GetService<IOptions<TenantContextOptions>>()?.Value;
        if (PlatformAdminAuthorization.IsAuthorized(context.User, tenantOptions))
        {
            return true;
        }

        var resource = snapshot.ResolveResource(layer);
        snapshot.Index.ServicesById.TryGetValue(layer.ServiceId, out var service);
        if (!TenantScopeHelpers.IsPublicationVisible(context, layer, resource, service))
        {
            return false;
        }

        // In multi-tenant mode, a tenant-bound admin may manage only publications with
        // explicit tenant ownership (never unscoped platform-wide publications).
        return !string.IsNullOrWhiteSpace(layer.Metadata.Tenant)
            || !string.IsNullOrWhiteSpace(resource?.Metadata.Tenant)
            || !string.IsNullOrWhiteSpace(service?.Metadata.Tenant);
    }

    private static async Task<IResult> PersistAndRespondAsync(HttpContext context, PersistTarget target)
    {
        var mutation = new AdminLayerConfigurationTargets.PublicationMutation(
            target.LayerId,
            layer => layer with { PermanentFilter = target.Filter });
        var updated = await AdminLayerConfigurationTargets
            .WritePublicationAsync(target.Store, mutation, context.RequestAborted)
            .ConfigureAwait(false);
        if (updated is null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status404NotFound, "Layer not found");
        }

        var cacheInvalidator = context.RequestServices.GetRequiredService<OutputCacheInvalidationService>();
        var storageLayerId = target.Snapshot.ResolveStorageLayerId(updated);
        var layerIds = BuildInvalidatedLayerIds(storageLayerId, updated.LayerIndex);
        // Route cache keys use the public service name/alias rather than the metadata ServiceId,
        // so pass null for serviceId to evict every matching service route and alias.
        await cacheInvalidator.InvalidateServiceCatalogAsync(null, layerIds, context.RequestAborted).ConfigureAwait(false);

        return JsonOk(BuildResponse(updated));
    }

    private static List<int> BuildInvalidatedLayerIds(int? storageLayerId, int? layerIndex)
    {
        var layerIds = new List<int>(2);
        if (storageLayerId.HasValue)
        {
            layerIds.Add(storageLayerId.Value);
        }

        if (layerIndex.HasValue && layerIndex.Value != storageLayerId)
        {
            layerIds.Add(layerIndex.Value);
        }

        return layerIds;
    }

    private static IResult InvalidLayerIdProblem(HttpContext context)
        => ProblemDetailsHelpers.CreateAdminProblem(
            context,
            StatusCodes.Status400BadRequest,
            "Invalid layer id",
            "Layer id must be non-empty, at most 256 characters, and contain no control characters.");

    private static bool IsValidLayerId(string layerId)
        => !string.IsNullOrWhiteSpace(layerId)
           && layerId.Length <= MaxLayerIdLength
           && !layerId.Any(char.IsControl);

    private static PublicationFilterConfigurationResponse BuildResponse(MetadataV2Layer layer)
        => new()
        {
            LayerId = layer.Metadata.Id,
            ResourceId = layer.ResourceId,
            ServiceId = layer.ServiceId,
            PermanentFilter = AdminLayerFilterConfigurationEndpoints.BuildPermanentFilterConfiguration(layer.PermanentFilter),
        };

    private static IResult JsonOk(PublicationFilterConfigurationResponse response)
        => Results.Json(
            ApiResponse<PublicationFilterConfigurationResponse>.CreateSuccess(response),
            PublicationFilterJsonContext.Default.ApiResponsePublicationFilterConfigurationResponse);
}
