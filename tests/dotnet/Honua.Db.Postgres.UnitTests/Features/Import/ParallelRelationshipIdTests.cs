// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Db.Postgres.Features.Migration;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed class ParallelRelationshipIdTests
{
    [UnitTheory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public void PlanCompositeRelationships_TwoRelationshipsOnTheSameKeys_KeepTheirOwnIdsOnBothLayers(
        int firstDestination, int secondDestination)
    {
        var plan = PostgresMigrationCatalogWriter.PlanCompositeRelationships(
            Graph(),
            [Origin(0), Origin(1), Destination(firstDestination), Destination(secondDestination)]);

        plan.Rejected.Should().BeEmpty();
        AssignedIds(plan.Candidate, "res-layer-10").Should().Equal(("rel-10-0", 0), ("rel-10-1", 1));
        AssignedIds(plan.Candidate, "res-layer-11").Should().Equal(("rel-11-0", 0), ("rel-11-1", 1));
    }

    [UnitTest]
    public void PlanCompositeRelationships_TwoRelationshipsOnTheSameKeysWithTakenIds_PairBySourceIdAndReplay()
    {
        var graph = Graph(new MetadataV2Relationship
        {
            Id = "existing",
            Name = "existing",
            RelatedResourceId = "res-layer-10",
            Role = "origin",
            OriginField = "other_id",
            DestinationField = "id",
            GeoServicesRelationshipId = 0
        });
        MigrationRelationshipApplyRequest[] requests = [Origin(0), Origin(1), Destination(1), Destination(0)];

        var plan = PostgresMigrationCatalogWriter.PlanCompositeRelationships(graph, requests);
        var replay = PostgresMigrationCatalogWriter.PlanCompositeRelationships(plan.Candidate, requests);

        plan.Rejected.Should().BeEmpty();
        AssignedIds(plan.Candidate, "res-layer-10").Should().Equal(("rel-10-0", 1), ("rel-10-1", 2));
        AssignedIds(plan.Candidate, "res-layer-11").Should().Equal(("rel-11-0", 1), ("rel-11-1", 2));
        replay.Changed.Should().BeFalse();
        replay.Rejected.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData(MetadataV2LifecycleStatus.Active)]
    [InlineData(MetadataV2LifecycleStatus.Retired)]
    [InlineData(MetadataV2LifecycleStatus.Archived)]
    public void PlanCompositeRelationships_IdHeldByAnotherLayer_StaysReservedInEveryLifecycleState(MetadataV2LifecycleStatus lifecycle)
    {
        var graph = Graph(new MetadataV2Relationship
        {
            Id = "existing",
            Name = "existing",
            RelatedResourceId = "res-layer-10",
            Role = "origin",
            OriginField = "other_id",
            DestinationField = "id",
            GeoServicesRelationshipId = 0
        });
        graph = graph with
        {
            Publications = [.. graph.Publications.Select(publication => publication.LayerIndex == 12
                ? publication with { Status = new MetadataV2Status { Lifecycle = lifecycle } }
                : publication)]
        };
        MigrationRelationshipApplyRequest[] requests = [Origin(0), Destination(0)];

        var plan = PostgresMigrationCatalogWriter.PlanCompositeRelationships(graph, requests);
        var replay = PostgresMigrationCatalogWriter.PlanCompositeRelationships(plan.Candidate, requests);

        AssignedIds(plan.Candidate, "res-layer-10").Should().Equal(("rel-10-0", 1));
        AssignedIds(plan.Candidate, "res-layer-11").Should().Equal(("rel-11-0", 1));
        replay.Changed.Should().BeFalse();
        replay.Rejected.Should().BeEmpty();
    }

    [UnitTest]
    public void PlanCompositeRelationships_ReciprocalPairWithDifferentKeyFieldCase_PairsUnderOneId()
    {
        var graph = Graph();
        graph = graph with
        {
            Resources = [.. graph.Resources.Select(resource => resource.Metadata.Id == "res-layer-10"
                ? resource with
                {
                    Relationships =
                    [
                        new MetadataV2Relationship
                        {
                            Id = "existing-origin",
                            Name = "Existing",
                            RelatedResourceId = "res-layer-11",
                            Role = "origin",
                            OriginField = "ID",
                            DestinationField = "PARENT_ID",
                            Cardinality = "one-to-many",
                            Composite = true,
                            GeoServicesRelationshipId = 0
                        }
                    ]
                }
                : resource)]
        };

        var plan = PostgresMigrationCatalogWriter.PlanCompositeRelationships(graph, [Destination(5)]);

        plan.Rejected.Should().BeEmpty();
        AssignedIds(plan.Candidate, "res-layer-11").Should().Equal(("rel-11-5", 0));
    }

    private static (string Id, int? GeoServicesId)[] AssignedIds(MetadataV2Graph graph, string resourceId)
        => [.. graph.Resources.Single(resource => resource.Metadata.Id == resourceId).Relationships
            .Select(relationship => (relationship.Id, relationship.GeoServicesRelationshipId))
            .OrderBy(static relationship => relationship.Id, StringComparer.Ordinal)];

    private static MigrationRelationshipApplyRequest Origin(int sourceId) => Request(sourceId, "esriRelRoleOrigin");

    private static MigrationRelationshipApplyRequest Destination(int sourceId)
        => Request(sourceId, "esriRelRoleDestination") with
        {
            OriginLayerId = 11,
            RelatedLayerId = 10,
            OriginKeyField = "parent_id",
            DestinationKeyField = "id"
        };

    private static MigrationRelationshipApplyRequest Request(int sourceId, string role) => new()
    {
        SourceRelationshipId = $"{role}-{sourceId}",
        GeoServicesRelationshipId = sourceId,
        Name = $"Relationship {sourceId}",
        OriginLayerId = 10,
        RelatedLayerId = 11,
        OriginKeyField = "id",
        DestinationKeyField = "parent_id",
        Role = role,
        Cardinality = "1:N",
        Composite = true
    };

    private static MetadataV2Graph Graph(params MetadataV2Relationship[] otherLayerRelationships) => new()
    {
        Revision = 1,
        Services =
        [
            new MetadataV2Service
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "svc", Name = "service" },
                Protocols = [ServiceProtocols.FeatureServer]
            }
        ],
        Resources = [Resource(10), Resource(11), Resource(12) with { Relationships = otherLayerRelationships }],
        Publications = [Publication(10), Publication(11), Publication(12)]
    };

    private static MetadataV2Object Resource(int layerId) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = $"res-layer-{layerId}", Name = $"layer-{layerId}" },
        SchemaFields =
        [
            new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.Integer },
            new MetadataV2Field { Name = "parent_id", Type = MetadataV2FieldType.Integer },
            new MetadataV2Field { Name = "other_id", Type = MetadataV2FieldType.Integer }
        ],
        Editing = new MetadataV2ObjectEditing { CanModify = false }
    };

    private static MetadataV2Layer Publication(int layerId) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = $"pub-{layerId}", Name = $"layer-{layerId}" },
        ServiceId = "svc",
        ResourceId = $"res-layer-{layerId}",
        LayerIndex = layerId
    };
}
