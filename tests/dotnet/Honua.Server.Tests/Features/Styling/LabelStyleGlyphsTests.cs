// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Styling;
using Honua.Core.Features.Styling.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Styling;

// MapLibre 4 and 5 refuse a whole style, not only its labels, when a layer has text-field and the document has no glyphs.
[Collection("Database")]
[Protocol(TestProtocols.OgcApiStyles)]
public sealed class LabelStyleGlyphsTests : IAsyncLifetime
{
    private const string LabelledDrawingInfo = """
        {"drawingInfo":{
          "renderer":{"type":"simple","symbol":{"type":"esriSMS","style":"esriSMSCircle","color":[240,170,0,255],"size":10}},
          "labelingInfo":[{"labelExpression":"[name]","labelPlacement":"esriServerPointLabelPlacementAboveCenter",
            "symbol":{"type":"esriTS","color":[0,0,0,255],"font":{"family":"Times New Roman","size":10}}}]}}
        """;

    private const string LabelledSld = """
        <StyledLayerDescriptor version="1.0.0" xmlns="http://www.opengis.net/sld" xmlns:ogc="http://www.opengis.net/ogc">
          <NamedLayer><Name>places</Name><UserStyle><FeatureTypeStyle><Rule>
            <TextSymbolizer>
              <Label><ogc:PropertyName>name</ogc:PropertyName></Label>
              <Font><CssParameter name="font-family">Arial</CssParameter><CssParameter name="font-size">12</CssParameter></Font>
              <Fill><CssParameter name="fill">#000000</CssParameter></Fill>
            </TextSymbolizer>
          </Rule></FeatureTypeStyle></UserStyle></NamedLayer>
        </StyledLayerDescriptor>
        """;

    private const string LabelledMapLibreStyle = """
        {"version":8,"name":"Labelled","sources":{"layer-0":{"type":"vector","tiles":["/tiles/0/{z}/{x}/{y}.mvt"]}},
         "layers":[{"id":"labels","type":"symbol","source":"layer-0","source-layer":"layer","layout":{"text-field":["get","name"]}}]}
        """;

    private readonly WebAppFixture _fixture = new();
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _admin = _fixture.CreateAdminClient();
    }

    public async Task DisposeAsync()
    {
        _admin.Dispose();
        await _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/style")]
    [Endpoint("GET /api/styles/{layerId}.json")]
    [Endpoint("GET /ogc/styles/{styleId}")]
    [Endpoint("GET /api/styles/glyphs/{fontstack}/{range}.pbf")]
    public async Task ServedStyle_LabelsConvertedFromLabelingInfo_NamesGlyphsAnyoneCanFetch()
    {
        using var stored = await _admin.PutAsync(AdminStyleRoute, Body(LabelledDrawingInfo, "application/json"));
        stored.StatusCode.Should().Be(HttpStatusCode.OK, await stored.Content.ReadAsStringAsync());

        await AssertEveryServedStyleLoadsAsync();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /api/v1/admin/metadata/layers/{storageLayerId}/style/import-sld")]
    [Endpoint("GET /api/styles/{layerId}.json")]
    [Endpoint("GET /ogc/styles/{styleId}")]
    [Endpoint("GET /api/styles/glyphs/{fontstack}/{range}.pbf")]
    public async Task ServedStyle_LabelsConvertedFromSld_NamesGlyphsAnyoneCanFetch()
    {
        using var stored = await _admin.PostAsync($"{AdminStyleRoute}/import-sld", Body(LabelledSld, "application/xml"));
        stored.StatusCode.Should().Be(HttpStatusCode.OK, await stored.Content.ReadAsStringAsync());

        await AssertEveryServedStyleLoadsAsync();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /api/styles/{layerId}.json")]
    [Endpoint("GET /ogc/styles/{styleId}")]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/style")]
    [Endpoint("GET /api/styles/glyphs/{fontstack}/{range}.pbf")]
    public async Task ServedStyle_StoredWithoutGlyphs_NamesGlyphsAnyoneCanFetch()
    {
        var stored = await _fixture.GetService<ILayerStyleCatalog>().SetMapLibreStyleAsync(WebAppFixture.TestLayerId, LabelledMapLibreStyle);
        stored.Should().NotBeNull();

        await AssertEveryServedStyleLoadsAsync();
        using var admin = JsonDocument.Parse(await _admin.GetStringAsync(AdminStyleRoute));
        admin.RootElement.GetProperty("data").GetProperty("mapLibreStyle").GetProperty("glyphs").GetString()
            .Should().Be("/api/styles/glyphs/{fontstack}/{range}.pbf");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /ogc/styles")]
    [Endpoint("GET /ogc/styles/{styleId}")]
    [Endpoint("GET /api/styles/glyphs/{fontstack}/{range}.pbf")]
    public async Task ServedStyle_StandaloneLabelStyle_NamesGlyphsAnyoneCanFetch()
    {
        using var created = await _admin.PostAsync("/ogc/styles", Body(LabelledMapLibreStyle, "application/vnd.mapbox.style+json"));
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());

        await AssertStyleLoadsAsync(created.Headers.Location!.ToString());
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/styles/{styleId}")]
    [Endpoint("GET /ogc/styles/{styleId}/impact")]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    public async Task ServedStyle_CachedBeforeGlyphsWereAdded_IsSentAgainAndItsNewTagStillGuardsSaves()
    {
        await _fixture.GetService<ILayerStyleCatalog>().SetMapLibreStyleAsync(WebAppFixture.TestLayerId, LabelledMapLibreStyle);
        var styleId = TestLayerStyle.Id(_fixture);
        using var scope = _fixture.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<IOgcStyleProjection>()
            .GetPublishedStylesheetAsync(styleId, OgcStyleEncoding.GlStyle);
        var tagWithoutGlyphs = SharedStyleIdentity.EntityTag(
            stored!.StoredVersion, SharedStyleIdentity.ContentHash(stored.CanonicalMapLibreJson!));
        var route = $"/ogc/styles/{Uri.EscapeDataString(styleId)}";
        using var client = _fixture.CreateClient();
        using var first = await client.GetAsync(route);
        var servedTag = first.Headers.ETag!;
        servedTag.ToString().Should().NotBe(tagWithoutGlyphs, "the served style names glyphs the stored one lacks");

        using var revalidation = new HttpRequestMessage(HttpMethod.Get, route);
        revalidation.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(tagWithoutGlyphs));
        using var revalidated = await client.SendAsync(revalidation);

        revalidated.StatusCode.Should().Be(HttpStatusCode.OK);
        using var impact = JsonDocument.Parse(await _admin.GetStringAsync($"{route}/impact"));
        impact.RootElement.GetProperty("etag").GetString().Should().Be(servedTag.ToString());
        using var save = new HttpRequestMessage(HttpMethod.Put, route)
        {
            Content = Body(LabelledMapLibreStyle, "application/vnd.mapbox.style+json")
        };
        save.Headers.IfMatch.Add(servedTag);
        using var saved = await _admin.SendAsync(save);
        saved.StatusCode.Should().Be(HttpStatusCode.NoContent, await saved.Content.ReadAsStringAsync());
    }

    private static string AdminStyleRoute => $"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/style";

    private static StringContent Body(string content, string mediaType)
        => new(content, Encoding.UTF8, new MediaTypeHeaderValue(mediaType));

    private async Task AssertEveryServedStyleLoadsAsync()
    {
        var publicationId = _fixture.GetCurrentV2GraphSnapshot().Graph.Publications
            .First(publication => publication.LayerIndex == WebAppFixture.TestLayerId).Metadata.Id;
        await AssertStyleLoadsAsync($"/api/styles/{Uri.EscapeDataString(publicationId)}.json");
        await AssertStyleLoadsAsync($"/api/styles/{Uri.EscapeDataString(publicationId)}.json?theme=dark");
        await AssertStyleLoadsAsync($"/ogc/styles/{Uri.EscapeDataString(TestLayerStyle.Id(_fixture))}");
    }

    private async Task AssertStyleLoadsAsync(string styleUrl)
    {
        using var client = _fixture.CreateClient();
        using var style = JsonDocument.Parse(await client.GetStringAsync(styleUrl));
        var layout = style.RootElement.GetProperty("layers").EnumerateArray()
            .Select(layer => layer.TryGetProperty("layout", out var value) ? value : default)
            .Single(value => value.ValueKind == JsonValueKind.Object && value.TryGetProperty("text-field", out _));

        style.RootElement.TryGetProperty("glyphs", out var glyphs).Should().BeTrue($"{styleUrl} has a text-field layer");

        foreach (var range in new[] { "0-255", "1024-1279" })
        {
            var glyphUrl = glyphs.GetString()!
                .Replace("{fontstack}", Uri.EscapeDataString(FontStack(layout)), StringComparison.Ordinal)
                .Replace("{range}", range, StringComparison.Ordinal);
            using var response = await client.GetAsync(new Uri(glyphUrl, UriKind.Absolute));
            response.StatusCode.Should().Be(HttpStatusCode.OK, glyphUrl);
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/x-protobuf");
        }
    }

    // MapLibre asks for its default stack when a layer names no font.
    private static string FontStack(JsonElement layout)
        => layout.TryGetProperty("text-font", out var fonts)
            ? string.Join(',', fonts.EnumerateArray().Select(font => font.GetString()))
            : "Open Sans Regular,Arial Unicode MS Regular";
}
