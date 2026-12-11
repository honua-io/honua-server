// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures, TestProtocols.Stac)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /stac/collections/{collectionId}/items")]
    public async Task PublishWithTemporalColumn_DrivesTimeFilteringConsistentlyAcrossProtocols()
    {
        await PublishObservedLayerAsync();

        var layerMetadata = await ReadJsonAsync($"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}?f=json");
        layerMetadata.GetProperty("timeInfo").GetProperty("startTimeField").GetString().Should().Be("observed_at");
        var collection = await ReadJsonAsync($"/ogc/features/collections/{_layerId}?f=json");
        collection.GetProperty("extent").GetProperty("temporal").GetProperty("interval")[0][0].GetString()
            .Should().NotBeNullOrEmpty();

        var start = LastObservation.AddDays(-1);
        var end = LastObservation.AddDays(1);
        var interval = Uri.EscapeDataString($"{start:yyyy-MM-ddTHH:mm:ssZ}/{end:yyyy-MM-ddTHH:mm:ssZ}");

        var geoServices = await ReadJsonAsync(
            $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/query?where=1%3D1&returnCountOnly=true&f=json" +
            $"&time={start.ToUnixTimeMilliseconds()},{end.ToUnixTimeMilliseconds()}");
        var ogc = await ReadJsonAsync($"/ogc/features/collections/{_layerId}/items?f=json&datetime={interval}");
        var stac = await ReadJsonAsync($"/stac/collections/{_layerId}/items?datetime={interval}");

        geoServices.GetProperty("count").GetInt32().Should().Be(1);
        ogc.GetProperty("numberMatched").GetInt32().Should().Be(1);
        stac.GetProperty("features").GetArrayLength().Should().Be(1);
    }
}
