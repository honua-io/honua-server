// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Honua.Tests.Telemetry;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.Edit;

public sealed class EditProcessorPreconditionTests
{
    private static readonly MetadataV2Object Resource = new();

    private static EditProcessor CreateProcessor() => new(NullLogger<EditProcessor>.Instance);

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ToFeatureEditBatch_ReplacementWithProtectedFields_PreservesProtectedAndRemovesOmittedEditableFields(bool ordered)
    {
        var resource = new MetadataV2Object
        {
            Editing = new MetadataV2ObjectEditing { GlobalIdField = "globalid" },
            SchemaFields =
            [
                new() { Name = "name", Editable = true },
                new() { Name = "description", Editable = true },
                new() { Name = "code", Editable = false },
                new() { Name = "globalid", Editable = true }
            ]
        };
        var update = EditFeature.ForUpdate(42, null,
            ImmutableDictionary<string, object?>.Empty.Add("name", "after"), EditUpdateMode.Replace);
        var request = ordered
            ? UnifiedEditRequest.WithOperations([UnifiedEditOperation.Update(update)])
            : UnifiedEditRequest.WithUpdates([update]);

        var batch = CreateProcessor().ToFeatureEditBatch(request, resource);
        var feature = ordered ? batch.Operations[0].Feature!.Value : batch.Updates[0];

        feature.PreserveOmittedMaskedAttributes.Should().BeFalse();
        feature.PreservedAttributeNames.Should().BeEquivalentTo(["code", "globalid"]);
        feature.ExplicitAttributeRemovals.Should().BeEmpty();
        feature.Attributes.Should().ContainSingle().Which.Key.Should().Be("name");
        feature.PreserveOmittedGeometry.Should().BeFalse("replacement still clears omitted geometry");
    }

    [UnitTest]
    public void ToFeatureEditBatch_WithoutPreconditions_ProducesEmptyPreconditions()
    {
        var request = UnifiedEditRequest.WithUpdates(
            ImmutableArray.Create(EditFeature.ForUpdate(5, null, ImmutableDictionary<string, object?>.Empty)));

        var batch = CreateProcessor().ToFeatureEditBatch(request, Resource);

        batch.Preconditions.Should().BeEmpty();
    }

    [UnitTest]
    public void ToFeatureEditBatch_RequestLevelPreconditions_FlowIntoBatch()
    {
        var request = UnifiedEditRequest.WithDeletes(ImmutableArray.Create(9L)) with
        {
            Preconditions = ImmutableArray.Create(new FeatureEditPrecondition
            {
                ObjectId = 9,
                ExpectedStateToken = "token-9"
            })
        };

        var batch = CreateProcessor().ToFeatureEditBatch(request, Resource);

        batch.Preconditions.Should().ContainSingle()
            .Which.Should().Be(new FeatureEditPrecondition { ObjectId = 9, ExpectedStateToken = "token-9" });
    }

    [UnitTest]
    public void ToFeatureEditBatch_UpdateConstraintToken_FlowsIntoBatch()
    {
        var update = EditFeature.ForUpdate(
            5,
            null,
            ImmutableDictionary<string, object?>.Empty,
            constraints: EditConstraints.WithExpectedState("token-5", etag: "\"abc\""));
        var request = UnifiedEditRequest.WithUpdates(ImmutableArray.Create(update));

        var batch = CreateProcessor().ToFeatureEditBatch(request, Resource);

        batch.Preconditions.Should().ContainSingle()
            .Which.Should().Be(new FeatureEditPrecondition { ObjectId = 5, ExpectedStateToken = "token-5" });
    }

    [UnitTest]
    public void ToFeatureEditBatch_OrderedUpdateConstraintToken_FlowsIntoBatch()
    {
        var update = EditFeature.ForUpdate(
            11,
            null,
            ImmutableDictionary<string, object?>.Empty,
            constraints: EditConstraints.WithExpectedState("token-11"));
        var request = UnifiedEditRequest.WithOperations(
            ImmutableArray.Create(UnifiedEditOperation.Update(update)));

        var batch = CreateProcessor().ToFeatureEditBatch(request, Resource);

        batch.Operations.Should().HaveCount(1);
        batch.Preconditions.Should().ContainSingle()
            .Which.Should().Be(new FeatureEditPrecondition { ObjectId = 11, ExpectedStateToken = "token-11" });
    }

    [UnitTest]
    public void ToFeatureEditBatch_RequestLevelPrecondition_WinsOverConstraintForSameObjectId()
    {
        var update = EditFeature.ForUpdate(
            5,
            null,
            ImmutableDictionary<string, object?>.Empty,
            constraints: EditConstraints.WithExpectedState("constraint-token"));
        var request = UnifiedEditRequest.WithUpdates(ImmutableArray.Create(update)) with
        {
            Preconditions = ImmutableArray.Create(new FeatureEditPrecondition
            {
                ObjectId = 5,
                ExpectedStateToken = "request-token"
            })
        };

        var batch = CreateProcessor().ToFeatureEditBatch(request, Resource);

        batch.Preconditions.Should().ContainSingle()
            .Which.ExpectedStateToken.Should().Be("request-token");
    }

    [UnitTest]
    public void ToFeatureEditBatch_EtagOnlyConstraint_DoesNotProducePrecondition()
    {
        // A bare protocol ETag is not a canonical state token; only ExpectedStateToken
        // participates in transactional enforcement.
        var update = EditFeature.ForConditionalUpdate(
            5,
            null,
            ImmutableDictionary<string, object?>.Empty,
            etag: "\"abc\"");
        var request = UnifiedEditRequest.WithUpdates(ImmutableArray.Create(update));

        var batch = CreateProcessor().ToFeatureEditBatch(request, Resource);

        batch.Preconditions.Should().BeEmpty();
    }

    [UnitTest]
    public void ToFeatureEditBatch_EmitsActivitySpan()
    {
        // Feature-write validation, optimization and conversion emit a telemetry span.
        using var capture = new ActivityCapture("Honua.Core.Edit");

        var request = UnifiedEditRequest.WithUpdates(
            ImmutableArray.Create(EditFeature.ForUpdate(5, null, ImmutableDictionary<string, object?>.Empty)));

        CreateProcessor().ToFeatureEditBatch(request, Resource);

        var activity = capture.SingleActivity("edit.tofeaturebatch");
        activity.TagObjects.Should().Contain(tag => tag.Key == "honua.resource.id");
    }

    [UnitTest]
    public void ToFeatureEditBatch_ParallelForeignInvocation_DoesNotContaminateCapturedSpan()
    {
        using var capture = new ActivityCapture("Honua.Core.Edit");
        var request = UnifiedEditRequest.WithUpdates(
            ImmutableArray.Create(EditFeature.ForUpdate(5, null, ImmutableDictionary<string, object?>.Empty)));

        using (ActivityCapture.StartIndependentParent())
        {
            CreateProcessor().ToFeatureEditBatch(request, Resource);
        }

        capture.Activities.Should().BeEmpty();

        CreateProcessor().ToFeatureEditBatch(request, Resource);

        var activity = capture.SingleActivity("edit.tofeaturebatch");
        activity.TagObjects.Should().Contain(tag => tag.Key == "honua.resource.id");
    }


    [UnitTest]
    public void ValidateCreate_SpatialLayerWithNullGeometry_Succeeds()
    {
        // A spatial layer does not universally require geometry: a nullable geometry
        // column legitimately accepts attribute-only ("null geometry") creates, which the
        // GeoServices/OGC/OData edit paths all support. The edit-validation layer must
        // not blanket-reject null geometry on a spatial layer; a NOT NULL geometry column
        // is enforced by the database constraint instead.
        var processor = CreateProcessor();

        var resource = new MetadataV2Object
        {
            Spatial = new Honua.Core.Features.Metadata.Domain.V2.MetadataV2ObjectSpatial
            {
                GeometryType = Honua.Core.Features.Metadata.Domain.V2.MetadataV2GeometryType.Point
            }
        };

        var feature = EditFeature.ForCreate(
            geometry: null,
            ImmutableDictionary<string, object?>.Empty);

        var request = UnifiedEditRequest.WithCreates(ImmutableArray.Create(feature));

        var result = processor.ValidateEdit(request, resource);

        result.IsValid.Should().BeTrue();
    }

    [UnitTest]
    public void ValidateCreate_SpatialLayerWithGeometry_Succeeds()
    {
        // a create with geometry on a spatial layer must still pass.
        var processor = CreateProcessor();

        var resource = new MetadataV2Object
        {
            Spatial = new Honua.Core.Features.Metadata.Domain.V2.MetadataV2ObjectSpatial
            {
                GeometryType = Honua.Core.Features.Metadata.Domain.V2.MetadataV2GeometryType.Point
            }
        };

        // Minimal WKB for a point (not validated in this test path)
        var wkb = new byte[] { 0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
        var feature = EditFeature.ForCreate(
            geometry: wkb,
            ImmutableDictionary<string, object?>.Empty);

        var request = UnifiedEditRequest.WithCreates(ImmutableArray.Create(feature));

        var result = processor.ValidateEdit(request, resource);

        result.IsValid.Should().BeTrue();
    }
    [UnitTest]
    public void ValidateEdit_EmptyRequest_EmitsErrorStatusOnSpan()
    {
        using var capture = new ActivityCapture("Honua.Core.Edit");

        var result = CreateProcessor().ValidateEdit(new UnifiedEditRequest(), Resource);

        result.IsValid.Should().BeFalse();
        var activity = capture.SingleActivity("edit.validate");
        activity.Status.Should().Be(ActivityStatusCode.Error);
    }
}
