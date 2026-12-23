// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using SkiaSharp;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const string LiveOnlyRowTimestamp = "2031-06-15T00:00:00Z";

    // Tile 3/2/5 of WebMercatorQuad holds (50, 50) and not the row present at publish, at (1, 1).
    private string FarRowWmtsTile =>
        $"/rest/services/{_serviceName}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0"
        + $"&LAYER={_serviceName}:Layer_{_tableName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=3&TILEROW=2&TILECOL=5";

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Protocol(TestProtocols.Admin, TestProtocols.MapServer)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapExport_RowInsertedAfterPublish_IsDrawn()
    {
        var layerIndex = await PublishThenInsertFarRowAsync();

        var image = await GetImageAsync(
            $"/rest/services/{_serviceName}/MapServer/export?bbox=49,49,51,51&bboxSR=4326&imageSR=4326"
            + $"&size=64,64&format=png32&transparent=true&layers=show:{layerIndex}&f=image");

        CountDrawnPixels(image).Should().BePositive();
    }

    [IntegrationTheory]
    [InlineData("""<PointSymbolizer><Graphic><Mark><WellKnownName>circle</WellKnownName><Fill><CssParameter name="fill"><ogc:Function name="Recode"><ogc:PropertyName>zone</ogc:PropertyName><ogc:Literal>12</ogc:Literal><ogc:Literal>#ff0000</ogc:Literal><ogc:Literal>13</ogc:Literal><ogc:Literal>#00ff00</ogc:Literal></ogc:Function></CssParameter></Fill></Mark><Size>30</Size></Graphic></PointSymbolizer>""")]
    [InlineData("""<ogc:Filter><ogc:PropertyIsEqualTo><ogc:PropertyName>zone</ogc:PropertyName><ogc:Literal>12</ogc:Literal></ogc:PropertyIsEqualTo></ogc:Filter><PointSymbolizer><Graphic><Mark><WellKnownName>circle</WellKnownName><Fill><CssParameter name="fill">#ff0000</CssParameter></Fill></Mark><Size>30</Size></Graphic></PointSymbolizer>""")]
    [Operation(Operations.Export)]
    [Protocol(TestProtocols.Admin, TestProtocols.MapServer)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapExport_SldNumberOnExactDecimalColumn_DrawsTheMatchingClass(string rule)
    {
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"ALTER TABLE public.{_tableName} ADD COLUMN zone numeric(10,2) NOT NULL DEFAULT 12;");
        TrackPublishedLayer(await PublishLayerAsync(
            SourceTablePublishRequest("Exact decimal classes", exactlyTypedFields: ["id", "name", "zone"])));
        using var sld = new StringContent($"""
            <StyledLayerDescriptor version="1.0.0" xmlns="http://www.opengis.net/sld" xmlns:ogc="http://www.opengis.net/ogc">
              <NamedLayer><Name>zones</Name><UserStyle><FeatureTypeStyle><Rule><Name>zone</Name>{rule}</Rule></FeatureTypeStyle></UserStyle></NamedLayer>
            </StyledLayerDescriptor>
            """, System.Text.Encoding.UTF8, "application/xml");
        using var imported = await _client.PostAsync($"/api/v1/admin/metadata/layers/{_layerId}/style/import-sld", sld);
        imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync());

        var image = await GetImageAsync(
            $"/rest/services/{_serviceName}/MapServer/export?bbox=0,0,2,2&bboxSR=4326&imageSR=4326"
            + $"&size=64,64&format=png32&transparent=true&layers=show:{_layerIndex}&f=image");

        using var bitmap = SKBitmap.Decode(image);
        bitmap.GetPixel(32, 32).Should().Be(new SKColor(255, 0, 0));
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Protocol(TestProtocols.Admin, TestProtocols.MapServer)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapExport_GeometryColumnDroppedAfterPublish_ReportsTheChangedSource()
    {
        var layer = await PublishLayerAsync(SourceTablePublishRequest("Dropped geometry render"));
        TrackPublishedLayer(layer);
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"ALTER TABLE public.{_tableName} DROP COLUMN geom;");

        using var response = await _client.GetAsync(
            $"/rest/services/{_serviceName}/MapServer/export?bbox=0,0,2,2&bboxSR=4326&imageSR=4326"
            + $"&size=64,64&format=png32&layers=show:{_layerIndex}&f=image");
        var body = await response.Content.ReadAsStringAsync();

        body.Should().Contain("\"code\":502").And.Contain("cannot be read");
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Protocol(TestProtocols.Admin, TestProtocols.MapServer)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task WmtsGetTile_RowInsertedAfterPublish_IsDrawn()
    {
        await PublishThenInsertFarRowAsync();

        var image = await GetImageAsync(FarRowWmtsTile);

        CountDrawnPixels(image).Should().BePositive();
    }

    [IntegrationTest]
    [Operation(Operations.Tile)]
    [Protocol(TestProtocols.Admin, TestProtocols.MapServer)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/tile/{z}/{y}/{x}")]
    public async Task MapServerTile_RowInsertedAfterPublish_IsDrawn()
    {
        await PublishThenInsertFarRowAsync();

        // Tile 3/2/5 holds (50, 50) and not the row present at publish, at (1, 1).
        var image = await GetImageAsync($"/rest/services/{_serviceName}/MapServer/tile/3/2/5");

        CountDrawnPixels(image).Should().BePositive();
    }

    [IntegrationTest]
    [Operation(Operations.Tile)]
    [Protocol(TestProtocols.Admin, TestProtocols.MapServer)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/tile/{z}/{y}/{x}")]
    public async Task MapServerTile_RowInsertedAfterTileWasServed_IsDrawn()
    {
        var layer = await PublishLayerAsync(SourceTablePublishRequest("Live source tile"));
        TrackPublishedLayer(layer);
        var tile = $"/rest/services/{_serviceName}/MapServer/tile/3/2/5";
        CountDrawnPixels(await GetImageAsync(tile)).Should().Be(0);
        await InsertPostGisFeatureAsync("Far feature", 500, 50, 50);

        // The extra parameter misses the output cache, as a request after its eviction would.
        var image = await GetImageAsync($"{tile}?afterEdit=1");

        CountDrawnPixels(image).Should().BePositive();
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Protocol(TestProtocols.Admin, TestProtocols.MapServer)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task WmtsGetTile_RowInsertedAfterTileWasServed_IsDrawn()
    {
        TrackPublishedLayer(await PublishLayerAsync(SourceTablePublishRequest("Live source WMTS tile")));
        CountDrawnPixels(await GetImageAsync(FarRowWmtsTile)).Should().Be(0);
        await InsertPostGisFeatureAsync("Far feature", 500, 50, 50);

        // The extra parameter misses the output cache, as a request after its eviction would.
        var image = await GetImageAsync($"{FarRowWmtsTile}&afterEdit=1");

        CountDrawnPixels(image).Should().BePositive();
    }

    [IntegrationTest]
    [Operation(Operations.Tile)]
    [Protocol(TestProtocols.Admin, TestProtocols.Mvt)]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task VectorTile_RowInsertedAfterTileWasServed_IsIncluded()
    {
        TrackPublishedLayer(await PublishLayerAsync(SourceTablePublishRequest("Live source vector tile")));
        var tile = $"/tiles/{_layerId}/0/0/0.mvt";
        var before = await _client.GetByteArrayAsync(tile);
        before.Should().NotBeEmpty();
        await InsertPostGisFeatureAsync("Far feature", 500, 50, 50);

        // The generation parameter misses the output cache, as a request after its eviction would.
        var after = await _client.GetByteArrayAsync($"{tile}?g=after-edit");

        after.Length.Should().BeGreaterThan(before.Length);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task FeatureServerTimeInfo_RowAddedAfterPublish_ExtendsTheTimeExtent()
    {
        var layerIndex = await PublishTemporalSourceThenAddLaterRowAsync();

        using var layer = JsonDocument.Parse(await _client.GetStringAsync(
            $"/rest/services/{_serviceName}/FeatureServer/{layerIndex}?f=json"));

        var end = layer.RootElement.GetProperty("timeInfo").GetProperty("timeExtent")[1].GetInt64();
        DateTimeOffset.FromUnixTimeMilliseconds(end).Should().Be(DateTimeOffset.Parse(LiveOnlyRowTimestamp, System.Globalization.CultureInfo.InvariantCulture));
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Admin, TestProtocols.OgcApiFeatures)]
    [Endpoint("GET /ogc/features/collections")]
    public async Task OgcCollectionTemporalExtent_RowAddedAfterPublish_IsIncluded()
    {
        await PublishTemporalSourceThenAddLaterRowAsync();

        var collections = await _client.GetStringAsync("/ogc/features/collections?f=json");

        collections.Should().Contain("2031-06-15");
    }

    private async Task<int> PublishThenInsertFarRowAsync()
    {
        var layer = await PublishLayerAsync(SourceTablePublishRequest("Live source render"));
        TrackPublishedLayer(layer);
        await InsertPostGisFeatureAsync("Far feature", 500, 50, 50);
        return _layerIndex!.Value;
    }

    private async Task<int> PublishTemporalSourceThenAddLaterRowAsync()
    {
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"ALTER TABLE public.{_tableName} ADD COLUMN valid_from timestamptz NOT NULL DEFAULT '2020-01-01T00:00:00Z';");
        var layer = await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = $"Layer {_tableName}",
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            PrimaryKey = "id",
            Fields = ["id", "name", "population", "valid_from"],
            ServiceName = _serviceName,
            Enabled = true
        });
        TrackPublishedLayer(layer);
        using var timeInfo = new StringContent(
            """{"timeInfo":{"startTimeField":"valid_from"}}""", System.Text.Encoding.UTF8, "application/json");
        (await _client.PutAsync($"/api/v1/admin/services/{_serviceName}/layers/{_layerIndex}/metadata", timeInfo))
            .EnsureSuccessStatusCode();
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"INSERT INTO public.{_tableName} (name, population, geom, valid_from) "
            + $"VALUES ('Later feature', 1, ST_SetSRID(ST_Point(2, 2), 4326), '{LiveOnlyRowTimestamp}');");
        return _layerIndex!.Value;
    }

    private async Task<byte[]> GetImageAsync(string url)
    {
        using var response = await _client.GetAsync(url);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(bytes));
        return bytes;
    }

    private static int CountDrawnPixels(byte[] png)
    {
        using var bitmap = SKBitmap.Decode(png);
        return bitmap.Pixels.Count(static pixel => pixel.Alpha > 0);
    }
}
