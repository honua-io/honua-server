// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ServiceDefaults;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

// Makes layer 1 really fail in PostgreSQL (ERRCODE XX001) across protocol families and verifies
// each protocol's serving error count rises while healthy layer 0 leaves it unchanged.
[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.Query)]
public sealed class ServingErrorCountByProtocolTests(UnreadableLayerHost host) : IClassFixture<UnreadableLayerHost>
{
    [IntegrationTheory]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [InlineData(
        HonuaTelemetry.Protocols.FeatureServer,
        "/rest/services/test/FeatureServer/1/query?where=1%3D1&outFields=*&f=json",
        "/rest/services/test/FeatureServer/0/query?where=1%3D1&outFields=*&f=json")]
    [InlineData(
        HonuaTelemetry.Protocols.MapServer,
        "/rest/services/test/MapServer/1/query?where=1%3D1&outFields=*&f=json",
        "/rest/services/test/MapServer/0/query?where=1%3D1&outFields=*&f=json")]
    [InlineData(
        HonuaTelemetry.Protocols.OgcFeatures,
        "/ogc/features/collections/1/items",
        "/ogc/features/collections/0/items")]
    [InlineData(
        HonuaTelemetry.Protocols.OgcMaps,
        "/ogc/services/test/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=test:Related_Test_Layer_1&STYLES=&CRS=CRS:84&BBOX=-158,21,-157,22&WIDTH=64&HEIGHT=64&FORMAT=image/png",
        "/ogc/services/test/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=test:Test_Layer&STYLES=&CRS=CRS:84&BBOX=-158,21,-157,22&WIDTH=64&HEIGHT=64&FORMAT=image/png")]
    [InlineData(
        HonuaTelemetry.Protocols.Wfs20,
        "/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=test:Related_Test_Layer_1",
        "/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=test:Test_Layer")]
    [InlineData(
        HonuaTelemetry.Protocols.OData,
        "/odata/Features(1)",
        "/odata/Features(0)")]
    public async Task UnreadableLayer_IncrementsProtocolServingErrorCount(
        string protocol,
        string failingPath,
        string healthyPath)
    {
        var beforeHealthy = CountErrors(protocol);
        using var healthyResponse = await host.App.Client.GetAsync(healthyPath);
        Assert.True(healthyResponse.IsSuccessStatusCode, $"{protocol} healthy layer returned {(int)healthyResponse.StatusCode}");
        Assert.Equal(beforeHealthy, CountErrors(protocol));

        using var failingResponse = await host.App.Client.GetAsync(failingPath);
        Assert.NotNull(failingResponse);
        Assert.Equal(beforeHealthy + 1, CountErrors(protocol));
    }

    private static long CountErrors(string protocol)
        => HonuaTelemetry.GetServingLatencySnapshot().Protocols
            .SingleOrDefault(item => item.Protocol == protocol)?.ErrorCount ?? 0;
}
