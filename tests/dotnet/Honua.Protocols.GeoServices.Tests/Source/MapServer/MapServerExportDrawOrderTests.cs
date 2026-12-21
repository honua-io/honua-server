// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

[Collection("Database.GeoServicesMapServer")]
[Protocol(TestProtocols.MapServer)]
public sealed class MapServerExportDrawOrderTests : MapServerEndpointTestBase
{
    private const int PointLayerId = 110;
    private const int PolygonLayerId = 112;
    private const string PointOverPolygonExtent = "bbox=-157.9,21.2,-157.7,21.4&bboxSR=4326&imageSR=4326&size=100,100";

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_OverlappingLayers_DrawsLayerZeroSideOnTop()
    {
        var serviceName = await SeedGenerateKmlGeometryServiceAsync();
        var styles = Fixture.GetService<ILayerStyleCatalog>();
        await styles.SetMapLibreStyleAsync(
            PointLayerId,
            """{"version":8,"layers":[{"id":"point","type":"circle","paint":{"circle-color":"#ff0000","circle-radius":12}}]}""");
        await styles.SetMapLibreStyleAsync(
            PolygonLayerId,
            """{"version":8,"layers":[{"id":"polygon","type":"fill","paint":{"fill-color":"#0000ff","fill-opacity":1}}]}""");

        using var bitmap = await ExportAsync(
            serviceName,
            $"{PointOverPolygonExtent}&layers=show:{PointLayerId},{PolygonLayerId}&format=png32&f=image");

        bitmap.GetPixel(50, 50).Should().Be(SKColors.Red, "the lower layer id is higher in the table of contents");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_OverlappingDynamicLayers_DrawsTheFirstDynamicLayerOnTop()
    {
        var serviceName = await SeedGenerateKmlGeometryServiceAsync();
        const string dynamicLayers = """
            [{"id":1,"source":{"type":"mapLayer","mapLayerId":110},"drawingInfo":{"renderer":{"type":"simple","symbol":{"type":"esriSMS","style":"esriSMSCircle","color":[255,0,0,255],"size":24}}}},
             {"id":2,"source":{"type":"mapLayer","mapLayerId":112},"drawingInfo":{"renderer":{"type":"simple","symbol":{"type":"esriSFS","style":"esriSFSSolid","color":[0,0,255,255]}}}}]
            """;

        using var bitmap = await ExportAsync(
            serviceName,
            $"{PointOverPolygonExtent}&format=png32&f=image&dynamicLayers={Uri.EscapeDataString(dynamicLayers)}");

        var center = bitmap.GetPixel(50, 50);
        center.Red.Should().BeGreaterThan(200, "the first dynamic layer is drawn on top");
        center.Blue.Should().BeLessThan(50);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_SparseTransparentPng_UsesInteractiveEncodingAndPreservesPixels()
    {
        var serviceName = await SeedGenerateKmlGeometryServiceAsync();
        var styles = Fixture.GetService<ILayerStyleCatalog>();
        await styles.SetMapLibreStyleAsync(
            PointLayerId,
            """{"version":8,"layers":[{"id":"point","type":"circle","paint":{"circle-color":"#ff0000","circle-radius":3}}]}""");
        var query = $"bbox=-157.9,21.2,-157.7,21.4&bboxSR=4326&imageSR=4326&size=256,256&layers=show:{PointLayerId}&transparent=true&f=image";

        using var reference = await ExportAsync(serviceName, $"{query}&format=png32");
        var png = await ExportPngAsync(serviceName, $"{query}&format=png");
        using var actual = SKBitmap.Decode(png);
        actual.GetPixel(128, 128).Should().Be(SKColors.Red);
        actual.GetPixel(0, 0).Alpha.Should().Be(0);
        actual.GetPixelSpan().SequenceEqual(reference.GetPixelSpan()).Should().BeTrue();

        using var surface = SKSurface.Create(new SKImageInfo(256, 256, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.DrawBitmap(reference, 0, 0);
        png.Should().Equal(SkiaMapRenderer.EncodeInteractiveSurface(surface, "png"));
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_SmallOpaqueCirclesOnTransparency_PreservesStraightRgbaWithPointEncoding()
    {
        var serviceName = await SeedGenerateKmlGeometryServiceAsync();
        var styles = Fixture.GetService<ILayerStyleCatalog>();
        await styles.SetMapLibreStyleAsync(
            PointLayerId,
            """{"version":8,"layers":[{"id":"point","type":"circle","paint":{"circle-color":"#ff0000","circle-radius":5}}]}""");
        var query = $"bbox=-157.9,21.2,-157.7,21.4&bboxSR=4326&imageSR=4326&layers=show:{PointLayerId}&transparent=true&f=image";

        var reference = await ExportPngAsync(serviceName, $"{query}&size=64,64&format=png32");
        var png = await ExportPngAsync(serviceName, $"{query}&size=64,64&format=png");
        var info = new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var expected = SKBitmap.Decode(reference, info);
        using var actual = SKBitmap.Decode(png, info);
        actual.GetPixel(32, 32).Should().Be(SKColors.Red);
        actual.GetPixel(0, 0).Alpha.Should().Be(0);
        actual.GetPixelSpan().SequenceEqual(expected.GetPixelSpan()).Should().BeTrue();

        using var surface = SKSurface.Create(info.WithAlphaType(SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.DrawBitmap(expected, 0, 0);
        png.Should().Equal(SkiaMapRenderer.EncodeInteractiveSurface(surface, "png", SKPngEncoderFilterFlags.None));

        var narrow = await ExportPngAsync(serviceName, $"{query}&size=63,64&format=png");
        var fullCompression = await ExportPngAsync(serviceName, $"{query}&size=63,64&format=png32");
        narrow.Should().Equal(fullCompression, "the point encoder declines images narrower than 64 pixels");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_DenseTransparentPng_KeepsFullCompression()
    {
        var serviceName = await SeedGenerateKmlGeometryServiceAsync();
        var styles = Fixture.GetService<ILayerStyleCatalog>();
        await styles.SetMapLibreStyleAsync(
            PointLayerId,
            """{"version":8,"layers":[{"id":"point","type":"circle","paint":{"circle-color":"#ff0000","circle-radius":48}}]}""");
        var query = $"{PointOverPolygonExtent}&layers=show:{PointLayerId}&transparent=true&f=image";
        var png = await ExportPngAsync(serviceName, $"{query}&format=png");
        var reference = await ExportPngAsync(serviceName, $"{query}&format=png32");

        png.Should().Equal(reference);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapServer_Export_UnevenPointCluster_PreservesBothCircleCenters()
    {
        var serviceName = await SeedGenerateKmlGeometryServiceAsync();
        await Fixture.GetService<ILayerStyleCatalog>().SetMapLibreStyleAsync(
            PointLayerId,
            """{"version":8,"layers":[{"id":"point","type":"circle","paint":{"circle-color":"#ff0000","circle-radius":8}}]}""");

        // At one pixel per degree these centers fall near opposite corners of an eight-pixel cell.
        await using var connection = await Fixture.Postgres.GetConnectionAsync(Fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (objectid, layer_id, geometry, attributes)
            SELECT 90200 + i, @layerId,
                   ST_SetSRID(CASE WHEN i = 8 THEN ST_MakePoint(15.9, 48.1) ELSE ST_MakePoint(8.1, 55.9) END, 4326),
                   '{}'::jsonb
            FROM generate_series(1, 8) AS points(i)
            """;
        command.Parameters.AddWithValue("layerId", PointLayerId);
        await command.ExecuteNonQueryAsync();

        using var bitmap = await ExportAsync(serviceName,
            $"bbox=0,0,64,64&bboxSR=4326&imageSR=4326&size=64,64&layers=show:{PointLayerId}&transparent=true&format=png&f=image");
        bitmap.GetPixel(8, 8).Should().Be(SKColors.Red);
        bitmap.GetPixel(15, 15).Should().Be(SKColors.Red);
        bitmap.GetPixel(40, 40).Alpha.Should().Be(0);
    }

    private async Task<SKBitmap> ExportAsync(string serviceName, string query)
        => SKBitmap.Decode(await ExportPngAsync(serviceName, query));

    private async Task<byte[]> ExportPngAsync(string serviceName, string query)
    {
        using var response = await Fixture.Client.GetAsync($"/rest/services/{serviceName}/MapServer/export?{query}");
        var bytes = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, Encoding.UTF8.GetString(bytes));
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        return bytes;
    }
}
