// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Export)]
    [Protocol(TestProtocols.Admin, TestProtocols.OgcApiMaps)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task OgcCollectionMap_RowInsertedAfterPublish_IsDrawn()
    {
        await PublishThenInsertFarRowAsync();

        var image = await GetImageAsync(
            $"/ogc/maps/collections/{_layerId}/map?bbox=49,49,51,51&width=64&height=64&transparent=true&f=png");

        CountDrawnPixels(image).Should().BePositive();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Protocol(TestProtocols.Admin, TestProtocols.OgcApiMaps)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task OgcCollectionMap_SourceTableDroppedAfterPublish_ReportsTheMissingSource()
    {
        var layer = await PublishLayerAsync(SourceTablePublishRequest("Dropped source map"));
        TrackPublishedLayer(layer);
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE public.{_tableName};");

        using var response = await _client.GetAsync(
            $"/ogc/maps/collections/{_layerId}/map?bbox=0,0,2,2&width=64&height=64&f=png");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway, body);
        body.Should().Contain("source table no longer exists");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Protocol(TestProtocols.Admin, TestProtocols.VectorTileServer)]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    public async Task TileJson_RowInsertedAfterPublish_BoundsCoverIt()
    {
        await PublishThenInsertFarRowAsync();

        using var tileJson = JsonDocument.Parse(await _client.GetStringAsync($"/tiles/{_layerId}/tile.json"));

        var bounds = tileJson.RootElement.GetProperty("bounds");
        bounds[2].GetDouble().Should().BeGreaterThanOrEqualTo(50, bounds.GetRawText());
        bounds[3].GetDouble().Should().BeGreaterThanOrEqualTo(50, bounds.GetRawText());
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Protocol(TestProtocols.Admin, TestProtocols.Stac)]
    [Endpoint("GET /stac/collections/{collectionId}")]
    public async Task StacCollection_RowInsertedAfterPublish_ExtentCoversIt()
    {
        await PublishThenInsertFarRowAsync();

        using var collection = JsonDocument.Parse(await _client.GetStringAsync($"/stac/collections/{_layerId}"));

        var bbox = collection.RootElement.GetProperty("extent").GetProperty("spatial").GetProperty("bbox")[0];
        bbox[2].GetDouble().Should().BeGreaterThanOrEqualTo(50, bbox.GetRawText());
        bbox[3].GetDouble().Should().BeGreaterThanOrEqualTo(50, bbox.GetRawText());
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Protocol(TestProtocols.Admin, TestProtocols.Stac)]
    [Endpoint("GET /stac/collections/{collectionId}")]
    public async Task StacCollection_SourceTableDroppedAfterPublish_ReportsTheMissingSource()
    {
        var layer = await PublishLayerAsync(SourceTablePublishRequest("Dropped source STAC"));
        TrackPublishedLayer(layer);
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE public.{_tableName};");

        using var response = await _client.GetAsync($"/stac/collections/{_layerId}");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway, body);
        body.Should().Contain("source table no longer exists");
    }
}
