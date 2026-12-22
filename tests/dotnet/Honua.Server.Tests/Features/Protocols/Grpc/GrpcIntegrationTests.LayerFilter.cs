// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Grpc.Core;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed partial class GrpcIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeatures")]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeaturesStream")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeaturesStream")]
    public async Task QueryFeatures_PublishedLayerFilter_LimitsUnaryAndStreamedRows()
    {
        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = WebAppFixture.TestServiceId,
            LayerId = WebAppFixture.TestLayerId,
        };
        (await _client.QueryFeaturesAsync(request, _headers)).Features.Should().HaveCountGreaterThan(1);

        _fixture.MutateV2Graph(static graph => graph with
        {
            Publications = [.. graph.Publications.Select(static layer => layer.LayerIndex == WebAppFixture.TestLayerId
                ? layer with { PermanentFilter = new MetadataV2PermanentFilter { Expression = "objectid = 1" } }
                : layer)],
        });

        var unary = await _client.QueryFeaturesAsync(request, _headers);
        var streamedIds = new List<long>();
        using var call = _client.QueryFeaturesStream(request, _headers);
        await foreach (var page in call.ResponseStream.ReadAllAsync())
        {
            streamedIds.AddRange(page.Features.Select(static feature => feature.Id));
        }

        unary.Features.Select(static feature => feature.Id).Should().Equal(1L);
        streamedIds.Should().Equal(1L);
    }
}
