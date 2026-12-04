// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

// Callers whose masks leave different relationships to the same related layer must not share a cached description.
public sealed class LayerMetadataCacheKeyTests
{
    private static readonly MetadataV2Object Layer = new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-layer", Name = "layer" },
    };

    [UnitTest]
    public void RelationshipsToTheSameLayerThroughDifferentFields_AreCachedApart()
    {
        var byOwner = Key(Relationship("by-owner", "owner_id"));
        var byParcel = Key(Relationship("by-parcel", "parcel_id"));

        byOwner.Should().NotBe(byParcel);
    }

    private static MetadataV2Relationship Relationship(string id, string destinationField) => new()
    {
        Id = id,
        RelatedResourceId = "res-related",
        OriginField = "objectid",
        DestinationField = destinationField,
    };

    private static string Key(MetadataV2Relationship visibleRelationship)
        => FeatureServerMetadataCacheHelper.BuildLayerMetadataKey(new LayerMetadataCacheKeyInput
        {
            Snapshot = new MetadataV2GraphSnapshot(new MetadataV2Graph { Revision = 1, Environment = "test" }, "etag", DateTimeOffset.UnixEpoch),
            Service = new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc", Name = "svc" } },
            Publication = new MetadataV2Layer { Metadata = new MetadataV2ObjectMetadata { Id = "pub", Name = "pub" } },
            SchemaResource = Layer,
            Limits = new QueryLimits(),
            SupportsGeobufOutput = false,
            SupportsAttachmentUploads = false,
            BranchVersioningEnabled = false,
            OfflineSyncEnabled = false,
            VisibleRelationships = [visibleRelationship],
        });
}
