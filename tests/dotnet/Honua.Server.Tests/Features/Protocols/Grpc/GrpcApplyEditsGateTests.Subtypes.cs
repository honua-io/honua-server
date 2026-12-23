// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Grpc.Core;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using NSubstitute;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed partial class GrpcApplyEditsGateTests
{
    // The stored row is red. The field's own domain allows only S.
    [UnitTheory]
    [InlineData("red", "XL", 1)]
    [InlineData("red", "S", 0)]
    [InlineData("blue", "S", 1)]
    [InlineData("blue", "XL", 0)]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    public async Task PartialUpdate_OmittingTheSubtypeField_IsJudgedByTheStoredSubtypesDomain(
        string restrictingSubtype, string size, int writtenPerCall)
    {
        var harness = Harness(resource: SubtypedShirtResource(restrictingSubtype));

        var partial = await harness.Service.ApplyEdits(PartialRequest(updates: [Update(size)]), Context(harness));
        var rollback = await CallAsync(harness, RollbackRequest(updates: [Update(size)]));

        partial.UpdateResults.Should().ContainSingle().Which.Success.Should().Be(writtenPerCall == 1);
        (rollback is null).Should().Be(writtenPerCall == 1);
        _written.SelectMany(static batch => batch.Updates).Should().HaveCount(2 * writtenPerCall);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    public async Task PartialUpdate_CodedDateInTheDeclaredSpelling_IsAccepted()
    {
        const string declaredDate = "2026-01-01T00:00:00+00:00";
        var resource = SubtypedShirtResource("blue");
        var harness = Harness(resource: resource with
        {
            SchemaFields = [.. resource.SchemaFields.Select(static field => field.Name == "size"
                ? field with { Type = MetadataV2FieldType.DateTime, Length = null, Domain = MetadataV2FieldDomainFixtures.CodedValue(declaredDate) }
                : field)],
        });

        var response = await harness.Service.ApplyEdits(PartialRequest(updates: [Update(declaredDate)]), Context(harness));

        response.UpdateResults.Should().ContainSingle().Which.Success.Should().BeTrue();
    }

    // Under red the subtype's own domain refuses the value; under blue, or with no stored subtype, the field's does.
    [UnitTheory]
    [InlineData("red", "red", "S")]
    [InlineData("blue", "red", "XL")]
    [InlineData("blue", null, "XL")]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    public async Task PartialUpdate_WithAMaskedSubtype_IsRefusedWithoutDescribingIt(
        string restrictingSubtype, string? storedSubtype, string size)
    {
        var visible = ImmutableDictionary<string, object?>.Empty.Add("name", "stored").Add("size", "S");
        var full = storedSubtype is null ? visible : visible.Add("color", storedSubtype);
        var harness = MaskedHarness(StoredReader(visible, full), SubtypedShirtResource(restrictingSubtype));

        var refused = await CallAsync(harness, RollbackRequest(updates: [Update(size)]));

        refused!.Status.Detail.Should().EndWith(FeatureEditGate.UnreadableDomainMessage);
        _written.Should().BeEmpty();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    public async Task PartialUpdate_CalculatedUnderAMaskedSubtype_IsRefusedWithoutDescribingIt()
    {
        var resource = SubtypedShirtResource("blue") with
        {
            AttributeRules =
            [
                new MetadataV2AttributeRule
                {
                    Name = "calculate-size",
                    Type = MetadataV2AttributeRuleType.Calculation,
                    FieldName = "size",
                    ScriptExpression = "'XL'",
                    IsEnabled = true,
                },
            ],
        };
        var visible = ImmutableDictionary<string, object?>.Empty.Add("name", "stored").Add("size", "S");
        var harness = MaskedHarness(StoredReader(visible, visible.Add("color", "red")), resource);

        var refused = await CallAsync(harness, RollbackRequest(updates: [Update("S")]));

        refused!.Status.Detail.Should().EndWith(FeatureEditGate.UnreadableDomainMessage);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    public async Task PartialUpdate_OfARowWithAnUndeclaredStoredKey_StillExplainsTheRefusal()
    {
        var visible = ImmutableDictionary<string, object?>.Empty.Add("name", "stored").Add("color", "red").Add("size", "S");
        var harness = Harness(StoredReader(visible, visible.Add("dropped", "old")), SubtypedShirtResource("red"));

        var refused = await CallAsync(harness, RollbackRequest(updates: [Update("S")]));

        refused!.Status.Detail.Should().Contain("size").And.NotContain(FeatureEditGate.UnreadableDomainMessage);
    }

    private static IFeatureReader StoredReader(
        ImmutableDictionary<string, object?> visible, ImmutableDictionary<string, object?> full)
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(Arg.Any<int>(), StoredId, Arg.Any<CancellationToken>()).Returns(
            Feature.Create(StoredId, null, visible) with { EditValidationAttributes = full });
        return reader;
    }

    // The stored subtype allows S and refuses XL.
    [UnitTheory]
    [InlineData("S")]
    [InlineData("XL")]
    [InlineData("S", "S")]
    [InlineData("S", "XL")]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    public async Task PartialUpdate_OfAnotherOwnersRow_IsDeniedWhateverItsSubtypeAllows(params string[] sizes)
    {
        var reader = StoredRowReader();
        var stored = (await reader.GetAsync(1, StoredId, CancellationToken.None))!.Value;
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [stored]));
        var harness = Harness(reader, SubtypedShirtResource("blue") with
        {
            OwnerEditPolicy = new MetadataV2OwnerEditPolicy { Enabled = true, OwnerField = "name" },
        });

        // Administrators bypass the owner check, so this caller only holds an update grant.
        using var editor = GrpcFeatureServiceTests.CreateCallContext(
            GrpcFeatureServiceTests.CreateAuthenticatedUser("editor"),
            new PermissionGrant { Service = "test", Layer = "*", Operation = "update" });

        var edit = () => harness.Service.ApplyEdits(PartialRequest(updates: [.. sizes.Select(Update)]), editor);

        var denied = (await edit.Should().ThrowAsync<RpcException>()).Which.Status;
        denied.StatusCode.Should().Be(StatusCode.PermissionDenied);
        denied.Detail.Should().Contain("owned by another principal");
    }

    [UnitTheory]
    [InlineData("blue", "S", "XL")]
    [InlineData("red", "XL", "S")]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    public async Task PartialUpdate_OneOfTwoForTheSameRowRefusedByItsSubtype_WritesTheOther(
        string restrictingSubtype, string accepted, string refused)
    {
        var harness = Harness(resource: SubtypedShirtResource(restrictingSubtype));

        var response = await harness.Service.ApplyEdits(PartialRequest(updates: [Update(accepted), Update(refused)]), Context(harness));

        response.UpdateResults.Select(static result => result.Success).Should().Equal(true, false);
        _written.Should().ContainSingle().Which.Updates.Should().ContainSingle();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    public async Task PartialUpdate_TwoAcceptedForTheSameRow_IsRefused()
    {
        var harness = Harness(resource: SubtypedShirtResource("blue"));

        var refused = await CallAsync(harness, PartialRequest(updates: [Update("S"), Update("S")]));

        refused!.StatusCode.Should().Be(StatusCode.InvalidArgument);
        _written.Should().BeEmpty();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    public async Task Update_ChangingTheSubtype_IsJudgedByTheSubmittedSubtypesDomain()
    {
        var harness = Harness(resource: SubtypedShirtResource("blue"));
        var update = Update("XL");
        update.Attributes["color"] = new Proto.AttributeValue { StringValue = "blue" };

        var response = await harness.Service.ApplyEdits(PartialRequest(updates: [update]), Context(harness));

        response.UpdateResults.Should().ContainSingle().Which.Success.Should().BeTrue();
    }

    private static MetadataV2Object SubtypedShirtResource(string restrictingSubtype)
    {
        var resource = ShirtResource();
        return resource with
        {
            ContingentValueGroups = [],
            SchemaFields = [.. resource.SchemaFields.Select(static field =>
                field.Name == "size" ? field with { Domain = MetadataV2FieldDomainFixtures.CodedValue("S") } : field)],
            Subtypes = new MetadataV2Subtypes
            {
                SubtypeField = "color",
                Subtypes = [.. new[] { "red", "blue" }.Select(code => new MetadataV2Subtype
                {
                    Code = JsonSerializer.SerializeToElement(code),
                    Name = code,
                    FieldOverrides = code == restrictingSubtype
                        ? new Dictionary<string, MetadataV2SubtypeFieldOverride> { ["size"] = new() { Domain = MetadataV2FieldDomainFixtures.CodedValue("XL") } }
                        : [],
                })],
            },
        };
    }
}
