// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Grpc.Core;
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

    // The stored subtype allows S and refuses XL.
    [UnitTheory]
    [InlineData("S")]
    [InlineData("XL")]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    public async Task PartialUpdate_OfAnotherOwnersRow_IsDeniedWhateverItsSubtypeAllows(string size)
    {
        var reader = StoredRowReader();
        var stored = (await reader.GetAsync(1, StoredId, CancellationToken.None))!.Value;
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [stored]));
        var harness = Harness(reader, SubtypedShirtResource("blue") with
        {
            OwnerEditPolicy = new MetadataV2OwnerEditPolicy { Enabled = true, OwnerField = "name" },
        });

        var denied = await CallAsync(harness, PartialRequest(updates: [Update(size)]));

        denied!.StatusCode.Should().Be(StatusCode.PermissionDenied);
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
