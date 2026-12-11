// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

[Collection("Database")]
[Protocol(TestProtocols.Grpc)]
public sealed class GrpcWriteRoundTripTests : IClassFixture<EditableLayerRoundTrip>, IDisposable
{
    private readonly EditableLayerRoundTrip _roundTrip;
    private readonly PublishedEditableLayer _layer;
    private readonly GrpcChannel _channel;
    private readonly Proto.FeatureService.FeatureServiceClient _client;
    private readonly Metadata _headers;

    public GrpcWriteRoundTripTests(EditableLayerRoundTrip roundTrip)
    {
        _roundTrip = roundTrip;
        _layer = roundTrip.Layer;
        _channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, roundTrip.Host.CreateHandler()),
        });
        _client = new Proto.FeatureService.FeatureServiceClient(_channel);
        _headers = new Metadata
        {
            { "X-API-Key", WebAppFixture.SharedAdminPassword },
            { "X-Honua-Test-Schema", roundTrip.Host.CurrentSchema! },
        };
    }

    private const string GrpcOutboxCarriesServiceLayerIndex =
        "gRPC edits resolve the outbox scope from the service-local layer index, so every edit rolls back.";

    public void Dispose() => _channel.Dispose();

    [IntegrationTest(Skip = GrpcOutboxCarriesServiceLayerIndex)]
    [Operation(Operations.Create, Operations.Update, Operations.Delete)]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeatures")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task ApplyEdits_InsertUpdateDelete_ReadsBackAndRecordsTheCatalogLayerId()
    {
        var added = await ApplyEditsAsync(request => request.Adds.Add(NewFeature("added")));
        var objectId = SucceededObjectId(added.AddResults);
        (await ReadNamesAsync(objectId)).Should().Equal("added");

        var updated = await ApplyEditsAsync(request => request.Updates.Add(Renamed(objectId, "updated")));
        SucceededObjectId(updated.UpdateResults).Should().Be(objectId);
        (await ReadNamesAsync(objectId)).Should().Equal("updated");

        var deleted = await ApplyEditsAsync(request => request.Deletes.Add(objectId));
        SucceededObjectId(deleted.DeleteResults).Should().Be(objectId);
        (await ReadNamesAsync(objectId)).Should().BeEmpty();

        await AssertOutboxCarriesCatalogLayerIdAsync(objectId);
    }

    [IntegrationTest(Skip = GrpcOutboxCarriesServiceLayerIndex)]
    [Operation(Operations.Create, Operations.Update, Operations.Delete)]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyServiceEdits")]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeatures")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyServiceEdits")]
    public async Task ApplyServiceEdits_InsertUpdateDelete_ReadsBackAndRecordsTheCatalogLayerId()
    {
        var added = await ApplyServiceEditsAsync(edits => edits.Adds.Add(NewFeature("added")));
        var objectId = SucceededObjectId(added.AddResults);
        (await ReadNamesAsync(objectId)).Should().Equal("added");

        var updated = await ApplyServiceEditsAsync(edits => edits.Updates.Add(Renamed(objectId, "updated")));
        SucceededObjectId(updated.UpdateResults).Should().Be(objectId);
        (await ReadNamesAsync(objectId)).Should().Equal("updated");

        var deleted = await ApplyServiceEditsAsync(edits => edits.Deletes.Add(objectId));
        SucceededObjectId(deleted.DeleteResults).Should().Be(objectId);
        (await ReadNamesAsync(objectId)).Should().BeEmpty();

        await AssertOutboxCarriesCatalogLayerIdAsync(objectId);
    }

    private async Task AssertOutboxCarriesCatalogLayerIdAsync(long objectId)
    {
        var outbox = await _roundTrip.ReadOutboxAsync(objectId);
        outbox.Select(row => row.Operation).Should().Equal("create", "update", "delete");
        outbox.Should().OnlyContain(row => row.LayerId == _layer.CatalogLayerId && row.JoinedChangeLogLayerId == _layer.CatalogLayerId);
    }

    private static Proto.Feature NewFeature(string name) => new()
    {
        Geometry = new Proto.Geometry { Point = new Proto.PointGeometry { X = -157.81, Y = 21.31 } },
        Attributes = { ["name"] = new Proto.AttributeValue { StringValue = name } },
    };

    private static Proto.Feature Renamed(long objectId, string name) => new()
    {
        Id = objectId,
        Attributes = { ["name"] = new Proto.AttributeValue { StringValue = name } },
    };

    private static long SucceededObjectId(IEnumerable<Proto.EditResult> results)
    {
        var result = results.Should().ContainSingle().Subject;
        result.Success.Should().BeTrue(result.Error?.Message);
        return result.ObjectId;
    }

    private async Task<Proto.ApplyEditsResponse> ApplyEditsAsync(Action<Proto.ApplyEditsRequest> edit)
    {
        var request = new Proto.ApplyEditsRequest { ServiceId = _layer.ServiceName, LayerId = _layer.LayerIndex, RollbackOnFailure = true };
        edit(request);
        return await _client.ApplyEditsAsync(request, _headers);
    }

    private async Task<Proto.ApplyEditsResponse> ApplyServiceEditsAsync(Action<Proto.ServiceLayerEdits> edit)
    {
        var edits = new Proto.ServiceLayerEdits { LayerId = _layer.LayerIndex };
        edit(edits);
        var request = new Proto.ApplyServiceEditsRequest { ServiceId = _layer.ServiceName, RollbackOnFailure = true, Edits = { edits } };
        var response = await _client.ApplyServiceEditsAsync(request, _headers);
        response.Error.Should().BeNull(response.Error?.Message);
        return response.Results.Should().ContainSingle(result => result.LayerId == _layer.LayerIndex).Subject.Results;
    }

    private async Task<string[]> ReadNamesAsync(long objectId)
    {
        var query = new Proto.QueryFeaturesRequest { ServiceId = _layer.ServiceName, LayerId = _layer.LayerIndex, OutFields = { "name" } };
        query.ObjectIds.Add(objectId);
        var response = await _client.QueryFeaturesAsync(query, _headers);
        return [.. response.Features.Select(feature => feature.Attributes["name"].StringValue)];
    }
}
