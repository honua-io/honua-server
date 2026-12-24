// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.MapServer;

// The layers a MapServer caller may see: refused layers left out, relationships only to layers listed for the caller.
internal static partial class MapServerEndpoints
{
    // The layer as this caller may see it: masked fields hidden, relationships only to layers this service lists for the caller.
    private static async Task<MetadataV2Object> ResolveCallerLayerSchemaAsync(
        HttpContext context,
        CallerLayerScope layer,
        CancellationToken cancellationToken)
    {
        var masked = await GeoServicesWithheldFields.HideMaskedFieldsAsync(
            context, layer.Resource, cancellationToken).ConfigureAwait(false);
        return masked.Relationships.Count == 0
            ? masked
            : masked with { Relationships = [.. masked.Relationships.Where(relationship => layer.ReadableLayerIds.ContainsKey(relationship.RelatedResourceId))] };
    }

    // A layer refused to the caller is left out of listings; requesting it directly still answers 403.
    private static async Task<MapServerMetadataLayerDescriptor[]> WithoutRefusedLayersAsync(
        HttpContext context,
        IEnumerable<MapServerMetadataLayerDescriptor> layers,
        CancellationToken cancellationToken)
    {
        var listed = new List<MapServerMetadataLayerDescriptor>();
        foreach (var layer in layers)
        {
            if (await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(context, layer.Resource, cancellationToken)
                    .ConfigureAwait(false) is not null)
            {
                listed.Add(layer);
            }
        }

        return [.. listed];
    }

    // A relationship names its related layer by the ID MapServer serves that layer at, not the one FeatureServer would pick.
    private static LayerRelationshipInfo[] MapServerRelationships(
        MetadataV2Object schemaResource, IReadOnlyDictionary<string, int> readableLayerIds)
        => FeatureServerEndpoints.BuildRelationshipResponseV2(schemaResource, readableLayerIds);

    private static async Task<IReadOnlyDictionary<string, int>> ResolveReadableLayerIdsAsync(
        HttpContext context,
        MapServerPublicationSelection selection,
        CancellationToken cancellationToken)
    {
        var (readable, _) = await AccessPolicyHelpers.FilterAccessibleResourcesAsync(
            context, selection.Layers, static layer => layer.Resource, selection.Service,
            AuthorizationOperation.Metadata, cancellationToken).ConfigureAwait(false);
        return ReadableLayerIds(readable);
    }

    // A related records query reads through the same choice: the primary layer, then the lowest ID.
    private static Dictionary<string, int> ReadableLayerIds(IEnumerable<MapServerMetadataLayerDescriptor> layers)
        => layers
            .GroupBy(static layer => layer.Resource.Metadata.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group
                .OrderByDescending(static layer => layer.Publication.IsPrimary)
                .ThenBy(static layer => layer.PublicLayerId)
                .First().PublicLayerId, StringComparer.OrdinalIgnoreCase);

    private readonly record struct CallerLayerScope(MetadataV2Object Resource, IReadOnlyDictionary<string, int> ReadableLayerIds);
}
