// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.Edit;

public sealed class EditProcessorCreateValidationTests
{
    private static EditProcessor CreateProcessor() => new(NullLogger<EditProcessor>.Instance);

    // Resource with one required non-nullable string field ("name") and one nullable field ("notes").
    private static MetadataV2Object CreateResourceWithRequiredField() => new()
    {
        SchemaFields =
        [
            new MetadataV2Field
            {
                Name = "objectid",
                Type = MetadataV2FieldType.BigInteger,
                Nullable = false,
                SemanticRoles = ["id.primary"]
            },
            new MetadataV2Field
            {
                Name = "name",
                Type = MetadataV2FieldType.String,
                Nullable = false,
                SemanticRoles = []
            },
            new MetadataV2Field
            {
                Name = "notes",
                Type = MetadataV2FieldType.String,
                Nullable = true,
                SemanticRoles = []
            }
        ]
    };

    // a feature that supplies SOME attributes (e.g. only the nullable "notes"
    // field) but omits the required "name" field must be rejected with a named error, not passed
    // through to the DB to fail with an opaque NOT NULL constraint violation.
    [UnitTest]
    public void ValidateEdit_CreateWithMissingRequiredField_ReturnsNamedFailure()
    {
        var processor = CreateProcessor();
        var resource = CreateResourceWithRequiredField();

        // Supply only the nullable field — "name" is absent.
        var attributes = ImmutableDictionary.Create<string, object?>(StringComparer.OrdinalIgnoreCase)
            .Add("notes", "some note");

        var request = UnifiedEditRequest.WithCreates(
            ImmutableArray.Create(EditFeature.ForCreate(geometry: null, attributes)));

        var result = processor.ValidateEdit(request, resource);

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().NotBeNull();
        result.ErrorMessage.Should().Contain("name",
            "the error message must name the missing required field");
        result.ErrorMessage.Should().Contain("Required attribute",
            "the error should identify the category of validation failure");
    }

    [UnitTest]
    public void ValidateEdit_CreateOmittingARequiredGlobalId_IsValid()
    {
        var resource = CreateResourceWithRequiredField() with
        {
            SchemaFields = [.. CreateResourceWithRequiredField().SchemaFields,
                new MetadataV2Field { Name = "gid", Type = MetadataV2FieldType.Uuid, Nullable = false, SemanticRoles = [] }],
            Editing = new MetadataV2ObjectEditing { GlobalIdField = "gid" },
        };
        var attributes = ImmutableDictionary.Create<string, object?>(StringComparer.OrdinalIgnoreCase).Add("name", "site");
        var request = UnifiedEditRequest.WithCreates(ImmutableArray.Create(EditFeature.ForCreate(geometry: null, attributes)));

        CreateProcessor().ValidateEdit(request, resource).IsValid.Should().BeTrue("the GlobalID is stamped on insert");
    }

    [UnitTest]
    public void DescribeCreateAttributeRejection_NamesOnlyTheMissingField()
    {
        var resource = CreateResourceWithRequiredField();
        var attributes = ImmutableDictionary.Create<string, object?>(StringComparer.OrdinalIgnoreCase)
            .Add("notes", "some note");

        EditProcessor.DescribeCreateAttributeRejection(resource, attributes)
            .Should().Be("Required attribute(s) missing for create operation: name");
        EditProcessor.DescribeCreateAttributeRejection(
                resource,
                ImmutableDictionary.Create<string, object?>(StringComparer.OrdinalIgnoreCase).Add("name", "ok"))
            .Should().BeNull();
    }

    [UnitTest]
    public void ValidateEdit_CreateWithAllRequiredFields_Succeeds()
    {
        var processor = CreateProcessor();
        var resource = CreateResourceWithRequiredField();

        var attributes = ImmutableDictionary.Create<string, object?>(StringComparer.OrdinalIgnoreCase)
            .Add("name", "Honua")
            .Add("notes", "optional");

        var request = UnifiedEditRequest.WithCreates(
            ImmutableArray.Create(EditFeature.ForCreate(geometry: null, attributes)));

        var result = processor.ValidateEdit(request, resource);

        // Validation passes — the "name" field is present; geometry is not required
        // because this resource has no Spatial configuration.
        result.IsValid.Should().BeTrue();
    }

    [UnitTest]
    public void ValidateEdit_CreateWithEmptyAttributesAndRequiredField_ReturnsGenericFailure()
    {
        var processor = CreateProcessor();
        var resource = CreateResourceWithRequiredField();

        // The empty attribute dictionary check should run before per-field validation.
        var attributes = ImmutableDictionary<string, object?>.Empty;

        var request = UnifiedEditRequest.WithCreates(
            ImmutableArray.Create(EditFeature.ForCreate(geometry: null, attributes)));

        var result = processor.ValidateEdit(request, resource);

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Attributes required",
            "the empty-attributes guard fires before the per-field check");
    }

    // Resource whose non-nullable "objectid" field carries NO semantic roles — mirrors the many
    // seeded/published layers (e.g. WebAppFixtureMetadataV2Mixin, ServiceRbacTestFixture) that
    // declare objectid as Nullable=false without the "id.primary" role.
    private static MetadataV2Object CreateResourceWithUnroledObjectId() => new()
    {
        SchemaFields =
        [
            new MetadataV2Field
            {
                Name = "objectid",
                Type = MetadataV2FieldType.Integer,
                Nullable = false,
                SemanticRoles = []
            },
            new MetadataV2Field
            {
                Name = "name",
                Type = MetadataV2FieldType.String,
                Nullable = false,
                SemanticRoles = []
            },
            new MetadataV2Field
            {
                Name = "notes",
                Type = MetadataV2FieldType.String,
                Nullable = true,
                SemanticRoles = []
            }
        ]
    };

    // Creates may omit the server-assigned objectid even when it lacks the
    // id.primary role; all required non-ID fields must still validate.
    [UnitTest]
    public void ValidateEdit_CreateOmittingUnroledObjectId_Succeeds()
    {
        var processor = CreateProcessor();
        var resource = CreateResourceWithUnroledObjectId();

        var attributes = ImmutableDictionary.Create<string, object?>(StringComparer.OrdinalIgnoreCase)
            .Add("name", "Honua");

        var request = UnifiedEditRequest.WithCreates(
            ImmutableArray.Create(EditFeature.ForCreate(geometry: null, attributes)));

        var result = processor.ValidateEdit(request, resource);

        result.IsValid.Should().BeTrue(
            "the server-assigned object-id field must never be required from the client, "
            + "even when it does not carry the id.primary semantic role");
    }

    // A missing required non-id field is rejected
    // even on a layer whose objectid lacks the id.primary role.
    [UnitTest]
    public void ValidateEdit_CreateMissingRequiredFieldOnUnroledObjectIdLayer_StillFails()
    {
        var processor = CreateProcessor();
        var resource = CreateResourceWithUnroledObjectId();

        // Supplies only the nullable "notes" field — the required "name" field is absent.
        var attributes = ImmutableDictionary.Create<string, object?>(StringComparer.OrdinalIgnoreCase)
            .Add("notes", "some note");

        var request = UnifiedEditRequest.WithCreates(
            ImmutableArray.Create(EditFeature.ForCreate(geometry: null, attributes)));

        var result = processor.ValidateEdit(request, resource);

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Contain("name",
            "a genuinely-missing required non-id field must still be reported");
        result.ErrorMessage.Should().NotContain("objectid",
            "the server-assigned object-id field must never appear as a missing required attribute");
    }

    // The update path must likewise not require the object-id field as a client attribute: the
    // caller identifies the row via EditFeature.ObjectId, not via an "objectid" attribute entry.
    [UnitTest]
    public void ValidateEdit_UpdateOmittingUnroledObjectIdAttribute_Succeeds()
    {
        var processor = CreateProcessor();
        var resource = CreateResourceWithUnroledObjectId();

        var attributes = ImmutableDictionary.Create<string, object?>(StringComparer.OrdinalIgnoreCase)
            .Add("name", "Updated");

        var request = UnifiedEditRequest.WithUpdates(
            ImmutableArray.Create(EditFeature.ForUpdate(objectId: 42, geometry: null, attributes)));

        var result = processor.ValidateEdit(request, resource);

        result.IsValid.Should().BeTrue(
            "an update identifies the row via EditFeature.ObjectId, so the object-id field is not "
            + "required as a client attribute");
    }

    [UnitTest]
    public void ValidateEdit_CreateWithCaseInsensitiveFieldName_Succeeds()
    {
        var processor = CreateProcessor();
        var resource = CreateResourceWithRequiredField();

        // Supply "NAME" (uppercase) — should match the schema field "name" case-insensitively.
        var attributes = ImmutableDictionary.Create<string, object?>(StringComparer.OrdinalIgnoreCase)
            .Add("NAME", "CaseTest");

        var request = UnifiedEditRequest.WithCreates(
            ImmutableArray.Create(EditFeature.ForCreate(geometry: null, attributes)));

        var result = processor.ValidateEdit(request, resource);

        result.IsValid.Should().BeTrue(
            "field presence check must be case-insensitive so 'NAME' satisfies the 'name' schema field");
    }

    private static MetadataV2Object CreateResourceWithDistinctPublicIdAndObjectId() => new()
    {
        SchemaFields =
        [
            new MetadataV2Field
            {
                Name = "id",
                Type = MetadataV2FieldType.String,
                Nullable = false,
                Length = 64,
                SemanticRoles = ["id.primary"]
            },
            new MetadataV2Field
            {
                Name = "objectid",
                Type = MetadataV2FieldType.Integer,
                Nullable = false,
                SemanticRoles = []
            },
            new MetadataV2Field
            {
                Name = "name",
                Type = MetadataV2FieldType.String,
                Nullable = false,
                SemanticRoles = []
            }
        ]
    };

    // A public string id and required name may be supplied without the server-assigned
    // integer objectid, even when objectid is non-nullable and the separate id field
    // carries the id.primary role.
    [UnitTest]
    public void ValidateEdit_CreateOmittingServerAssignedObjectIdBesidePublicId_Succeeds()
    {
        var processor = CreateProcessor();
        var resource = CreateResourceWithDistinctPublicIdAndObjectId();

        var attributes = ImmutableDictionary.Create<string, object?>(StringComparer.OrdinalIgnoreCase)
            .Add("id", "top-level-created")
            .Add("name", "Top Level ID Created");

        var request = UnifiedEditRequest.WithCreates(
            ImmutableArray.Create(EditFeature.ForCreate(geometry: null, attributes)));

        var result = processor.ValidateEdit(request, resource);

        result.IsValid.Should().BeTrue(
            "the conventional server-assigned integer object-id must never be required from the "
            + "client, even when a distinct id.primary field is the resource's resolved primary id");
    }

    // On a two-ID-field layer, reject a missing required name without including
    // the server-assigned objectid in the missing-required list.
    [UnitTest]
    public void ValidateEdit_CreateMissingRequiredFieldBesidePublicIdAndObjectId_StillFails()
    {
        var processor = CreateProcessor();
        var resource = CreateResourceWithDistinctPublicIdAndObjectId();

        // Supplies only the public "id"; the required "name" field is absent.
        var attributes = ImmutableDictionary.Create<string, object?>(StringComparer.OrdinalIgnoreCase)
            .Add("id", "top-level-created");

        var request = UnifiedEditRequest.WithCreates(
            ImmutableArray.Create(EditFeature.ForCreate(geometry: null, attributes)));

        var result = processor.ValidateEdit(request, resource);

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Contain("name",
            "a genuinely-missing required non-id field must still be reported");
        result.ErrorMessage.Should().NotContain("objectid",
            "the server-assigned object-id field must never appear as a missing required attribute");
    }

    [UnitTest]
    public void ValidateEdit_CreateOmittingStampedOwnerField_RespectsStampOwnerOnInsert()
    {
        var processor = CreateProcessor();
        var baseResource = CreateResourceWithRequiredField() with
        {
            SchemaFields = [.. CreateResourceWithRequiredField().SchemaFields, new MetadataV2Field { Name = "owner", Type = MetadataV2FieldType.String, Nullable = false }],
        };
        var attributes = ImmutableDictionary.Create<string, object?>(StringComparer.OrdinalIgnoreCase).Add("name", "Honua");
        var request = UnifiedEditRequest.WithCreates(ImmutableArray.Create(EditFeature.ForCreate(null, attributes)));
        var stamped = baseResource with { OwnerEditPolicy = new MetadataV2OwnerEditPolicy { Enabled = true, OwnerField = "owner", StampOwnerOnInsert = true } };

        processor.ValidateEdit(request, stamped).IsValid.Should().BeTrue();
        var unstamped = processor.ValidateEdit(request, baseResource with { OwnerEditPolicy = stamped.OwnerEditPolicy with { StampOwnerOnInsert = false } });
        unstamped.IsValid.Should().BeFalse();
        unstamped.ErrorMessage.Should().Contain("owner");
    }

    [UnitTest]
    public void ValidateEdit_CreateOmittingCalculatedNonNullableField_DefersCheckToAttributeRules()
    {
        var processor = CreateProcessor();
        var baseResource = CreateResourceWithRequiredField() with
        {
            SchemaFields = [.. CreateResourceWithRequiredField().SchemaFields, new MetadataV2Field { Name = "code", Type = MetadataV2FieldType.String, Nullable = false }],
        };
        var attributes = ImmutableDictionary.Create<string, object?>(StringComparer.OrdinalIgnoreCase).Add("name", "Honua");
        var request = UnifiedEditRequest.WithCreates(ImmutableArray.Create(EditFeature.ForCreate(null, attributes)));
        var batch = FeatureEditBatch.Create(creates: [Feature.Create(0, null, attributes)]);
        var scope = new FeatureEditHookScope("svc", 0);

        var calculated = baseResource with { AttributeRules = [new MetadataV2AttributeRule { Name = "calc-code", Type = MetadataV2AttributeRuleType.Calculation, FieldName = "code", ScriptExpression = "'AUTO'" }] };
        processor.ValidateEdit(request, calculated).IsValid.Should().BeTrue();
        var applied = FeatureEditGate.ApplyAttributeRules(new FeatureEditCheck(calculated, scope, batch));
        applied.Rejections.Should().BeEmpty();
        applied.Batch.Creates[0].Attributes["code"].Should().Be("AUTO");

        var unsupported = baseResource with { AttributeRules = [new MetadataV2AttributeRule { Name = "calc-code", Type = MetadataV2AttributeRuleType.Calculation, FieldName = "code", ScriptExpression = "UnsupportedFunc($feature.name)" }] };
        processor.ValidateEdit(request, unsupported).IsValid.Should().BeTrue();
        FeatureEditGate.ApplyAttributeRules(new FeatureEditCheck(unsupported, scope, batch)).Rejections.Should().ContainSingle().Which.Message.Should().Contain("code");

        var updateOnly = baseResource with { AttributeRules = [new MetadataV2AttributeRule { Name = "calc-code", Type = MetadataV2AttributeRuleType.Calculation, FieldName = "code", ScriptExpression = "'AUTO'", TriggeringEvents = ["update"] }] };
        processor.ValidateEdit(request, updateOnly).IsValid.Should().BeFalse();
    }
}
