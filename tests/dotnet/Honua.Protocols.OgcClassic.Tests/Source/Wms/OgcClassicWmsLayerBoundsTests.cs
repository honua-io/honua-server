// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

[Collection("Database")]
[Protocol(TestProtocols.Wms13)]
public sealed class OgcClassicWmsLayerBoundsTests : IAsyncLifetime
{
    private const string GetMapQuery =
        "?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&CRS=CRS:84&BBOX=-180,-90,180,90" +
        "&WIDTH=8&HEIGHT=8&FORMAT=image/png";

    private readonly IFeatureReader _reader = Substitute.For<IFeatureReader>();
    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync()
    {
        _reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(0, []));
        _fixture.ReplaceRequestService(_reader);
        await _fixture.InitializeAsync();
        // Keep the request on the plain render path: no TIME dimension resolution.
        _fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, clearTemporal: true);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_QueryOnlyReader_ResolvesNearestTime()
    {
        var layer = WebAppFixture.TestLayerId;
        var before = new DateTimeOffset(2024, 6, 15, 11, 0, 0, TimeSpan.Zero);
        _fixture.UpdateV2ResourceMetadata(layer, temporal: new MetadataV2ObjectTemporal { StartTimeField = "timestamp" });
        _reader.GetTemporalExtentAsync(layer, "timestamp", TemporalPropertyType.DateTime, Arg.Any<CancellationToken>())
            .Returns(TemporalExtentResult.Create(before, before.AddHours(2)));
        var candidate = Feature.Create(17, null, ImmutableDictionary<string, object?>.Empty.Add("timestamp", before));
        _reader.QueryAsync(layer, Arg.Is<FeatureQuery>(q =>
            q.Limit == 1 && q.ExcludeGeometry && q.TemporalFilter.HasValue && q.TemporalFilter.Value.End.HasValue),
            Arg.Any<CancellationToken>()).Returns(QueryResult<Feature>.Create(1, [candidate]));

        var response = await _fixture.Client.GetAsync(
            WmsPath("mapserver") + GetMapQuery + $"&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&TIME=2024-06-15T12:00:00Z");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        response.Headers.GetValues("Warning").Should().ContainSingle(v => v.Contains("time=2024-06-15T11:00:00Z", StringComparison.Ordinal));
        await _reader.Received(2).QueryAsync(layer, Arg.Is<FeatureQuery>(q =>
            q.Limit == 1 && q.ExcludeGeometry && q.OrderBy.HasValue), Arg.Any<CancellationToken>());
    }

    [IntegrationTheory]
    [InlineData("mapserver")]
    [InlineData("ogc")]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public async Task Wms_GetMap_DuplicateLayers_QueriesFeatureReaderOnce(string route)
    {
        const string layerName = WebAppFixture.TestOgcLayerName;
        var response = await _fixture.Client.GetAsync(
            WmsPath(route) + GetMapQuery + $"&LAYERS={layerName},{layerName},{layerName}&STYLES=,default,");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        await _reader.Received(1).QueryAsync(WebAppFixture.TestLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [IntegrationTheory]
    [InlineData("mapserver")]
    [InlineData("ogc")]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public async Task Wms_GetMap_LayersOverCap_ReturnsInvalidParameterValue(string route)
    {
        var layers = string.Join(',', Enumerable.Repeat(
            WebAppFixture.TestOgcLayerName,
            new QueryLimits().MaxMapLayersPerRequest + 1));

        var response = await _fixture.Client.GetAsync(
            WmsPath(route) + GetMapQuery + $"&LAYERS={layers}&STYLES=");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("ServiceExceptionReport");
        body.Should().Contain("InvalidParameterValue");
        body.Should().Contain("LAYERS");
        await _reader.DidNotReceiveWithAnyArgs().QueryAsync(default, default!, default);
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetFeatureInfo_DuplicateQueryLayers_QueriesFeatureReaderOnce()
    {
        const string layerName = WebAppFixture.TestOgcLayerName;
        var response = await _fixture.Client.GetAsync(
            WmsPath("mapserver") +
            "?SERVICE=WMS&REQUEST=GetFeatureInfo&VERSION=1.3.0&CRS=CRS:84&BBOX=-180,-90,180,90" +
            $"&WIDTH=256&HEIGHT=256&LAYERS={layerName},{layerName}&QUERY_LAYERS={layerName},{layerName},{layerName}" +
            "&INFO_FORMAT=application/json&I=41&J=74");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        await _reader.Received(1).QueryAsync(WebAppFixture.TestLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetFeatureInfo_QueryLayersOverCap_ReturnsInvalidParameterValue()
    {
        const string layer = WebAppFixture.TestOgcLayerName;
        var queryLayers = string.Join(',', Enumerable.Repeat(layer, new QueryLimits().MaxMapLayersPerRequest + 1));

        var response = await _fixture.Client.GetAsync(
            WmsPath("mapserver") +
            "?SERVICE=WMS&REQUEST=GetFeatureInfo&VERSION=1.3.0&CRS=CRS:84&BBOX=-180,-90,180,90" +
            $"&WIDTH=256&HEIGHT=256&LAYERS={layer}&QUERY_LAYERS={queryLayers}" +
            "&INFO_FORMAT=application/json&I=41&J=74");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("ServiceExceptionReport");
        body.Should().Contain("InvalidParameterValue");
        await _reader.DidNotReceiveWithAnyArgs().QueryAsync(default, default!, default);
    }

    private static string WmsPath(string route) => route switch
    {
        "ogc" => $"/ogc/services/{WebAppFixture.TestServiceId}/wms",
        _ => $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS"
    };
}
