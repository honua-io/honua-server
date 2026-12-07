// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    private async Task<IReadOnlyList<PublishedLayerSummary>> HydrateSourceGovernanceAsync(
        List<PublishedLayerSummary> layers,
        string serviceName,
        LayerStorageScope? storageScope, CancellationToken cancellationToken)
    {
        if (layers.Count == 0)
        {
            return layers;
        }

        var (graph, _) = await LoadCurrentOrEmptyGraphAsync(cancellationToken).ConfigureAwait(false);
        var metadataByLayerId = IndexSourceGovernanceByStorageLayer(graph, serviceName, storageScope);
        var indexByLayerId = IndexServiceLayerIndicesByStorageLayer(graph, serviceName, storageScope);
        return layers
            .Select(layer =>
            {
                var serviceLayerIndex = indexByLayerId.TryGetValue(layer.StorageLayerId, out var idx) ? idx : layer.ServiceLayerIndex;
                return metadataByLayerId.TryGetValue(layer.StorageLayerId, out var metadata)
                    ? HydrateSourceGovernance(layer, metadata, serviceLayerIndex)
                    : layer;
            })
            .ToArray();
    }

    internal static PublishedLayerSummary HydrateSourceGovernance(
        PublishedLayerSummary layer,
        MetadataV2Graph graph,
        string serviceName, LayerStorageScope? storageScope = null)
    {
        var metadataByLayerId = IndexSourceGovernanceByStorageLayer(graph, serviceName, storageScope);
        var indexByLayerId = IndexServiceLayerIndicesByStorageLayer(graph, serviceName, storageScope);
        var serviceLayerIndex = indexByLayerId.TryGetValue(layer.StorageLayerId, out var idx) ? idx : layer.ServiceLayerIndex;
        return metadataByLayerId.TryGetValue(layer.StorageLayerId, out var metadata)
            ? HydrateSourceGovernance(layer, metadata, serviceLayerIndex)
            : layer;
    }

    private static Dictionary<int, int?> IndexServiceLayerIndicesByStorageLayer(
        MetadataV2Graph graph,
        string serviceName,
        LayerStorageScope? storageScope)
    {
        var service = ResolveUniquePublishedFeatureService(graph, serviceName, layerId: null);
        if (service is null)
        {
            return new Dictionary<int, int?>();
        }

        var snapshot = new MetadataV2GraphSnapshot(graph, "\"service-layer-index\"", DateTimeOffset.UtcNow);
        var result = new Dictionary<int, int?>();
        foreach (var publication in graph.Publications.Where(publication =>
                     string.Equals(publication.ServiceId, service.Metadata.Id, StringComparison.Ordinal) &&
                     publication.PublicationType == MetadataV2LayerType.EsriFeatureLayer)
                 .OrderByDescending(snapshot.IsRoutable))
        {
            var binding = snapshot.ResolveStorageBinding(publication);
            if (binding?.StorageLayerId is { } layerId && BindingMatchesStorageScope(binding, storageScope))
            {
                result.TryAdd(layerId, publication.LayerIndex);
            }
        }

        return result;
    }

    internal static IReadOnlyDictionary<int, MetadataV2ObjectMetadata> IndexSourceGovernanceByStorageLayer(
        MetadataV2Graph graph,
        string serviceName, LayerStorageScope? storageScope = null)
    {
        var service = ResolveUniquePublishedFeatureService(graph, serviceName, layerId: null);
        if (service is null)
        {
            return new Dictionary<int, MetadataV2ObjectMetadata>();
        }

        var snapshot = new MetadataV2GraphSnapshot(graph, "\"source-governance\"", DateTimeOffset.UtcNow);
        var metadataByLayerId = new Dictionary<int, MetadataV2ObjectMetadata>();
        foreach (var publication in graph.Publications.Where(publication =>
                     string.Equals(publication.ServiceId, service.Metadata.Id, StringComparison.Ordinal) &&
                     publication.PublicationType == MetadataV2LayerType.EsriFeatureLayer)
                 .OrderByDescending(snapshot.IsRoutable)
                 .ThenByDescending(publication =>
                     publication.Status.Lifecycle != MetadataV2LifecycleStatus.Retired &&
                     snapshot.Index.ResourcesById.TryGetValue(publication.ResourceId, out var resource) &&
                     resource.Status.Lifecycle != MetadataV2LifecycleStatus.Retired)
                 .ThenByDescending(publication =>
                     publication.Status.Lifecycle == MetadataV2LifecycleStatus.Active &&
                     snapshot.Index.ResourcesById.TryGetValue(publication.ResourceId, out var resource) &&
                     resource.Status.Lifecycle == MetadataV2LifecycleStatus.Active))
        {
            var resource = snapshot.ResolveResource(publication);
            var binding = snapshot.ResolveStorageBinding(publication);
            if (resource is null || binding?.StorageLayerId is not { } layerId || !BindingMatchesStorageScope(binding, storageScope))
            {
                continue;
            }

            if (!metadataByLayerId.ContainsKey(layerId))
            {
                metadataByLayerId.Add(layerId, resource.Metadata);
            }
        }

        return metadataByLayerId;
    }

    private async Task<PublishedLayerSummary?> HydrateSourceGovernanceAsync(
        PublishedLayerSummary? layer,
        string serviceName,
        LayerStorageScope? storageScope, CancellationToken cancellationToken)
    {
        if (layer is null)
        {
            return null;
        }

        var hydrated = await HydrateSourceGovernanceAsync([layer], serviceName, storageScope, cancellationToken).ConfigureAwait(false);
        return hydrated[0];
    }

    private static PublishedLayerSummary HydrateSourceGovernance(
        PublishedLayerSummary layer,
        MetadataV2ObjectMetadata metadata,
        int? serviceLayerIndex = null)
        => new()
        {
            StorageLayerId = layer.StorageLayerId,
            ServiceLayerIndex = serviceLayerIndex ?? layer.ServiceLayerIndex,
            LayerName = layer.LayerName,
            Description = layer.Description,
            Schema = layer.Schema,
            Table = layer.Table,
            GeometryType = layer.GeometryType,
            Srid = layer.Srid,
            PrimaryKey = layer.PrimaryKey,
            FieldCount = layer.FieldCount,
            Enabled = layer.Enabled,
            ServiceName = layer.ServiceName,
            Extent = layer.Extent,
            License = metadata.License,
            Attribution = metadata.Attribution,
            Publisher = metadata.Publisher,
            LicenseUrl = FindCanonicalGovernanceLink(metadata, "license"),
            SourceUrl = FindCanonicalGovernanceLink(metadata, "describedby")
        };

    internal static string? FindCanonicalGovernanceLink(MetadataV2ObjectMetadata metadata, string relation)
    {
        var relationLinks = metadata.Links
            .Where(link => string.Equals(link.Rel, relation, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return relationLinks.FirstOrDefault(link =>
                   string.Equals(
                       link.ManagedBy,
                       LayerSourceGovernance.LinkManager,
                       StringComparison.Ordinal))?.Href ??
               relationLinks.FirstOrDefault()?.Href;
    }
}
