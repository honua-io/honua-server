// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit.Attributes;

namespace Honua.Protocols.GeoServices.UnitTests.Source.FeatureServer;

public sealed class ReplicationTryReadObjectIdTests
{
    [UnitTest]
    public void TryReadObjectId_CustomPrimaryIdWithDifferentCasing_MatchesCaseInsensitively()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "parcels" },
            SchemaFields =
            [
                new MetadataV2Field
                {
                    Name = "parcel_id",
                    Type = MetadataV2FieldType.Integer,
                    SemanticRoles = ["id.primary"]
                }
            ]
        };

        var feature = JsonSerializer.Deserialize<GeoServicesFeature>(
            """{"attributes":{"PARCEL_ID":42}}""",
            FeatureServerJsonContext.Default.GeoServicesFeature);

        feature.Should().NotBeNull();
        FeatureServerEndpoints.TryReadObjectId(feature!, resource).Should().Be(42);
    }
}
