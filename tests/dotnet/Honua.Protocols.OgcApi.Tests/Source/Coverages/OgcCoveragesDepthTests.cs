// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.ServiceDefaults;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Formats;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Coverages;

[Collection("Database.OgcApiData")]
[Protocol(TestProtocols.OgcApiCoverages)]
public sealed class OgcCoveragesDepthTests : IClassFixture<OgcCoveragesDepthTestsFixture>
{
    private readonly OgcCoveragesDepthTestsFixture _fixture;

    public OgcCoveragesDepthTests(OgcCoveragesDepthTestsFixture fixture)
    {
        _fixture = fixture;
        _fixture.ExportQueries.Clear();
    }

    private HttpClient Client => _fixture.App.Client;

    private static string CoveragePath => $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}/coverage";

    [IntegrationTest]
    [Operation(Operations.ContentNegotiation)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverage_AcceptUnsupportedMediaType_ReturnsNotAcceptable()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, CoveragePath);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
        _fixture.ExportQueries.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.ContentNegotiation)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverage_AcceptQualityValues_SelectPreferredFormat()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, CoveragePath);
        request.Headers.TryAddWithoutValidation("Accept", "image/tiff;q=0.4, image/png;q=0.9");

        var response = await Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        _fixture.ExportQueries.Should().ContainSingle();
        _fixture.ExportQueries.Single().OutputFormat.Should().Be(RasterFormat.PNG);
    }

    [IntegrationTest]
    [Operation(Operations.ContentNegotiation)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverage_AcceptWildcard_DefaultsToGeoTiff()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, CoveragePath);
        request.Headers.TryAddWithoutValidation("Accept", "*/*");

        var response = await Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/tiff");
        _fixture.ExportQueries.Should().ContainSingle();
        _fixture.ExportQueries.Single().OutputFormat.Should().Be(RasterFormat.TIFF);
    }

    [IntegrationTest]
    [Operation(Operations.ContentNegotiation)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverage_FormatParameter_OverridesAcceptHeader()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{CoveragePath}?f=png");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/tiff"));

        var response = await Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        _fixture.ExportQueries.Should().ContainSingle();
        _fixture.ExportQueries.Single().OutputFormat.Should().Be(RasterFormat.PNG);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverage_UnsupportedFormatParameters_ReturnBadRequest()
    {
        var invalidFormats = new (string Format, string ExpectedDetail)[]
        {
            ("jpeg", "JPEG"),
            ("jpg", "JPEG"),
            ("gif", "Unsupported coverage format"),
            ("json", "Unsupported coverage format")
        };

        foreach (var (format, expectedDetail) in invalidFormats)
        {
            var response = await Client.GetAsync($"{CoveragePath}?f={format}");
            var content = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
            content.Should().Contain(expectedDetail);
        }

        _fixture.ExportQueries.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverage_MultipleScalingParameters_ReturnsBadRequest()
    {
        var conflictingQueries = new[]
        {
            "resolution=0.003125&scale-factor=1",
            "scale-factor=1&scale-size=32,32",
            "resolution=0.003125&scale-size=32,32"
        };

        foreach (var query in conflictingQueries)
        {
            var response = await Client.GetAsync($"{CoveragePath}?{query}");
            var content = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
            content.Should().Contain("only one of resolution, scale-factor, or scale-size");
        }

        _fixture.ExportQueries.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverage_InvalidScaleSize_ReturnsBadRequest()
    {
        var invalidScaleSizes = new[]
        {
            "512",              // single value
            "0,512",            // zero
            "-1,512",           // negative
            "9000,512",         // above the 8192 cap
            "x(32)",            // one axis only
            "y(16),x(32)",      // axes swapped
            "x(32),x(16)"       // duplicate axis
        };

        foreach (var scaleSize in invalidScaleSizes)
        {
            var response = await Client.GetAsync(
                $"{CoveragePath}?scale-size={Uri.EscapeDataString(scaleSize)}");
            var content = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"scale-size '{scaleSize}': {content}");
            content.Should().Contain("scale-size");
        }

        _fixture.ExportQueries.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverage_InvalidProperties_ReturnsBadRequest()
    {
        var invalidProperties = new (string Properties, string ExpectedDetail)[]
        {
            ("band_1,band_1", "more than once"),
            ("band_4", "band range"),
            ("band_0", "band range"),
            ("band_1,,band_2", "comma-separated")
        };

        foreach (var (properties, expectedDetail) in invalidProperties)
        {
            var response = await Client.GetAsync($"{CoveragePath}?properties={properties}");
            var content = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"properties '{properties}': {content}");
            content.Should().Contain(expectedDetail);
        }

        _fixture.ExportQueries.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverage_Wgs84Output_EmitsCanonicalContentCrsHeader()
    {
        var response = await Client.GetAsync($"{CoveragePath}?bbox=-122.5,37.7,-122.3,37.9");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.TryGetValues("Content-Crs", out var defaultCrs).Should().BeTrue();
        defaultCrs!.Single().Should().Be("<http://www.opengis.net/def/crs/OGC/1.3/CRS84>");
        response.Headers.TryGetValues("Content-Bbox", out _).Should().BeTrue();
        response.Headers.TryGetValues("Link", out var links).Should().BeTrue();
        links!.Single().Should().Contain("rel=\"self\"");
        links!.Single().Should().Contain("rel=\"alternate\"");

        var epsg4326Response = await Client.GetAsync(
            $"{CoveragePath}?crs={Uri.EscapeDataString("http://www.opengis.net/def/crs/EPSG/0/4326")}");
        epsg4326Response.StatusCode.Should().Be(HttpStatusCode.OK);
        epsg4326Response.Headers.TryGetValues("Content-Crs", out var epsg4326Crs).Should().BeTrue();
        epsg4326Crs!.Single().Should().Be("<http://www.opengis.net/def/crs/EPSG/0/4326>");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /ogc/coverages/collections")]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}")]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/schema")]
    public async Task MetadataEndpoints_WithUnknownQueryParameter_ReturnBadRequest()
    {
        var collections = await Client.GetAsync("/ogc/coverages/collections?unsupported=1");
        collections.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var collection = await Client.GetAsync(
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}?bbox=-122.5,37.7,-122.3,37.9");
        collection.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var schema = await Client.GetAsync(
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}/schema?properties=band_1");
        schema.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}")]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/schema")]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task CoverageEndpoints_WithUnknownCollection_ReturnNotFound()
    {
        var collection = await Client.GetAsync("/ogc/coverages/collections/9999999");
        collection.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var schema = await Client.GetAsync("/ogc/coverages/collections/9999999/schema");
        schema.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var coverage = await Client.GetAsync("/ogc/coverages/collections/9999999/coverage");
        coverage.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.ContentNegotiation)]
    [Endpoint("GET /ogc/coverages")]
    [Endpoint("GET /ogc/coverages/collections")]
    public async Task Metadata_FormatParameter_SupportsHtml()
    {
        var landing = await Client.GetAsync("/ogc/coverages?f=html");
        landing.StatusCode.Should().Be(HttpStatusCode.OK);
        landing.Content.Headers.ContentType?.MediaType.Should().Be("text/html");

        var collections = await Client.GetAsync("/ogc/coverages/collections?f=html");
        collections.StatusCode.Should().Be(HttpStatusCode.OK);
        collections.Content.Headers.ContentType?.MediaType.Should().Be("text/html");
    }
}

[Collection("Database.OgcApiData")]
[Protocol(TestProtocols.OgcApiCoverages)]
public sealed class OgcCoveragesOversizeDepthTests : IClassFixture<OgcCoveragesOversizeDepthTestsFixture>
{
    private readonly OgcCoveragesOversizeDepthTestsFixture _fixture;

    public OgcCoveragesOversizeDepthTests(OgcCoveragesOversizeDepthTestsFixture fixture)
    {
        _fixture = fixture;
    }

    private static string CoveragePath => $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}/coverage";

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverage_NativeSizeExceedsCap_WithoutSubsetting_ReturnsBadRequest()
    {
        var response = await _fixture.App.Client.GetAsync(CoveragePath);
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("8192");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverage_NativeSizeExceedsCap_WithBboxOrDownsampling_Succeeds()
    {
        var bboxResponse = await _fixture.App.Client.GetAsync(
            $"{CoveragePath}?bbox=-122.41,37.79,-122.39,37.81");
        var bboxContent = await bboxResponse.Content.ReadAsStringAsync();
        bboxResponse.StatusCode.Should().Be(HttpStatusCode.OK, bboxContent);

        var scaledResponse = await _fixture.App.Client.GetAsync($"{CoveragePath}?scale-size=64,64");
        var scaledContent = await scaledResponse.Content.ReadAsStringAsync();
        scaledResponse.StatusCode.Should().Be(HttpStatusCode.OK, scaledContent);
    }

    [IntegrationTheory]
    [InlineData("-122.5,37.7,-122.3,37.9")]
    [InlineData("-180,-90,180,90")]
    [InlineData("-122.5,37.79,-122.3,37.81")]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverage_NativeBbox_RejectsOversizeGridBeforeExport(string bbox)
    {
        _fixture.ExportQueries.Clear();
        using var response = await _fixture.App.Client.GetAsync($"{CoveragePath}?bbox={bbox}");
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        _fixture.ExportQueries.Should().BeEmpty();

        using var downsampled = await _fixture.App.Client.GetAsync($"{CoveragePath}?bbox={bbox}&scale-size=128,64");
        downsampled.StatusCode.Should().Be(HttpStatusCode.OK, await downsampled.Content.ReadAsStringAsync());
        _fixture.ExportQueries.Should().ContainSingle();
        _fixture.ExportQueries[0].OutputWidth.Should().Be(128);
        _fixture.ExportQueries[0].OutputHeight.Should().Be(64);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverage_NativeSubset_EnforcesClippedGridCapBeforeExport()
    {
        // The authored fixture is 20,000 x 20,000 over 0.2 x 0.2 degrees.
        // A full-width trim is therefore over the 8192 cap in either axis order.
        _fixture.ExportQueries.Clear();
        foreach (var subset in new[]
        {
            "Lon(-122.5:-122.3),Lat(37.7:37.9)",
            "Lat(37.7:37.9),Lon(-122.5:-122.3)",
            "Lon(-122.41:-122.39)",
            "x(-122.5:-122.3),y(37.7:37.9)",
        })
        {
            var response = await _fixture.App.Client.GetAsync($"{CoveragePath}?subset={Uri.EscapeDataString(subset)}");
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).Should().Contain("8192");
        }
        _fixture.ExportQueries.Should().BeEmpty();

        // 0.02 / 0.00001 = 2000 pixels per axis; this native window is safe.
        var bounded = await _fixture.App.Client.GetAsync(
            $"{CoveragePath}?subset=Lon(-122.41:-122.39),Lat(37.79:37.81)");
        bounded.StatusCode.Should().Be(HttpStatusCode.OK, await bounded.Content.ReadAsStringAsync());
        _fixture.ExportQueries.Should().ContainSingle();

        // Explicit dimensions bound even the full-raster subset.
        var scaled = await _fixture.App.Client.GetAsync(
            $"{CoveragePath}?subset=Lon(-122.5:-122.3),Lat(37.7:37.9)&scaleSize=Lat(64),Lon(128)");
        scaled.StatusCode.Should().Be(HttpStatusCode.OK, await scaled.Content.ReadAsStringAsync());
        _fixture.ExportQueries.Last().OutputWidth.Should().Be(128);
        _fixture.ExportQueries.Last().OutputHeight.Should().Be(64);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverage_EmptyExportResult_ReturnsNotFound()
    {
        // The fixture's raster store returns an empty payload when only band 2 is
        // selected, modeling a store that produced no data for the request.
        var response = await _fixture.App.Client.GetAsync(
            $"{CoveragePath}?bbox=-122.41,37.79,-122.39,37.81&properties=band_2");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverage_ZarrErrorResponse_RecordsSpanErrorNotSuccess()
    {
        await using var zarrFixture = await CreateZarrFixtureAsync("coverage-telemetry-err");
        await zarrFixture.InitializeAsync();

        var captured = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == HonuaTelemetry.ActivitySource.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => captured.Add(activity)
        };
        ActivitySource.AddActivityListener(listener);

        using var response = await zarrFixture.Client.GetAsync($"{CoveragePath}?f=png");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var coverageSpan = captured.Should().ContainSingle(activity =>
            Equals(activity.GetTagItem(HonuaTelemetry.Tags.Protocol), HonuaTelemetry.Protocols.OgcCoverages) &&
            Equals(activity.GetTagItem(HonuaTelemetry.Tags.Operation), "coverage")).Subject;
        coverageSpan.Status.Should().Be(ActivityStatusCode.Error);
        coverageSpan.GetTagItem(HonuaTelemetry.Tags.FeatureCount).Should().BeNull();
    }

    private static async Task<WebAppFixture> CreateZarrFixtureAsync(string root)
    {
        var zarrObjects = ZarrFixtureBuilder.BuildGroupedZlib(
            root, 2, 2, 2, 2, (row, column) => (row * 2f) + column, 4326, -1, -1, 1, 1);
        var reader = new InMemoryZarrRangeReader(zarrObjects);
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", root);
        var zarrStore = Substitute.For<IZarrStore>();
        zarrStore.ListByLayerAsync(WebAppFixture.TestLayerId, Arg.Any<CancellationToken>()).Returns([
            new ZarrRegistration
            {
                Id = 8491,
                LayerId = WebAppFixture.TestLayerId,
                Name = root,
                Provider = CloudStorageProvider.AwsS3,
                Bucket = "bucket",
                RootPath = root,
                Metadata = metadata,
                CreatedAt = DateTimeOffset.UtcNow
            }
        ]);
        var emptyRasterStore = Substitute.For<IRasterStore>();
        emptyRasterStore.GetPrimaryRasterInfoAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns((RasterInfo?)null);

        return new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService(emptyRasterStore)
            .ConfigureServices(services =>
            {
                services.RemoveAll<IZarrStore>();
                services.AddSingleton(zarrStore);
                services.RemoveAll<ICloudRangeReader>();
                services.AddSingleton<ICloudRangeReader>(reader);
            });
    }
}

public sealed class OgcCoveragesDepthTestsFixture : IAsyncLifetime
{
    private const long TestRasterId = 731;

    public OgcCoveragesDepthTestsFixture()
    {
        var raster = CoverageDepthRasterStore.CreateRasterInfo(TestRasterId, width: 64, height: 64, pixelSize: 0.003125);
        RasterStore = CoverageDepthRasterStore.Create(raster, ExportQueries, emptyDataForSingleBand: null);
        App = new WebAppFixture().ReplaceService(RasterStore);
    }

    public IRasterStore RasterStore { get; }

    public List<RasterQuery> ExportQueries { get; } = [];

    public WebAppFixture App { get; }

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}

public sealed class OgcCoveragesOversizeDepthTestsFixture : IAsyncLifetime
{
    private const long TestRasterId = 733;

    public OgcCoveragesOversizeDepthTestsFixture()
    {
        var raster = CoverageDepthRasterStore.CreateRasterInfo(TestRasterId, width: 20_000, height: 20_000, pixelSize: 0.00001);
        RasterStore = CoverageDepthRasterStore.Create(raster, ExportQueries, emptyDataForSingleBand: 2);
        App = new WebAppFixture().ReplaceService(RasterStore);
    }

    public IRasterStore RasterStore { get; }

    public List<RasterQuery> ExportQueries { get; } = [];

    public WebAppFixture App { get; }

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}

internal static class CoverageDepthRasterStore
{
    public static IRasterStore Create(RasterInfo raster, List<RasterQuery> exportQueries, int? emptyDataForSingleBand)
    {
        var rasterStore = Substitute.For<IRasterStore>();

        rasterStore.GetPrimaryRasterInfoAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RasterInfo?>(null));
        rasterStore.GetPrimaryRasterInfoAsync(WebAppFixture.TestLayerId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RasterInfo?>(raster));

        rasterStore.GetExtentAsync(WebAppFixture.TestLayerId, raster.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RasterExtent?>(raster.Extent));

        rasterStore.GetStatisticsAsync(
                WebAppFixture.TestLayerId,
                raster.Id,
                Arg.Any<int[]?>(),
                Arg.Any<RasterIdentifyRendering?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new[]
            {
                new RasterStatistics { Band = 1, MinValue = 1, MaxValue = 10, MeanValue = 5, StandardDeviation = 1.5, ValidPixelCount = 4096 },
                new RasterStatistics { Band = 2, MinValue = 2, MaxValue = 20, MeanValue = 10, StandardDeviation = 2.5, ValidPixelCount = 4096 },
                new RasterStatistics { Band = 3, MinValue = 3, MaxValue = 30, MeanValue = 15, StandardDeviation = 3.5, ValidPixelCount = 4096 }
            }));

        rasterStore.ExportImageAsync(
                WebAppFixture.TestLayerId,
                raster.Id,
                Arg.Any<RasterQuery>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var query = call.ArgAt<RasterQuery>(2);
                exportQueries.Add(query);
                var isEmpty = emptyDataForSingleBand.HasValue &&
                              query.Bands is { Length: 1 } bands &&
                              bands[0] == emptyDataForSingleBand.Value;
                var srid = query.OutputSrid ?? 4326;
                var width = query.OutputWidth ?? 64;
                var height = query.OutputHeight ?? 64;

                // The covered extent follows the requested clip instead of always
                // reporting the raster's full 20000 x 20000 native footprint, so a narrow
                // bbox that the handler failed to apply is now distinguishable from one it
                // applied correctly.
                var extent = ClippedExtent(
                    raster.Extent ?? OgcCoveragesEndpointsTests.NativeExtent,
                    query,
                    srid);
                return Task.FromResult(new RasterResult
                {
                    Data = isEmpty
                        ? []
                        : OgcCoveragesEndpointsTests.SyntheticRasterBytes(query.OutputFormat, extent, width, height),
                    ContentType = query.OutputFormat.ToContentType(),
                    Width = width,
                    Height = height,
                    Srid = srid,
                    Extent = extent,
                    BandCount = query.Bands?.Length ?? 3,
                    PixelType = "32BF"
                });
            });

        return rasterStore;
    }

    private static RasterExtent ClippedExtent(RasterExtent native, RasterQuery query, int srid)
    {
        if (query.ClipRegion is not { } clip)
        {
            return native with { Srid = srid };
        }

        var envelope = new NetTopologySuite.IO.WKBReader().Read(clip.Geometry).EnvelopeInternal;
        return new RasterExtent
        {
            XMin = Math.Max(native.XMin, envelope.MinX),
            YMin = Math.Max(native.YMin, envelope.MinY),
            XMax = Math.Min(native.XMax, envelope.MaxX),
            YMax = Math.Min(native.YMax, envelope.MaxY),
            Srid = srid
        };
    }

    public static RasterInfo CreateRasterInfo(long rasterId, int width, int height, double pixelSize)
        => new()
        {
            Id = rasterId,
            LayerId = WebAppFixture.TestLayerId,
            Name = "test-coverage-depth",
            Width = width,
            Height = height,
            BandCount = 3,
            PixelType = "32BF",
            Srid = 4326,
            NoDataValue = -9999,
            GeoTransform = [-122.5, pixelSize, 0, 37.9, 0, -pixelSize],
            Extent = new RasterExtent
            {
                XMin = -122.5,
                YMin = 37.9 - (height * pixelSize),
                XMax = -122.5 + (width * pixelSize),
                YMax = 37.9,
                Srid = 4326
            },
            CreatedAt = DateTimeOffset.UtcNow
        };
}
