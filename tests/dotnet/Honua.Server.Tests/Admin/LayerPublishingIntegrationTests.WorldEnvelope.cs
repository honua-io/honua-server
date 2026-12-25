// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTheory]
    [InlineData("-230,-125,230,125", StationCount)]
    [InlineData("-170,-95,170,95", StationCount)]
    [InlineData("-190,-80,190,80", StationCount)]
    [InlineData("-149.5,-71,-148.5,-69", 1)]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_EnvelopeReachingPastTheWorld_ReturnsTheFeaturesInside(string envelope, int expected)
    {
        var stations = await PublishStationsAsync();

        using var ids = await QueryLayerAsync(stations, $"geometry={envelope}&geometryType=esriGeometryEnvelope&inSR=4326&returnIdsOnly=true");

        ids.RootElement.GetProperty("objectIds").GetArrayLength().Should().Be(expected);
    }

    [IntegrationTheory]
    [InlineData("10,20,20,10")]
    [InlineData("0,100,10,110")]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_EnvelopeThatIsNoAreaOfTheWorld_IsRefused(string envelope)
    {
        var stations = await PublishStationsAsync();

        using var response = await _client.GetAsync(
            $"{LayerPath(stations)}/query?f=json&geometry={envelope}&geometryType=esriGeometryEnvelope&inSR=4326&returnIdsOnly=true");

        await response.AssertGeoServicesErrorAsync(400);
    }
}
