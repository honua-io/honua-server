// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;

namespace Honua.Protocols.OgcClassic.UnitTests.Source.Wfs20;

public sealed class WfsPropertyNameResolverAliasTests
{
    [UnitTest]
    public void Resolve_AliasedGeometryAndAttribute_MapsToPhysicalColumnNames()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "parcels" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "geom_4326", Type = MetadataV2FieldType.Geometry },
                new MetadataV2Field { Name = "parcel_num", Type = MetadataV2FieldType.String, Alias = "apn" },
            ],
        };
        var publicationAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["geom_4326"] = "shape",
        };

        WfsPropertyNameResolver.Resolve(resource, "shape", allowGeometryAlias: true, fieldAliases: publicationAliases)
            .Should().Be("geom_4326");
        WfsPropertyNameResolver.Resolve(resource, "honua:apn", allowGeometryAlias: true, fieldAliases: publicationAliases)
            .Should().Be("parcel_num");
        WfsPropertyNameResolver.Resolve(resource, "shape", allowGeometryAlias: false, fieldAliases: publicationAliases)
            .Should().BeNull();
    }
}
