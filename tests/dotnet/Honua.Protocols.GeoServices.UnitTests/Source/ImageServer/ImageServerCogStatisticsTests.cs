// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using NSubstitute;
using SkiaSharp;
using static Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer.ImageServerCogStatisticsData;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

// computeStatisticsHistograms and legend on a layer whose imagery is only a registered cloud COG
// read the COG's coarsest overview instead of answering "No rasters found".
[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerCogStatisticsTests
{
    private readonly IRasterStore _rasterStore = Substitute.For<IRasterStore>();
    private readonly ICogStore _cogStore = Substitute.For<ICogStore>();
    private readonly ICogTileResolver _tileResolver = Substitute.For<ICogTileResolver>();

    public ImageServerCogStatisticsTests()
    {
        _rasterStore.QueryRastersAsync(default, default, default).ReturnsForAnyArgs(Array.Empty<RasterInfo>());
        _rasterStore.ListRastersAsync(default, default).ReturnsForAnyArgs(Array.Empty<RasterInfo>());
        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns(new[] { Registration() });
        ServeOverview(_tileResolver);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeStatisticsHistograms_CogOnlyLayer_DescribesTheOverviewSamples()
    {
        var response = await ComputeAsync(new() { ["histogramParameters"] = "{\"size\":4}" });

        response.Statistics.Should().HaveCount(3);
        response.Statistics[0].Min.Should().Be(10);
        response.Statistics[0].Max.Should().Be(30);
        response.Statistics[0].Mean.Should().BeApproximately(20, 1e-9);
        response.Statistics[0].StandardDeviation.Should().BeApproximately(10, 1e-9);
        response.Statistics[0].Count.Should().Be(TileSize * TileSize);
        response.Histograms[0].Counts.Should().Equal(32768, 0, 0, 32768);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeStatisticsHistograms_CogNoDataSamples_AreNotCounted()
    {
        var response = await ComputeAsync(new() { ["bandIds"] = "2" });

        response.Statistics.Should().ContainSingle();
        response.Statistics[0].Min.Should().Be(7);
        response.Statistics[0].Max.Should().Be(7);
        response.Statistics[0].Count.Should().Be((TileSize - 64) * TileSize);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeStatisticsHistograms_CogOnlyLayerWithGeometry_AnswersNotImplemented()
    {
        var context = CreateContext();
        var values = new Dictionary<string, StringValues> { ["geometry"] = "{\"xmin\":0,\"ymin\":0,\"xmax\":1,\"ymax\":1}" };

        var result = await StatisticsHandler().ComputeAsync(context, 1, values, CancellationToken.None);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status501NotImplemented);
        await _tileResolver.DidNotReceiveWithAnyArgs().GetTileAsync(default!, default, default, default, default, default);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeStatisticsHistograms_CogOnlyLayerWithMosaicRule_AnswersNotImplemented()
    {
        var context = CreateContext();
        var values = new Dictionary<string, StringValues> { ["mosaicRule"] = "{\"mosaicMethod\":\"esriMosaicNone\"}" };

        var result = await StatisticsHandler().ComputeAsync(context, 1, values, CancellationToken.None);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status501NotImplemented);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeStatisticsHistograms_CogNeedingTooManyTileReads_AnswersNotImplementedWithoutReading()
    {
        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns(new[] { WideRegistration() });
        var context = CreateContext();

        var result = await StatisticsHandler().ComputeAsync(context, 1, new Dictionary<string, StringValues>(), CancellationToken.None);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status501NotImplemented);
        await _tileResolver.DidNotReceiveWithAnyArgs().GetTileAsync(default!, default, default, default, default, default);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeStatisticsHistograms_OverlappingCogs_CountEachPixelOnceForTheFirstCog()
    {
        var second = Registration() with { Id = 8 };
        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns(new[] { Registration(), second });
        var samples = Enumerable.Repeat((byte)99, TileSize * TileSize * 3).ToArray();
        _tileResolver.GetTileAsync(Arg.Is<CogRegistration>(registration => registration.Id == 8), 11, 791, 327, RasterFormat.Raw, Arg.Any<CancellationToken>())
            .Returns(RawTile(samples));

        var response = await ComputeAsync(new() { ["bandIds"] = "0" });

        response.Statistics[0].Max.Should().Be(30, "the second COG lies under the first everywhere");
        response.Statistics[0].Count.Should().Be(TileSize * TileSize);
    }

    [UnitTest]
    public void Compute_Float32NoData_IsMatchedAtFloat32Precision()
    {
        var registration = Registration() with
        {
            Metadata = Registration().Metadata! with { BandCount = 1, PixelType = "float32", BitsPerSample = 32, NoData = "-9999.9" },
        };
        var samples = new byte[TileSize * TileSize * 4];
        for (var index = 0; index < TileSize * TileSize; index++)
        {
            BitConverter.GetBytes(index % 2 == 0 ? -9999.9f : 2.5f).CopyTo(samples, index * 4);
        }

        var block = new ImageServerCogStatistics.CogPixelBlock(new(0, registration, new(11, 327, 791)), samples, []);
        var result = ImageServerCogStatistics.Compute([block], [1], 4);

        result.Statistics[0].ValidPixelCount.Should().Be(TileSize * TileSize / 2);
        result.Statistics[0].MinValue.Should().Be(2.5);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeStatisticsHistograms_CogOnlyLayerWithoutEntitlement_AnswersPaymentRequired()
    {
        var context = CreateContext(services => services.AddSingleton(WithoutEntitlement()));

        var result = await StatisticsHandler().ComputeAsync(context, 1, new Dictionary<string, StringValues>(), CancellationToken.None);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status402PaymentRequired);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeStatisticsHistograms_LayerWithoutRastersOrCogs_StillAnswersNotFound()
    {
        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns(Array.Empty<CogRegistration>());

        var context = CreateContext();

        var result = await StatisticsHandler().ComputeAsync(context, 1, new Dictionary<string, StringValues>(), CancellationToken.None);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status404NotFound);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeStatisticsHistograms_RestWithoutGeometryOnCogOnlyLayer_AnswersFromTheCog()
    {
        var context = CreateContext();

        var result = await StatisticsHandler().ComputeAsync(context, new StatisticsRequest { LayerId = 1, Values = new Dictionary<string, StringValues>(), Aoi = StatisticsAoi.Required }, CancellationToken.None);

        var response = result.Should().BeOfType<JsonHttpResult<ComputeStatisticsHistogramsResponse>>().Which.Value!;
        response.Statistics.Should().HaveCount(3);
        response.Statistics[0].Min.Should().Be(10);
    }

    [UnitTheory]
    [Operation(Operations.Query)]
    [InlineData("mosaicRule", "{\"mosaicMethod\":\"esriMosaicNone\"}")]
    public async Task ComputeHistograms_RestWithUnappliedParameterButNoGeometryOnCogOnlyLayer_AnswersNotImplemented(string name, string value)
    {
        var context = CreateContext();
        var values = new Dictionary<string, StringValues> { [name] = value };

        var result = await StatisticsHandler().ComputeHistogramsAsync(context, new StatisticsRequest { LayerId = 1, Values = values, Aoi = StatisticsAoi.Required }, CancellationToken.None);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status501NotImplemented);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeStatisticsHistograms_RestWithoutGeometryOnLayerWithoutCogs_AnswersGeometryRequired()
    {
        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns(Array.Empty<CogRegistration>());
        var context = CreateContext();

        var result = await StatisticsHandler().ComputeAsync(context, new StatisticsRequest { LayerId = 1, Values = new Dictionary<string, StringValues>(), Aoi = StatisticsAoi.Required }, CancellationToken.None);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
        await _rasterStore.DidNotReceiveWithAnyArgs().QueryRastersAsync(default, default, default);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeStatisticsHistograms_RestWithoutGeometryOnCatalogLayer_AnswersGeometryRequiredWithoutCogLookup()
    {
        _rasterStore.GetPrimaryRasterInfoAsync(1, Arg.Any<CancellationToken>()).Returns((RasterInfo?)ImageServerCogRasters.Describe(Registration()));
        var context = CreateContext();

        var result = await StatisticsHandler().ComputeAsync(context, new StatisticsRequest { LayerId = 1, Values = new Dictionary<string, StringValues>(), Aoi = StatisticsAoi.Required }, CancellationToken.None);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
        await _cogStore.DidNotReceiveWithAnyArgs().ListByLayerAsync(default, default);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task Legend_CogOnlyLayer_StretchesOverTheCogBandOneRange()
    {
        var legend = await GetLegendAsync();

        legend.LegendType.Should().Be("Stretched");
        legend.Legend.First().Values.Should().Equal(10, 14);
        legend.Legend.Last().Values.Should().Equal(26, 30);
    }

    [UnitTheory]
    [InlineData(8, 1, new byte[] { 10, 15, 20, 25, 30 })]
    [InlineData(8, 0, new byte[] { 245, 240, 235, 230, 225 })]
    [InlineData(16, 1, new byte[] { 0, 64, 128, 191, 255 })]
    [InlineData(16, 0, new byte[] { 255, 191, 128, 64, 0 })]
    [Operation(Operations.Metadata)]
    public async Task Legend_GreyCog_ShowsTheGreysItsTilesDraw(int bits, int photometric, byte[] expected)
    {
        ServeGreyCog(bits, photometric, row => row < TileSize / 2 ? 10 : 30);

        var legend = await GetLegendAsync();

        legend.Legend.Select(ReadSwatch).Should().Equal(expected.Select(static grey => new SKColor(grey, grey, grey)));
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task Legend_UniformSixteenBitCog_ShowsTheGreyItsTileDraws()
    {
        var (metadata, samples) = ServeGreyCog(bits: 16, photometric: 1, _ => 500);

        var legend = await GetLegendAsync();

        var drawn = CogTileEncoder.DecodeToRgba8888(samples, metadata)![0];
        legend.Legend.Select(ReadSwatch).Should().Equal(new SKColor(drawn, drawn, drawn));
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task Legend_JpegColorCogOverAReadableCog_DescribesTheCogOnTop()
    {
        var readable = Registration();
        var jpeg = readable with { Id = 8, Metadata = readable.Metadata! with { Compression = "JPEG", PhotometricInterpretation = 6 } };
        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns([jpeg, readable]);

        (await GetLegendAsync()).LegendType.Should().Be("RGB Composite");
    }

    // protects=the legend describes the picture clients see; fails_when=a color file off the tile grid, which the default
    // picture leaves out, decides the legend; no_claim=legends of reprojected files.
    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task Legend_ColorCogOffTheTileGridOverAReadableCog_DescribesTheReadableCog()
    {
        var offGrid = OffGridRegistration();
        var color = offGrid with { Metadata = offGrid.Metadata! with { PhotometricInterpretation = 2 } };
        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns([color, Registration()]);

        (await GetLegendAsync()).LegendType.Should().Be("Stretched");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task Legend_RgbCog_NamesTheBandOfEachDisplayChannel()
    {
        var registration = Registration();
        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns(
            [registration with { Metadata = registration.Metadata! with { PhotometricInterpretation = 2 } }]);

        var legend = await GetLegendAsync();

        legend.LegendType.Should().Be("RGB Composite");
        legend.Legend.Select(static entry => entry.Label).Should().Equal("Red: Band_1", "Green: Band_2", "Blue: Band_3");
    }

    private static CogRegistration OffGridRegistration()
    {
        var registration = Registration();
        var metadata = registration.Metadata!;
        var shifted = metadata.Extent with { XMin = metadata.Extent.XMin + 100, XMax = metadata.Extent.XMax + 100 };
        return registration with { Id = 9, Metadata = metadata with { Extent = shifted } };
    }

    private (CogMetadata Metadata, byte[] Samples) ServeGreyCog(int bits, int photometric, Func<int, int> sampleOfRow)
    {
        var registration = Registration();
        var metadata = registration.Metadata! with
        {
            BandCount = 1,
            PixelType = $"uint{bits}",
            BitsPerSample = bits,
            PhotometricInterpretation = photometric,
        };
        var stride = bits / 8;
        var samples = new byte[TileSize * TileSize * stride];
        for (var pixel = 0; pixel < TileSize * TileSize; pixel++)
        {
            var sample = sampleOfRow(pixel / TileSize);
            samples[pixel * stride] = (byte)sample;
            if (stride == 2)
            {
                samples[(pixel * 2) + 1] = (byte)(sample >> 8);
            }
        }

        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns([registration with { Metadata = metadata }]);
        _tileResolver.GetTileAsync(Arg.Any<CogRegistration>(), 11, 791, 327, RasterFormat.Raw, Arg.Any<CancellationToken>())
            .Returns(RawTile(samples));
        return (metadata, samples);
    }

    private async Task<LegendLayer> GetLegendAsync()
    {
        var handler = new ImageServerLegendHandler(
            ImageServerTestFixtures.BuildGraphWithLayer(1),
            _rasterStore,
            new ImageServerLegendSwatchBuilder(),
            NullLogger<ImageServerLegendHandler>.Instance);
        var result = await handler.GetLegendAsync(CreateContext(), 1, CancellationToken.None, renderingRule: string.Empty);
        return result.Should().BeOfType<JsonHttpResult<LegendResponse>>().Which.Value!.Layers.Single();
    }

    private static SKColor ReadSwatch(LegendEntry entry)
    {
        using var bitmap = SKBitmap.Decode(Convert.FromBase64String(entry.ImageData));
        return bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
    }

    [UnitTest]
    public void IsReadable_JpegCog_IsNotReadForStatistics()
    {
        var registration = Registration();
        var jpeg = registration with { Metadata = registration.Metadata! with { Compression = "JPEG" } };

        ImageServerCogStatistics.IsReadable(registration).Should().BeTrue();
        ImageServerCogStatistics.IsReadable(jpeg).Should().BeFalse();
    }

    // protects=clients never get statistics of a file that is not read; fails_when=a Web Mercator file off the tile grid, whose
    // stored tiles cannot be read, is described as a layer without values; no_claim=statistics of reprojected or damaged files.
    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeStatisticsHistograms_CogOffTheTileGrid_AnswersNotFoundInsteadOfEmptyStatistics()
    {
        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns(new[] { OffGridRegistration() });
        var context = CreateContext();

        var result = await StatisticsHandler().ComputeAsync(context, 1, new Dictionary<string, StringValues>(), CancellationToken.None);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status404NotFound);
    }

    [UnitTest]
    public void CacheKey_PartitionsByTenantSchemaBucketAndObjectKey()
    {
        var baseRegistration = Registration();
        var otherBucket = baseRegistration with { Bucket = "other-bucket" };
        var otherObjectKey = baseRegistration with { ObjectKey = "other/cog.tif" };

        HttpContext BuildContext(string? tenantId, string? schema)
            => CreateContext(services =>
            {
                var tenant = Substitute.For<ITenantContext>();
                tenant.TenantId.Returns(tenantId);
                services.AddSingleton(tenant);

                var schemaContext = Substitute.For<ISchemaContext>();
                schemaContext.CurrentSchema.Returns(schema);
                services.AddSingleton(schemaContext);
            });

        var baseline = ImageServerCogStatistics.CacheKey(BuildContext("tenant-a", "schema_a"), new([baseRegistration], [1]), 4);
        var differentTenant = ImageServerCogStatistics.CacheKey(BuildContext("tenant-b", "schema_a"), new([baseRegistration], [1]), 4);
        var differentSchema = ImageServerCogStatistics.CacheKey(BuildContext("tenant-a", "schema_b"), new([baseRegistration], [1]), 4);
        var differentBucket = ImageServerCogStatistics.CacheKey(BuildContext("tenant-a", "schema_a"), new([otherBucket], [1]), 4);
        var differentObject = ImageServerCogStatistics.CacheKey(BuildContext("tenant-a", "schema_a"), new([otherObjectKey], [1]), 4);

        new[] { baseline, differentTenant, differentSchema, differentBucket, differentObject }
            .Should().OnlyHaveUniqueItems();
    }

    [UnitTest]
    public void Compute_TileInsideHugeExtent_DoesNotWrapPixelRangeToZero()
    {
        var registration = Registration() with
        {
            Metadata = Registration().Metadata! with
            {
                BandCount = 1,
                Extent = new RasterExtent { XMin = -1e15, YMin = -1e15, XMax = 1e15, YMax = 1e15, Srid = 3857 },
            },
        };
        var samples = Enumerable.Repeat((byte)42, TileSize * TileSize).ToArray();
        var block = new ImageServerCogStatistics.CogPixelBlock(new(0, registration, new(11, 327, 791)), samples, []);

        var result = ImageServerCogStatistics.Compute([block], [1], 4);

        result.Statistics.Should().ContainSingle();
        result.Statistics[0].ValidPixelCount.Should().Be(TileSize * TileSize);
    }

    [UnitTest]
    public void Compute_WhenCancelled_ThrowsOperationCanceledException()
    {
        var registration = Registration() with
        {
            Metadata = Registration().Metadata! with { BandCount = 1 },
        };
        var samples = Enumerable.Repeat((byte)42, TileSize * TileSize).ToArray();
        var block = new ImageServerCogStatistics.CogPixelBlock(new(0, registration, new(11, 327, 791)), samples, []);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => ImageServerCogStatistics.Compute([block], ([1], 4), cts.Token);

        act.Should().Throw<OperationCanceledException>();
    }

    [UnitTheory]
    [Operation(Operations.Query)]
    [InlineData(CogTileFailureReason.BudgetExceeded, StatusCodes.Status400BadRequest)]
    [InlineData(CogTileFailureReason.UnsupportedSampleType, StatusCodes.Status415UnsupportedMediaType)]
    public async Task ComputeStatisticsHistograms_CogTileRefused_PropagatesRefusalInsteadOfZeroedStats(CogTileFailureReason reason, int expectedStatus)
    {
        _tileResolver.GetTileAsync(Arg.Any<CogRegistration>(), 11, 791, 327, RasterFormat.Raw, Arg.Any<CancellationToken>())
            .Returns<RasterResult?>(_ => throw new CogTileRefusedException(new CogTileLookup(null, false)
            {
                Failure = new CogTileFailure(reason, "Tile refused."),
            }));
        var context = CreateContext();

        var result = await StatisticsHandler().ComputeAsync(context, 1, new Dictionary<string, StringValues>(), CancellationToken.None);

        await AssertGeoServicesErrorAsync(context, result, expectedStatus);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputeStatisticsHistograms_PartialCogTileReadFailure_ReturnsServiceUnavailableInsteadOfPartialStats()
    {
        var second = Registration() with { Id = 8 };
        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns([Registration(), second]);
        _tileResolver.GetTileAsync(Arg.Is<CogRegistration>(r => r.Id == 8), 11, 791, 327, RasterFormat.Raw, Arg.Any<CancellationToken>())
            .Returns<RasterResult?>(_ => throw new IOException("storage outage"));
        var context = CreateContext();

        var result = await StatisticsHandler().ComputeAsync(context, 1, new Dictionary<string, StringValues>(), CancellationToken.None);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status503ServiceUnavailable);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task Legend_CogTileReadFailure_ReturnsServiceUnavailable()
    {
        _tileResolver.GetTileAsync(Arg.Any<CogRegistration>(), 11, 791, 327, RasterFormat.Raw, Arg.Any<CancellationToken>())
            .Returns<RasterResult?>(_ => throw new IOException("storage outage"));
        var context = CreateContext();
        var handler = new ImageServerLegendHandler(
            ImageServerTestFixtures.BuildGraphWithLayer(1),
            _rasterStore,
            new ImageServerLegendSwatchBuilder(),
            NullLogger<ImageServerLegendHandler>.Instance);

        var result = await handler.GetLegendAsync(context, 1, CancellationToken.None, renderingRule: string.Empty);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status503ServiceUnavailable);
    }

    private async Task<ComputeStatisticsHistogramsResponse> ComputeAsync(Dictionary<string, StringValues> values)
    {
        var result = await StatisticsHandler().ComputeAsync(CreateContext(), 1, values, CancellationToken.None);
        return result.Should().BeOfType<JsonHttpResult<ComputeStatisticsHistogramsResponse>>().Which.Value!;
    }

    private ImageServerStatisticsHistogramsHandler StatisticsHandler()
        => new(ImageServerTestFixtures.BuildGraphWithLayer(1), _rasterStore, NullLogger<ImageServerStatisticsHistogramsHandler>.Instance);

    private DefaultHttpContext CreateContext(Action<IServiceCollection>? configure = null)
        => ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/computeStatisticsHistograms", services =>
        {
            services.AddSingleton(_cogStore);
            services.AddSingleton(_tileResolver);
            configure?.Invoke(services);
        });
}
