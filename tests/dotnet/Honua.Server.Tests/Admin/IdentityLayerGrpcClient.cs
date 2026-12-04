// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.TestKit;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Admin;

internal sealed record IdentityLayerAddress(string ServiceId, int LayerIndex);

// Creates, updates and deletes features of one published layer over gRPC-Web on the test host.
internal sealed class IdentityLayerGrpcClient : IDisposable
{
    private readonly GrpcChannel _channel;
    private readonly Proto.FeatureService.FeatureServiceClient _client;
    private readonly Metadata _headers;
    private readonly IdentityLayerAddress _address;

    public IdentityLayerGrpcClient(WebAppFixture host, IdentityLayerAddress address)
    {
        _channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, host.CreateHandler())
        });
        _client = new Proto.FeatureService.FeatureServiceClient(_channel);
        _headers = [new Metadata.Entry("X-API-Key", WebAppFixture.SharedAdminPassword)];
        if (host.CurrentSchema is not null)
        {
            _headers.Add("X-Honua-Test-Schema", host.CurrentSchema);
        }

        _address = address;
    }

    public async Task<long> AddAsync(string name)
    {
        var request = NewRequest();
        request.Adds.Add(new Proto.Feature
        {
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = name } },
            Geometry = new Proto.Geometry { Point = new Proto.PointGeometry { X = 2, Y = 2 } }
        });
        var result = (await _client.ApplyEditsAsync(request, _headers)).AddResults.Should().ContainSingle().Subject;
        result.Success.Should().BeTrue(result.ToString());
        return result.ObjectId;
    }

    public async Task RenameAsync(long id, string name)
    {
        var request = NewRequest();
        request.Updates.Add(new Proto.Feature
        {
            Id = id,
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = name } }
        });
        var result = (await _client.ApplyEditsAsync(request, _headers)).UpdateResults.Should().ContainSingle().Subject;
        result.Success.Should().BeTrue(result.ToString());
    }

    public async Task DeleteAsync(long id)
    {
        var request = NewRequest();
        request.Deletes.Add(id);
        var result = (await _client.ApplyEditsAsync(request, _headers)).DeleteResults.Should().ContainSingle().Subject;
        result.Success.Should().BeTrue(result.ToString());
    }

    public void Dispose() => _channel.Dispose();

    private Proto.ApplyEditsRequest NewRequest() => new()
    {
        ServiceId = _address.ServiceId,
        LayerId = _address.LayerIndex,
        RollbackOnFailure = true
    };
}
