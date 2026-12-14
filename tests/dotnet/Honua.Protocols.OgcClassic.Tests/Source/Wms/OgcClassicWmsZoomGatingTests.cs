// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Styling.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Formats;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

[Collection("Database")]
[Protocol(TestProtocols.Wms13)]
public sealed class OgcClassicWmsZoomGatingTests : IAsyncLifetime
{
    private const string Bbox3857 = "-13692297.3676,4439106.7873,-13580977.8768,4579425.8129";
    private const int ZoomedOutPixels = 256;   // derived MapLibre zoom ~7.158
    private const int ZoomedInPixels = 1024;   // derived MapLibre zoom ~9.158

    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        // Exercise zoom gating over a static layer, independently of WMS default TIME.
        _fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, clearTemporal: true);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    private static string CircleStyle(string? zoomScoping, string radius = "10") =>
        $$"""
        {
          "version": 8,
          "sources": {},
          "layers": [
            {
              "id": "points",
              "type": "circle",
              "source": "features",
              {{zoomScoping}}
              "paint": { "circle-color": "#ff0000", "circle-radius": {{radius}} }
            }
          ]
        }
        """;

    private async Task<byte[]> GetMapAsync(int pixels, string options = "TRANSPARENT=true")
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS" +
            $"?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&BBOX={Bbox3857}" +
            $"&WIDTH={pixels}&HEIGHT={pixels}&CRS=EPSG:3857" +
            $"&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&FORMAT=image/png&{options}");

        var content = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(content));
        return content;
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_CircleRadius_SkipsPngPredictionOnlyForConstantStyles()
    {
        var catalog = _fixture.GetService<ILayerStyleCatalog>();
        const string zoomRadius = """["interpolate", ["linear"], ["zoom"], 0, 10, 24, 10]""";
        await catalog.SetMapLibreStyleAsync(WebAppFixture.TestLayerId, CircleStyle(null, zoomRadius));
        var styled = await GetMapAsync(ZoomedOutPixels);
        HasStyledPixel(styled).Should().BeTrue();
        var expected = MiniPngDecoder.Decode(styled);
        expected.RowFilters.Should().OnlyContain(filter => filter == 1, "zoom expressions retain the Sub filter");

        await catalog.SetMapLibreStyleAsync(WebAppFixture.TestLayerId, CircleStyle(null));
        var actual = MiniPngDecoder.Decode(await GetMapAsync(ZoomedOutPixels));
        actual.RowFilters.Should().OnlyContain(filter => filter == 0, "constant circles use the None filter");
        actual.Rgba.AsSpan().SequenceEqual(expected.Rgba).Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_CircleRadius_KeepsSubForOpaqueOrScaledMaps()
    {
        var catalog = _fixture.GetService<ILayerStyleCatalog>();
        await catalog.SetMapLibreStyleAsync(WebAppFixture.TestLayerId, CircleStyle(null));

        var opaque = await GetMapAsync(ZoomedOutPixels, "TRANSPARENT=false");
        var scaled = await GetMapAsync(ZoomedOutPixels, "TRANSPARENT=true&FORMAT_OPTIONS=dpi:180");
        MiniPngDecoder.Decode(opaque).RowFilters.Should().OnlyContain(filter => filter == 1);
        MiniPngDecoder.Decode(scaled).RowFilters.Should().OnlyContain(filter => filter == 1);
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_UnscopedStyle_RendersAtEveryScale()
    {
        var catalog = _fixture.GetService<ILayerStyleCatalog>();
        await catalog.SetMapLibreStyleAsync(WebAppFixture.TestLayerId, CircleStyle(null));

        // Baseline: with no minzoom/maxzoom the layer must draw at both scales. This pins the
        // style binding and the layer mapping so a gating failure below cannot be a false positive.
        HasStyledPixel(await GetMapAsync(ZoomedOutPixels)).Should().BeTrue();
        HasStyledPixel(await GetMapAsync(ZoomedInPixels)).Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_MinZoomScopedStyle_OmitsLayerBelowThreshold()
    {
        var catalog = _fixture.GetService<ILayerStyleCatalog>();
        await catalog.SetMapLibreStyleAsync(WebAppFixture.TestLayerId, CircleStyle("\"minzoom\": 8,"));

        HasStyledPixel(await GetMapAsync(ZoomedOutPixels)).Should()
            .BeFalse("derived zoom ~7.16 is below the layer's minzoom of 8");
        HasStyledPixel(await GetMapAsync(ZoomedInPixels)).Should()
            .BeTrue("derived zoom ~9.16 is at or above the layer's minzoom of 8");
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_MaxZoomScopedStyle_OmitsLayerAtOrAboveThreshold()
    {
        var catalog = _fixture.GetService<ILayerStyleCatalog>();
        await catalog.SetMapLibreStyleAsync(WebAppFixture.TestLayerId, CircleStyle("\"maxzoom\": 8,"));

        // maxzoom is exclusive in MapLibre, so the zoomed-in request (~9.16) is gated out while
        // the zoomed-out request (~7.16) still draws.
        HasStyledPixel(await GetMapAsync(ZoomedOutPixels)).Should()
            .BeTrue("derived zoom ~7.16 is below the layer's maxzoom of 8");
        HasStyledPixel(await GetMapAsync(ZoomedInPixels)).Should()
            .BeFalse("derived zoom ~9.16 is at or above the layer's exclusive maxzoom of 8");
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetFeatureInfo_MinZoomScopedStyle_ReturnsNothingWhereGetMapDrawsNothing()
    {
        var catalog = _fixture.GetService<ILayerStyleCatalog>();
        await catalog.SetMapLibreStyleAsync(WebAppFixture.TestLayerId, CircleStyle(null));
        var (pixelX, pixelY) = FindTopmostCircleCentre(await GetMapAsync(ZoomedInPixels));

        await catalog.SetMapLibreStyleAsync(WebAppFixture.TestLayerId, CircleStyle("\"minzoom\": 8,"));

        (await GetFeatureInfoCountAsync(ZoomedInPixels, pixelX, pixelY)).Should()
            .BeGreaterThan(0, "GetMap draws the layer at derived zoom ~9.16");
        var scale = ZoomedInPixels / ZoomedOutPixels;
        (await GetFeatureInfoCountAsync(ZoomedOutPixels, pixelX / scale, pixelY / scale)).Should()
            .Be(0, "GetMap omits the layer at derived zoom ~7.16, below its minzoom of 8");
    }

    private async Task<int> GetFeatureInfoCountAsync(int pixels, int pixelX, int pixelY)
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS" +
            $"?SERVICE=WMS&REQUEST=GetFeatureInfo&VERSION=1.3.0&BBOX={Bbox3857}" +
            $"&WIDTH={pixels}&HEIGHT={pixels}&CRS=EPSG:3857&LAYERS={WebAppFixture.TestOgcLayerName}" +
            $"&QUERY_LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&I={pixelX}&J={pixelY}" +
            "&INFO_FORMAT=application/json&FEATURE_COUNT=10");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = System.Text.Json.JsonDocument.Parse(body);
        return document.RootElement.GetProperty("features").GetArrayLength();
    }

    // Locate the centre of the topmost rendered circle by taking the midpoint of its top chord
    // and vertical span, keeping the identify click within WMS's 3-pixel tolerance.
    private static (int X, int Y) FindTopmostCircleCentre(byte[] pngBytes)
    {
        using var bitmap = SKBitmap.Decode(pngBytes);
        for (var y = 0; y < bitmap.Height; y++)
        {
            for (var x = 0; x < bitmap.Width; x++)
            {
                if (!IsStyledRed(bitmap.GetPixel(x, y)))
                {
                    continue;
                }

                var right = x;
                while (right + 1 < bitmap.Width && IsStyledRed(bitmap.GetPixel(right + 1, y)))
                {
                    right++;
                }

                var centerX = (x + right) / 2;
                var bottom = y;
                while (bottom + 1 < bitmap.Height && IsStyledRed(bitmap.GetPixel(centerX, bottom + 1)))
                {
                    bottom++;
                }

                return (centerX, (y + bottom) / 2);
            }
        }

        throw new InvalidOperationException("GetMap drew no styled pixel to identify.");
    }

    private static bool IsStyledRed(SKColor pixel)
        => pixel.Alpha > 0 && pixel.Red > 150 && pixel.Green < 80 && pixel.Blue < 80;

    private static bool HasStyledPixel(byte[] pngBytes)
    {
        using var bitmap = SKBitmap.Decode(pngBytes);
        bitmap.Should().NotBeNull("the GetMap response must be a decodable PNG");

        for (var y = 0; y < bitmap.Height; y++)
        {
            for (var x = 0; x < bitmap.Width; x++)
            {
                var pixel = bitmap.GetPixel(x, y);
                if (pixel.Alpha > 0 && pixel.Red > 150 && pixel.Green < 80 && pixel.Blue < 80)
                {
                    return true;
                }
            }
        }

        return false;
    }
}
