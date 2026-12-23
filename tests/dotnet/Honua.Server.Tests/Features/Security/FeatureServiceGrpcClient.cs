// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.TestKit;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Security;

internal sealed class FeatureServiceGrpcClient(WebAppFixture app) : IDisposable
{
    private readonly GrpcChannel _channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
    {
        HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, app.CreateHandler()),
    });

    public Proto.FeatureService.FeatureServiceClient Service => new(_channel);

    public Metadata Headers { get; } = new() { { "X-Honua-Test-Schema", app.CurrentSchema! } };

    public void Dispose() => _channel.Dispose();
}
