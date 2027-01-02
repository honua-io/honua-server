// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Catalog.Domain;
using Honua.TestKit.Infrastructure;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public class ImageServerLegendHandlerTests
{
    private readonly TestMetadataV2GraphProvider _graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
    private readonly IRasterStore _rasterStore = Substitute.For<IRasterStore>();
    private readonly ImageServerLegendHandler _handler;

    public ImageServerLegendHandlerTests()
    {
        _handler = new ImageServerLegendHandler(
            _graphProvider,
            _rasterStore,
            new ImageServerLegendSwatchBuilder(),
            NullLogger<ImageServerLegendHandler>.Instance);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task GetLegendAsync_LayerNotFound_ReturnsNotFound()
    {

        var context = CreateImageServerContext();
        var result = await _handler.GetLegendAsync(context, 99, CancellationToken.None);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status404NotFound);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task GetLegendAsync_NoRasters_ReturnsNotFound()
    {
        _rasterStore.ListRastersAsync(default, default)
            .ReturnsForAnyArgs(Array.Empty<RasterInfo>());

        var context = CreateImageServerContext();
        var result = await _handler.GetLegendAsync(context, 1, CancellationToken.None);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status404NotFound);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task GetLegendAsync_NormalRange_ReturnsFiveSwatches()
    {
        SetupSuccessfulLegend(min: 0, max: 100);

        var context = CreateImageServerContext();
        var result = await _handler.GetLegendAsync(context, 1, CancellationToken.None);

        var jsonResult = result.Should().BeOfType<JsonHttpResult<LegendResponse>>().Which;
        jsonResult.Value!.Layers.Should().HaveCount(1);
        jsonResult.Value.Layers[0].Legend.Should().HaveCount(5);
        jsonResult.Value.Layers[0].LayerName.Should().Be("test-layer");
        jsonResult.Value.Layers[0].LayerType.Should().Be("Raster Layer");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task GetLegendAsync_NormalRange_SwatchesCoverContiguousRange()
    {
        SetupSuccessfulLegend(min: 0, max: 100);

        var context = CreateImageServerContext();
        var result = await _handler.GetLegendAsync(context, 1, CancellationToken.None);

        var jsonResult = result.Should().BeOfType<JsonHttpResult<LegendResponse>>().Which;
        var legend = jsonResult.Value!.Layers[0].Legend;

        // Equal interval over [0, 100] with 5 classes -> 0-20, 20-40, 40-60, 60-80, 80-100.
        legend[0].Values.Should().Equal(0, 20);
        legend[1].Values.Should().Equal(20, 40);
        legend[2].Values.Should().Equal(40, 60);
        legend[3].Values.Should().Equal(60, 80);
        legend[4].Values.Should().Equal(80, 100);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task GetLegendAsync_NormalRange_SwatchPngBytesAreNonEmpty()
    {
        SetupSuccessfulLegend(min: 0, max: 100);

        var context = CreateImageServerContext();
        var result = await _handler.GetLegendAsync(context, 1, CancellationToken.None);

        var jsonResult = result.Should().BeOfType<JsonHttpResult<LegendResponse>>().Which;
        var legend = jsonResult.Value!.Layers[0].Legend;

        foreach (var entry in legend)
        {
            entry.ImageData.Should().NotBeNullOrEmpty();
            entry.ContentType.Should().Be("image/png");
            entry.Width.Should().Be(20);
            entry.Height.Should().Be(20);
        }
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task GetLegendAsync_WithoutColormap_UsesMonotonicGrayscaleRamp()
    {
        SetupSuccessfulLegend(min: 0, max: 100);

        var context = CreateImageServerContext();
        var result = await _handler.GetLegendAsync(context, 1, CancellationToken.None);

        var jsonResult = result.Should().BeOfType<JsonHttpResult<LegendResponse>>().Which;
        var legend = jsonResult.Value!.Layers[0].Legend;
        legend.Should().HaveCount(5);

        byte previousLuminance = 0;
        for (var i = 0; i < legend.Length; i++)
        {
            using var bitmap = SKBitmap.Decode(Convert.FromBase64String(legend[i].ImageData));
            var center = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
            center.Red.Should().Be(center.Green);
            center.Green.Should().Be(center.Blue);
            if (i > 0)
            {
                center.Red.Should().BeGreaterThan(previousLuminance);
            }

            previousLuminance = center.Red;
        }
    }

    [UnitTheory]
    [InlineData(40, 120, new byte[] { 40, 60, 80, 100, 120 })]
    [InlineData(0, 1, new byte[] { 0, 0, 0, 1, 1 })]
    [InlineData(-100, 1000, new byte[] { 0, 64, 128, 191, 255 })]
    [Operation(Operations.Metadata)]
    public async Task GetLegendAsync_SingleBand_SwatchesShowTheGreysTheDefaultImageDraws(double min, double max, byte[] expectedGreys)
    {
        SetupSuccessfulLegend(min, max);

        var legend = await ReadLegendLayerAsync();

        legend.Legend.Select(ReadSwatchColor).Should().Equal(expectedGreys.Select(grey => new SKColor(grey, grey, grey)));
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task GetLegendAsync_ColorRaster_NamesTheBandOfEachDisplayChannel()
    {
        SetupSuccessfulLegend(min: 0, max: 255, bandCount: 3);

        var legend = await ReadLegendLayerAsync();

        legend.LegendType.Should().Be("RGB Composite");
        legend.Legend.Select(entry => entry.Label).Should().Equal("Red: Band_1", "Green: Band_2", "Blue: Band_3");
        legend.Legend.Select(ReadSwatchColor).Should().Equal(
            new SKColor(255, 0, 0), new SKColor(0, 255, 0), new SKColor(0, 0, 255));
    }

    // the GSR legend layer names its renderer in legendType.
    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task GetLegendAsync_NamesRendererType()
    {
        SetupSuccessfulLegend(min: 0, max: 100);
        var context = CreateImageServerContext();
        var result = await _handler.GetLegendAsync(context, 1, CancellationToken.None);
        result.Should().BeOfType<JsonHttpResult<LegendResponse>>().Which.Value!.Layers[0].LegendType.Should().Be("Stretched");

        const string rule =
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colorramp":{"type":"algorithmic","fromColor":[0,0,0],"toColor":[255,255,255],"algorithm":"esriHSVAlgorithm"}}}""";
        var colormapResult = await _handler.GetLegendAsync(CreateImageServerContext(), 1, CancellationToken.None, rule);
        colormapResult.Should().BeOfType<JsonHttpResult<LegendResponse>>().Which.Value!.Layers[0].LegendType.Should().Be("Colormap");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task GetLegendAsync_UniformRaster_CollapsesToSingleClass()
    {
        SetupSuccessfulLegend(min: 5, max: 5);

        var context = CreateImageServerContext();
        var result = await _handler.GetLegendAsync(context, 1, CancellationToken.None);

        var jsonResult = result.Should().BeOfType<JsonHttpResult<LegendResponse>>().Which;
        jsonResult.Value!.Layers[0].Legend.Should().HaveCount(1);
        jsonResult.Value.Layers[0].Legend[0].Values.Should().Equal(5, 5);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task GetLegendAsync_NoStatistics_DefaultsToZeroToTwoFiftyFive()
    {
        _rasterStore.ListRastersAsync(default, default)
            .ReturnsForAnyArgs([CreateTestRasterInfo()]);
        _rasterStore.GetDefaultDisplayStatisticsAsync(1, Arg.Is<long[]>(ids => ids.SequenceEqual(new long[] { 100 })), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<RasterStatistics>());

        var context = CreateImageServerContext();
        var result = await _handler.GetLegendAsync(context, 1, CancellationToken.None);

        var jsonResult = result.Should().BeOfType<JsonHttpResult<LegendResponse>>().Which;
        var legend = jsonResult.Value!.Layers[0].Legend;
        legend.Should().HaveCount(5);
        legend[0].Values![0].Should().Be(0);
        legend[4].Values![1].Should().Be(255);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task GetLegendAsync_RasterStoreThrows_ReturnsServerError()
    {
        _rasterStore.ListRastersAsync(default, default)
            .ReturnsForAnyArgs(_ => Task.FromException<RasterInfo[]>(new InvalidOperationException("boom")));

        var context = CreateImageServerContext();
        var result = await _handler.GetLegendAsync(context, 1, CancellationToken.None);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status500InternalServerError);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task GetLegendAsync_InlineColorrampRenderingRule_SwatchesMatchResolvedColormap()
    {
        _rasterStore.ListRastersAsync(default, default)
            .ReturnsForAnyArgs([CreateTestRasterInfo()]);

        // The same renderingRule the exportImage path threads onto RasterQuery.Colormap.
        const string renderingRule =
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colorramp":{"type":"algorithmic","fromColor":[255,0,0],"toColor":[0,0,255],"algorithm":"esriHSVAlgorithm"}}}""";

        var context = CreateImageServerContext();
        var result = await _handler.GetLegendAsync(context, 1, CancellationToken.None, renderingRule);

        var jsonResult = result.Should().BeOfType<JsonHttpResult<LegendResponse>>().Which;
        var legend = jsonResult.Value!.Layers[0].Legend;

        // The legend emits one swatch per resolved colormap stop, so it matches the rendered image
        // that exportImage produces from the identical MapRenderingRule colormap.
        var document = System.Text.Json.JsonSerializer.Deserialize(
            renderingRule, ImageServerJsonContext.Default.RasterFunctionDocument)!;
        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);
        mapping.Colormap.Should().NotBeNull();

        legend.Should().HaveCount(mapping.Colormap!.Entries.Count);
        var sortedStops = mapping.Colormap.Entries.OrderBy(static e => e.Value).ToArray();
        for (var i = 0; i < sortedStops.Length; i++)
        {
            legend[i].Values.Should().Equal(sortedStops[i].Value, sortedStops[i].Value);
            ReadSwatchColor(legend[i]).Should().Be(new SKColor(
                sortedStops[i].Red, sortedStops[i].Green, sortedStops[i].Blue, sortedStops[i].Alpha));
        }
    }

    [UnitTest]
    public async Task GetLegendAsync_ColormapExceedingMaxEntries_ReturnsBadRequest()
    {
        SetupSuccessfulLegend(min: 0, max: 255);
        var entries = Enumerable.Range(0, ImageServerLegendHandler.MaxColormapLegendEntries + 1)
            .Select(static i => $"[{i},0,0,0]");
        var renderingRule = "{\"rasterFunction\":\"Colormap\",\"rasterFunctionArguments\":{\"Colormap\":["
            + string.Join(',', entries) + "]}}";

        var result = await _handler.GetLegendAsync(CreateImageServerContext(), 1, CancellationToken.None, renderingRule);

        var context = CreateImageServerContext();
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        body.Should().Contain("400");
        body.Should().Contain(ImageServerLegendHandler.MaxColormapLegendEntries.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private async Task<LegendLayer> ReadLegendLayerAsync()
    {
        var result = await _handler.GetLegendAsync(CreateImageServerContext(), 1, CancellationToken.None);
        return result.Should().BeOfType<JsonHttpResult<LegendResponse>>().Which.Value!.Layers.Single();
    }

    private static SKColor ReadSwatchColor(LegendEntry entry)
    {
        using var bitmap = SKBitmap.Decode(Convert.FromBase64String(entry.ImageData));
        return bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
    }

    private void SetupSuccessfulLegend(double min, double max, int bandCount = 1)
    {
        _rasterStore.ListRastersAsync(default, default)
            .ReturnsForAnyArgs([CreateTestRasterInfo()]);
        _rasterStore.GetDefaultDisplayStatisticsAsync(1, Arg.Is<long[]>(ids => ids.SequenceEqual(new long[] { 100 })), Arg.Any<CancellationToken>())
            .Returns(Enumerable.Range(1, bandCount).Select(band => new RasterStatistics
            {
                Band = band,
                MinValue = min,
                MaxValue = max,
                MeanValue = (min + max) / 2,
                StandardDeviation = 1,
                ValidPixelCount = 1024,
                NoDataPixelCount = 0,
            }).ToArray());
    }

    private static DefaultHttpContext CreateImageServerContext()
        => ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/legend");

    private static RasterInfo CreateTestRasterInfo() => ImageServerTestFixtures.CreateSmallRasterInfo(bandCount: 1);
}
