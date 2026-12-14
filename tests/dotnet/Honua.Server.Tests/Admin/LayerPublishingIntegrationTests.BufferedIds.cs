// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task PublishLayer_BufferedIds_ResolvesPostGisReaderOnceAndReturnsProtobufIds()
    {
        await InsertPostGisFeatureAsync("Second feature", 200, 2d, 2d);
        TrackPublishedLayer(await PublishLayerAsync(SourceTablePublishRequest("Bounded object IDs")));
        var serviceId = _fixture.GetCurrentV2GraphSnapshot().Graph.Services
            .Single(service => service.Metadata.Name == _serviceName).Metadata.Id;
        var resolutions = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "Honua.Core.FeatureStore",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "featurestore.resolve_reader" &&
                    activity.GetTagItem("service.id") as string == serviceId)
                {
                    Interlocked.Increment(ref resolutions);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        using var response = await _client.GetAsync(
            $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/query?f=pbf&where=1%3D1&returnIdsOnly=true&orderByFields=id");
        response.Be200Ok();
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/x-protobuf");
        var (fieldName, ids) = FeatureServerEndpointTests.DecodePbfIds(await response.Content.ReadAsByteArrayAsync());
        fieldName.Should().Be("id");
        ids.Should().Equal(1UL, 2UL);
        resolutions.Should().Be(1);
    }
}
