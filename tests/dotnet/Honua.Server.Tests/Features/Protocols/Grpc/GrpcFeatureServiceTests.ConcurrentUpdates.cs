// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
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
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task ApplyEdits_UnconditionalUpdateLosingTheSnapshotRace_RereadsAndLastWriterWins()
    {
        var before = StoredRow("before");
        var after = StoredRow("changed elsewhere");
        _featureReader
            .GetAsync(Arg.Any<int>(), 11, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Feature?>(before), Task.FromResult<Feature?>(after));
        var written = new List<FeatureEditBatch>();
        _featureWriter
            .ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(call =>
            {
                written.Add(call.ArgAt<FeatureEditBatch>(1));
                return Task.FromResult(written.Count == 1
                    ? FeatureEditResult.Success(0, 0, 0, updateResults: [EditOperationResult.PreconditionFailed(11)])
                    : FeatureEditResult.Success(0, 1, 0, updateResults: [EditOperationResult.Success(11)]));
            });

        using var callContext = CreateCallContext();
        var response = await _sut.ApplyEdits(RenameRequest(), callContext);

        response.UpdateResults.Should().ContainSingle().Which.Success.Should().BeTrue();
        written.Should().HaveCount(2);
        written[1].Preconditions.Should().ContainSingle()
            .Which.ExpectedStateToken.Should().Be(FeatureStateToken.FromReadSnapshot(after));
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task ApplyEdits_SnapshotGuardFailureInAMixedBatch_ReportsAConcurrentChangeNotACallerPrecondition()
    {
        _featureReader
            .GetAsync(Arg.Any<int>(), 11, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Feature?>(StoredRow("before")));
        _featureWriter
            .ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromResult(FeatureEditResult.Success(
                1, 0, 0,
                createdIds: [12],
                createResults: [EditOperationResult.Success(12)],
                updateResults: [EditOperationResult.PreconditionFailed(11)])));
        var request = RenameRequest();
        request.Adds.Add(new Proto.Feature { Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "new" } } });

        using var callContext = CreateCallContext();
        var response = await _sut.ApplyEdits(request, callContext);

        var error = response.UpdateResults.Should().ContainSingle().Which.Error;
        error.Code.Should().Be(EditOperationResult.ConcurrentChangeErrorCode);
        error.Message.Should().Be(EditOperationResult.ConcurrentChangeMessage);
        _featureWriter.ReceivedCalls().Should().ContainSingle(call =>
            call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync));
    }

    private static Feature StoredRow(string name)
        => Feature.Create(11, new byte[] { 1 }, ImmutableDictionary<string, object?>.Empty.Add("name", name));

    private static Proto.ApplyEditsRequest RenameRequest()
    {
        var request = new Proto.ApplyEditsRequest { ServiceId = "test", LayerId = 0 };
        request.Updates.Add(new Proto.Feature
        {
            Id = 11,
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "renamed" } }
        });
        return request;
    }
}
