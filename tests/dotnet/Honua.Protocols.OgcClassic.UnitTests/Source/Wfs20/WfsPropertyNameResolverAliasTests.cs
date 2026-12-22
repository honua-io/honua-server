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
            ["parcel_num"] = "apn",
        };

        WfsPropertyNameResolver.Resolve(new WfsPropertyNameRequest(resource, "shape")
        {
            AllowGeometryAlias = true,
            FieldAliases = publicationAliases
        }).Should().Be("geom_4326");
        WfsPropertyNameResolver.Resolve(new WfsPropertyNameRequest(resource, "honua:apn")
        {
            AllowGeometryAlias = true,
            FieldAliases = publicationAliases
        }).Should().Be("parcel_num");
        WfsPropertyNameResolver.Resolve(new WfsPropertyNameRequest(resource, "shape")
        {
            AllowGeometryAlias = false,
            FieldAliases = publicationAliases
        }).Should().BeNull();
    }

    [UnitTest]
    public void Resolve_XmlEncodedAlias_MapsToPhysicalColumnName()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-2", Name = "parcels" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "disp_col", Type = MetadataV2FieldType.String, Alias = "display name" },
                new MetadataV2Field { Name = "eo_col", Type = MetadataV2FieldType.Double, Alias = "eo:cloud_cover" },
                new MetadataV2Field { Name = "cloud_cover", Type = MetadataV2FieldType.Double },
                new MetadataV2Field { Name = "trap_col", Type = MetadataV2FieldType.Double, Alias = "eo_x003A_cloud_cover" },
            ],
        };

        var publicationAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["disp_col"] = "display name",
            ["eo_col"] = "eo:cloud_cover",
            ["trap_col"] = "eo_x003A_cloud_cover",
        };

        WfsPropertyNameResolver.Resolve(new WfsPropertyNameRequest(resource, "honua:display_x0020_name")
        {
            AllowGeometryAlias = true,
            FieldAliases = publicationAliases
        }).Should().Be("disp_col");
        WfsPropertyNameResolver.Resolve(new WfsPropertyNameRequest(resource, "eo:cloud_cover")
        {
            FieldAliases = publicationAliases
        }).Should().Be("eo_col");
        WfsPropertyNameResolver.Resolve(new WfsPropertyNameRequest(resource, "eo_x003A_cloud_cover")
        {
            AllowGeometryAlias = true,
            FieldAliases = publicationAliases
        }).Should().Be("eo_col");
    }
}
