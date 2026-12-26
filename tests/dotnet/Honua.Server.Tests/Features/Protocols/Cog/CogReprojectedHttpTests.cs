// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Tiles;
using Honua.FileStorage;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SkiaSharp;
using static Honua.Server.Tests.Features.Protocols.Cog.CogObjectStoreEmulator;

namespace Honua.Server.Tests.Features.Protocols.Cog;

[Collection("Emulators")]
[Protocol(TestProtocols.ImageServer)]
public sealed partial class CogReprojectedHttpTests : IAsyncLifetime
{
    private const int UtmLayer = 1;
    private const int OtherLayer = 2;
    private const string Utm33Grid = "UTM33NWGS84Quad";
    private const string AlignedFixture = "lzw_pred2_uint8_multitile.tif";

    private readonly string _keyPrefix = $"reprojected/{Guid.NewGuid():N}/";
    private WebAppFixture _fixture = null!;
    private RecordingRangeReader _recorder = null!;
    private CountingTransforms.Counter _transformCalls = null!;
    private long _utmRegistrationId;

    public async Task InitializeAsync()
    {
        if (!IsConfigured)
        {
            return;
        }

        _fixture = CreateFixture(HonuaEdition.Pro);
        await _fixture.InitializeAsync();
        _utmRegistrationId = await RegisterAsync(UtmLayer, ReprojectedCogFixtures.PathOf(ReprojectedCogFixtures.RgbUint16));
    }

    public Task DisposeAsync() => _fixture?.DisposeAsync() ?? Task.CompletedTask;

    // protects=a COG in a UTM zone is registered in place and drawn on a web map; fails_when=registration refuses it or
    // a covered zoom answers anything but a visible PNG; no_claim=imagery outside zone 33.
    [EmulatorTest(BucketEnv, RegionEnv, AccessKeyEnv, SecretKeyEnv, ServiceUrlEnv, ForcePathStyleEnv)]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{id}/ImageServer/tile/{level}/{row}/{col}")]
    public async Task ImageServerTile_UtmUint16Cog_ServesVisiblePngAtEveryCoveredZoom()
    {
        foreach (var level in new[] { 8, 10, 12, 14 })
        {
            var (row, col) = CenterTile(TileMatrixSetRegistry.WebMercatorQuadId, level);
            using var response = await _fixture.Client.GetAsync($"/rest/services/{UtmLayer}/ImageServer/tile/{level}/{row}/{col}?format=png");

            await AssertVisiblePngAsync(response);
        }
    }

    // protects=served sample values sit at the right place on the ground; fails_when=PostGIS, the control grid or the
    // GeoTIFF georeferencing moves a pixel by half a source pixel; no_claim=display stretch of PNG tiles.
    [EmulatorTest(BucketEnv, RegionEnv, AccessKeyEnv, SecretKeyEnv, ServiceUrlEnv, ForcePathStyleEnv)]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{id}/ImageServer/tile/{level}/{row}/{col}")]
    public async Task ImageServerTile_UtmCogAsTiff_CarriesTheSamplesOfEachGroundPosition()
    {
        var (row, col) = CenterTile(TileMatrixSetRegistry.WebMercatorQuadId, 13);

        using var response = await _fixture.Client.GetAsync($"/rest/services/{UtmLayer}/ImageServer/tile/13/{row}/{col}?format=tiff");

        await AssertGroundPositionsAsync(response, 3857);
    }

    // protects=WMS maps show COGs in any projection; fails_when=the map is blank although the layer has imagery there;
    // no_claim=pixel positions, which the tile tests check.
    [EmulatorTest(BucketEnv, RegionEnv, AccessKeyEnv, SecretKeyEnv, ServiceUrlEnv, ForcePathStyleEnv)]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task WmsGetMap_UtmCogBesideWebMercatorCog_DrawsTheUtmImagery()
    {
        await RegisterAsync(UtmLayer, Path.Join(AppContext.BaseDirectory, "CogFixtures", AlignedFixture));
        const string service = "/rest/services/reprojected-service-1/MapServer/WMS?SERVICE=WMS&VERSION=1.3.0";
        var capabilities = System.Xml.Linq.XDocument.Parse(await _fixture.Client.GetStringAsync($"{service}&REQUEST=GetCapabilities"));
        var layer = capabilities.Descendants().Last(static element => element.Name.LocalName == "Layer").Elements().First(static element => element.Name.LocalName == "Name").Value;
        const double half = ReprojectedCogFixtures.SourceSize * ReprojectedCogFixtures.PixelSize / 2;
        var (x, y) = Utm33TransformService.Transform(
            (ReprojectedCogFixtures.OriginEasting + half, ReprojectedCogFixtures.OriginNorthing - half), (32633, 3857));

        using var response = await _fixture.Client.GetAsync(
            $"{service}&REQUEST=GetMap&LAYERS={Uri.EscapeDataString(layer)}&STYLES=&CRS=EPSG:3857&WIDTH=256&HEIGHT=256&FORMAT=image/png&TRANSPARENT=TRUE"
            + FormattableString.Invariant($"&BBOX={x - 5000},{y - 5000},{x + 5000},{y + 5000}"));

        await AssertVisiblePngAsync(response);
    }

    // protects=grid tiles use registered COGs; fails_when=WorldCRS84Quad reports no rasters for a COG layer;
    // no_claim=sets the operator has not enabled.
    [EmulatorTest(BucketEnv, RegionEnv, AccessKeyEnv, SecretKeyEnv, ServiceUrlEnv, ForcePathStyleEnv)]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{id}/ImageServer/WMTS")]
    public async Task ImageServerWmts_UtmCogInWorldCrs84Quad_ServesTheSamplesOfEachGroundPosition()
    {
        using var image = await _fixture.Client.GetAsync(WmtsUrl(TileMatrixSetRegistry.WorldCrs84QuadId, 12, "image/png"));
        await AssertVisiblePngAsync(image);

        using var samples = await _fixture.Client.GetAsync(WmtsUrl(TileMatrixSetRegistry.WorldCrs84QuadId, 12, "image/tiff"));
        await AssertGroundPositionsAsync(samples, 4326);
    }

    // protects=catalogue grids draw a COG in the grid's own projection; fails_when=UTM33NWGS84Quad is refused or drawn
    // in another projection; no_claim=grids in projections PostGIS does not know.
    [EmulatorTest(BucketEnv, RegionEnv, AccessKeyEnv, SecretKeyEnv, ServiceUrlEnv, ForcePathStyleEnv)]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{id}/ImageServer/WMTS")]
    public async Task ImageServerWmts_UtmCogInUtm33Grid_ServesTheSamplesOfEachGroundPosition()
    {
        using var image = await _fixture.Client.GetAsync(WmtsUrl(Utm33Grid, 12, "image/png"));
        await AssertVisiblePngAsync(image);

        using var samples = await _fixture.Client.GetAsync(WmtsUrl(Utm33Grid, 12, "image/tiff"));
        await AssertGroundPositionsAsync(samples, 32633);
    }

    // protects=the standalone route accepts every registered tile matrix set; fails_when=it still answers 501 for a
    // registered set or 200 for a tile outside the matrix; no_claim=render parameters on reprojected tiles.
    [EmulatorTest(BucketEnv, RegionEnv, AccessKeyEnv, SecretKeyEnv, ServiceUrlEnv, ForcePathStyleEnv)]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /api/v1/cloud-rasters/{id}/tiles/{tms}/{z}/{x}/{y}.{format}")]
    public async Task StandaloneTile_UtmCogInRegisteredGrid_ServesPngAndRejectsIndicesOutsideTheMatrix()
    {
        var (row, col) = CenterTile(Utm33Grid, 12);
        var route = $"/api/v1/cloud-rasters/{_utmRegistrationId}/tiles/{Utm33Grid}";

        using var inside = await _fixture.Client.GetAsync($"{route}/12/{col}/{row}.png");
        using var outside = await _fixture.Client.GetAsync($"{route}/0/5/5.png");

        await AssertVisiblePngAsync(inside);
        outside.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // protects=clients learn why a file cannot be drawn as asked; fails_when=a problem found in the file is answered as a
    // missing tile; no_claim=problems found before the file is read.
    [EmulatorTest(BucketEnv, RegionEnv, AccessKeyEnv, SecretKeyEnv, ServiceUrlEnv, ForcePathStyleEnv)]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /api/v1/cloud-rasters/{id}/tiles/{tms}/{z}/{x}/{y}.{format}")]
    public async Task StandaloneTile_BandTheFileDoesNotHave_ReturnsTheParameterError()
    {
        var (row, col) = CenterTile(Utm33Grid, 12);

        using var response = await _fixture.Client.GetAsync(
            $"/api/v1/cloud-rasters/{_utmRegistrationId}/tiles/{Utm33Grid}/12/{col}/{row}.png?bands=9&rescale=0,255");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("invalid_parameter");
    }

    // protects=a tile beside the image is a missing tile; fails_when=it becomes an error or an empty image;
    // no_claim=tiles partly covered by the image.
    [EmulatorTest(BucketEnv, RegionEnv, AccessKeyEnv, SecretKeyEnv, ServiceUrlEnv, ForcePathStyleEnv)]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /rest/services/{id}/ImageServer/tile/{level}/{row}/{col}")]
    public async Task ImageServerTile_OutsideTheUtmCog_ReturnsTheMissingTileResponse()
    {
        using var response = await _fixture.Client.GetAsync($"/rest/services/{UtmLayer}/ImageServer/tile/10/0/0?format=png");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var envelope = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        envelope.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(404);
    }

    // protects=a zoom the file has no overview for is refused with a remedy; fails_when=the refusal turns into a missing
    // tile or names the stored object; no_claim=files with overviews.
    [EmulatorTest(BucketEnv, RegionEnv, AccessKeyEnv, SecretKeyEnv, ServiceUrlEnv, ForcePathStyleEnv)]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /rest/services/{id}/ImageServer/tile/{level}/{row}/{col}")]
    public async Task ImageServerTile_NoOverviewAtZoom_Returns400BudgetExceededWithoutStorageDetail()
    {
        await RegisterAsync(OtherLayer, ReprojectedCogFixtures.PathOf(ReprojectedCogFixtures.NoOverviews));
        var (row, col) = CenterTile(TileMatrixSetRegistry.WebMercatorQuadId, 6);

        using var response = await _fixture.Client.GetAsync($"/rest/services/{OtherLayer}/ImageServer/tile/6/{row}/{col}?format=png");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("raster_budget_exceeded")
            .And.Contain("Source has no overview at this zoom; build overviews or request a higher zoom.")
            .And.NotContain(Bucket).And.NotContain(_keyPrefix).And.NotContain("Exception");
    }

    // protects=tiles stored on the Web Mercator grid keep their one-read path; fails_when=they are reprojected or need a
    // second range read; no_claim=the first request, which also reads the header.
    [EmulatorTest(BucketEnv, RegionEnv, AccessKeyEnv, SecretKeyEnv, ServiceUrlEnv, ForcePathStyleEnv)]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{id}/ImageServer/tile/{level}/{row}/{col}")]
    public async Task ImageServerTile_AlignedWebMercatorCog_IssuesExactlyOneRangeRead()
    {
        await RegisterAsync(OtherLayer, Path.Join(AppContext.BaseDirectory, "CogFixtures", AlignedFixture));
        const string url = "/rest/services/2/ImageServer/tile/8/1/1?format=png";
        using var warm = await _fixture.Client.GetAsync(url);
        warm.StatusCode.Should().Be(HttpStatusCode.OK);
        _recorder.Reset();

        using var response = await _fixture.Client.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _recorder.Reads.Should().ContainSingle();
    }

    // protects=serving from object storage stays behind the Pro entitlement for reprojected tiles; fails_when=a
    // Community install receives pixels; no_claim=other gated raster features.
    [EmulatorTest(BucketEnv, RegionEnv, AccessKeyEnv, SecretKeyEnv, ServiceUrlEnv, ForcePathStyleEnv)]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /rest/services/{id}/ImageServer/tile/{level}/{row}/{col}")]
    public async Task ImageServerTile_CommunityLicence_Returns402()
    {
        await _fixture.DisposeAsync();
        _fixture = CreateFixture(HonuaEdition.Community);
        await _fixture.InitializeAsync();
        await RegisterAsync(UtmLayer, ReprojectedCogFixtures.PathOf(ReprojectedCogFixtures.RgbUint16));
        var (row, col) = CenterTile(TileMatrixSetRegistry.WebMercatorQuadId, 12);

        using var tile = await _fixture.Client.GetAsync($"/rest/services/{UtmLayer}/ImageServer/tile/12/{row}/{col}?format=png");
        using var gridTile = await _fixture.Client.GetAsync(WmtsUrl(TileMatrixSetRegistry.WorldCrs84QuadId, 12, "image/png"));

        foreach (var response in new[] { tile, gridTile })
        {
            var body = await response.Content.ReadAsStringAsync();
            using var envelope = JsonDocument.Parse(body);
            envelope.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(402, body);
        }
    }

    private WebAppFixture CreateFixture(HonuaEdition edition)
    {
        var builder = new TestMetadataV2GraphBuilder();
        foreach (var layerId in new[] { UtmLayer, OtherLayer })
        {
            builder
                .AddResource($"reprojected-resource-{layerId}", $"reprojected-resource-{layerId}", MetadataV2ObjectType.RasterDataset)
                .AddStorageBinding($"reprojected-binding-{layerId}", $"reprojected-resource-{layerId}", $"rasters:{layerId}", storageLayerId: layerId)
                .AddService($"reprojected-service-{layerId}", $"reprojected-service-{layerId}", protocols: [ServiceProtocols.ImageServer, ServiceProtocols.MapServer, ServiceProtocols.Wms])
                .AddPublication(
                    $"reprojected-publication-{layerId}",
                    $"reprojected-service-{layerId}",
                    $"reprojected-resource-{layerId}",
                    layerIndex: layerId,
                    storageBindingId: $"reprojected-binding-{layerId}",
                    publicationType: ReprojectedCogFixtures.ImageLayerType);
        }

        var graph = builder.BuildProvider();
        return new WebAppFixture()
            .WithTestLicense(edition)
            .OverrideConfiguration(new Dictionary<string, string?>
            {
                ["TileMatrixSets:Catalog:0"] = Utm33Grid,
                ["GeoServices:ImageServer:TileMatrixSets:Enabled:0"] = TileMatrixSetRegistry.WorldCrs84QuadId,
                ["GeoServices:ImageServer:TileMatrixSets:Enabled:1"] = Utm33Grid,
            })
            .ConfigureServices(services =>
            {
                services.RemoveAll<IMetadataV2GraphProvider>();
                services.RemoveAll<IMetadataV2GraphStore>();
                services.AddSingleton<IMetadataV2GraphProvider>(graph);
                services.AddSingleton<IMetadataV2GraphStore>(graph);
                services.RemoveAll<ICloudRangeReader>();
                _recorder = new RecordingRangeReader(new AwsS3RangeReader(CreateClient()));
                services.AddSingleton<ICloudRangeReader>(_recorder);
                _transformCalls = CountingTransforms.Decorate(services);
            });
    }

    private async Task<long> RegisterAsync(int layerId, string path)
    {
        var objectKey = _keyPrefix + Path.GetFileName(path);
        await UploadAsync(objectKey, path);
        using var response = await _fixture.Client.PostAsJsonAsync(
            "/api/v1/admin/cloud-rasters",
            new { layerId, name = Path.GetFileName(path), provider = "AwsS3", bucket = Bucket, objectKey });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("id").GetInt64();
    }

    private string WmtsUrl(string tileMatrixSetId, int level, string format)
    {
        var (row, col) = CenterTile(tileMatrixSetId, level);
        return $"/rest/services/{UtmLayer}/ImageServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={UtmLayer}&STYLE=default"
            + $"&FORMAT={format}&TILEMATRIXSET={tileMatrixSetId}&TILEMATRIX={level}&TILEROW={row}&TILECOL={col}";
    }

    // The tile holding the middle of the source image.
    private (long Row, long Col) CenterTile(string tileMatrixSetId, int level)
    {
        _fixture.Services.GetRequiredService<ITileMatrixSetRegistry>()
            .TryGetGeometry(tileMatrixSetId, level, out var geometry).Should().BeTrue();
        const double halfSize = ReprojectedCogFixtures.SourceSize * ReprojectedCogFixtures.PixelSize / 2;
        var center = (X: ReprojectedCogFixtures.OriginEasting + halfSize, Y: ReprojectedCogFixtures.OriginNorthing - halfSize);
        var (x, y) = geometry!.Srid == 32633 ? center : Utm33TransformService.Transform(center, (32633, geometry.Srid));
        var span = geometry.FindLevel(level)!.Value.CellSize * geometry.TileWidth;
        return ((long)((geometry.TopLeftY - y) / span), (long)((x - geometry.TopLeftX) / span));
    }

    private static async Task AssertVisiblePngAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(body.AsSpan(0, Math.Min(body.Length, 512))));
        response.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
        using var bitmap = SKBitmap.Decode(body);
        (bitmap.Width, bitmap.Height).Should().Be((256, 256));
        var visible = bitmap.Pixels.Where(static pixel => pixel.Alpha == 255).ToArray();
        visible.Should().NotBeEmpty();
        visible.Max(static pixel => pixel.Blue).Should().BeGreaterThan(200, "16-bit samples are stretched to the display range");
    }

    // Red is 1000 + 8 x column and green 1000 + 8 x row of the full-resolution source, so each sample names the
    // ground position it was read from; half a source pixel is 4 units.
    private static async Task AssertGroundPositionsAsync(HttpResponseMessage response, int srid)
    {
        var body = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(body.AsSpan(0, Math.Min(body.Length, 512))));
        var tiff = await new CogMetadataExtractor().ReadMetadataAsync(new CountingRangeReader(body), "bucket", "tile.tif");
        (tiff.Srid, tiff.BandCount, tiff.PixelType, tiff.Compression).Should().Be((srid, 3, "uint16", "NONE"));

        var samples = body.AsMemory((int)tiff.OverviewLevels[0].TileOffsets[0]);
        var compared = 0;
        for (var index = 0; index < 256 * 256; index += 97)
        {
            var x = tiff.Extent.XMin + (((index % 256) + 0.5) * (tiff.Extent.XMax - tiff.Extent.XMin) / 256);
            var y = tiff.Extent.YMax - (((index / 256) + 0.5) * (tiff.Extent.YMax - tiff.Extent.YMin) / 256);
            var ground = srid == 32633 ? (X: x, Y: y) : Utm33TransformService.Transform((x, y), (srid, 32633));
            var column = ((ground.X - ReprojectedCogFixtures.OriginEasting) / ReprojectedCogFixtures.PixelSize) - 0.5;
            var row = ((ReprojectedCogFixtures.OriginNorthing - ground.Y) / ReprojectedCogFixtures.PixelSize) - 0.5;
            if (column is < 32 or > ReprojectedCogFixtures.SourceSize - 32 || row is < 32 or > ReprojectedCogFixtures.SourceSize - 32)
            {
                continue;
            }

            compared++;
            ((double)ReadSample(samples.Span, index, 0)).Should().BeApproximately(1000 + (8 * column), 4.0);
            ((double)ReadSample(samples.Span, index, 1)).Should().BeApproximately(1000 + (8 * row), 4.0);
        }

        compared.Should().BeGreaterThan(100);
    }

    private static ushort ReadSample(ReadOnlySpan<byte> samples, int pixel, int band)
        => BinaryPrimitives.ReadUInt16LittleEndian(samples.Slice(((pixel * 3) + band) * 2, 2));
}
