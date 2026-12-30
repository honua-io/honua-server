// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Collection("Database.GeoServicesRaster")]
[Protocol(TestProtocols.ImageServer)]
public class ImageServerRasterMetadataTests : IClassFixture<ImageServerRasterMetadataTests.RasterMetadataFixture>
{
    private const int TestLayerId = 0;
    private readonly WebAppFixture _fixture;

    public ImageServerRasterMetadataTests(RasterMetadataFixture fixture) => _fixture = fixture.App;

    public sealed class RasterMetadataFixture : IAsyncLifetime
    {
        public WebAppFixture App { get; } = new WebAppFixture()
            .ConfigureServices(services => services.AddSingleton(CreateRasterStoreSubstitute()));

        public Task InitializeAsync() => App.InitializeAsync();

        public Task DisposeAsync() => App.DisposeAsync();
    }

    private static IRasterStore CreateRasterStoreSubstitute(int bandCount = 1)
    {
        var store = Substitute.For<IRasterStore>();
        var rasterInfo = new RasterInfo
        {
            Id = 100,
            LayerId = TestLayerId,
            Name = "test-raster",
            Width = 256,
            Height = 256,
            BandCount = bandCount,
            PixelType = "8BUI",
            Srid = 4326,
            GeoTransform = [-180, 1.40625, 0, 90, 0, -0.703125],
            Extent = new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 },
            NoDataValue = 0,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        store.GetPrimaryRasterInfoAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(rasterInfo);
        store.ListRastersAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([rasterInfo]);
        store.GetStatisticsAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int[]?>(), Arg.Any<RasterIdentifyRendering?>(), Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                new RasterStatistics
                {
                    Band = 1,
                    MinValue = 0,
                    MaxValue = 255,
                    MeanValue = 128,
                    StandardDeviation = 45,
                    ValidPixelCount = 65536,
                    NoDataPixelCount = 0,
                },
            });
        store.GetHistogramsAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int[]?>(), Arg.Any<int>(), Arg.Any<RasterIdentifyRendering?>(), Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                new RasterHistogram
                {
                    Band = 1,
                    BinCount = 4,
                    Min = 0,
                    Max = 255,
                    Counts = [10, 20, 30, 40],
                },
            });

        return store;
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{id}/ImageServer/statistics")]
    [Endpoint("POST /rest/services/{id}/ImageServer/statistics")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/statistics")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/statistics")]
    [Operation(Operations.Metadata)]
    public async Task Statistics_GetAndPost_ReturnPerBandStatistics()
    {
        var getResponse = await _fixture.Client.GetAsync(
            $"/rest/services/{TestLayerId}/ImageServer/statistics?f=json");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        getResponse.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

        var json = JsonDocument.Parse(await getResponse.Content.ReadAsStringAsync());
        var stats = json.RootElement.GetProperty("statistics");
        stats.GetArrayLength().Should().Be(1);
        stats[0].GetProperty("min").GetDouble().Should().Be(0);
        stats[0].GetProperty("max").GetDouble().Should().Be(255);
        stats[0].GetProperty("mean").GetDouble().Should().Be(128);
        stats[0].GetProperty("standardDeviation").GetDouble().Should().Be(45);

        using var statisticsContent = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("f", "json") });
        var postResponse = await _fixture.Client.PostAsync(
            $"/rest/services/{TestLayerId}/ImageServer/statistics",
            statisticsContent);
        postResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var postJson = JsonDocument.Parse(await postResponse.Content.ReadAsStringAsync());
        postJson.RootElement.GetProperty("statistics").GetArrayLength().Should().Be(1);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{id}/ImageServer/histograms")]
    [Endpoint("POST /rest/services/{id}/ImageServer/histograms")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/histograms")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/histograms")]
    [Operation(Operations.Metadata)]
    public async Task Histograms_GetAndPost_ReturnPerBandHistograms()
    {
        var getResponse = await _fixture.Client.GetAsync(
            $"/rest/services/{TestLayerId}/ImageServer/histograms?f=json");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = JsonDocument.Parse(await getResponse.Content.ReadAsStringAsync());
        var histograms = json.RootElement.GetProperty("histograms");
        histograms.GetArrayLength().Should().Be(1);
        histograms[0].GetProperty("size").GetInt32().Should().Be(4);
        histograms[0].GetProperty("counts").GetArrayLength().Should().Be(4);

        using var histogramsContent = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("f", "json") });
        var postResponse = await _fixture.Client.PostAsync(
            $"/rest/services/{TestLayerId}/ImageServer/histograms",
            histogramsContent);
        postResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var postJson = JsonDocument.Parse(await postResponse.Content.ReadAsStringAsync());
        postJson.RootElement.GetProperty("histograms").GetArrayLength().Should().Be(1);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{id}/ImageServer/rasterFunctionInfos")]
    [Endpoint("POST /rest/services/{id}/ImageServer/rasterFunctionInfos")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/rasterFunctionInfos")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/rasterFunctionInfos")]
    [Operation(Operations.Metadata)]
    public async Task RasterFunctionInfos_GetAndPost_ListSupportedFunctions()
    {
        var getResponse = await _fixture.Client.GetAsync(
            $"/rest/services/{TestLayerId}/ImageServer/rasterFunctionInfos?f=json");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = JsonDocument.Parse(await getResponse.Content.ReadAsStringAsync());
        var infos = json.RootElement.GetProperty("rasterFunctionInfos");
        infos.GetArrayLength().Should().BeGreaterThan(0);
        var names = infos.EnumerateArray().Select(e => e.GetProperty("name").GetString()).ToArray();
        names.Should().Contain("Stretch");
        names.Should().Contain("Clip");

        using var rasterFunctionInfosContent = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("f", "json") });
        var postResponse = await _fixture.Client.PostAsync(
            $"/rest/services/{TestLayerId}/ImageServer/rasterFunctionInfos",
            rasterFunctionInfosContent);
        postResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{id}/ImageServer/rasterAttributeTable")]
    [Endpoint("POST /rest/services/{id}/ImageServer/rasterAttributeTable")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/rasterAttributeTable")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/rasterAttributeTable")]
    [Operation(Operations.Metadata)]
    public async Task RasterAttributeTable_GetAndPost_ReturnSchemaWithNoRows()
    {
        var getResponse = await _fixture.Client.GetAsync(
            $"/rest/services/{TestLayerId}/ImageServer/rasterAttributeTable?f=json");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = JsonDocument.Parse(await getResponse.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("objectIdFieldName").GetString().Should().Be("OBJECTID");
        json.RootElement.GetProperty("fields").GetArrayLength().Should().BeGreaterThan(0);
        // Continuous rasters carry no value/attribute table, so features is empty but present.
        json.RootElement.GetProperty("features").GetArrayLength().Should().Be(0);

        using var rasterAttributeTableContent = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("f", "json") });
        var postResponse = await _fixture.Client.PostAsync(
            $"/rest/services/{TestLayerId}/ImageServer/rasterAttributeTable",
            rasterAttributeTableContent);
        postResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{id}/ImageServer/colormap")]
    [Endpoint("POST /rest/services/{id}/ImageServer/colormap")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/colormap")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/colormap")]
    [Operation(Operations.Metadata)]
    public async Task Colormap_WithColormapRenderingRule_ReturnsResolvedStops()
    {
        const string renderingRule =
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colormap":[[0,0,0,0],[255,255,255,255]]}}""";
        var encoded = Uri.EscapeDataString(renderingRule);

        // Numeric-layer GET.
        var getResponse = await _fixture.Client.GetAsync(
            $"/rest/services/{TestLayerId}/ImageServer/colormap?f=json&renderingRule={encoded}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        getResponse.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

        var json = JsonDocument.Parse(await getResponse.Content.ReadAsStringAsync());
        var colormap = json.RootElement.GetProperty("colormap");
        colormap.GetArrayLength().Should().Be(2);
        var lastStop = colormap[colormap.GetArrayLength() - 1];
        colormap[0][0].GetInt32().Should().Be(0);
        colormap[0][1].GetInt32().Should().Be(0);
        lastStop[0].GetInt32().Should().Be(255);
        lastStop[1].GetInt32().Should().Be(255);
        // The colormap resource emits [value, r, g, b] stops (no alpha channel).
        lastStop.GetArrayLength().Should().Be(4);

        // Service-name GET resolves the same colormap.
        var byServiceResponse = await _fixture.Client.GetAsync(
            $"/rest/services/{TestLayerId}/ImageServer/colormap?f=json&renderingRule={encoded}");
        byServiceResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        // POST mirror accepts the renderingRule via the form body.
        using var colormapContent = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("renderingRule", renderingRule),
        });
        var postResponse = await _fixture.Client.PostAsync(
            $"/rest/services/{TestLayerId}/ImageServer/colormap",
            colormapContent);
        postResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var postJson = JsonDocument.Parse(await postResponse.Content.ReadAsStringAsync());
        postJson.RootElement.GetProperty("colormap").GetArrayLength().Should().Be(2);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{id}/ImageServer/colormap")]
    [Operation(Operations.Metadata)]
    public async Task Colormap_WithInlineColorrampRenderingRule_ReturnsResolvedStops()
    {
        const string renderingRule =
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colorramp":{"type":"algorithmic","fromColor":[0,0,0],"toColor":[255,255,255],"algorithm":"esriHSVAlgorithm"}}}""";
        var encoded = Uri.EscapeDataString(renderingRule);

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestLayerId}/ImageServer/colormap?f=json&renderingRule={encoded}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var colormap = json.RootElement.GetProperty("colormap");
        colormap.GetArrayLength().Should().BeGreaterThan(1);
        // Gradient spans black -> white across the display range.
        colormap[0][0].GetInt32().Should().Be(0);
        colormap[colormap.GetArrayLength() - 1][0].GetInt32().Should().Be(255);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{id}/ImageServer/colormap")]
    [Operation(Operations.Metadata)]
    public async Task Colormap_WithoutRenderer_ReturnsNotAvailable()
    {
        // No renderingRule: a continuous raster has no intrinsic colormap -> not available.
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestLayerId}/ImageServer/colormap?f=json");
        await response.AssertGeoServicesErrorAsync(400);

        // A supported renderingRule that carries no Colormap function is likewise not available.
        const string stretchOnly =
            """{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":5}}""";
        var stretchResponse = await _fixture.Client.GetAsync(
            $"/rest/services/{TestLayerId}/ImageServer/colormap?f=json&renderingRule={Uri.EscapeDataString(stretchOnly)}");
        await stretchResponse.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{id}/ImageServer/statistics")]
    [Operation(Operations.Metadata)]
    public async Task RasterMetadata_InvalidFormatAndMissingLayer_ReturnErrors()
    {
        var invalidFormat = await _fixture.Client.GetAsync(
            $"/rest/services/{TestLayerId}/ImageServer/statistics?f=xml");
        await invalidFormat.AssertGeoServicesErrorAsync(400);

        var missingLayer = await _fixture.Client.GetAsync(
            "/rest/services/99999/ImageServer/histograms?f=json");
        await missingLayer.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{id}/ImageServer/statistics")]
    [Operation(Operations.Metadata)]
    public async Task Statistics_CogOnlyLayer_ReturnsComputedStatisticsAndHonorsEntitlement()
    {
        var services = CreateCogOnlyStatisticsServices();

        await using var entitledApp = await CreateCogAppAsync(services, licensing: null);
        var okResponse = await entitledApp.Client.GetAsync($"/rest/services/{TestLayerId}/ImageServer/statistics?f=json");
        okResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var okJson = JsonDocument.Parse(await okResponse.Content.ReadAsStringAsync());
        var stats = okJson.RootElement.GetProperty("statistics");
        stats.GetArrayLength().Should().Be(1);
        stats[0].GetProperty("min").GetDouble().Should().Be(10);
        stats[0].GetProperty("max").GetDouble().Should().Be(30);
        stats[0].GetProperty("mean").GetDouble().Should().BeApproximately(20, 1e-6);

        var licensing = Substitute.For<ILicenseEntitlementService>();
        licensing.CheckEntitlement(ImageServerCogRasters.Entitlement).Returns(new LicenseEntitlementDecision(
            ImageServerCogRasters.Entitlement, false, default, default, RequiredEdition: null, UpgradeMessage: "not active"));
        await using var unentitledApp = await CreateCogAppAsync(services, licensing);
        var deniedResponse = await unentitledApp.Client.GetAsync($"/rest/services/{TestLayerId}/ImageServer/statistics?f=json");
        await deniedResponse.AssertGeoServicesErrorAsync(402);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{id}/ImageServer/histograms")]
    [Operation(Operations.Metadata)]
    public async Task Histograms_WhenBudgetExpires_ReturnsRetryableServiceUnavailable()
    {
        var store = CreateRasterStoreSubstitute();
        store.GetHistogramsAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int[]?>(), Arg.Any<int>(), Arg.Any<RasterIdentifyRendering?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<RasterHistogram[]>(new TimeoutException("simulated budget expiry")));

        await using var timeoutApp = new WebAppFixture().ConfigureServices(s =>
        {
            s.RemoveAll<IRasterStore>();
            s.AddSingleton(store);
        });
        await timeoutApp.InitializeAsync();

        var response = await timeoutApp.Client.GetAsync($"/rest/services/{TestLayerId}/ImageServer/histograms?f=json");
        await response.AssertGeoServicesErrorAsync(503);
    }

    private static async Task<WebAppFixture> CreateCogAppAsync(
        (IRasterStore RasterStore, ICogStore CogStore, ICogTileResolver TileResolver) doubles,
        ILicenseEntitlementService? licensing)
    {
        var app = new WebAppFixture().ConfigureServices(s =>
        {
            s.RemoveAll<IRasterStore>();
            s.RemoveAll<ICogStore>();
            s.RemoveAll<ICogTileResolver>();
            s.AddSingleton(doubles.RasterStore);
            s.AddSingleton(doubles.CogStore);
            s.AddSingleton(doubles.TileResolver);
            if (licensing is not null)
            {
                s.RemoveAll<ILicenseEntitlementService>();
                s.AddSingleton(licensing);
            }
        });
        await app.InitializeAsync();
        return app;
    }

    private static (IRasterStore RasterStore, ICogStore CogStore, ICogTileResolver TileResolver) CreateCogOnlyStatisticsServices()
    {
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.ListRastersAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<RasterInfo>());
        var extent = new RasterExtent { XMin = -13638811.83098057, YMin = 4539747.983913188, XMax = -13619243.951739565, YMax = 4559315.863154193 };
        var registration = new CogRegistration
        {
            Id = 7,
            LayerId = TestLayerId,
            Name = "cog-stats-test",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "fixtures",
            ObjectKey = "cog/stats-3857.tif",
            Metadata = new CogMetadata(512, 512, 1, "uint8", 3857, "DEFLATE", 256, 256, [new(0, 512, 512, 0, [], []), new(1, 256, 256, 0, [], [])], extent),
            CreatedAt = DateTimeOffset.UnixEpoch,
        };
        var cogStore = Substitute.For<ICogStore>();
        cogStore.ListByLayerAsync(TestLayerId, Arg.Any<CancellationToken>()).Returns([registration]);
        var samples = new byte[256 * 256];
        Array.Fill(samples, (byte)10, 0, samples.Length / 2);
        Array.Fill(samples, (byte)30, samples.Length / 2, samples.Length / 2);
        var tileResolver = Substitute.For<ICogTileResolver>();
        tileResolver.GetTileAsync(Arg.Is<CogRegistration>(r => r.Id == 7), 11, 791, 327, RasterFormat.Raw, Arg.Any<CancellationToken>())
            .Returns(new RasterResult { Data = samples, ContentType = "application/octet-stream", Width = 256, Height = 256 });
        return (rasterStore, cogStore, tileResolver);
    }
}
