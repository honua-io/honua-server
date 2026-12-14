// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Styling;

// A categorised renderer saved through OGC API Styles is what every map output draws and lists.
[Collection("Database")]
[Protocol(TestProtocols.OgcApiStyles)]
public sealed class CategorisedRendererProtocolTests : IAsyncLifetime
{
    private const string DrawingInfoMediaType = "application/vnd.esri.drawinginfo+json";
    private const string Bbox4326LatLon = "37,-123,38,-122";
    private const string Bbox3857 = "-13692297.3676,4439106.7873,-13580977.8768,4579425.8129";

    private static readonly SKColor Grey = new(128, 128, 128);
    private static readonly SKColor Red = new(230, 0, 0);
    private static readonly SKColor Blue = new(0, 0, 230);

    private const string CategoryDrawingInfo = """
        {
          "renderer": {
            "type": "uniqueValue",
            "field1": "category",
            "defaultSymbol": { "type": "esriSMS", "style": "esriSMSCircle", "color": [128, 128, 128, 255], "size": 10 },
            "defaultLabel": "Other",
            "uniqueValueInfos": [
              { "value": "test", "label": "Tested", "symbol": { "type": "esriSMS", "style": "esriSMSCircle", "color": [230, 0, 0, 255], "size": 10 } },
              { "value": "sample", "label": "Sampled", "symbol": { "type": "esriSMS", "style": "esriSMSSquare", "color": [0, 0, 230, 255], "size": 14 } }
            ]
          }
        }
        """;

    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        // WMS applies a default TIME to temporal layers; draw every seeded feature.
        _fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, clearTemporal: true);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Protocol(TestProtocols.Wms13)]
    [Operation(Operations.Wms)]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task UniqueValueRenderer_IsDrawnPerClassByWmsGetMapAndExport()
    {
        await PutDrawingInfoAsync(CategoryDrawingInfo);

        var ogcWms = await GetPngAsync(
            $"/ogc/services/{WebAppFixture.TestServiceId}/wms?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0" +
            $"&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&CRS=EPSG:4326&BBOX={Bbox4326LatLon}" +
            "&WIDTH=256&HEIGHT=256&FORMAT=image/png&TRANSPARENT=true");
        var mapServerWms = await GetPngAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0" +
            $"&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&CRS=EPSG:3857&BBOX={Bbox3857}" +
            "&WIDTH=256&HEIGHT=256&FORMAT=image/png&TRANSPARENT=true");
        var export = await GetPngAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export" +
            "?bbox=-123,37,-122,38&bboxSR=4326&imageSR=4326&size=256,256&format=png32&transparent=true&f=image");

        foreach (var image in new[] { export, ogcWms, mapServerWms })
        {
            HasPixel(image, Red).Should().BeTrue("features in the 'test' class draw with that class's symbol");
            HasPixel(image, Blue).Should().BeTrue("features in the 'sample' class draw with that class's symbol");
            HasPixel(image, Grey).Should().BeFalse("every seeded feature belongs to a class");
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wms13)]
    [Operation(Operations.Wms)]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public async Task UniqueValueRenderer_IsListedPerClassByWmsGetLegendGraphic()
    {
        await PutDrawingInfoAsync(CategoryDrawingInfo);

        var legend = await GetPngAsync(
            $"/ogc/services/{WebAppFixture.TestServiceId}/wms?SERVICE=WMS&REQUEST=GetLegendGraphic&VERSION=1.3.0" +
            $"&LAYER={WebAppFixture.TestOgcLayerName}&FORMAT=image/png");

        HasPixel(legend, Red).Should().BeTrue("the legend lists the 'test' class");
        HasPixel(legend, Blue).Should().BeTrue("the legend lists the 'sample' class");
        HasPixel(legend, Grey).Should().BeTrue("the legend lists the default symbol");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.MapServer)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/legend")]
    public async Task UniqueValueRenderer_IsListedPerClassWithLabelsByMapServerLegend()
    {
        await PutDrawingInfoAsync(CategoryDrawingInfo);

        var body = await GetTextAsync($"/rest/services/{WebAppFixture.TestServiceId}/MapServer/legend?f=json");

        using var document = JsonDocument.Parse(body);
        var entries = document.RootElement.GetProperty("layers").EnumerateArray()
            .Single(layer => layer.GetProperty("layerId").GetInt32() == WebAppFixture.TestLayerId)
            .GetProperty("legend").EnumerateArray()
            .Select(entry => (
                Label: entry.GetProperty("label").GetString(),
                Values: entry.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Array
                    ? string.Join(",", values.EnumerateArray().Select(value => value.GetString()))
                    : null))
            .ToList();

        entries.Should().Equal(("Tested", "test"), ("Sampled", "sample"), ("Other", null));
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}")]
    public async Task UniqueValueRenderer_ReadsBackWithLabelsAndMarkerStyles()
    {
        await PutDrawingInfoAsync(CategoryDrawingInfo);

        foreach (var family in new[] { "FeatureServer", "MapServer" })
        {
            var body = await GetTextAsync($"/rest/services/{WebAppFixture.TestServiceId}/{family}/{WebAppFixture.TestLayerId}?f=json");
            using var document = JsonDocument.Parse(body);
            var renderer = document.RootElement.GetProperty("drawingInfo").GetProperty("renderer");

            renderer.GetProperty("uniqueValueInfos").EnumerateArray()
                .Select(info => (
                    Label: info.GetProperty("label").GetString(),
                    Style: info.GetProperty("symbol").GetProperty("style").GetString()))
                .Should().Equal([("Tested", "esriSMSCircle"), ("Sampled", "esriSMSSquare")], family);
            renderer.GetProperty("defaultLabel").GetString().Should().Be("Other", family);
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.MapServer)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}")]
    public async Task ClassBreaksAndSimpleRenderers_ReadBackWithLabelsAndMarkerStyles()
    {
        await PutDrawingInfoAsync("""
            {
              "renderer": {
                "type": "classBreaks",
                "field": "objectid",
                "minValue": 0,
                "defaultSymbol": { "type": "esriSMS", "style": "esriSMSCircle", "color": [128, 128, 128, 255], "size": 10 },
                "defaultLabel": "Unclassed",
                "classBreakInfos": [
                  { "classMaxValue": 10, "label": "Few", "symbol": { "type": "esriSMS", "style": "esriSMSTriangle", "color": [230, 0, 0, 255], "size": 10 } },
                  { "classMaxValue": 1000, "label": "Many", "symbol": { "type": "esriSMS", "style": "esriSMSX", "color": [0, 0, 230, 255], "size": 10 } }
                ]
              }
            }
            """);

        var classBreaks = await GetLayerRendererAsync("MapServer");
        classBreaks.GetProperty("classBreakInfos").EnumerateArray()
            .Select(info => (info.GetProperty("label").GetString(), info.GetProperty("symbol").GetProperty("style").GetString()))
            .Should().Equal(("Few", "esriSMSTriangle"), ("Many", "esriSMSX"));
        classBreaks.GetProperty("defaultLabel").GetString().Should().Be("Unclassed");

        await PutDrawingInfoAsync("""
            { "renderer": { "type": "simple", "label": "Sites", "symbol": { "type": "esriSMS", "style": "esriSMSDiamond", "color": [230, 0, 0, 255], "size": 12 } } }
            """);

        var simple = await GetLayerRendererAsync("MapServer");
        simple.GetProperty("label").GetString().Should().Be("Sites");
        simple.GetProperty("symbol").GetProperty("style").GetString().Should().Be("esriSMSDiamond");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.MapServer)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task LayerWithOnlyTheDefaultStyle_AdvertisesTheSameDefaultRendererOnMapServerAndFeatureServer()
    {
        var featureServer = await GetLayerRendererAsync("FeatureServer");
        var mapServer = await GetLayerRendererAsync("MapServer");

        mapServer.GetProperty("type").GetString().Should().Be("simple");
        mapServer.GetRawText().Should().Be(featureServer.GetRawText());

        var layers = await GetTextAsync($"/rest/services/{WebAppFixture.TestServiceId}/MapServer/layers?f=json");
        using var document = JsonDocument.Parse(layers);
        document.RootElement.GetProperty("layers").EnumerateArray()
            .Single(layer => layer.GetProperty("id").GetInt32() == WebAppFixture.TestLayerId)
            .GetProperty("drawingInfo").GetProperty("renderer").GetProperty("type").GetString()
            .Should().Be("simple");
    }

    [IntegrationTheory]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [InlineData("""{ "renderer": { "type": "heatmap", "field": "category" } }""", "heatmap")]
    [InlineData("""{ "renderer": { "type": "uniqueValue", "field1": "no_such_field", "uniqueValueInfos": [ { "value": "a", "symbol": { "type": "esriSMS", "style": "esriSMSCircle", "color": [1, 2, 3, 255], "size": 8 } } ] } }""", "no_such_field")]
    [InlineData("""{ "renderer": { "type": "simple", "symbol": { "type": "esriSFS", "style": "esriSFSSolid", "color": [1, 2, 3, 255] } } }""", "Polygon")]
    public async Task RendererTheLayerCannotDraw_IsRefusedAndTheSavedStyleIsKept(string drawingInfo, string namedProblem)
    {
        await PutDrawingInfoAsync(CategoryDrawingInfo);

        var client = _fixture.CreateAdminClient();
        using var content = new StringContent(drawingInfo, Encoding.UTF8, DrawingInfoMediaType);
        using var response = await client.PutAsync($"/ogc/styles/{Uri.EscapeDataString(TestLayerStyleId())}", content);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain(namedProblem);
        var renderer = await GetLayerRendererAsync("FeatureServer");
        renderer.GetProperty("type").GetString().Should().Be("uniqueValue");
        renderer.GetProperty("field1").GetString().Should().Be("category");
    }

    private async Task<JsonElement> GetLayerRendererAsync(string family)
    {
        var body = await GetTextAsync($"/rest/services/{WebAppFixture.TestServiceId}/{family}/{WebAppFixture.TestLayerId}?f=json");
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("drawingInfo").GetProperty("renderer").Clone();
    }

    private async Task PutDrawingInfoAsync(string drawingInfo)
    {
        var client = _fixture.CreateAdminClient();
        using var content = new StringContent(drawingInfo, Encoding.UTF8, DrawingInfoMediaType);
        var response = await client.PutAsync($"/ogc/styles/{Uri.EscapeDataString(TestLayerStyleId())}", content);
        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }

    private string TestLayerStyleId()
        => _fixture.GetCurrentV2GraphSnapshot().Index.ResourcesByStorageLayerId[WebAppFixture.TestLayerId].Metadata.Id;

    private async Task<byte[]> GetPngAsync(string url)
    {
        var response = await _fixture.Client.GetAsync(url);
        var content = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, Encoding.UTF8.GetString(content));
        return content;
    }

    private async Task<string> GetTextAsync(string url)
    {
        using var response = await _fixture.Client.GetAsync(url);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return text;
    }

    private static bool HasPixel(byte[] pngBytes, SKColor color)
    {
        using var bitmap = SKBitmap.Decode(pngBytes);
        bitmap.Should().NotBeNull("the response must be a decodable PNG");

        for (var y = 0; y < bitmap.Height; y++)
        {
            for (var x = 0; x < bitmap.Width; x++)
            {
                var pixel = bitmap.GetPixel(x, y);
                if (pixel.Alpha == 255
                    && Math.Abs(pixel.Red - color.Red) <= 8
                    && Math.Abs(pixel.Green - color.Green) <= 8
                    && Math.Abs(pixel.Blue - color.Blue) <= 8)
                {
                    return true;
                }
            }
        }

        return false;
    }
}
