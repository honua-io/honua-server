// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Honua.Server.Features.Admin;

internal static class LayerProtocolEndpoints
{
    private const int MaxMutationAttempts = 4;

    public static void MapLayerProtocolEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/services/{serviceName}/layers/{serviceLayerIndex:int}/protocols")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Services")
            .RequireAdminAuthorization();

        group.MapGet("", HandleGet)
            .WithName("GetLayerProtocols")
            .WithSummary("Get service default, disabled, and effective protocols for a layer")
            .Produces<ApiResponse<LayerProtocolsResponse>>()
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict);

        group.MapPut("", HandleUpdate)
            .WithName("UpdateLayerProtocols")
            .WithSummary("Set protocols disabled for a single layer without changing the service default")
            .Produces<ApiResponse<LayerProtocolsResponse>>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> HandleGet(
        string serviceName,
        int serviceLayerIndex,
        HttpContext context)
    {
        var graphProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await graphProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        var (target, error) = ResolveTarget(context, snapshot, new(serviceName, serviceLayerIndex));
        if (error is not null)
        {
            return error;
        }

        context.Response.Headers.ETag = snapshot.Etag;
        var payload = BuildResponse(target!, new(serviceName, serviceLayerIndex));
        return Results.Json(
            ApiResponse<LayerProtocolsResponse>.CreateSuccess(payload),
            LayerProtocolsJsonContext.Default.ApiResponseLayerProtocolsResponse);
    }

    private static async Task<IResult> HandleUpdate(
        string serviceName,
        int serviceLayerIndex,
        HttpContext context)
    {
        var (request, parseError) = await ReadRequestAsync(context).ConfigureAwait(false);
        if (parseError is not null)
        {
            return parseError;
        }

        var normalization = NormalizeProtocols(request!.DisabledProtocols!);
        if (normalization.InvalidName is not null)
        {
            return TypedResults.BadRequest(
                ApiResponse<object>.Failure($"Unknown protocol '{normalization.InvalidName}'."));
        }

        var graphStore = context.RequestServices.GetRequiredService<IMetadataV2GraphStore>();
        var address = new LayerAddress(serviceName, serviceLayerIndex);
        var (saved, target, error) = await SaveOverrideAsync(context, graphStore, (address, normalization.Normalized))
            .ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        var resolvedTarget = target!;
        await InvalidateCacheAsync(context, address, resolvedTarget).ConfigureAwait(false);
        context.Response.Headers.ETag = saved!.Etag;
        var payload = BuildResponse(resolvedTarget, address);
        return Results.Json(
            ApiResponse<LayerProtocolsResponse>.CreateSuccess(payload),
            LayerProtocolsJsonContext.Default.ApiResponseLayerProtocolsResponse);
    }

    private static async Task<(UpdateLayerProtocolsRequest? Request, IResult? Error)> ReadRequestAsync(HttpContext context)
    {
        try
        {
            var request = await JsonSerializer.DeserializeAsync(
                context.Request.Body,
                LayerProtocolsJsonContext.Default.UpdateLayerProtocolsRequest,
                context.RequestAborted).ConfigureAwait(false);
            return request?.DisabledProtocols is null
                ? (null, TypedResults.BadRequest(ApiResponse<object>.Failure("disabledProtocols is required.")))
                : (request, null);
        }
        catch (JsonException)
        {
            return (null, TypedResults.BadRequest(ApiResponse<object>.Failure("Request body must be valid JSON.")));
        }
    }

    private static ProtocolNormalizationResult NormalizeProtocols(IReadOnlyList<string> requested)
    {
        var result = new List<string>(requested.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in requested)
        {
            var canonical = ServiceProtocols.All.FirstOrDefault(
                item => string.Equals(item, raw?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (canonical is null)
            {
                return new ProtocolNormalizationResult([], raw ?? string.Empty);
            }

            if (seen.Add(canonical))
            {
                result.Add(canonical);
            }
        }

        return new ProtocolNormalizationResult(result.ToArray(), null);
    }

#if !HONUA_EXCLUDE_GEOSERVICES
    private static IResult? ValidateProtocolClash(
        HttpContext context,
        (MetadataV2GraphSnapshot Current, MetadataV2Graph Updated) graphs,
        ResolvedTarget target)
    {
        var candidate = new MetadataV2GraphSnapshot(graphs.Updated, graphs.Current.Etag, graphs.Current.LoadedAt);
        if (ServiceRelationshipIdRule.DescribeIntroducedProtocolClash(graphs.Current, candidate, target.ServiceIds) is { } clash)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, clash);
        }

        return null;
    }
#endif

    private static async Task<(MetadataV2GraphSnapshot? Saved, ResolvedTarget? Target, IResult? Error)> SaveOverrideAsync(
        HttpContext context,
        IMetadataV2GraphStore graphStore,
        (LayerAddress Address, string[] Disabled) change)
    {
        for (var attempt = 1; ; attempt++)
        {
            var snapshot = await graphStore.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
            var (target, error) = ResolveTarget(context, snapshot, change.Address);
            if (error is not null)
            {
                return (null, null, error);
            }

            var updated = ApplyDisabledProtocols(snapshot.Graph, target!, change.Disabled);
#if !HONUA_EXCLUDE_GEOSERVICES
            if (ValidateProtocolClash(context, (snapshot, updated), target!) is { } clashError)
            {
                return (null, null, clashError);
            }
#endif
            try
            {
                var saved = await graphStore.SaveAsync(updated, snapshot.Etag, context.RequestAborted)
                    .ConfigureAwait(false);
                var updatedTarget = target! with { DisabledProtocols = change.Disabled };
                return (saved, updatedTarget, null);
            }
            catch (MetadataV2GraphConcurrencyException) when (attempt < MaxMutationAttempts)
            {
                // Concurrent metadata write; re-read and retry against the fresh snapshot.
            }
            catch (MetadataV2GraphConcurrencyException)
            {
                return (null, null, MetadataConflictResult());
            }
        }
    }

    private static ProblemHttpResult MetadataConflictResult()
        => TypedResults.Problem(
            title: "Metadata conflict",
            detail: "Layer metadata changed concurrently. Reload and retry.",
            statusCode: StatusCodes.Status409Conflict);

    private static MetadataV2Graph ApplyDisabledProtocols(
        MetadataV2Graph graph,
        ResolvedTarget target,
        string[] disabled)
    {
        var publications = graph.Publications.ToArray();
        for (var i = 0; i < publications.Length; i++)
        {
            if (target.PublicationIds.Contains(publications[i].Metadata.Id))
            {
                publications[i] = publications[i] with { DisabledProtocols = disabled };
            }
        }

        return graph with { Publications = publications };
    }

    private static (ResolvedTarget? Target, IResult? Error) ResolveTarget(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        LayerAddress address)
    {
        var services = snapshot.Graph.Services
            .Where(service => string.Equals(service.Metadata.Name, address.ServiceName, StringComparison.OrdinalIgnoreCase)
                && ServiceResourceValidationHelpers.IsAdminServiceTenantVisible(context, service))
            .ToArray();
        if (services.Length == 0)
        {
            return (null, TypedResults.NotFound(ApiResponse<object>.Failure($"Service '{address.ServiceName}' not found.")));
        }

        var serviceIds = services.Select(static s => s.Metadata.Id).ToHashSet(StringComparer.Ordinal);
        var matching = snapshot.Graph.Publications
            .Where(pub => serviceIds.Contains(pub.ServiceId)
                && snapshot.IsRoutable(pub)
                && pub.LayerIndex == address.LayerIndex
                && IsTenantVisible(context, snapshot, pub.ResourceId))
            .ToArray();
        var storageLayerIds = matching
            .Select(pub => snapshot.ResolveStorageLayerId(pub, snapshot.ResolveResource(pub)))
            .Where(static id => id.HasValue)
            .Select(static id => id!.Value)
            .Distinct()
            .ToArray();
        return BuildResolvedTarget((services, serviceIds, matching, storageLayerIds), address);
    }

    private static (ResolvedTarget? Target, IResult? Error) BuildResolvedTarget(
        (MetadataV2Service[] Services, HashSet<string> ServiceIds, MetadataV2Layer[] Matching, int[] StorageLayerIds) match,
        LayerAddress address)
    {
        var resourceIds = match.Matching.Select(static p => p.ResourceId).Distinct(StringComparer.Ordinal).ToArray();
        if (resourceIds.Length == 0)
        {
            return (null, TypedResults.NotFound(ApiResponse<object>.Failure(
                $"Layer {address.LayerIndex} not found in service '{address.ServiceName}'.")));
        }

        if (resourceIds.Length > 1)
        {
            return (null, TypedResults.Problem(
                title: "Ambiguous service layer",
                detail: $"Layer {address.LayerIndex} in service '{address.ServiceName}' resolves to multiple resources.",
                statusCode: StatusCodes.Status409Conflict));
        }

        var publicationIds = match.Matching.Select(static p => p.Metadata.Id).ToHashSet(StringComparer.Ordinal);
        var serviceProtocols = match.Services
            .SelectMany(static s => s.Protocols)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var disabled = match.Matching
            .SelectMany(static p => p.DisabledProtocols)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return (new ResolvedTarget
        {
            Services = match.Services,
            ServiceIds = match.ServiceIds,
            PublicationIds = publicationIds,
            StorageLayerIds = match.StorageLayerIds,
            ServiceProtocols = serviceProtocols,
            DisabledProtocols = disabled,
        }, null);
    }

    private static bool IsTenantVisible(HttpContext context, MetadataV2GraphSnapshot snapshot, string resourceId)
        => snapshot.Index.ResourcesById.TryGetValue(resourceId, out var resource)
            && ServiceResourceValidationHelpers.IsAdminResourceTenantVisible(context, snapshot, resource);

    private static LayerProtocolsResponse BuildResponse(ResolvedTarget target, LayerAddress address)
    {
        var stubPublication = new MetadataV2Layer { DisabledProtocols = target.DisabledProtocols };
        var effective = target.ServiceProtocols
            .Where(protocol => target.Services.Any(
                service => ServiceProtocols.IsProtocolEnabled(service, stubPublication, protocol)))
            .ToArray();

        return new LayerProtocolsResponse
        {
            ServiceName = address.ServiceName,
            ServiceLayerIndex = address.LayerIndex,
            ServiceProtocols = target.ServiceProtocols,
            DisabledProtocols = target.DisabledProtocols,
            EffectiveProtocols = effective,
        };
    }

    private static async Task InvalidateCacheAsync(
        HttpContext context,
        LayerAddress address,
        ResolvedTarget target)
    {
        var invalidator = context.RequestServices.GetService<OutputCacheInvalidationService>();
        if (invalidator is null || target.ServiceIds.Count == 0)
        {
            return;
        }

        var layerIds = BuildInvalidatedLayerIds(address.LayerIndex, target.StorageLayerIds);
        await invalidator.InvalidateServiceCatalogAsync(
            address.ServiceName,
            layerIds,
            context.RequestAborted).ConfigureAwait(false);
    }

    private static int[] BuildInvalidatedLayerIds(int layerIndex, int[] storageLayerIds)
    {
        if (storageLayerIds.Length == 0)
        {
            return [layerIndex];
        }

        var ids = new HashSet<int>(storageLayerIds) { layerIndex };
        return [.. ids];
    }

    private readonly record struct LayerAddress(string ServiceName, int LayerIndex);

    private readonly record struct ProtocolNormalizationResult(string[] Normalized, string? InvalidName);

    private sealed record ResolvedTarget
    {
        public required MetadataV2Service[] Services { get; init; }
        public required HashSet<string> ServiceIds { get; init; }
        public required HashSet<string> PublicationIds { get; init; }
        public required int[] StorageLayerIds { get; init; }
        public required string[] ServiceProtocols { get; init; }
        public required string[] DisabledProtocols { get; init; }
    }
}

internal sealed record UpdateLayerProtocolsRequest
{
    public IReadOnlyList<string>? DisabledProtocols { get; init; }
}

internal sealed record LayerProtocolsResponse
{
    public required string ServiceName { get; init; }
    public required int ServiceLayerIndex { get; init; }
    public required string[] ServiceProtocols { get; init; }
    public required string[] DisabledProtocols { get; init; }
    public required string[] EffectiveProtocols { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(UpdateLayerProtocolsRequest))]
[JsonSerializable(typeof(LayerProtocolsResponse))]
[JsonSerializable(typeof(ApiResponse<LayerProtocolsResponse>))]
[JsonSerializable(typeof(ApiResponse<object>))]
internal sealed partial class LayerProtocolsJsonContext : JsonSerializerContext
{
}
