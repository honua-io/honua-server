// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    // DeletedLayerIds lose their storage binding everywhere; ServiceName, when set, also loses the
    // service and every publication in it, including those of layers it shared.
    internal sealed record LayerDeletionScope(IReadOnlySet<int> DeletedLayerIds, LayerStorageScope StorageScope)
    {
        public string? ServiceName { get; init; }
    }

    internal sealed record LayerDeletionGraphPlan(
        IReadOnlySet<string> BindingIds,
        IReadOnlySet<string> ResourceIds,
        IReadOnlyList<MetadataV2Layer> Publications)
    {
        // The deleted service, for a service delete.
        public MetadataV2Service? Service { get; init; }

        // Every service a deleted publication belonged to.
        public IReadOnlyList<MetadataV2Service> AffectedServices { get; init; } = [];
    }

    internal static LayerDeletionGraphPlan PlanLayerDeletionGraph(MetadataV2Graph graph, LayerDeletionScope scope)
    {
        var bindingIds = graph.StorageBindings
            .Where(binding => binding.StorageLayerId is { } id && scope.DeletedLayerIds.Contains(id)
                && BindingMatchesStorageScope(binding, scope.StorageScope))
            .Select(binding => binding.Metadata.Id)
            .ToHashSet(StringComparer.Ordinal);
        var resourceIds = graph.StorageBindings
            .GroupBy(binding => binding.ResourceId, StringComparer.Ordinal)
            .Where(group => group.All(binding => bindingIds.Contains(binding.Metadata.Id)))
            .Select(group => group.Key)
            .Concat(FindOrphanedMirroredStyleIds(graph, scope.DeletedLayerIds, bindingIds))
            .ToHashSet(StringComparer.Ordinal);
        var service = scope.ServiceName is { } serviceName ? FindService(graph, serviceName) : null;
        var resourcesById = graph.Resources.ToDictionary(resource => resource.Metadata.Id, StringComparer.Ordinal);
        var publications = graph.Publications.Where(publication =>
                (service is not null && string.Equals(publication.ServiceId, service.Metadata.Id, StringComparison.Ordinal))
                || resourceIds.Contains(publication.ResourceId)
                || EffectiveBindingId(publication, resourcesById) is { } bindingId && bindingIds.Contains(bindingId))
            .ToArray();
        var affectedServiceIds = publications.Select(publication => publication.ServiceId).OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        return new LayerDeletionGraphPlan(bindingIds, resourceIds, publications)
        {
            Service = service,
            AffectedServices = graph.Services.Where(candidate => affectedServiceIds.Contains(candidate.Metadata.Id)).ToArray()
        };
    }

    // A layer the graph binds only to other connections is not this connection's to delete.
    internal static bool IsBoundOutsideStorageScope(
        MetadataV2Graph graph,
        IReadOnlySet<int> layerIds,
        LayerStorageScope storageScope)
        => graph.StorageBindings
            .Where(binding => binding.StorageLayerId is { } id && layerIds.Contains(id))
            .GroupBy(binding => binding.StorageLayerId!.Value)
            .Any(group => !group.Any(binding => BindingMatchesStorageScope(binding, storageScope)));

    internal static MetadataV2Graph BuildLayerDeletionMetadataV2Graph(
        MetadataV2Graph graph,
        LayerDeletionGraphPlan plan,
        DateTimeOffset now)
    {
        var publicationIds = plan.Publications.Select(publication => publication.Metadata.Id).ToHashSet(StringComparer.Ordinal);
        return graph with
        {
            Revision = Math.Max(graph.Revision + 1, 1),
            GeneratedAt = now,
            Services = graph.Services
                .Where(service => plan.Service is null || service.Metadata.Id != plan.Service.Metadata.Id)
                .Select(service => service.PublicationIds.Any(publicationIds.Contains)
                    ? service with { PublicationIds = service.PublicationIds.Where(id => !publicationIds.Contains(id)).ToArray() }
                    : service)
                .Select(service => WithLayerIndexHighWater(service, HighestRemovedLayerIndex(plan, service.Metadata.Id)))
                .ToArray(),
            Publications = graph.Publications
                .Where(publication => !publicationIds.Contains(publication.Metadata.Id))
                .ToArray(),
            StorageBindings = graph.StorageBindings
                .Where(binding => !plan.BindingIds.Contains(binding.Metadata.Id))
                .ToArray(),
            Resources = graph.Resources
                .Where(resource => !plan.ResourceIds.Contains(resource.Metadata.Id))
                .Select(resource => WithoutDeletedTargets(resource, plan))
                .ToArray(),
        };
    }

    private static int? HighestRemovedLayerIndex(LayerDeletionGraphPlan plan, string serviceId)
        => plan.Publications
            .Where(publication => string.Equals(publication.ServiceId, serviceId, StringComparison.Ordinal))
            .Max(static publication => publication.LayerIndex);

    // Relationships from resources that stay, pointing at a resource that goes.
    internal static IReadOnlyList<LayerReference> FindRemainingRelationshipReferences(
        MetadataV2Graph graph,
        LayerDeletionGraphPlan plan)
        => graph.Resources
            .Where(resource => !plan.ResourceIds.Contains(resource.Metadata.Id))
            .SelectMany(resource => resource.Relationships
                .Where(relationship => plan.ResourceIds.Contains(relationship.RelatedResourceId))
                .Select(relationship => new LayerReference
                {
                    Kind = "relationship",
                    Id = relationship.Id,
                    Name = $"{resource.Metadata.Name}/{relationship.Name}"
                }))
            .ToArray();

    // The Studio identities of every publication that goes. A service whose only layer goes is
    // also reachable through its bare service id.
    internal static StudioSourceReferenceQuery BuildStudioReferenceQuery(MetadataV2Graph graph, LayerDeletionGraphPlan plan)
    {
        var sourceIds = new HashSet<string>(StringComparer.Ordinal);
        var locators = new List<StudioSourceLocator>();
        foreach (var publication in plan.Publications)
        {
            if (publication.ServiceId is not { } serviceId || publication.LayerIndex is not { } layerIndex)
            {
                continue;
            }

            locators.Add(new StudioSourceLocator(serviceId, layerIndex));
            if (StudioCatalogSourceIdentity.TryCreate(serviceId, layerIndex, out var sourceId))
            {
                sourceIds.Add(sourceId);
            }
        }

        foreach (var serviceId in locators.Select(locator => locator.ServiceId).Distinct(StringComparer.Ordinal))
        {
            var serviceLayerIndexes = graph.Publications
                .Where(publication => string.Equals(publication.ServiceId, serviceId, StringComparison.Ordinal))
                .Select(publication => publication.LayerIndex)
                .OfType<int>()
                .Distinct()
                .ToArray();
            if (serviceLayerIndexes.All(index => locators.Contains(new StudioSourceLocator(serviceId, index))))
            {
                sourceIds.Add(serviceId);
            }
        }

        return new StudioSourceReferenceQuery { SourceIds = sourceIds, Locators = locators.Distinct().ToArray() };
    }

    private const string MirroredStyleObjectIdPrefix = "style-style-layer-";

    private static IEnumerable<string> FindOrphanedMirroredStyleIds(
        MetadataV2Graph graph,
        IReadOnlySet<int> deletedLayerIds,
        HashSet<string> deletedBindingIds)
    {
        if (deletedLayerIds.Count == 0)
        {
            return [];
        }

        var candidateStyleIds = deletedLayerIds
            .Select(id => FormattableString.Invariant($"{MirroredStyleObjectIdPrefix}{id}"))
            .ToHashSet(StringComparer.Ordinal);
        var retainedStyleIds = graph.Resources
            .Where(obj => obj.Type != MetadataV2ObjectType.Style
                && !deletedBindingIds.Contains(obj.PrimaryStorageBindingId ?? string.Empty))
            .SelectMany(obj => obj.StyleObjectIds)
            .ToHashSet(StringComparer.Ordinal);

        return graph.Resources
            .Where(obj => obj.Type == MetadataV2ObjectType.Style
                && candidateStyleIds.Contains(obj.Metadata.Id)
                && !retainedStyleIds.Contains(obj.Metadata.Id))
            .Select(obj => obj.Metadata.Id)
            .ToArray();
    }

    private static MetadataV2Service? FindService(MetadataV2Graph graph, string serviceName)
        => graph.Services.FirstOrDefault(service =>
               string.Equals(service.Metadata.Id, serviceName, StringComparison.Ordinal))
           ?? graph.Services.FirstOrDefault(service =>
               string.Equals(service.Metadata.Name, serviceName, StringComparison.OrdinalIgnoreCase));

    private static string? EffectiveBindingId(
        MetadataV2Layer publication,
        Dictionary<string, MetadataV2Object> resourcesById)
        => publication.StorageBindingId
           ?? (resourcesById.TryGetValue(publication.ResourceId, out var resource) ? resource.PrimaryStorageBindingId : null);

    private static MetadataV2Object WithoutDeletedTargets(MetadataV2Object resource, LayerDeletionGraphPlan plan)
    {
        var bindingIds = resource.StorageBindingIds.Where(id => !plan.BindingIds.Contains(id)).ToArray();
        var relationships = resource.Relationships
            .Where(relationship => !plan.ResourceIds.Contains(relationship.RelatedResourceId))
            .ToArray();
        if (bindingIds.Length == resource.StorageBindingIds.Count && relationships.Length == resource.Relationships.Count)
        {
            return resource;
        }

        var primary = resource.PrimaryStorageBindingId is { } current && !plan.BindingIds.Contains(current)
            ? current
            : bindingIds.FirstOrDefault();
        return resource with
        {
            StorageBindingIds = bindingIds,
            PrimaryStorageBindingId = primary,
            Relationships = relationships
        };
    }
}
