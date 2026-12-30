// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using Honua.Db.Postgres.Features.Admin;

namespace Honua.Db.Postgres.Tests.Features.Import;

[Trait("Tier", "Fast")]
public sealed class PublishedLayerFieldRewriteTests
{
    [Theory]
    [InlineData("\"future-\\u0076alue\"")]
    [InlineData("\"\"")]
    [InlineData("18446744073709551616")]
    public void ApplyReplacementFieldMetadata_UnknownDatasetKind_RetainsToken(string token)
    {
        var resource = JsonSerializer.Deserialize("{\"metadata\":{},\"status\":{},\"type\":" + token + "}",
            MetadataV2JsonContext.Default.MetadataV2Object)!;
        var request = new LayerPublishRequest { Schema = "public", Table = "source", LayerName = "Source" };

        var updated = PostgreSqlLayerPublishingService.ApplyReplacementFieldMetadata(
            resource, [], request, "objectid", null, null, DateTimeOffset.UnixEpoch);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(updated, MetadataV2JsonContext.Default.MetadataV2Object));
        json.RootElement.GetProperty("type").GetRawText().Should().Be(token);
    }

    [Fact]
    public void ApplyReplacementFieldMetadata_DropsDanglingReferencesAndKeepsTheNewSchema()
    {
        var now = new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero);
        var statusDomain = new MetadataV2FieldDomain
        {
            Name = "Status",
            Type = "codedValue",
            CodedValues = [new MetadataV2CodedValue { Name = "Open", Code = JsonSerializer.SerializeToElement(1) }]
        };
        var schemaFields = new MetadataV2Field[]
        {
            new() { Name = "objectid", Type = MetadataV2FieldType.Integer },
            new() { Name = "name", Type = MetadataV2FieldType.String },
            new() { Name = "status", Type = MetadataV2FieldType.String, Domain = statusDomain },
            new() { Name = "observed", Type = MetadataV2FieldType.String },
            new() { Name = "global_id", Type = MetadataV2FieldType.Uuid },
            new() { Name = "geom", Type = MetadataV2FieldType.Geometry }
        };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = "res-layer-7",
                Name = "parcels",
                UpdatedAt = DateTimeOffset.UnixEpoch
            },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = [new MetadataV2Field { Name = "zoning", Type = MetadataV2FieldType.String }],
            Display = new MetadataV2ObjectDisplay { DisplayField = "zoning", HasZ = false, HasM = false },
            Spatial = new MetadataV2ObjectSpatial
            {
                PrimaryGeometryField = "shape",
                GeometryType = MetadataV2GeometryType.Point
            },
            Temporal = new MetadataV2ObjectTemporal { StartTimeField = "observed", EndTimeField = "zoning" },
            Editing = new MetadataV2ObjectEditing
            {
                GlobalIdField = "global_id",
                CreatorField = "created_by",
                CanModify = true,
                SupportsAttachments = true,
                SupportsRelatedRecords = true
            },
            Subtypes = new MetadataV2Subtypes
            {
                SubtypeField = "zoning",
                Subtypes = [new MetadataV2Subtype { Name = "Residential", Code = JsonSerializer.SerializeToElement(1) }]
            },
            Symbology3D = new Symbology3D
            {
                Rules =
                [
                    new Symbology3DRule { Attribute = "zoning", Value = "1" },
                    new Symbology3DRule { Attribute = "name", Value = "Beta" }
                ]
            },
            Extrusion = new MetadataV2ExtrusionInfo { HeightField = "zoning", Unit = "meters" }
        };
        var request = new LayerPublishRequest
        {
            Schema = "honua_data",
            Table = "parcels",
            LayerName = "Parcels",
            GeometryColumn = "geom",
            GeometryType = "MULTIPOLYGON",
            HasZ = true,
            HasM = true,
            PrimaryKey = "objectid",
            GlobalIdField = "global_id",
            SupportsAttachments = false,
            Subtypes = resource.Subtypes,
            AttributeRules =
            [
                new MetadataV2AttributeRule
                {
                    Name = "calc-zoning",
                    Type = MetadataV2AttributeRuleType.Calculation,
                    FieldName = "zoning",
                    ScriptExpression = "1"
                },
                new MetadataV2AttributeRule
                {
                    Name = "calc-name",
                    Type = MetadataV2AttributeRuleType.Calculation,
                    FieldName = "name",
                    ScriptExpression = "\"x\""
                }
            ]
        };

        var updated = PostgreSqlLayerPublishingService.ApplyReplacementFieldMetadata(
            resource, schemaFields, request, "objectid", "geom", "MULTIPOLYGON", now);

        updated.Metadata.Id.Should().Be("res-layer-7");
        updated.Metadata.UpdatedAt.Should().Be(now);
        updated.Type.Should().Be(MetadataV2ObjectType.FeatureDataset);
        updated.SchemaFields.Select(field => field.Name).Should().Equal("objectid", "name", "status", "observed", "global_id", "geom");
        updated.SchemaFields.Should().NotContain(field => field.Name == "zoning");
        updated.SchemaFields.Single(field => field.Name == "status").Domain.Should().BeSameAs(statusDomain);
        updated.Display!.DisplayField.Should().Be("name");
        updated.Display.HasZ.Should().BeTrue();
        updated.Display.HasM.Should().BeTrue();
        updated.Spatial!.PrimaryGeometryField.Should().Be("geom");
        updated.Spatial.GeometryType.Should().Be(MetadataV2GeometryType.MultiPolygon);
        updated.Temporal.Should().BeNull();
        updated.Subtypes.Should().BeNull();
        updated.Extrusion.Should().BeNull();
        updated.Symbology3D!.Rules.Should().ContainSingle().Which.Attribute.Should().Be("name");
        updated.AttributeRules.Should().ContainSingle().Which.Name.Should().Be("calc-name");
        updated.Editing!.GlobalIdField.Should().Be("global_id");
        updated.Editing.CreatorField.Should().BeNull();
        updated.Editing.CanModify.Should().BeTrue();
        updated.Editing.SupportsAttachments.Should().BeTrue();
        updated.Editing.SupportsRelatedRecords.Should().BeTrue();
    }

    [Fact]
    public void ApplyReplacementFieldMetadata_WhenSridChanges_UpdatesSpatialReferenceAndStorageCrs()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-layer-9", Name = "parcels", UpdatedAt = DateTimeOffset.UnixEpoch },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = [new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer }],
            Spatial = new MetadataV2ObjectSpatial
            {
                PrimaryGeometryField = "geom",
                GeometryType = MetadataV2GeometryType.Polygon,
                SpatialReference = new MetadataV2SpatialReference { Srid = 4326, Crs = "EPSG:4326", IsGeographic = true },
                StorageCrs = new MetadataV2SpatialReference { Srid = 4326, Crs = "EPSG:4326", IsGeographic = true },
                StorageCrsCoordinateEpoch = 2020.0
            }
        };
        var request = new LayerPublishRequest
        {
            Schema = "honua_data",
            Table = "parcels",
            LayerName = "Parcels",
            GeometryColumn = "geom",
            GeometryType = "POLYGON",
            Srid = 3857
        };

        var updated = PostgreSqlLayerPublishingService.ApplyReplacementFieldMetadata(
            resource, resource.SchemaFields, request, "objectid", "geom", "POLYGON", now);

        updated.Spatial!.SpatialReference!.Srid.Should().Be(3857);
        updated.Spatial.SpatialReference.Crs.Should().Be("EPSG:3857");
        updated.Spatial.SpatialReference.IsGeographic.Should().BeFalse();
        updated.Spatial.StorageCrs!.Srid.Should().Be(3857);
        updated.Spatial.StorageCrs.Crs.Should().Be("EPSG:3857");
        updated.Spatial.StorageCrsCoordinateEpoch.Should().BeNull();
    }

    [Fact]
    public void ApplyReplacementFieldMetadata_WhenSridUnchanged_PreservesSpatialReferenceAndEpoch()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var originalSr = new MetadataV2SpatialReference { Srid = 4326, Crs = "OGC:CRS84", IsGeographic = true };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-layer-10", Name = "parcels", UpdatedAt = DateTimeOffset.UnixEpoch },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = [new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer }],
            Spatial = new MetadataV2ObjectSpatial
            {
                PrimaryGeometryField = "geom",
                GeometryType = MetadataV2GeometryType.Polygon,
                SpatialReference = originalSr,
                StorageCrs = originalSr,
                StorageCrsCoordinateEpoch = 2022.5
            }
        };
        var request = new LayerPublishRequest
        {
            Schema = "honua_data",
            Table = "parcels",
            LayerName = "Parcels",
            GeometryColumn = "geom",
            GeometryType = "POLYGON",
            Srid = 4326
        };

        var updated = PostgreSqlLayerPublishingService.ApplyReplacementFieldMetadata(
            resource, resource.SchemaFields, request, "objectid", "geom", "POLYGON", now);

        updated.Spatial!.SpatialReference.Should().BeSameAs(originalSr);
        updated.Spatial.StorageCrs.Should().BeSameAs(originalSr);
        updated.Spatial.StorageCrsCoordinateEpoch.Should().Be(2022.5);
    }
}
