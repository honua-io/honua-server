// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Admin;
using Xunit;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed partial class PostgreSqlLayerPublishingServiceSqlTests
{
    private static readonly PostgreSqlLayerPublishingService.LayerStorageScope _sourceScope = new(null);

    [Trait("Tier", "Fast")]
    [Fact]
    public void LayerDeletion_LayerTarget_RemovesItsBindingResourceAndEveryPublication()
    {
        var graph = CreateTwoServiceDeletionGraph();
        var scope = new PostgreSqlLayerPublishingService.LayerDeletionScope(new HashSet<int> { 7 }, _sourceScope);

        var plan = PostgreSqlLayerPublishingService.PlanLayerDeletionGraph(graph, scope);
        var updated = PostgreSqlLayerPublishingService.BuildLayerDeletionMetadataV2Graph(graph, plan, DateTimeOffset.UnixEpoch);

        plan.Publications.Select(publication => publication.Metadata.Id).Should().BeEquivalentTo("pub-a-7", "pub-b-7");
        updated.Services.Select(service => service.Metadata.Id).Should().BeEquivalentTo("service-a", "service-b");
        updated.Services.Single(service => service.Metadata.Id == "service-b").PublicationIds.Should().Equal("pub-b-8");
        updated.Publications.Select(publication => publication.Metadata.Id).Should().Equal("pub-b-8");
        updated.StorageBindings.Select(binding => binding.Metadata.Id).Should().Equal("binding-8");
        updated.Resources.Select(resource => resource.Metadata.Id).Should().Equal("resource-8");
        updated.Revision.Should().Be(graph.Revision + 1);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void LayerDeletion_ServiceTarget_RemovesTheServiceAndKeepsALayerSharedWithAnotherService()
    {
        var graph = CreateTwoServiceDeletionGraph();
        var scope = new PostgreSqlLayerPublishingService.LayerDeletionScope(new HashSet<int>(), _sourceScope)
        {
            ServiceName = "Service A"
        };

        var plan = PostgreSqlLayerPublishingService.PlanLayerDeletionGraph(graph, scope);
        var updated = PostgreSqlLayerPublishingService.BuildLayerDeletionMetadataV2Graph(graph, plan, DateTimeOffset.UnixEpoch);

        updated.Services.Select(service => service.Metadata.Id).Should().Equal("service-b");
        updated.Publications.Select(publication => publication.Metadata.Id).Should().BeEquivalentTo("pub-b-7", "pub-b-8");
        updated.StorageBindings.Select(binding => binding.Metadata.Id).Should().BeEquivalentTo("binding-7", "binding-8");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void LayerDeletion_RelationshipFromARemainingResource_IsReported()
    {
        var graph = CreateTwoServiceDeletionGraph();
        graph = graph with
        {
            Resources = graph.Resources.Select(resource => resource.Metadata.Id == "resource-8"
                ? resource with
                {
                    Relationships = [new MetadataV2Relationship { Id = "rel-1", Name = "owner", RelatedResourceId = "resource-7" }]
                }
                : resource).ToArray()
        };
        var scope = new PostgreSqlLayerPublishingService.LayerDeletionScope(new HashSet<int> { 7 }, _sourceScope);

        var plan = PostgreSqlLayerPublishingService.PlanLayerDeletionGraph(graph, scope);

        PostgreSqlLayerPublishingService.FindRemainingRelationshipReferences(graph, plan)
            .Should().ContainSingle().Which.Should().BeEquivalentTo(new { Kind = "relationship", Id = "rel-1", Name = "roads/owner" });
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void LayerDeletion_LayerBoundToAnotherConnection_IsOutsideTheScope()
    {
        var graph = CreateTwoServiceDeletionGraph();
        var otherConnection = new PostgreSqlLayerPublishingService.LayerStorageScope(Guid.NewGuid());

        PostgreSqlLayerPublishingService.IsBoundOutsideStorageScope(graph, new HashSet<int> { 7 }, otherConnection)
            .Should().BeTrue();
        PostgreSqlLayerPublishingService.IsBoundOutsideStorageScope(graph, new HashSet<int> { 7 }, _sourceScope)
            .Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void LayerDeletion_OrphanedMirroredStyleResource_IsRemovedWithItsLayer()
    {
        var styleObject = MetadataV2StyleResourceFactory.BuildStyleResource(
            "style-layer-7", "{}", "Parcels Style", null, null, 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        var graph = CreateTwoServiceDeletionGraph();
        graph = graph with
        {
            Resources =
            [
                graph.Resources[0] with { StyleObjectIds = [styleObject.Metadata.Id] },
                graph.Resources[1],
                styleObject,
            ],
        };
        var scope = new PostgreSqlLayerPublishingService.LayerDeletionScope(new HashSet<int> { 7 }, _sourceScope);

        var plan = PostgreSqlLayerPublishingService.PlanLayerDeletionGraph(graph, scope);
        var updated = PostgreSqlLayerPublishingService.BuildLayerDeletionMetadataV2Graph(graph, plan, DateTimeOffset.UnixEpoch);

        updated.Resources.Select(r => r.Metadata.Id).Should().Equal("resource-8");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void LayerDeletion_SiblingLayerOnSameDataset_ScopesDeletedExportSourceToPublicationId()
    {
        var graph = CreateTwoServiceDeletionGraph();
        graph = graph with
        {
            Services = graph.Services.Select(service => service.Metadata.Id == "service-b"
                ? service with { PublicationIds = [.. service.PublicationIds, "pub-b-7-sibling"] }
                : service).ToArray(),
            StorageBindings = [.. graph.StorageBindings, CreateDeletionBinding(9) with { ResourceId = "resource-7" }],
            Publications =
            [
                .. graph.Publications,
                CreatePublication("pub-b-7-sibling", "service-b", "resource-7", "binding-9", 2, MetadataV2LayerType.OgcCollection),
            ],
        };
        var scope = new PostgreSqlLayerPublishingService.LayerDeletionScope(new HashSet<int> { 7 }, _sourceScope);

        var plan = PostgreSqlLayerPublishingService.PlanLayerDeletionGraph(graph, scope);
        var sources = PostgreSqlLayerPublishingService.ServedExportSources(plan);

        sources.Should().ContainEquivalentOf(new { Service = "service-a", Layer = "resource-7", PublicationId = (string?)null });
        sources.Should().ContainEquivalentOf(new { Service = "service-b", Layer = "resource-7", PublicationId = "pub-b-7" });
    }

    // Layer 7 is published in both services; layer 8 only in service B.
    private static MetadataV2Graph CreateTwoServiceDeletionGraph() => new()
    {
        Revision = 3,
        Services =
        [
            CreateDeletionService("service-a", "service a", "pub-a-7"),
            CreateDeletionService("service-b", "service b", "pub-b-7", "pub-b-8"),
        ],
        Resources = [CreateDeletionResource(7, "parcels"), CreateDeletionResource(8, "roads")],
        StorageBindings = [CreateDeletionBinding(7), CreateDeletionBinding(8)],
        Publications =
        [
            CreatePublication("pub-a-7", "service-a", "resource-7", "binding-7", 0, MetadataV2LayerType.EsriFeatureLayer),
            CreatePublication("pub-b-7", "service-b", "resource-7", "binding-7", 0, MetadataV2LayerType.EsriFeatureLayer),
            CreatePublication("pub-b-8", "service-b", "resource-8", "binding-8", 1, MetadataV2LayerType.EsriFeatureLayer),
        ],
    };

    private static MetadataV2Service CreateDeletionService(string id, string name, params string[] publicationIds) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = id, Name = name },
        PublicationIds = publicationIds,
    };

    private static MetadataV2Object CreateDeletionResource(int layerId, string name) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = $"resource-{layerId}", Name = name },
        StorageBindingIds = [$"binding-{layerId}"],
    };

    private static MetadataV2StorageBinding CreateDeletionBinding(int layerId) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = $"binding-{layerId}" },
        ResourceId = $"resource-{layerId}",
        StorageLayerId = layerId,
    };
}
