// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Honua.Server.Tests.Infrastructure;
using Honua.ServiceDefaults;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.Query)]
public sealed class UnreadableLayerLogTests(UnreadableLayerHost host) : IClassFixture<UnreadableLayerHost>
{
    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task RequestLine_CarriesTheCodeInTheBody()
    {
        await host.QueryErrorCodeAsync(UnreadableLayerHost.UnreadableLayerQuery);
        await host.QueryErrorCodeAsync(UnreadableLayerHost.ReadableLayerQuery);

        var failed = RequestLines("/rest/services/test/FeatureServer/1/query").Last();
        Assert.Equal("500", failed.Properties["ErrorCode"]?.ToString());
        var answered = RequestLines("/rest/services/test/FeatureServer/0/query").Last();
        Assert.False(answered.Properties.ContainsKey("ErrorCode"));
    }

    [IntegrationTheory]
    [InlineData("INIMAGE")]
    [InlineData("BLANK")]
    [Protocol(TestProtocols.Wms13)]
    [Operation(Operations.Wms)]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public async Task MapErrorDrawnAsAnImage_CountsAsAServerError(string exceptions)
    {
        const string path = "/ogc/services/test/wms";
        var errorsBefore = CountErrors(HonuaTelemetry.Protocols.OgcMaps);

        using var response = await host.App.Client.GetAsync(
            $"{path}?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS={WebAppFixture.TestServiceId}:Related_Test_Layer_1&STYLES=&CRS=CRS:84&BBOX=-158,21,-157,22" +
            $"&WIDTH=64&HEIGHT=64&FORMAT=image/png&EXCEPTIONS={exceptions}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("500", RequestLines(path).Last().Properties.GetValueOrDefault("ErrorCode")?.ToString());
        Assert.Equal(errorsBefore + 1, CountErrors(HonuaTelemetry.Protocols.OgcMaps));
    }

    private static long CountErrors(string protocol)
        => HonuaTelemetry.GetServingLatencySnapshot().Protocols.SingleOrDefault(item => item.Protocol == protocol)?.ErrorCount ?? 0;

    private IEnumerable<CapturedLogEvent> RequestLines(string path)
        => host.Logs.Events.Where(entry =>
            entry.Properties.ContainsKey("HonuaProtocol") && entry.Properties["RequestPath"]?.ToString()?.Trim('"') == path);
}
