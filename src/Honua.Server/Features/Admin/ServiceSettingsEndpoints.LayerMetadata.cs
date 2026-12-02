// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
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
        var target = ResolveFeatureLayerTarget(snapshot, serviceName, serviceLayerIndex);
        if (target.Error is not null)
            return target.Error;
        var resource = target.Resource!;
        context.Response.Headers.ETag = snapshot.Etag;
        return Results.Json(
            ApiResponse<LayerMetadataResponse>.CreateSuccess(
                BuildLayerMetadataResponse(serviceLayerIndex, resource, target.Service, target.Publication)),
            ServiceSettingsJsonContext.Default.ApiResponseLayerMetadataResponse);
    }

    private sealed record FeatureLayerTarget(
        MetadataV2Object? Resource,
        MetadataV2Service? Service,
        MetadataV2Layer? Publication,
        IResult? Error);

    private static FeatureLayerTarget ResolveFeatureLayerTarget(MetadataV2GraphSnapshot snapshot, string serviceName, int serviceLayerIndex)
    {
        if (!TryResolveServicesByName(snapshot, serviceName, out var services))
            return new(null, null, null, TypedResults.NotFound(ApiResponse<object>.Failure($"Service '{serviceName}' not found.")));
        var serviceIds = FindFeatureServiceIds(snapshot.Graph, services);
        if (serviceIds.Count == 0)
            return new(null, null, null, TypedResults.Problem(title: "FeatureServer service not found",
                detail: $"Service '{serviceName}' does not resolve to a FeatureServer service.", statusCode: 409));
        var publications = FindLayerMetadataPublications(snapshot, serviceIds, serviceLayerIndex);
        var resourceIds = publications.Select(publication => publication.ResourceId).Distinct(StringComparer.Ordinal).ToArray();
        if (resourceIds.Length > 1)
            return new(null, null, null, TypedResults.Problem(title: "Ambiguous FeatureServer layer",
                detail: $"Layer {serviceLayerIndex} in service '{serviceName}' resolves to multiple resources.", statusCode: 409));
        if (resourceIds.Length == 1 && snapshot.Index.ResourcesById.TryGetValue(resourceIds[0], out var resource))
        {
            var publication = publications[0];
            var service = services.FirstOrDefault(candidate =>
                string.Equals(candidate.Metadata.Id, publication.ServiceId, StringComparison.Ordinal));
            return new(resource, service, publication, null);
        }

        return new(null, null, null, TypedResults.NotFound(ApiResponse<object>.Failure($"Layer {serviceLayerIndex} not found in service '{serviceName}'.")));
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

    private static string[] FindLayerMetadataResourceIds(MetadataV2GraphSnapshot snapshot,
        HashSet<string> serviceIds, int serviceLayerIndex) =>
        FindLayerMetadataPublications(snapshot, serviceIds, serviceLayerIndex)
            .Select(publication => publication.ResourceId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
}
