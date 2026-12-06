// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Studio.Abstractions;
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
    public void LayerDeletion_StudioQuery_NamesEveryDeletedPublicationAndTheBareIdOfAnEmptiedService()
    {
        var graph = CreateTwoServiceDeletionGraph();
        var scope = new PostgreSqlLayerPublishingService.LayerDeletionScope(new HashSet<int> { 7 }, _sourceScope);
        var plan = PostgreSqlLayerPublishingService.PlanLayerDeletionGraph(graph, scope);

        var query = PostgreSqlLayerPublishingService.BuildStudioReferenceQuery(graph, plan);

        query.Locators.Should().BeEquivalentTo([new StudioSourceLocator("service-a", 0), new StudioSourceLocator("service-b", 0)]);
        query.SourceIds.Should().BeEquivalentTo("service-a/0", "service-b/0", "service-a");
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

    // Layer 7 is published in both services; layer 8 only in service B.
    private static MetadataV2Graph CreateTwoServiceDeletionGraph() => new()
    {
        Revision = 3,
        Services =
        [
            new MetadataV2Service
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "service-a", Name = "service a" },
                PublicationIds = ["pub-a-7"],
            },
            new MetadataV2Service
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "service-b", Name = "service b" },
                PublicationIds = ["pub-b-7", "pub-b-8"],
            },
        ],
        Resources =
        [
            new MetadataV2Object
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "resource-7", Name = "parcels" },
                StorageBindingIds = ["binding-7"],
            },
            new MetadataV2Object
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "resource-8", Name = "roads" },
                StorageBindingIds = ["binding-8"],
            },
        ],
        StorageBindings =
        [
            new MetadataV2StorageBinding
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "binding-7" },
                ResourceId = "resource-7",
                StorageLayerId = 7,
            },
            new MetadataV2StorageBinding
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "binding-8" },
                ResourceId = "resource-8",
                StorageLayerId = 8,
            },
        ],
        Publications =
        [
            CreatePublication("pub-a-7", "service-a", "resource-7", "binding-7", 0, MetadataV2LayerType.EsriFeatureLayer),
            CreatePublication("pub-b-7", "service-b", "resource-7", "binding-7", 0, MetadataV2LayerType.EsriFeatureLayer),
            CreatePublication("pub-b-8", "service-b", "resource-8", "binding-8", 1, MetadataV2LayerType.EsriFeatureLayer),
        ],
    };
}
