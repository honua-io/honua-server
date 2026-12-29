// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Metadata.Services;

public sealed partial class PublicCatalogQueryService
{
    private sealed record ProjectedServiceEntry(
        PublicCatalogItem ServiceItem,
        IReadOnlyList<PublicCatalogItem> LayerItems);

    private sealed record ProjectedLayerEntry(
        PublicCatalogLayerSummary Summary,
        PublicCatalogItem Item);

    private sealed record LayerProjectionContext
    {
        public required MetadataV2GraphSnapshot Snapshot { get; init; }
        public required MetadataV2Service Service { get; init; }
        public string? FolderPath { get; init; }
        public required ServiceProtocolLinkContext LinkContext { get; init; }
    }

    private sealed record ServiceProjectionInput
    {
        public required MetadataV2GraphSnapshot Snapshot { get; init; }
        public required PublishedMetadataService Published { get; init; }
        public string? FolderPath { get; init; }
        public required IReadOnlyList<string> Protocols { get; init; }
        public required IReadOnlyList<PublicCatalogProtocolLink> ProtocolLinks { get; init; }
        public required IReadOnlyList<PublicCatalogLayerSummary> Layers { get; init; }
    }

    private sealed record LayerProjectionFields
    {
        public required MetadataV2Layer Publication { get; init; }
        public required MetadataV2Object Resource { get; init; }
        public required string Title { get; init; }
        public required string Description { get; init; }
        public required string Owner { get; init; }
        public required string Access { get; init; }
        public string? GeometryType { get; init; }
        public required List<string> Tags { get; init; }
        public PublicCatalogBbox? Extent { get; init; }
        public PublicCatalogTemporalRange? Temporal { get; init; }
        public required IReadOnlyList<string> Protocols { get; init; }
        public required IReadOnlyList<PublicCatalogProtocolLink> Links { get; init; }
    }

    private List<PublicCatalogItem> ProjectVisibleCatalog(PublicCatalogSearchRequest request)
    {
        var items = new List<PublicCatalogItem>();
        var servicesByFolder = new Dictionary<string, List<PublicCatalogItem>>(StringComparer.Ordinal);

        foreach (var service in request.Snapshot.Graph.Services)
        {
            if (!MetadataV2TenantVisibility.IsVisibleToTenant(service.Metadata.Tenant, request.TenantId))
            {
                continue;
            }

            var entry = ProjectServiceEntry(request, service);
            if (entry is null)
            {
                continue;
            }

            items.Add(entry.ServiceItem);
            items.AddRange(entry.LayerItems);
            TrackFolderService(servicesByFolder, entry.ServiceItem);
        }

        AppendVisibleFolders(request, servicesByFolder, items);
        return items;
    }

    private ProjectedServiceEntry? ProjectServiceEntry(
        PublicCatalogSearchRequest request,
        MetadataV2Service service)
    {
        var published = projection.ProjectService(
            new PublishedMetadataRequest(request.Snapshot, request.Principal, request.BaseUrl),
            service);
        if (published is null)
        {
            return null;
        }

        var visiblePublications = published.Publications
            .Where(pub => IsTenantVisiblePublication(request, pub, service))
            .ToArray();
        if (published.Publications.Count > 0 && visiblePublications.Length == 0)
        {
            return null;
        }

        return BuildProjectedServiceEntry(request, published, visiblePublications);
    }

    private ProjectedServiceEntry BuildProjectedServiceEntry(
        PublicCatalogSearchRequest request,
        PublishedMetadataService published,
        MetadataV2Layer[] visiblePublications)
    {
        var service = published.Service;
        var linkContext = new ServiceProtocolLinkContext(request.Snapshot, service, request.BaseUrl)
        {
            EnabledServerProtocols = request.EnabledServerProtocols,
        };
        var folderPath = ServiceProtocolLinkBuilder.ResolveFolderName(request.Snapshot.Graph, service.FolderId);
        var layerEntries = ProjectLayers(
            new LayerProjectionContext
            {
                Snapshot = request.Snapshot,
                Service = service,
                FolderPath = folderPath,
                LinkContext = linkContext,
            },
            visiblePublications);
        var effectiveProtocols = ServiceProtocolLinkBuilder.ResolveEffectiveServiceProtocols(
            linkContext, visiblePublications);
        var serviceItem = BuildServiceItem(new ServiceProjectionInput
        {
            Snapshot = request.Snapshot,
            Published = published,
            FolderPath = folderPath,
            Protocols = effectiveProtocols,
            ProtocolLinks = ServiceProtocolLinkBuilder.BuildServiceLinks(linkContext, effectiveProtocols),
            Layers = layerEntries.Select(static e => e.Summary).ToArray(),
        });

        return new ProjectedServiceEntry(serviceItem, layerEntries.Select(static e => e.Item).ToArray());
    }

    private List<ProjectedLayerEntry> ProjectLayers(
        LayerProjectionContext context,
        MetadataV2Layer[] publications)
    {
        var entries = new List<ProjectedLayerEntry>(publications.Length);
        foreach (var pub in publications)
        {
            var resource = context.Snapshot.ResolveResource(pub);
            if (resource is not null)
            {
                entries.Add(BuildLayerEntry(context, pub, resource));
            }
        }

        return entries;
    }

    private ProjectedLayerEntry BuildLayerEntry(
        LayerProjectionContext context,
        MetadataV2Layer pub,
        MetadataV2Object resource)
    {
        var fields = ResolveLayerFields(context, pub, resource);
        return new ProjectedLayerEntry(
            BuildLayerSummary(fields),
            BuildLayerItem(context, fields));
    }

    private LayerProjectionFields ResolveLayerFields(
        LayerProjectionContext context,
        MetadataV2Layer pub,
        MetadataV2Object resource)
    {
        var service = context.Service;
        var descriptive = DescriptiveMetadataResolver.ForDataset(
            context.Snapshot.Graph, new(resource, service, pub));
        var protocols = ServiceProtocolLinkBuilder.ResolveEffectiveLayerProtocols(context.LinkContext, pub);
        var geometryType = resource.Spatial?.GeometryType is { } geom && geom != MetadataV2GeometryType.None
            ? geom.ToString()
            : null;

        return new LayerProjectionFields
        {
            Publication = pub,
            Resource = resource,
            Title = FirstNonBlank(pub.TitleOverride, descriptive.Title, resource.Metadata.Name, pub.Metadata.Id),
            Description = FirstNonBlank(descriptive.Description, pub.Metadata.Description, resource.Metadata.Description),
            Owner = PublishedMetadataProjection.ResolveOwner(
                string.IsNullOrWhiteSpace(resource.Metadata.Publisher) ? service.Metadata : resource.Metadata),
            Access = projection.DeriveAccessTier(resource.AccessPolicy, service.AccessPolicy),
            GeometryType = geometryType,
            Tags = CollectTags(resource.Metadata, pub.Metadata, descriptive.Keywords),
            Extent = ToBbox(resource.Spatial?.Bbox),
            Temporal = ToTemporalRange(resource.Temporal?.Extent),
            Protocols = protocols,
            Links = ServiceProtocolLinkBuilder.BuildLayerLinks(context.LinkContext, new(pub, resource), protocols),
        };
    }

    private static PublicCatalogLayerSummary BuildLayerSummary(LayerProjectionFields fields) => new()
    {
        Id = fields.Publication.Metadata.Id,
        Name = fields.Resource.Metadata.Name,
        Title = fields.Title,
        Description = fields.Description,
        LayerIndex = fields.Publication.LayerIndex,
        GeometryType = fields.GeometryType,
        Access = fields.Access,
        Tags = fields.Tags,
        Extent = fields.Extent,
        TemporalExtent = fields.Temporal,
        Protocols = fields.Protocols,
        ProtocolLinks = fields.Links,
    };

    private static PublicCatalogItem BuildLayerItem(
        LayerProjectionContext context,
        LayerProjectionFields fields)
    {
        return new PublicCatalogItem
        {
            Id = fields.Publication.Metadata.Id,
            Kind = PublicCatalogItemKinds.Layer,
            Name = fields.Resource.Metadata.Name,
            PublicName = fields.Publication.ServiceLocalId,
            Title = fields.Title,
            Description = fields.Description,
            Owner = fields.Owner,
            Access = fields.Access,
            CreatedAt = fields.Publication.Metadata.CreatedAt ?? fields.Resource.Metadata.CreatedAt ?? context.Service.Metadata.CreatedAt,
            UpdatedAt = fields.Publication.Metadata.UpdatedAt ?? fields.Resource.Metadata.UpdatedAt ?? context.Service.Metadata.UpdatedAt,
            FolderId = context.Service.FolderId,
            FolderPath = context.FolderPath,
            ServiceId = context.Service.Metadata.Id,
            LayerIndex = fields.Publication.LayerIndex,
            GeometryType = fields.GeometryType,
            Tags = fields.Tags,
            Extent = fields.Extent,
            TemporalExtent = fields.Temporal,
            Protocols = fields.Protocols,
            ProtocolLinks = fields.Links,
        };
    }

    private static PublicCatalogItem BuildServiceItem(ServiceProjectionInput input)
    {
        var service = input.Published.Service;
        var descriptive = DescriptiveMetadataResolver.ForService(input.Snapshot.Graph, service);
        var title = FirstNonBlank(descriptive.Title, service.Metadata.Title, service.EffectivePublicName, service.Metadata.Id);

        return new PublicCatalogItem
        {
            Id = service.Metadata.Id,
            Kind = PublicCatalogItemKinds.Service,
            Name = service.Metadata.Name,
            PublicName = service.EffectivePublicName,
            Title = title,
            Description = FirstNonBlank(descriptive.Description, service.Metadata.Description),
            Owner = PublishedMetadataProjection.ResolveOwner(service.Metadata),
            Access = input.Published.Access,
            CreatedAt = service.Metadata.CreatedAt,
            UpdatedAt = service.Metadata.UpdatedAt,
            FolderId = service.FolderId,
            FolderPath = input.FolderPath,
            Tags = CollectTags(service.Metadata, null, descriptive.Keywords),
            Extent = MergeBboxes(input.Layers.Select(static layer => layer.Extent)),
            TemporalExtent = MergeTemporalRanges(input.Layers.Select(static layer => layer.TemporalExtent)),
            Protocols = input.Protocols,
            ProtocolLinks = input.ProtocolLinks,
            Layers = input.Layers,
        };
    }
}
