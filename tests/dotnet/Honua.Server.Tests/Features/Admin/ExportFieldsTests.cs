// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Exports;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed class ExportFieldsTests
{
    [UnitTest]
    public void Resolve_HiddenFieldWithUnportableName_IsLeftOutOfTheDescriptor()
    {
        var fields = ExportFields.Resolve(
            Resource(Field("objectid", MetadataV2FieldType.Integer), Field("tmk", MetadataV2FieldType.String),
                Field("Owner Name", MetadataV2FieldType.String) with { Hidden = true }),
            "tmk");

        fields.Declared.Select(field => field.Name).Should().Equal("objectid", "tmk");
        fields.Hidden.Should().Equal("Owner Name");
    }

    [UnitTest]
    public void Resolve_HiddenField_DeclaresOnlyNameTypeAndVisibility()
    {
        var fields = ExportFields.Resolve(
            Resource(Field("objectid", MetadataV2FieldType.Integer), Field("tmk", MetadataV2FieldType.String),
                Field("owner", MetadataV2FieldType.String) with { Hidden = true, Alias = "Owner", Description = "Private" }),
            "tmk");

        var owner = fields.Declared.Single(field => field.Name == "owner");
        owner.Public.Should().BeFalse();
        owner.Title.Should().BeNull();
        owner.Description.Should().BeNull();
        fields.TileFields.Should().Equal("objectid", "tmk");
    }

    [UnitTheory]
    [InlineData("geometry")]
    [InlineData("bbox")]
    public void Resolve_VisibleFieldNamedLikeAGeoParquetColumn_IsRefused(string name)
    {
        var resolve = () => ExportFields.Resolve(
            Resource(Field("objectid", MetadataV2FieldType.Integer), Field("tmk", MetadataV2FieldType.String),
                Field(name, MetadataV2FieldType.String)),
            "tmk");

        resolve.Should().Throw<ExportException>().WithMessage($"*'{name}'*");
    }

    [UnitTest]
    public void Resolve_HiddenObjectId_IsRefused()
    {
        var resolve = () => ExportFields.Resolve(
            Resource(Field("objectid", MetadataV2FieldType.Integer) with { Hidden = true }, Field("tmk", MetadataV2FieldType.String)),
            "tmk");

        resolve.Should().Throw<ExportException>().WithMessage("*'objectid' is hidden*");
    }

    [UnitTest]
    public void Resolve_NumericIdentity_IsRefused()
    {
        var resolve = () => ExportFields.Resolve(
            Resource(Field("objectid", MetadataV2FieldType.Integer), Field("tmk", MetadataV2FieldType.Integer)),
            "tmk");

        resolve.Should().Throw<ExportException>().WithMessage("*Identity field 'tmk'*");
    }

    [UnitTheory]
    [InlineData(MetadataV2FieldType.Boolean)]
    [InlineData(MetadataV2FieldType.DateTime)]
    public void Resolve_ObjectIdHasUnsupportedType_RefusesAmbiguousJoinValues(MetadataV2FieldType type)
    {
        var resource = Resource(Field("key", type) with { SemanticRoles = ["id.primary"] });

        var resolve = () => ExportFields.Resolve(resource, "key");

        resolve.Should().Throw<ExportException>().WithMessage("*must be an integer or text field*");
    }

    private static MetadataV2Field Field(string name, MetadataV2FieldType type) => new() { Name = name, Type = type, Nullable = true };

    private static MetadataV2Object Resource(params MetadataV2Field[] fields) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "parcels", Name = "parcels" },
        SchemaFields =
        [
            .. fields,
            new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = true, SemanticRoles = ["geometry.primary"] }
        ],
        Spatial = new MetadataV2ObjectSpatial
        {
            SpatialReference = MetadataV2SpatialReference.Wgs84,
            GeometryType = MetadataV2GeometryType.Polygon,
            PrimaryGeometryField = "shape"
        }
    };
}
