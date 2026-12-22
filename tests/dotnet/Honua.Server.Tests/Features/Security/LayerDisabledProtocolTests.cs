// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Security;

// A layer withdrawn from one protocol is neither listed nor served there, and its service keeps serving its other layers.
[Collection("Database")]
[Operation(Operations.GetMetadata)]
public sealed class LayerDisabledProtocolTests : IAsyncLifetime
{
    private const string LayerName = "Test Layer";
    private const string OtherLayerName = "Related Test Layer 1";
    private const string Services = $"/rest/services/{WebAppFixture.TestServiceId}";

    private readonly WebAppFixture _fixture = new();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.MapServer, TestProtocols.ODataV4, TestProtocols.Stac, TestProtocols.OgcApiFeatures)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}")]
    [Endpoint("GET /odata/Layers")]
    [Endpoint("GET /odata/Features({layerId})")]
    [Endpoint("GET /stac/collections")]
    [Endpoint("GET /stac/collections/{collectionId}")]
    [Endpoint("GET /ogc/features/collections")]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    [InlineData(ServiceProtocols.FeatureServer, $"{Services}/FeatureServer?f=json", $"{Services}/FeatureServer/0?f=json")]
    [InlineData(ServiceProtocols.FeatureServer, $"{Services}/FeatureServer?f=json", $"{Services}/FeatureServer/0/query?where=1=1&f=json")]
    [InlineData(ServiceProtocols.MapServer, $"{Services}/MapServer?f=json", $"{Services}/MapServer/0?f=json")]
    [InlineData(ServiceProtocols.MapServer, $"{Services}/MapServer/layers?f=json", $"{Services}/MapServer/0/query?where=1=1&f=json")]
    [InlineData(ServiceProtocols.OData, "/odata/Layers", "/odata/Features(0)")]
    [InlineData(ServiceProtocols.Stac, "/stac/collections", "/stac/collections/0")]
    [InlineData(ServiceProtocols.OgcFeatures, "/ogc/features/collections?f=json", "/ogc/features/collections/0?f=json")]
    public async Task DisabledOnLayer_LayerIsNeitherListedNorServed(string protocol, string listing, string layer)
    {
        (await ListsLayerAsync(listing)).Should().BeTrue("the layer is served until it is withdrawn");
        (await IsServedAsync(layer)).Should().BeTrue();

        WithdrawLayer(protocol);

        (await ListsLayerAsync(listing)).Should().BeFalse();
        (await IsServedAsync(layer)).Should().BeFalse();
        (await _fixture.Client.GetStringAsync(listing)).Should().Contain(OtherLayerName);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.VectorTileServer)]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/tile/{z}/{y}/{x}.pbf")]
    public async Task DisabledOnLayer_ServiceHasNoVectorTileOfTheLayer()
    {
        const string tile = $"{Services}/VectorTileServer/tile/0/0/0.pbf";
        using var before = await _fixture.Client.GetAsync(tile);

        WithdrawLayer(ServiceProtocols.VectorTileServer);

        using var after = await _fixture.Client.GetAsync(tile);
        before.StatusCode.Should().Be(HttpStatusCode.OK);
        after.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.StaticMap)]
    [Endpoint("GET /static/{serviceId}/bbox/{bbox}/{dimensions}.{format}")]
    public async Task MapServerDisabledOnLayers_StaticMapDrawsNothing()
    {
        const string map = $"/static/{WebAppFixture.TestServiceId}/bbox/-123,37,-122,38/64x64.png";
        _fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, clearTemporal: true);
        var before = await _fixture.Client.GetByteArrayAsync(map);

        _fixture.MutateV2Graph(static graph => graph with
        {
            Publications = [.. graph.Publications.Select(static layer => layer with { DisabledProtocols = [ServiceProtocols.MapServer] })],
        });

        CountVisiblePixels(before).Should().BeGreaterThan(0);
        CountVisiblePixels(await _fixture.Client.GetByteArrayAsync(map)).Should().Be(0);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Grpc)]
    [Endpoint("POST /geospatial.v1.FeatureService/DescribeService")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DescribeService")]
    public async Task GrpcDisabledOnLayer_ServiceDescriptionOmitsTheLayer()
    {
        using var channel = CreateGrpcChannel();
        var client = new Proto.FeatureService.FeatureServiceClient(channel);
        var request = new Proto.DescribeServiceRequest { ServiceId = WebAppFixture.TestServiceId };
        var headers = new Metadata { { "X-Honua-Test-Schema", _fixture.CurrentSchema! } };
        var before = await client.DescribeServiceAsync(request, headers);

        WithdrawLayer("Grpc");

        var after = await client.DescribeServiceAsync(request, headers);
        before.ToString().Should().Contain($"\"{LayerName}\"");
        after.ToString().Should().NotContain($"\"{LayerName}\"").And.Contain(OtherLayerName);
    }

    private GrpcChannel CreateGrpcChannel() => GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
    {
        HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, _fixture.CreateHandler()),
    });

    private void WithdrawLayer(string protocol)
        => _fixture.MutateV2Graph(graph => graph with
        {
            Publications = [.. graph.Publications.Select(layer => layer.LayerIndex == WebAppFixture.TestLayerId
                ? layer with { DisabledProtocols = [protocol] }
                : layer)],
        });

    private async Task<bool> ListsLayerAsync(string url)
        => (await _fixture.Client.GetStringAsync(url)).Contains($"\"{LayerName}\"", StringComparison.Ordinal);

    private async Task<bool> IsServedAsync(string url)
    {
        using var response = await _fixture.Client.GetAsync(url);
        if (!response.IsSuccessStatusCode)
        {
            return false;
        }

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return !json.RootElement.TryGetProperty("error", out _);
    }

    private static int CountVisiblePixels(byte[] png)
    {
        using var image = SkiaSharp.SKBitmap.Decode(png);
        return image!.Pixels.Count(static pixel => pixel.Alpha > 0 && (pixel.Red < 250 || pixel.Green < 250 || pixel.Blue < 250));
    }
}
