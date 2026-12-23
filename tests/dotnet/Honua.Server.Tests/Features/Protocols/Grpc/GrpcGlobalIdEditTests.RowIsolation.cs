// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Grpc.Core;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using NSubstitute;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

// Without rollback, a row rejected by validation fails alone and is never resolved to a target.
public sealed partial class GrpcGlobalIdEditTests
{
    private const string UnknownGlobalId = "00000000-0000-4000-8000-000000000001";

    private static readonly Proto.AttributeValue ValidCount = new() { Int32Value = 3 };
    private static readonly Proto.AttributeValue InvalidCount = new() { StringValue = "not a number" };

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    public async Task UpdateByGlobalId_InvalidRowWithUnknownTarget_FailsOnlyItsOwnRow()
    {
        UseCountedLayer(CountedResource());

        var response = await _sut.ApplyEdits(Updates((GlobalId, ValidCount), (UnknownGlobalId, InvalidCount)), CallContext("update"));

        AssertOnlySecondRowFailed(response);
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    public async Task UpdateByGlobalId_InvalidRowSharingAValidRowsTarget_FailsOnlyItsOwnRow()
    {
        UseCountedLayer(CountedResource());

        var response = await _sut.ApplyEdits(Updates((GlobalId, ValidCount), (GlobalId, InvalidCount)), CallContext("update"));

        AssertOnlySecondRowFailed(response);
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    public async Task UpdateByGlobalId_InvalidRowOnAnOwnerRestrictedLayer_FailsOnlyItsOwnRow()
    {
        var resource = CountedResource();
        UseCountedLayer(resource with
        {
            OwnerEditPolicy = new MetadataV2OwnerEditPolicy { Enabled = true, OwnerField = "owner" },
            SchemaFields = [.. resource.SchemaFields, new MetadataV2Field { Name = "owner", Type = MetadataV2FieldType.String, Nullable = true }],
        });

        var response = await _sut.ApplyEdits(Updates((GlobalId, ValidCount), (UnknownGlobalId, InvalidCount)), CallContext("update"));

        AssertOnlySecondRowFailed(response);
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    public async Task UpdateByGlobalId_RejectedRow_IsNeverResolvedToItsTarget()
    {
        UseCountedLayer(CountedResource());

        var response = await _sut.ApplyEdits(Updates((GlobalId, InvalidCount)), CallContext("update"));

        response.UpdateResults.Should().ContainSingle().Which.ObjectId.Should().Be(0);
        _featureReader.ReceivedCalls().Should().NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureReader.QueryAsync));
    }

    // The stored row's subtype has no domain of its own, so the field's applies and allows only S.
    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    public async Task UpdateByGlobalId_RowRefusedByTheStoredSubtypeSharingAValidRowsTarget_FailsOnlyItsOwnRow()
    {
        var resource = GlobalIdResource();
        UseCountedLayer(resource with
        {
            SchemaFields =
            [
                .. resource.SchemaFields,
                new MetadataV2Field { Name = "kind", Type = MetadataV2FieldType.String, Nullable = true },
                new MetadataV2Field { Name = "count", Type = MetadataV2FieldType.String, Nullable = true, Domain = MetadataV2FieldDomainFixtures.CodedValue("S") },
            ],
            Subtypes = new MetadataV2Subtypes
            {
                SubtypeField = "kind",
                Subtypes =
                [
                    new MetadataV2Subtype { Code = JsonSerializer.SerializeToElement("plain"), Name = "plain" },
                    new MetadataV2Subtype
                    {
                        Code = JsonSerializer.SerializeToElement("large"),
                        Name = "large",
                        FieldOverrides = new Dictionary<string, MetadataV2SubtypeFieldOverride>
                        {
                            ["count"] = new() { Domain = MetadataV2FieldDomainFixtures.CodedValue("XL") },
                        },
                    },
                ],
            },
        });
        _featureReader.GetAsync(Arg.Any<int>(), ResolvedObjectId, Arg.Any<CancellationToken>())
            .Returns(Feature.Create(ResolvedObjectId, null, StoredGlobalId().Add("kind", "plain")));
        var request = Updates(
            (GlobalId, new Proto.AttributeValue { StringValue = "S" }), (GlobalId, new Proto.AttributeValue { StringValue = "XL" }));

        var response = await _sut.ApplyEdits(request, CallContext("update"));

        response.UpdateResults.Select(static result => result.Success).Should().Equal(true, false);
        WrittenBatch().Updates.Should().ContainSingle();
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    public async Task UpdateAndDeleteOfTheSameGlobalId_FailTheCallWithoutWriting()
    {
        UseCountedLayer(CountedResource());
        var request = Updates((GlobalId, ValidCount));
        request.DeleteGlobalIds.Add(GlobalId);

        var act = async () => await _sut.ApplyEdits(request, CallContext("update", "delete"));

        (await act.Should().ThrowAsync<RpcException>()).Which.Status.Detail.Should().Contain("repeats global ID");
        AssertNothingWritten();
    }

    private void UseCountedLayer(MetadataV2Object resource)
    {
        UseLayer(resource, capabilities: null);
        _featureReader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [Feature.Create(ResolvedObjectId, null, StoredGlobalId().Add("owner", "test-user"))]));
        _featureWriter.ApplyEditsAsync(default, default, default).ReturnsForAnyArgs(Task.FromResult(
            FeatureEditResult.Success(0, 1, 0, updateResults: [EditOperationResult.Success(ResolvedObjectId)])));
    }

    private static MetadataV2Object CountedResource()
    {
        var resource = GlobalIdResource();
        return resource with
        {
            SchemaFields = [.. resource.SchemaFields, new MetadataV2Field { Name = "count", Type = MetadataV2FieldType.Integer, Nullable = true }],
        };
    }

    private static Proto.ApplyEditsRequest Updates(params (string GlobalId, Proto.AttributeValue Count)[] rows)
    {
        var request = new Proto.ApplyEditsRequest { ServiceId = "test", LayerId = 0, UseGlobalIds = true };
        request.Updates.AddRange(rows.Select(static row => new Proto.Feature { GlobalId = row.GlobalId, Attributes = { ["count"] = row.Count } }));
        return request;
    }

    private void AssertOnlySecondRowFailed(Proto.ApplyEditsResponse response)
    {
        response.UpdateResults.Select(static result => result.Success).Should().Equal(true, false);
        response.UpdateResults[1].Error.Message.Should().Contain("'count'");
        response.UpdateResults[1].ObjectId.Should().Be(0);
        WrittenBatch().Updates.Select(static update => update.Id).Should().Equal(ResolvedObjectId);
    }
}
