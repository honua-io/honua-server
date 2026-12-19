// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Admin;

[Trait("Tier", "Fast")]
public sealed class PostgreSqlLayerPublishingServiceFieldReferencesTests
{
    [Theory]
    [InlineData(MetadataV2FieldType.Uuid, true)]
    [InlineData(MetadataV2FieldType.String, false)]
    [InlineData(MetadataV2FieldType.Integer, false)]
    public void WithFieldReferencesReconciled_GlobalIdField_IsKeptOnlyWhenUuid(
        MetadataV2FieldType fieldType, bool expectedKept)
    {
        var resource = ResourceWith(
            fields: [new MetadataV2Field { Name = "global_id", Type = fieldType }],
            editing: new MetadataV2ObjectEditing
            {
                GlobalIdField = "global_id",
                CanModify = true,
                SupportsRelatedRecords = false
            });

        var reconciled = PostgreSqlLayerPublishingService.WithFieldReferencesReconciled(resource);

        reconciled.Editing!.GlobalIdField.Should().Be(expectedKept ? "global_id" : null);
    }

    [Theory]
    [InlineData(MetadataV2FieldType.String, true)]
    [InlineData(MetadataV2FieldType.Integer, false)]
    [InlineData(MetadataV2FieldType.Boolean, false)]
    [InlineData(MetadataV2FieldType.Uuid, false)]
    public void WithFieldReferencesReconciled_CreatorAndEditorFields_AreKeptOnlyWhenString(
        MetadataV2FieldType fieldType, bool expectedKept)
    {
        var resource = ResourceWith(
            fields:
            [
                new MetadataV2Field { Name = "creator", Type = fieldType },
                new MetadataV2Field { Name = "editor", Type = fieldType }
            ],
            editing: new MetadataV2ObjectEditing
            {
                CreatorField = "creator",
                EditorField = "editor",
                CanModify = true,
                SupportsRelatedRecords = false
            });

        var reconciled = PostgreSqlLayerPublishingService.WithFieldReferencesReconciled(resource);

        reconciled.Editing!.CreatorField.Should().Be(expectedKept ? "creator" : null);
        reconciled.Editing.EditorField.Should().Be(expectedKept ? "editor" : null);
    }

    [Theory]
    [InlineData(MetadataV2FieldType.Date, true)]
    [InlineData(MetadataV2FieldType.DateTime, true)]
    [InlineData(MetadataV2FieldType.TimestampOffset, true)]
    [InlineData(MetadataV2FieldType.String, true)]
    [InlineData(MetadataV2FieldType.BigInteger, true)]
    [InlineData(MetadataV2FieldType.Double, true)]
    [InlineData(MetadataV2FieldType.Integer, false)]
    [InlineData(MetadataV2FieldType.Boolean, false)]
    [InlineData(MetadataV2FieldType.Uuid, false)]
    public void WithFieldReferencesReconciled_CreatedAndUpdatedAtFields_AreKeptOnlyForAllowedTimeTypes(
        MetadataV2FieldType fieldType, bool expectedKept)
    {
        var resource = ResourceWith(
            fields:
            [
                new MetadataV2Field { Name = "created_at", Type = fieldType },
                new MetadataV2Field { Name = "updated_at", Type = fieldType }
            ],
            editing: new MetadataV2ObjectEditing
            {
                CreatedAtField = "created_at",
                UpdatedAtField = "updated_at",
                CanModify = true,
                SupportsRelatedRecords = false
            });

        var reconciled = PostgreSqlLayerPublishingService.WithFieldReferencesReconciled(resource);

        reconciled.Editing!.CreatedAtField.Should().Be(expectedKept ? "created_at" : null);
        reconciled.Editing.UpdatedAtField.Should().Be(expectedKept ? "updated_at" : null);
    }

    [UnitTest]
    public void ApplyReplacementFieldMetadata_RetypedEditorTrackingFields_AreDropped()
    {
        var resource = ResourceWith(
            fields:
            [
                new MetadataV2Field { Name = "creator", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "created_at", Type = MetadataV2FieldType.TimestampOffset },
                new MetadataV2Field { Name = "editor", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "updated_at", Type = MetadataV2FieldType.DateTime }
            ],
            editing: new MetadataV2ObjectEditing
            {
                CreatorField = "creator",
                CreatedAtField = "created_at",
                EditorField = "editor",
                UpdatedAtField = "updated_at",
                CanModify = true,
                SupportsRelatedRecords = false
            });
        var newFields = new MetadataV2Field[]
        {
            new() { Name = "id", Type = MetadataV2FieldType.Integer },
            new() { Name = "creator", Type = MetadataV2FieldType.Integer },
            new() { Name = "created_at", Type = MetadataV2FieldType.Boolean },
            new() { Name = "editor", Type = MetadataV2FieldType.Double },
            new() { Name = "updated_at", Type = MetadataV2FieldType.Integer }
        };
        var request = new LayerPublishRequest { Schema = "public", Table = "parcels", LayerName = "Parcels" };

        var updated = PostgreSqlLayerPublishingService.ApplyReplacementFieldMetadata(
            resource, newFields, request, "id", null, null, DateTimeOffset.UnixEpoch);

        updated.Editing!.CreatorField.Should().BeNull();
        updated.Editing.CreatedAtField.Should().BeNull();
        updated.Editing.EditorField.Should().BeNull();
        updated.Editing.UpdatedAtField.Should().BeNull();
    }

    [UnitTest]
    public void WithFieldReferencesReconciled_RemovedFields_DropDependentMetadataReferences()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "parcels" },
            SchemaFields = [new MetadataV2Field { Name = "keep_me", Type = MetadataV2FieldType.String }],
            Display = new MetadataV2ObjectDisplay { DisplayField = "gone", HasZ = false, HasM = false },
            Temporal = new MetadataV2ObjectTemporal
            {
                StartTimeField = "gone_start",
                EndTimeField = "gone_end",
                TrackIdField = "gone_track"
            },
            Subtypes = new MetadataV2Subtypes
            {
                SubtypeField = "gone",
                Subtypes = [new MetadataV2Subtype { Name = "One", Code = JsonSerializer.SerializeToElement(1) }]
            },
            AttributeRules =
            [
                new MetadataV2AttributeRule
                {
                    Name = "calc-gone",
                    Type = MetadataV2AttributeRuleType.Calculation,
                    FieldName = "gone",
                    ScriptExpression = "1"
                },
                new MetadataV2AttributeRule
                {
                    Name = "calc-keep",
                    Type = MetadataV2AttributeRuleType.Calculation,
                    FieldName = "keep_me",
                    ScriptExpression = "\"ok\""
                }
            ],
            Symbology3D = new Symbology3D
            {
                Rules =
                [
                    new Symbology3DRule { Attribute = "gone", Value = "1" },
                    new Symbology3DRule { Attribute = "keep_me", Value = "2" }
                ]
            },
            Extrusion = new MetadataV2ExtrusionInfo { HeightField = "gone", Unit = "meters" }
        };

        var reconciled = PostgreSqlLayerPublishingService.WithFieldReferencesReconciled(resource);

        reconciled.Display!.DisplayField.Should().BeNull();
        reconciled.Temporal.Should().BeNull();
        reconciled.Subtypes.Should().BeNull();
        reconciled.AttributeRules.Should().ContainSingle().Which.Name.Should().Be("calc-keep");
        reconciled.Symbology3D!.Rules.Should().ContainSingle().Which.Attribute.Should().Be("keep_me");
        reconciled.Extrusion.Should().BeNull();
    }

    private static MetadataV2Object ResourceWith(
        IReadOnlyList<MetadataV2Field> fields,
        MetadataV2ObjectEditing editing)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "parcels" },
            SchemaFields = fields,
            Editing = editing
        };
}
