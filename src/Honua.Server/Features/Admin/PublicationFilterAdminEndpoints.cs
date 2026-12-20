// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

public sealed record PublicationFilterConfigurationResponse
{
    public required string PublicationId { get; init; }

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
    private const int MaxPublicationIdLength = 256;

    public static void MapPublicationFilterAdminEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/metadata/publications")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Metadata", "Filters")
            .RequireAdminAuthorization();

        group.MapGet("/{publicationId}/filter", HandleGetFilterAsync)
            .WithName("GetAdminPublicationFilter")
            .WithSummary("Get persisted permanent filter for a published layer")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Get]))
            .Produces<ApiResponse<PublicationFilterConfigurationResponse>>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPut("/{publicationId}/filter", HandleUpdateFilterAsync)
            .WithName("UpdateAdminPublicationFilter")
            .WithSummary("Update persisted permanent filter for a published layer")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Put]))
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants)
            .Produces<ApiResponse<PublicationFilterConfigurationResponse>>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> HandleGetFilterAsync(
        string publicationId,
        HttpContext context,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        CancellationToken cancellationToken)
    {
        if (!IsValidPublicationId(publicationId))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status400BadRequest,
                "Invalid publication id",
                "Publication id must be non-empty, at most 256 characters, and contain no control characters.");
        }

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (!snapshot.Index.PublicationsById.TryGetValue(publicationId, out var publication))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status404NotFound,
                "Publication not found");
        }

        return JsonOk(BuildResponse(publication));
    }

    private static async Task<IResult> HandleUpdateFilterAsync(
        string publicationId,
        LayerFilterConfigurationUpdateRequest request,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!IsValidPublicationId(publicationId))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status400BadRequest,
                "Invalid publication id",
                "Publication id must be non-empty, at most 256 characters, and contain no control characters.");
        }

        var graphStore = context.RequestServices.GetRequiredService<IMetadataV2GraphStore>();
        var filterExpressionService = context.RequestServices.GetRequiredService<IFilterExpressionService>();
        var snapshot = await graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (!snapshot.Index.PublicationsById.TryGetValue(publicationId, out var publication)
            || snapshot.ResolveResource(publication) is not { } resource)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status404NotFound,
                "Publication not found");
        }

        var validation = AdminLayerFilterConfigurationEndpoints.ValidateAndBuildPermanentFilter(
            resource,
            request.PermanentFilter,
            filterExpressionService);
        if (validation.Error is not null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status400BadRequest,
                "Invalid layer filter",
                validation.Error);
        }

        return await PersistAndRespondAsync(
            context,
            (graphStore, snapshot, publicationId),
            validation.Filter,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> PersistAndRespondAsync(
        HttpContext context,
        (IMetadataV2GraphStore Store, MetadataV2GraphSnapshot Snapshot, string PublicationId) target,
        MetadataV2PermanentFilter? filter,
        CancellationToken cancellationToken)
    {
        var updated = await AdminLayerConfigurationTargets.WritePublicationAsync(
            target.Store,
            target.PublicationId,
            layer => layer with { PermanentFilter = filter },
            cancellationToken).ConfigureAwait(false);
        if (updated is null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status404NotFound,
                "Publication not found");
        }

        var cacheInvalidator = context.RequestServices.GetRequiredService<OutputCacheInvalidationService>();
        var storageLayerId = target.Snapshot.ResolveStorageLayerId(updated);
        var layerIds = new List<int>(2);
        if (storageLayerId.HasValue)
        {
            layerIds.Add(storageLayerId.Value);
        }

        if (updated.LayerIndex.HasValue && updated.LayerIndex.Value != storageLayerId)
        {
            layerIds.Add(updated.LayerIndex.Value);
        }

        // Route cache keys use the public service name/alias rather than the metadata ServiceId,
        // so pass null for serviceId to evict every matching service route and alias.
        await cacheInvalidator.InvalidateServiceCatalogAsync(null, layerIds, cancellationToken).ConfigureAwait(false);

        return JsonOk(BuildResponse(updated));
    }

    private static bool IsValidPublicationId(string publicationId)
        => !string.IsNullOrWhiteSpace(publicationId)
           && publicationId.Length <= MaxPublicationIdLength
           && !publicationId.Any(char.IsControl);

    private static PublicationFilterConfigurationResponse BuildResponse(MetadataV2Layer publication)
        => new()
        {
            PublicationId = publication.Metadata.Id,
            ResourceId = publication.ResourceId,
            ServiceId = publication.ServiceId,
            PermanentFilter = AdminLayerFilterConfigurationEndpoints.BuildPermanentFilterConfiguration(publication.PermanentFilter),
        };

    private static IResult JsonOk(PublicationFilterConfigurationResponse response)
        => Results.Json(
            ApiResponse<PublicationFilterConfigurationResponse>.CreateSuccess(response),
            PublicationFilterJsonContext.Default.ApiResponsePublicationFilterConfigurationResponse);
}
