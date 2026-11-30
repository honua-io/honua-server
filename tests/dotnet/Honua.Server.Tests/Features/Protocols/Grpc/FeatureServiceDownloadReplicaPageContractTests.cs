// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

[Collection("Database")]
[Protocol(TestProtocols.Grpc)]
public sealed class FeatureServiceDownloadReplicaPageContractTests(WebAppFixture fixture) : IClassFixture<WebAppFixture>
{
    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.FeatureService/DownloadReplicaPage")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DownloadReplicaPage")]
    public async Task DownloadReplicaPage_WhenNotYetImplemented_ReturnsUnimplemented()
    {
        var grpcWebHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, fixture.CreateHandler());
        using var channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = grpcWebHandler });
        var client = new Proto.FeatureService.FeatureServiceClient(channel);

        var headers = new Metadata();
        if (fixture.CurrentSchema is not null)
        {
            headers.Add("X-Honua-Test-Schema", fixture.CurrentSchema);
        }

        var act = async () => await client.DownloadReplicaPageAsync(
            new Proto.DownloadReplicaPageRequest { ServiceId = "test", LayerId = 0 },
            headers);

        (await act.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.Unimplemented);
    }
}
