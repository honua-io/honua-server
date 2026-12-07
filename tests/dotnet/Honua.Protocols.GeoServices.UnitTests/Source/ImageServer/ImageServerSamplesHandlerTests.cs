// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public class ImageServerSamplesHandlerTests
{
    private readonly TestMetadataV2GraphProvider _graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
    private readonly IRasterStore _rasterStore = Substitute.For<IRasterStore>();

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task GetSamplesAsync_NativeBatch_FormatsCoveredPointsInOrderAndCapsInput()
    {
        var store = Substitute.For<IRasterStore, ISingleRasterPointSampler>();
        var sampler = (ISingleRasterPointSampler)store;
        double[] expectedX = [3, 1, 2];
        sampler.TrySampleSingleRasterAsync(1,
            Arg.Is<RasterSampleCoordinates>(p => p.Srid == 4326 && p.X.SequenceEqual(expectedX)),
            Arg.Any<CancellationToken>())
            .Returns(new RasterPointSamples(7, 0.5,
                [new() { [1] = 30d, [2] = null }, null, new() { [1] = 20d, [2] = 21d }]));
        var handler = CreateHandler(Substitute.For<IZarrStore>(), store);
        var values = new Dictionary<string, StringValues>
        {
            ["geometry"] = """{"points":[[3,0],[1,0],[2,0],[4,0]]}""",
            ["sampleCount"] = "3",
        };

        var context = CreateImageServerContext();
        var result = await handler.GetSamplesAsync(context, 1, values, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(context.Response.Body);
        var samples = json.RootElement.GetProperty("samples");
        samples.GetArrayLength().Should().Be(2);
        samples[0].GetProperty("location").GetProperty("x").GetDouble().Should().Be(3);
        samples[0].GetProperty("value").GetString().Should().Be("30 NoData");
        samples[0].GetProperty("rasterId").GetInt64().Should().Be(7);
        samples[0].GetProperty("resolution").GetDouble().Should().Be(0.5);
        samples[0].GetProperty("attributes").GetProperty("Band_2").ValueKind.Should().Be(JsonValueKind.Null);
        samples[1].GetProperty("location").GetProperty("x").GetDouble().Should().Be(2);
        await store.DidNotReceiveWithAnyArgs().QueryRastersAsync(default, default!, default);
        await store.DidNotReceiveWithAnyArgs().IdentifyAsync(default, default, default, default);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void GetSamples_PolylineSampleDistanceCarriesSpacingAcrossVertices()
    {
        var ok = ImageServerGeometryHelpers.TryGetSamplePoints(
            "{\"paths\":[[[0,0],[1,0],[10,0]]],\"spatialReference\":{\"wkid\":4326}}",
            sampleDistance: 2,
            maxPointCount: 1000,
            out var points,
            out var error);

        ok.Should().BeTrue(error);
        points.Select(static point => point.X).Should().Equal(0, 2, 4, 6, 8, 10);
        points.Should().OnlyContain(static point => Math.Abs(point.Y) <= 1e-12 && point.Srid == 4326);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task GetSamplesAsync_UnsupportedInterpolationReturns501InsteadOfIgnoringIt()
    {
        var handler = CreateHandler(Substitute.For<IZarrStore>());
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["geometry"] = "{\"x\":0,\"y\":0}",
            ["interpolation"] = "RSP_BilinearInterpolation",
        };

        var context = CreateImageServerContext();
        await AssertGeoServicesErrorAsync(
            context,
            await handler.GetSamplesAsync(context, 1, values, CancellationToken.None),
            StatusCodes.Status501NotImplemented);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task GetSamplesAsync_WithMultidimensionalDefinition_NoZarrStore_ReturnsNotImplemented()
    {
        var handler = CreateHandler(Substitute.For<IZarrStore>());
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["geometry"] = "{\"x\":0,\"y\":0,\"spatialReference\":{\"wkid\":4326}}",
            ["multidimensionalDefinition"] = "[{\"dimensionName\":\"elevation\",\"values\":[10]}]",
        };

        var context = CreateImageServerContext();
        var result = await handler.GetSamplesAsync(context, 1, values, CancellationToken.None);

        // No servable Zarr store for the layer: honest NotImplemented (501) rather than sampling the
        // collapsed raster. GeoServices passes 501 through as body error.code 501.
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status501NotImplemented);
        await _rasterStore.DidNotReceiveWithAnyArgs().IdentifyAsync(default, default, default, default);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task GetSamplesAsync_WithMalformedMultidimensionalDefinition_ReturnsBadRequest()
    {
        var handler = CreateHandler(Substitute.For<IZarrStore>());
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["geometry"] = "{\"x\":0,\"y\":0,\"spatialReference\":{\"wkid\":4326}}",
            ["multidimensionalDefinition"] = "not-json",
        };

        var context = CreateImageServerContext();
        var result = await handler.GetSamplesAsync(context, 1, values, CancellationToken.None);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task GetSamplesAsync_WithVerticalSlice_SamplesZarrStore()
    {
        var (store, _) = await BuildVerticalZarrStoreAsync();
        var handler = CreateHandler(store);

        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            // Point at the centre of a 4326 world extent (col 2, row 2 of a 4x4 grid).
            ["geometry"] = "{\"x\":0,\"y\":0,\"spatialReference\":{\"wkid\":4326}}",
            // elevation 500 -> level index 2 on a {0..1000, 5 samples} axis is index 2 (here 4 levels).
            ["multidimensionalDefinition"] = "[{\"variableName\":\"temperature\",\"dimensionName\":\"elevation\",\"values\":[333.3333],\"isSlice\":true}]",
        };

        var context = CreateImageServerContext();
        var result = await handler.GetSamplesAsync(context, 1, values, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        var body = await reader.ReadToEndAsync();
        // Sample value is encoded as level*1000 + row*10 + col; level 1, row 2, col 2 -> 1022.
        body.Should().Contain("1022");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task GetSamplesAsync_WithMultiplePoints_ResolvesRegistrationOnce()
    {
        var (store, _) = await BuildVerticalZarrStoreAsync();
        var handler = CreateHandler(store);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["geometry"] = "{\"points\":[[0,0],[90,45]],\"spatialReference\":{\"wkid\":4326}}",
            ["multidimensionalDefinition"] =
                "[{\"variableName\":\"temperature\",\"dimensionName\":\"elevation\",\"values\":[333.3333]}]",
        };
        var context = CreateImageServerContext();

        var result = await handler.GetSamplesAsync(context, 1, values, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(context.Response.Body);
        json.RootElement.GetProperty("samples").GetArrayLength().Should().Be(2);
        await store.Received(1).ListByLayerAsync(1, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ReadAsync_WithDuplicateDimensions_ReturnsInvalidSelection()
    {
        Activity? stoppedActivity = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "Honua.Core.Raster.Zarr",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => stoppedActivity = activity,
        };
        ActivitySource.AddActivityListener(listener);
        var store = Substitute.For<IZarrStore>();
        var reader = new ZarrPointSliceReader(
            store,
            new ZarrSubsetReader(),
            Array.Empty<ICloudRangeReader>());

        var result = await reader.ReadAsync(
            1,
            0,
            0,
            4326,
            [
                new ZarrPointSliceSelection("temperature", "elevation", 100),
                new ZarrPointSliceSelection("temperature", "ELEVATION", 200),
            ]);

        result.Status.Should().Be(ZarrPointSliceReadStatus.InvalidSelection);
        result.Error.Should().Contain("may be selected only once");
        await store.DidNotReceiveWithAnyArgs().ListByLayerAsync(default, default);
        stoppedActivity.Should().NotBeNull();
        stoppedActivity!.Status.Should().Be(ActivityStatusCode.Unset);
        stoppedActivity.TagObjects.Should().Contain(
            tag => tag.Key == "honua.slice.failure_count" && Equals(tag.Value, 1));
        stoppedActivity.TagObjects.Should().Contain(
            tag => tag.Key == "honua.slice.read_failure_count" && Equals(tag.Value, 0));
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ReadAsync_FirstUnavailableSecondReadable_UsesReadableRegistration()
    {
        var (_, metadata) = await BuildVerticalZarrStoreAsync();
        var unavailable = CreateRegistration(1, CloudStorageProvider.AzureBlob, metadata);
        var readable = CreateRegistration(2, CloudStorageProvider.AwsS3, metadata);
        var store = Substitute.For<IZarrStore>();
        store.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns([unavailable, readable]);
        var reader = new ZarrPointSliceReader(
            store,
            new ZarrSubsetReader(),
            [_currentRangeReader]);

        var result = await reader.ReadAsync(
            1,
            0,
            0,
            4326,
            [new ZarrPointSliceSelection("temperature", "elevation", 333.3333)]);

        result.Status.Should().Be(ZarrPointSliceReadStatus.Success);
        result.Value.Should().Be(1022);
        await store.Received(1).ListByLayerAsync(1, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task GetSamplesAsync_LockRasterMosaicRule_SamplesOnlyTheLockedRaster()
    {
        var rasterStore = Substitute.For<IRasterStore, ISingleRasterPointSampler>();
        rasterStore.QueryRastersAsync(default, default!, default)
            .ReturnsForAnyArgs([SampleRaster(1), SampleRaster(2)]);
        rasterStore.IdentifyAsync(
                1,
                2,
                Arg.Any<double>(),
                Arg.Any<double>(),
                Arg.Any<int?>(),
                Arg.Any<RasterIdentifyRendering?>(),
                Arg.Any<CancellationToken>())
            .Returns(new PixelValueResult
            {
                X = 0,
                Y = 0,
                Srid = 4326,
                HasData = true,
                BandValues = new Dictionary<int, object?> { [1] = 2.0 },
            });
        var handler = CreateHandler(Substitute.For<IZarrStore>(), rasterStore);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["geometry"] = "{\"points\":[[0,0],[1,1]]}",
            ["mosaicRule"] = "{\"mosaicMethod\":\"esriMosaicLockRaster\",\"lockRasterIds\":[2]}",
        };

        var context = CreateImageServerContext();
        var result = await handler.GetSamplesAsync(context, 1, values, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(context.Response.Body);
        var samples = json.RootElement.GetProperty("samples");
        samples.GetArrayLength().Should().Be(2);
        samples[0].GetProperty("rasterId").GetInt64().Should().Be(2);
        samples[1].GetProperty("rasterId").GetInt64().Should().Be(2);
        await ((ISingleRasterPointSampler)rasterStore).DidNotReceiveWithAnyArgs().TrySampleSingleRasterAsync(default, default!);
        await rasterStore.DidNotReceive().IdentifyAsync(
            1,
            1,
            Arg.Any<double>(),
            Arg.Any<double>(),
            Arg.Any<int?>(),
            Arg.Any<RasterIdentifyRendering?>(),
            Arg.Any<CancellationToken>());
        await rasterStore.DidNotReceiveWithAnyArgs().IdentifyMosaicAsync(
            default, default!, default, default, default, default, default, default, default, default);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task GetSamplesAsync_NonTrivialMosaicWhere_ReturnsNotImplemented()
    {
        var handler = CreateHandler(Substitute.For<IZarrStore>());
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["geometry"] = "{\"points\":[[0,0]]}",
            ["mosaicRule"] = "{\"where\":\"Name='scene-b'\"}",
        };

        var context = CreateImageServerContext();
        await AssertGeoServicesErrorAsync(
            context,
            await handler.GetSamplesAsync(context, 1, values, CancellationToken.None),
            StatusCodes.Status501NotImplemented);
        await _rasterStore.DidNotReceiveWithAnyArgs().QueryRastersAsync(default, default!, default);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task GetSamplesAsync_UnsupportedMosaicMethodOverSeveralRasters_ReturnsNotImplemented()
    {
        _rasterStore.QueryRastersAsync(default, default!, default)
            .ReturnsForAnyArgs([SampleRaster(1), SampleRaster(2)]);
        var handler = CreateHandler(Substitute.For<IZarrStore>());
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["geometry"] = "{\"x\":0,\"y\":0}",
            ["mosaicRule"] = "{\"mosaicMethod\":\"esriMosaicCenter\"}",
        };

        var context = CreateImageServerContext();
        await AssertGeoServicesErrorAsync(
            context,
            await handler.GetSamplesAsync(context, 1, values, CancellationToken.None),
            StatusCodes.Status501NotImplemented);
        await _rasterStore.DidNotReceiveWithAnyArgs().IdentifyMosaicAsync(
            default, default!, default, default, default, default, default, default, default, default);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task GetSamplesAsync_WithUnknownDimension_ReturnsBadRequest()
    {
        var (store, _) = await BuildVerticalZarrStoreAsync();
        var handler = CreateHandler(store);

        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["geometry"] = "{\"x\":0,\"y\":0,\"spatialReference\":{\"wkid\":4326}}",
            ["multidimensionalDefinition"] = "[{\"dimensionName\":\"salinity\",\"values\":[10]}]",
        };

        var context = CreateImageServerContext();
        var result = await handler.GetSamplesAsync(context, 1, values, CancellationToken.None);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
    }

    private ImageServerSamplesHandler CreateHandler(IZarrStore zarrStore, IRasterStore? rasterStore = null)
    {
        var sampler = new ZarrPointSliceReader(
            zarrStore,
            new ZarrSubsetReader(),
            new[] { (ICloudRangeReader)_currentRangeReader });
        return new ImageServerSamplesHandler(
            _graphProvider,
            rasterStore ?? _rasterStore,
            sampler,
            NullLogger<ImageServerSamplesHandler>.Instance);
    }

    private ImageServerFixtureRangeReader _currentRangeReader = new(new Dictionary<string, byte[]>());

    private async Task<(IZarrStore Store, ZarrStoreMetadata Metadata)> BuildVerticalZarrStoreAsync()
    {
        var objects = ImageServerZarrTestFixture.BuildVerticalStore("stores/vertical", levels: 4, rows: 4, cols: 4);
        _currentRangeReader = new ImageServerFixtureRangeReader(objects);

        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(_currentRangeReader, "bucket", "stores/vertical");

        var registration = CreateRegistration(1, CloudStorageProvider.AwsS3, metadata);

        var store = Substitute.For<IZarrStore>();
        store.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns([registration]);
        return (store, metadata);
    }

    private static ZarrRegistration CreateRegistration(
        long id,
        CloudStorageProvider provider,
        ZarrStoreMetadata metadata)
        => new()
        {
            Id = id,
            LayerId = 1,
            Name = $"vertical-{id}",
            Provider = provider,
            Bucket = "bucket",
            RootPath = "stores/vertical",
            Metadata = metadata,
            CreatedAt = DateTimeOffset.UtcNow,
        };

    private static RasterInfo SampleRaster(long id) => new()
    {
        Id = id,
        LayerId = 1,
        Name = $"raster-{id}",
        Width = 4,
        Height = 4,
        BandCount = 1,
        PixelType = "8BUI",
        Srid = 4326,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private static DefaultHttpContext CreateImageServerContext()
        => ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/getSamples");

}
