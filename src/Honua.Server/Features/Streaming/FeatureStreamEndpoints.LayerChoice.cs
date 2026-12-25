// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Validation;

namespace Honua.Server.Features.Streaming;

internal static partial class FeatureStreamEndpoints
{
    // A client numbers the layers of a service as the service does. The number can also be the storage layer number of
    // another dataset, which counts only when the service has no layer with that number.
    internal static StreamLayerDescriptor? ResolveRequestedStreamLayer(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service? service,
        int layerId)
        => (service is null
                ? null
                : ResolveServiceStreamLayers(snapshot, service)
                    .Where(layer => layer.PublicLayerId == layerId)
                    .OrderByDescending(static layer => layer.Publication!.IsPrimary)
                    .FirstOrDefault())
            ?? ResolveStreamLayer(snapshot, service, layerId);

    internal static StreamLayerDescriptor? ResolveStreamLayer(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service? service,
        int layerId)
    {
        var layers = service is null
            ? ResolveAllStreamLayers(snapshot)
            : ResolveServiceStreamLayers(snapshot, service);

        foreach (var layer in layers
            .Where(layer => layer.LayerId == layerId || layer.PublicLayerId == layerId)
            .OrderByDescending(layer => layer.LayerId == layerId)
            .ThenByDescending(layer => layer.PublicLayerId == layerId)
            .ThenByDescending(layer => layer.Publication?.IsPrimary ?? false)
            .ThenBy(layer => layer.Service?.Metadata.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            return layer;
        }

        return null;
    }

    internal sealed record StreamLayerRequest(MetadataV2GraphSnapshot Snapshot, MetadataV2Service? Service, int LayerId);

    // Only a layer number within a named service says which layer is meant. A storage layer number is shared by every layer
    // of its dataset. When those show different rows it means the primary one.
    internal static async Task<(StreamLayerDescriptor? Layer, string? NotNamed)> ChooseStreamLayerAsync(
        HttpContext context,
        StreamLayerRequest request,
        CancellationToken cancellationToken)
    {
        var (snapshot, service, layerId) = request;
        var layer = ResolveRequestedStreamLayer(snapshot, service, layerId);
        if (layer?.Publication is null || (service is not null && layer.PublicLayerId == layerId))
        {
            return (layer, null);
        }

        MetadataV2Layer[] numbered =
        [
            .. snapshot.Index.PublicationsByResource[layer.Resource.Metadata.Id]
                .Where(candidate => service is null || candidate.ServiceId == service.Metadata.Id),
        ];
        var number = SharedLayerName.SharedBy(snapshot, numbered);
        var meant = number.MeantAmong(numbered.Where(snapshot.IsRoutable));
        if (meant.Count == 0)
        {
            return (null, null);
        }

        var readable = await LayerValidationHelpers.FindReadableLayersAsync(context, new(snapshot, meant), cancellationToken).ConfigureAwait(false);
        if (number.IsUndecidedFor(readable))
        {
            return (layer, service is null
                ? $"Layer {layerId} is published as layers with different filters. Name a service and one of its layer numbers."
                : $"Layer {layerId} is published as layers with different filters. Use the number of one layer of service '{service.Metadata.Name}'.");
        }

        var chosen = readable.Count > 0 ? readable : meant;
        return chosen.Contains(layer.Publication)
            ? (layer, null)
            : (CreateStreamLayer(snapshot, chosen[0], snapshot.Index.ServicesById.GetValueOrDefault(chosen[0].ServiceId)), null);
    }
}
