// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed partial class GrpcFeatureServiceTests
{
    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_EmptyGeometryMessage_KeepsStoredGeometry()
    {
        var storedGeometry = new byte[] { 1, 2, 3, 4 };
        var stored = Feature.Create(
            11,
            storedGeometry,
            ImmutableDictionary<string, object?>.Empty.Add("name", "original"));
        _featureReader
            .GetAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Feature?>(stored));

        var captured = CaptureApplyEditsResult(FeatureEditResult.Success(
            createdCount: 0,
            updatedCount: 1,
            deletedCount: 0,
            updateResults: ImmutableArray.Create(EditOperationResult.Success(11))));

        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "test",
            LayerId = 0
        };
        request.Updates.Add(new Proto.Feature
        {
            Id = 11,
            Geometry = new Proto.Geometry(),
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "renamed" } }
        });

        var response = await _sut.ApplyEdits(request, CreateCallContext());

        response.UpdateResults.Should().ContainSingle().Which.Success.Should().BeTrue();
        captured.Batch.Should().NotBeNull();
        captured.Batch!.Value.Updates.Should().ContainSingle().Subject.Geometry.Should().Equal(storedGeometry);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_WithoutRollback_DeletesExistingAndReportsMissingUpdate()
    {
        var captured = SetupExistingAndMissingDeleteCapture();
        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "test",
            LayerId = 0,
            RollbackOnFailure = false,
            Deletes = { 1 }
        };
        request.Updates.Add(new Proto.Feature
        {
            Id = 999,
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "missing row" } }
        });

        var response = await _sut.ApplyEdits(request, CreateCallContext());

        captured.Batch.Should().NotBeNull();
        captured.Batch!.Value.Updates.Should().BeEmpty();
        captured.Batch.Value.Deletes.Should().Equal(1);
        AssertMissingRowError(response.UpdateResults.Single(), 999);
        response.DeleteResults.Should().ContainSingle().Which.ObjectId.Should().Be(1);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_WithoutRollback_ReportsMissingDeleteAndAppliesExistingDelete()
    {
        var captured = SetupExistingAndMissingDeleteCapture();
        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "test",
            LayerId = 0,
            RollbackOnFailure = false,
            Deletes = { 999, 1 }
        };

        var response = await _sut.ApplyEdits(request, CreateCallContext());

        captured.Batch.Should().NotBeNull();
        captured.Batch!.Value.Deletes.Should().Equal(1);
        response.DeleteResults.Should().HaveCount(2);
        AssertMissingRowError(response.DeleteResults[0], 999);
        response.DeleteResults[1].Success.Should().BeTrue();
        response.DeleteResults[1].ObjectId.Should().Be(1);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_WithWhereClauseLongerThan4000Chars_ReturnsFeatures()
    {
        var whereClause = $"objectid IN ({string.Join(",", Enumerable.Range(1, 1500))})";
        whereClause.Length.Should().BeGreaterThan(4000);

        var features = ImmutableArray.Create(
            Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty
                .Add("name", "A")));
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, features));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            Where = whereClause
        };

        var response = await _sut.QueryFeatures(request, CreateCallContext());

        response.Features.Should().HaveCount(1);
        response.Features[0].Id.Should().Be(1);
    }

    private EditBatchCapture SetupExistingAndMissingDeleteCapture()
    {
        _featureReader
            .GetAsync(0, 1, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Feature?>(Feature.Create(1, geometry: null)));
        _featureReader
            .GetAsync(0, 999, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Feature?>(null));

        return CaptureApplyEditsResult(FeatureEditResult.Success(
            createdCount: 0,
            updatedCount: 0,
            deletedCount: 1,
            deleteResults: ImmutableArray.Create(EditOperationResult.Success(1))));
    }

    private EditBatchCapture CaptureApplyEditsResult(FeatureEditResult result)
    {
        var capture = new EditBatchCapture();
        _featureWriter
            .ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(call =>
            {
                capture.Batch = call.ArgAt<FeatureEditBatch>(1);
                return Task.FromResult(result);
            });
        return capture;
    }

    private static void AssertMissingRowError(Proto.EditResult result, long objectId)
    {
        result.Success.Should().BeFalse();
        result.ObjectId.Should().Be(objectId);
        result.Error.Message.Should().Contain(objectId.ToString(CultureInfo.InvariantCulture)).And.Contain("not found");
    }

    private sealed class EditBatchCapture
    {
        public FeatureEditBatch? Batch { get; set; }
    }
}
