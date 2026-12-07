// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Features.Admin;

internal static partial class ServiceSettingsEndpoints
{
    private static async Task<IResult> HandleGetLayerMetadata(string serviceName, int serviceLayerIndex, HttpContext context)
    {
        var provider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var store = context.RequestServices.GetService<IMetadataV2GraphStore>();
        var snapshot = await GetSnapshotForServiceAsync(provider, store, serviceName, context.RequestAborted)
            .ConfigureAwait(false);
        var target = ResolveFeatureLayerTarget(context, snapshot, new(serviceName, serviceLayerIndex));
        if (target.Error is { } refusal)
            return refusal;
        context.Response.Headers.ETag = snapshot.Etag;
        return Results.Json(ApiResponse<LayerMetadataResponse>.CreateSuccess(BuildLayerMetadataResponse(serviceLayerIndex, target)),
            ServiceSettingsJsonContext.Default.ApiResponseLayerMetadataResponse);
    }

    internal sealed record FeatureLayerTarget
    {
        public MetadataV2Object? Resource { get; init; }

        public MetadataV2Service? Service { get; init; }

        public MetadataV2Layer? Publication { get; init; }

        public int? StorageLayerId { get; init; }

        public IResult? Error { get; init; }
    }

    // Layers outside the caller's tenant are left out before the ambiguity check, so they answer as missing.
    internal readonly record struct ServiceLayerAddress(string ServiceName, int ServiceLayerIndex);

    internal static FeatureLayerTarget ResolveFeatureLayerTarget(HttpContext context, MetadataV2GraphSnapshot snapshot, ServiceLayerAddress address)
    {
        var (serviceName, serviceLayerIndex) = address;
        if (!TryResolveServicesByName(snapshot, serviceName, out var services))
            return new() { Error = TypedResults.NotFound(ApiResponse<object>.Failure($"Service '{serviceName}' not found.")) };
        var serviceIds = FindFeatureServiceIds(snapshot.Graph, services);
        if (serviceIds.Count == 0)
            return new()
            {
                Error = TypedResults.Problem(title: "FeatureServer service not found",
                    detail: $"Service '{serviceName}' does not resolve to a FeatureServer service.", statusCode: 409)
            };
        var publications = FindLayerMetadataPublications(snapshot, serviceIds, serviceLayerIndex)
            .Where(publication => IsTenantVisibleResource(context, snapshot, publication.ResourceId))
            .ToArray();
        var resourceIds = publications.Select(publication => publication.ResourceId).Distinct(StringComparer.Ordinal).ToArray();
        if (resourceIds.Length > 1)
            return new()
            {
                Error = TypedResults.Problem(title: "Ambiguous FeatureServer layer",
                    detail: $"Layer {serviceLayerIndex} in service '{serviceName}' resolves to multiple resources.", statusCode: 409)
            };
        if (resourceIds.Length == 1 && snapshot.Index.ResourcesById.TryGetValue(resourceIds[0], out var resource))
        {
            var publication = publications[0];
            var service = services.FirstOrDefault(candidate =>
                string.Equals(candidate.Metadata.Id, publication.ServiceId, StringComparison.Ordinal));
            return new()
            {
                Resource = resource,
                Service = service,
                Publication = publication,
                StorageLayerId = snapshot.ResolveStorageLayerId(publication, resource),
            };
        }

        return new() { Error = TypedResults.NotFound(ApiResponse<object>.Failure($"Layer {serviceLayerIndex} not found in service '{serviceName}'.")) };
    }

    private static HashSet<string> FindFeatureServiceIds(MetadataV2Graph graph, IEnumerable<MetadataV2Service> services) =>
        services.Where(service => ServiceProtocols.IsProtocolEnabled(service, ServiceProtocols.FeatureServer) &&
                IsFeatureServerService(graph, service))
            .Select(service => service.Metadata.Id).ToHashSet(StringComparer.Ordinal);

    private static MetadataV2Layer[] FindLayerMetadataPublications(MetadataV2GraphSnapshot snapshot,
        HashSet<string> serviceIds, int serviceLayerIndex) => snapshot.Graph.Publications
        .Where(publication => serviceIds.Contains(publication.ServiceId) &&
            publication.PublicationType == MetadataV2LayerType.EsriFeatureLayer &&
            snapshot.IsRoutable(publication) && publication.LayerIndex == serviceLayerIndex)
        .ToArray();

    private static bool IsTenantVisibleResource(HttpContext context, MetadataV2GraphSnapshot snapshot, string resourceId)
        => snapshot.Index.ResourcesById.TryGetValue(resourceId, out var resource) &&
            ServiceResourceValidationHelpers.IsAdminResourceTenantVisible(context, snapshot, resource);

    // Edit capabilities come from the service and publication; attachment support from the resource.
    private static LayerMetadataEditingPolicyResponse BuildEditingPolicy(FeatureLayerTarget target)
    {
        bool Supports(string capability) => target is { Service: { } service, Publication: { } publication }
            && MetadataV2EditCapabilities.Supports(service, publication, capability);
        var resource = target.Resource!;
        var allowCreate = Supports(MetadataV2EditCapabilities.Create);
        var allowUpdate = Supports(MetadataV2EditCapabilities.Update);
        var allowDelete = Supports(MetadataV2EditCapabilities.Delete);
        return new LayerMetadataEditingPolicyResponse
        {
            AllowCreate = allowCreate,
            AllowUpdate = allowUpdate,
            AllowDelete = allowDelete,
            SupportsAttachments = MetadataV2EditingConfiguration.SupportsAttachments(resource),
            GlobalIdField = resource.Editing?.GlobalIdField,
            CanModify = resource.Editing?.CanModify ?? (allowCreate || allowUpdate || allowDelete)
        };
    }

    private static LayerMetadataDisplayResponse BuildDisplayResponse(MetadataV2ObjectDisplay display) => new()
    {
        MinScale = display.MinScale,
        MaxScale = display.MaxScale,
        DefaultVisibility = display.DefaultVisibility,
        DisplayField = display.DisplayField,
        Queryable = display.Queryable,
        HasZ = display.HasZ,
        HasM = display.HasM
    };

    private static string[] FindLayerMetadataResourceIds(MetadataV2GraphSnapshot snapshot,
        HashSet<string> serviceIds, int serviceLayerIndex) =>
        FindLayerMetadataPublications(snapshot, serviceIds, serviceLayerIndex)
            .Select(publication => publication.ResourceId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
}
