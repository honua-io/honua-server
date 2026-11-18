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

namespace Honua.Server.Tests.Features.Styling;

// The Console "Layer presentation" override (saved through the admin drawing-info endpoint) is
// drawn by every raster output. The vector style documents for the same layer must carry it too,
// or a MapLibre client shows the default symbol while WMS shows the saved one.
[Collection("Database")]
[Protocol(TestProtocols.OgcApiStyles)]
public sealed class SavedLayerPresentationStyleDocumentTests : IAsyncLifetime
{
    private const string SavedCircleColor = "rgba(230,0,0,1)";
    private const string PublicationId = "pub-feature-0";

    private const string RedPointDrawingInfo = """
        {
          "renderer": {
            "type": "simple",
            "symbol": {
              "type": "esriSMS",
              "style": "esriSMSCircle",
              "color": [230, 0, 0, 255],
              "size": 12
            }
          }
        }
        """;

    private readonly WebAppFixture _fixture = new();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{layerId}/drawing-info")]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/resources/styles/root.json")]
    [Endpoint("GET /ogc/styles/{styleId}")]
    [Endpoint("GET /api/styles/{publicationId}.json")]
    public async Task SavedDrawingInfo_ReachesEveryVectorStyleDocument_AndClearingRestoresDefault()
    {
        (await CircleColorsAsync()).Should().NotContain(SavedCircleColor, "the default symbol is not red");

        await PutDrawingInfoAsync(RedPointDrawingInfo);

        var saved = await CircleColorsAsync();
        saved.Should().OnlyContain(
            color => color == SavedCircleColor,
            "VectorTileServer root.json, OGC Styles and the collection style link must draw the saved renderer");

        await PutDrawingInfoAsync("null");

        (await CircleColorsAsync()).Should().NotContain(SavedCircleColor, "clearing the override restores the catalog style");
    }

    // One circle-color per document, in a fixed order: VectorTileServer, OGC Styles, collection link.
    private async Task<string?[]> CircleColorsAsync()
    {
        var styleId = _fixture.GetCurrentV2GraphSnapshot().Index.ResourcesById["res-layer-0"].Metadata.Name;
        return
        [
            await CircleColorAsync($"/rest/services/{WebAppFixture.TestServiceId}/VectorTileServer/resources/styles/root.json"),
            await CircleColorAsync($"/ogc/styles/{Uri.EscapeDataString(styleId)}?f=mapbox"),
            await CircleColorAsync($"/api/styles/{PublicationId}.json"),
        ];
    }

    private async Task<string?> CircleColorAsync(string url)
    {
        var response = await _fixture.Client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"{url}: {body}");

        using var style = JsonDocument.Parse(body);
        var circleLayer = style.RootElement.GetProperty("layers").EnumerateArray()
            .FirstOrDefault(layer => layer.GetProperty("type").GetString() == "circle");
        circleLayer.ValueKind.Should().Be(JsonValueKind.Object, $"{url} must style the point layer: {body}");
        return circleLayer.GetProperty("paint").GetProperty("circle-color").ToString();
    }

    private async Task PutDrawingInfoAsync(string json)
    {
        var client = _fixture.CreateAdminClient();
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await client.PutAsync(
            $"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/drawing-info", content);
        response.Be200Ok();
    }
}
