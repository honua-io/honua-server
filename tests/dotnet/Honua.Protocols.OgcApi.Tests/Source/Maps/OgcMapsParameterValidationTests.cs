// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;

using FluentAssertions;

using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Maps;

[Collection("Database.OgcApiTiles")]
[Protocol(TestProtocols.OgcApiMaps)]
// Every case only renders or reads with GET on the shared default host, so one host serves them all.
public sealed class OgcMapsParameterValidationTests(WebAppFixture fixture) : IClassFixture<WebAppFixture>
{
    private readonly WebAppFixture _fixture = fixture;
    private const int TestLayerId = 0;

    #region Format Parameter

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_PngFormat_ReturnsSuccess()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map?f=png&bbox=-180,-90,180,90");

        using var bitmap = await AssertDecodedMapAsync(response, "image/png", (256, 128));
        bitmap.Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_JpegFormat_ReturnsSuccess()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map?f=jpeg&bbox=-180,-90,180,90");

        var bytes = await AssertEncodedMapAsync(response, "image/jpeg");
        bytes.AsSpan(0, 2).ToArray().Should().Equal(0xFF, 0xD8);
        using var bitmap = SKBitmap.Decode(bytes);
        bitmap.Width.Should().Be(256);
        bitmap.Height.Should().Be(128);
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_TiffFormat_ReturnsSuccess()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map?f=tiff&bbox=-180,-90,180,90");

        var bytes = await AssertEncodedMapAsync(response, "image/tiff");
        bytes.Length.Should().BeGreaterThan(8);
        var isLittleEndianTiff = bytes[0] == 'I' && bytes[1] == 'I' && bytes[2] == 42 && bytes[3] == 0;
        var isBigEndianTiff = bytes[0] == 'M' && bytes[1] == 'M' && bytes[2] == 0 && bytes[3] == 42;
        (isLittleEndianTiff || isBigEndianTiff).Should().BeTrue("response body must carry a valid TIFF header");
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_DefaultFormat_ReturnsPng()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map?bbox=-180,-90,180,90");

        using var bitmap = await AssertDecodedMapAsync(response, "image/png", (256, 128));
        bitmap.Should().NotBeNull();
    }

    #endregion

    #region Dimensions

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_CustomDimensions_ReturnsSuccess()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map?width=512&height=512&bbox=-180,-90,180,90&f=png");

        using var bitmap = await AssertDecodedMapAsync(response, "image/png", (512, 512));
        bitmap.Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_MinimumDimensions_ReturnsSuccess()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map?width=1&height=1&bbox=-180,-90,180,90&f=png");

        using var bitmap = await AssertDecodedMapAsync(response, "image/png", (1, 1));
        bitmap.Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_MaximumDimensions_ReturnsSuccess()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map?width=4096&height=4096&bbox=-180,-90,180,90&f=png");

        using var bitmap = await AssertDecodedMapAsync(response, "image/png", (4096, 4096));
        bitmap.Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_DefaultDimensions_Uses256()
    {
        // No width/height specified — longer side defaults to 256 and height follows the 2:1 bbox aspect ratio.
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map?bbox=-180,-90,180,90&f=png");

        using var bitmap = await AssertDecodedMapAsync(response, "image/png", (256, 128));
        bitmap.Should().NotBeNull();
    }

    #endregion

    #region Bbox Parameter

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_ProjectedBboxWithoutBboxCrs_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map" +
            "?bbox=-20037508,-20037508,20037508,20037508&f=png");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_ProjectedBboxWithExplicitBboxCrs_ReturnsSuccess()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map" +
            "?bbox=-20037508,-20037508,20037508,20037508&bbox-crs=EPSG:3857&f=png");

        using var bitmap = await AssertDecodedMapAsync(response, "image/png", (256, 256));
        bitmap.Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_SafeCurieBboxCrs_ReturnsSuccess()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map" +
            "?bbox=-90,-180,90,180&bbox-crs=%5BEPSG:4326%5D&f=png");

        using var bitmap = await AssertDecodedMapAsync(response, "image/png", (256, 128));
        bitmap.Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_NoBbox_UsesLayerExtent()
    {
        // When no bbox is provided, handler should use the layer's extent and keep the longer side at 256 px.
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map?f=png");

        var bytes = await AssertEncodedMapAsync(response, "image/png");
        using var bitmap = SKBitmap.Decode(bytes);
        Math.Max(bitmap.Width, bitmap.Height).Should().Be(256);
    }

    #endregion

    #region Background Color

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_BackgroundParameters_ReturnSuccess()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map" +
            "?bbox=-180,-90,180,90&f=png&bgcolor=0xFF0000&transparent=false");

        using var bitmap = await AssertDecodedMapAsync(response, "image/png", (256, 128));
        var backgroundPixel = bitmap.GetPixel(0, 0);
        backgroundPixel.Red.Should().Be(255);
        backgroundPixel.Green.Should().Be(0);
        backgroundPixel.Blue.Should().Be(0);
        backgroundPixel.Alpha.Should().Be(255);
    }

    #endregion

    #region Quality Parameter

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_QualityBoundaryMin_ReturnsSuccess()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map" +
            "?bbox=-180,-90,180,90&f=jpeg&quality=1");

        using var bitmap = await AssertDecodedMapAsync(response, "image/jpeg", (256, 128));
        bitmap.Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task GetCollectionMap_QualityBoundaryMax_ReturnsSuccess()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map" +
            "?bbox=-180,-90,180,90&f=jpeg&quality=100");

        using var bitmap = await AssertDecodedMapAsync(response, "image/jpeg", (256, 128));
        bitmap.Should().NotBeNull();
    }

    #endregion

    #region Styled Maps

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/styles/{styleId}/map")]
    public async Task GetStyledMap_ValidStyleId_ReachesStyledMapEndpoint()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/styles/default/map" +
            "?bbox=-180,-90,180,90&f=png");

        response.StatusCode.Should().BeOneOf(
            HttpStatusCode.OK,
            HttpStatusCode.NotFound,
            HttpStatusCode.Unauthorized,
            HttpStatusCode.Forbidden,
            HttpStatusCode.NotImplemented);
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/styles/{styleId}/map")]
    public async Task GetStyledMap_AlphanumericStyleId_ReachesStyledMapEndpoint()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/styles/my-custom_style123/map" +
            "?bbox=-180,-90,180,90&f=png");

        response.StatusCode.Should().BeOneOf(
            HttpStatusCode.OK,
            HttpStatusCode.NotFound,
            HttpStatusCode.Unauthorized,
            HttpStatusCode.Forbidden,
            HttpStatusCode.NotImplemented);
    }

    #endregion

    #region Dataset Map - Valid Parameters

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/map")]
    public async Task GetDatasetMap_SingleCollection_ReturnsSuccess()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/map?collections={TestLayerId}&bbox=-180,-90,180,90&f=png");

        using var bitmap = await AssertDecodedMapAsync(response, "image/png", (256, 128));
        bitmap.Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/map")]
    public async Task GetDatasetMap_MultipleCollections_ReturnsSuccess()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/map?collections={TestLayerId},{TestLayerId}&bbox=-180,-90,180,90&f=png");

        using var bitmap = await AssertDecodedMapAsync(response, "image/png", (256, 128));
        bitmap.Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/map")]
    public async Task GetDatasetMap_CollectionsWithWhitespace_ParsesCorrectly()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/map?collections=%20{TestLayerId}%20,%20{TestLayerId}%20&bbox=-180,-90,180,90&f=png");

        // Whitespace should be trimmed during parsing.
        using var bitmap = await AssertDecodedMapAsync(response, "image/png", (256, 128));
        bitmap.Should().NotBeNull();
    }

    private static async Task<byte[]> AssertEncodedMapAsync(HttpResponseMessage response, string expectedMediaType)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be(expectedMediaType);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        bytes.Should().NotBeEmpty();
        return bytes;
    }

    private static async Task<SKBitmap> AssertDecodedMapAsync(
        HttpResponseMessage response,
        string expectedMediaType,
        (int Width, int Height) expectedSize)
    {
        var bytes = await AssertEncodedMapAsync(response, expectedMediaType);
        var bitmap = SKBitmap.Decode(bytes);
        bitmap.Should().NotBeNull("response bytes must decode as a valid raster image");
        bitmap.Width.Should().Be(expectedSize.Width);
        bitmap.Height.Should().Be(expectedSize.Height);
        return bitmap;
    }

    #endregion

    #region TileSet Response Structure

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map/tiles")]
    public async Task GetMapTileSets_ValidCollection_ReturnsExpectedStructure()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map/tiles");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        using var json = JsonDocument.Parse(content);
        json.RootElement.ValueKind.Should().Be(JsonValueKind.Object);
        json.RootElement.TryGetProperty("tilesets", out var tileSetsElement).Should().BeTrue();
        tileSetsElement.ValueKind.Should().Be(JsonValueKind.Array);

        var tileSets = tileSetsElement.EnumerateArray().ToArray();
        tileSets.Should().HaveCountGreaterOrEqualTo(1);

        foreach (var tileSet in tileSets)
        {
            tileSet.TryGetProperty("title", out _).Should().BeTrue();
            tileSet.TryGetProperty("dataType", out var dataType).Should().BeTrue();
            dataType.GetString().Should().Be("map");
            tileSet.TryGetProperty("crs", out _).Should().BeTrue();
            tileSet.TryGetProperty("tileMatrixSetURI", out _).Should().BeTrue();
            tileSet.TryGetProperty("links", out var links).Should().BeTrue();
            links.EnumerateArray().Should().NotBeEmpty();
        }
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map/tiles")]
    public async Task GetMapTileSets_ValidCollection_IncludesWebMercatorAndWgs84()
    {
        var response = await _fixture.Client.GetAsync(
            $"/ogc/maps/collections/{TestLayerId}/map/tiles");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var json = JsonDocument.Parse(content);
        json.RootElement.TryGetProperty("tilesets", out var tileSetsElement).Should().BeTrue();
        var tileSets = tileSetsElement.EnumerateArray().ToArray();
        tileSets.Should().NotBeEmpty();

        var crsValues = tileSets.Select(ts => ts.GetProperty("crs").GetString()).ToArray();

        // Should include both Web Mercator and WGS84
        crsValues.Should().Contain(c => c != null && c.Contains("3857"),
            "should include Web Mercator tile set");
        crsValues.Should().Contain(c => c != null && c.Contains("CRS84"),
            "should include WGS84 tile set");
    }

    [IntegrationTheory]
    [InlineData("/ogc/maps?token=test-query-token")]
    [InlineData("/ogc/maps/conformance?token=test-query-token")]
    [InlineData("/ogc/maps/openapi.json?token=test-query-token")]
    [InlineData("/ogc/maps/collections?token=test-query-token")]
    [InlineData("/ogc/maps/collections/0?token=test-query-token")]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/maps")]
    [Endpoint("GET /ogc/maps/conformance")]
    [Endpoint("GET /ogc/maps/openapi.json")]
    [Endpoint("GET /ogc/maps/collections")]
    [Endpoint("GET /ogc/maps/collections/{collectionId}")]
    public async Task GetMetadataAndOpenApiEndpoints_WithQueryTokenParameter_DoesNotRejectAsUnknown(string path)
    {
        var response = await _fixture.Client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().NotContain("Unknown query parameter");
    }

    #endregion
}
