// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Shared.Models;
using Honua.TestKit.Formats;
using NSubstitute;
using Xunit;

namespace Honua.Core.Tests.Raster.ZarrParser;

public sealed class ZarrRasterSliceReaderTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadAsync_OversizedOutput_IsRejectedBeforeCatalogLookup()
    {
        var store = new CountingZarrStore([]);
        var reader = CreateReader(store);

        var result = await reader.ReadAsync(
            7,
            Request(outputWidth: 4097, outputHeight: 1));

        result.Status.Should().Be(ZarrRasterSliceReadStatus.InvalidSelection);
        result.Error.Should().Contain("output dimensions");
        store.ListCalls.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadAsync_DuplicateDimensions_AreRejectedBeforeCatalogLookup()
    {
        var store = new CountingZarrStore([]);
        var reader = CreateReader(store);
        var request = Request() with
        {
            Selections =
            [
                new ZarrPointSliceSelection("temperature", "elevation", 100),
                new ZarrPointSliceSelection("temperature", "ELEVATION", 200),
            ],
        };

        var result = await reader.ReadAsync(7, request);

        result.Status.Should().Be(ZarrRasterSliceReadStatus.InvalidSelection);
        result.Error.Should().Contain("only once");
        store.ListCalls.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadAsync_NonNativeSpatialReference_IsRejectedAfterOneCatalogLookup()
    {
        var store = new CountingZarrStore([Registration()]);
        var reader = CreateReader(store);

        var result = await reader.ReadAsync(7, Request() with { InputSrid = 3857 });

        result.Status.Should().Be(ZarrRasterSliceReadStatus.InvalidSelection);
        result.Error.Should().Contain("EPSG:4326");
        store.ListCalls.Should().Be(1);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadAsync_NonIntersectingBounds_ReturnsTypedOutsideCoverage()
    {
        var store = new CountingZarrStore([Registration()]);
        var reader = CreateReader(store);
        var request = Request() with
        {
            Bounds = new RasterExtent { XMin = 181, YMin = 0, XMax = 182, YMax = 1, Srid = 4326 },
        };

        var result = await reader.ReadAsync(7, request);

        result.Status.Should().Be(ZarrRasterSliceReadStatus.OutsideCoverage);
        store.ListCalls.Should().Be(1);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadAsync_AdvertisedStdZ_IsAcceptedAsTheVerticalAxis()
    {
        var reader = CreateReader(new CountingZarrStore([Registration()]));
        var request = Request() with
        {
            Selections = [new ZarrPointSliceSelection("temperature", "StdZ", 500)],
        };

        var result = await reader.ReadAsync(7, request);

        // The selection resolves (the empty range reader fails the read afterwards);
        // before the alias it was rejected as an unknown dimension.
        result.Status.Should().NotBe(ZarrRasterSliceReadStatus.InvalidSelection, result.Error);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadAsync_Wgs84ToWebMercator_UsesSeparable1DAxesWithoutTransformPointsCall()
    {
        var (store, rangeReader) = BuildPopulated4326Store();
        var reader = new ZarrRasterSliceReader(store, new ZarrSubsetReader(), [rangeReader]);
        var pointBatches = new List<int>();
        var transform = CreateTrackingTransform(
            (x, y, from, to) => from == 4326 && to == 3857
                ? WebMercatorMath.LonLatToWebMercator(x, y)
                : WebMercatorMath.WebMercatorToLonLat(x, y),
            pointBatches);

        var request = Request(outputWidth: 64, outputHeight: 64) with
        {
            Bounds = new RasterExtent { XMin = 0, YMin = 0, XMax = 40, YMax = 40, Srid = 4326 },
            InputSrid = 4326,
            OutputSrid = 3857,
        };

        var result = await reader.ReadAsync(7, request, transform);

        result.Status.Should().Be(ZarrRasterSliceReadStatus.Success, result.Error);
        result.Rgba.Should().HaveCount(64 * 64 * 4);
        pointBatches.Should().BeEmpty("4326<->3857 must use separable 1D axis transforms instead of a 2D TransformPointsAsync batch");
        result.Rgba![3].Should().Be(255);
        result.Rgba[^1].Should().Be(255);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadAsync_GeneralCrsLargeOutput_UsesBounded33x33ControlGrid()
    {
        var (store, rangeReader) = BuildPopulated4326Store();
        var reader = new ZarrRasterSliceReader(store, new ZarrSubsetReader(), [rangeReader]);
        var pointBatches = new List<int>();
        // Simple linear synthetic CRS 32610 = 1000 * lon/lat so bilinear interpolation is exact.
        var transform = CreateTrackingTransform(
            (x, y, from, to) => from == 4326 && to == 32610 ? (x * 1000.0, y * 1000.0) : (x / 1000.0, y / 1000.0),
            pointBatches);

        var request = Request(outputWidth: 128, outputHeight: 128) with
        {
            Bounds = new RasterExtent { XMin = 0, YMin = 0, XMax = 40_000, YMax = 40_000, Srid = 32610 },
            InputSrid = 32610,
            OutputSrid = 32610,
        };

        var result = await reader.ReadAsync(7, request, transform);

        result.Status.Should().Be(ZarrRasterSliceReadStatus.Success, result.Error);
        pointBatches.Should().Equal([33 * 33], "general CRS reprojection must transform a bounded 33x33 control grid, not 128x128");
        result.Rgba![0].Should().Be(0, "north-west pixel holds the minimum cell value");
        result.Rgba![((127 * 128) + 127) * 4].Should().Be(255, "south-east pixel holds the maximum cell value");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadAsync_AntimeridianPolarWarp_FallsBackToExactTransformWithoutDatelineArtifact()
    {
        var (store, rangeReader) = BuildAntimeridian4326Store();
        var reader = new ZarrRasterSliceReader(store, new ZarrSubsetReader(), [rangeReader]);
        var pointBatches = new List<int>();
        // Synthetic polar CRS 3031 across the dateline: x < 0 maps to +179 deg, x >= 0 maps to -179 deg.
        var transform = CreateTrackingTransform(
            (x, y, from, to) => from == 3031 && to == 4326
                ? (x < 0 ? 179.0 : -179.0, 75.0)
                : (x, y),
            pointBatches);

        var request = Request(outputWidth: 64, outputHeight: 4) with
        {
            Bounds = new RasterExtent { XMin = -100, YMin = -10, XMax = 100, YMax = 10, Srid = 3031 },
            InputSrid = 3031,
            OutputSrid = 3031,
        };

        var result = await reader.ReadAsync(7, request, transform);

        result.Status.Should().Be(ZarrRasterSliceReadStatus.Success, result.Error);
        pointBatches.Should().Equal([33 * 4, 64 * 4], "antimeridian discontinuity must fall back from control grid to exact per-pixel transform");
        // Every pixel lies at +/-179 deg (value 100), never interpolated near 0 deg (value 0).
        result.Rgba![32 * 4].Should().Be(255);
        result.Rgba![31 * 4].Should().Be(255);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(1024, 1024, "ms/r0/temperature/")]
    [InlineData(64, 64, "ms/r3/temperature/")]
    public async Task ReadAsync_MultiscaleGeoZarr_SelectsLevelMatchingRequestedOutputDimensions(
        int outputWidth,
        int outputHeight,
        string expectedKeyPrefix)
    {
        var (store, rangeReader) = BuildMultiscale3857Store();
        var reader = new ZarrRasterSliceReader(store, new ZarrSubsetReader(), [rangeReader]);
        var request = Request(outputWidth: outputWidth, outputHeight: outputHeight) with { InputSrid = 3857 };

        var result = await reader.ReadAsync(7, request);

        result.Status.Should().Be(ZarrRasterSliceReadStatus.Success, result.Error);
        result.Raster!.Value.Width.Should().Be(outputWidth);
        result.Raster.Value.Height.Should().Be(outputHeight);
        rangeReader.KeysRead.Should().NotBeEmpty();
        rangeReader.KeysRead.Should().OnlyContain(key => key.StartsWith(expectedKeyPrefix, StringComparison.Ordinal));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadAsync_MultiscaleGeoZarrOverExtent_ScalesTargetPixelsToIntersectedCoverage()
    {
        var (store, rangeReader) = BuildMultiscale3857Store();
        var reader = new ZarrRasterSliceReader(store, new ZarrSubsetReader(), [rangeReader]);
        var request = Request(outputWidth: 256, outputHeight: 256) with
        {
            Bounds = new RasterExtent { XMin = 0, YMin = 0, XMax = 409_600, YMax = 409_600, Srid = 3857 },
            InputSrid = 3857,
        };

        var result = await reader.ReadAsync(7, request);

        result.Status.Should().Be(ZarrRasterSliceReadStatus.Success, result.Error);
        rangeReader.KeysRead.Should().NotBeEmpty();
        rangeReader.KeysRead.Should().OnlyContain(key => key.StartsWith("ms/r3/temperature/", StringComparison.Ordinal));
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(ResamplingAlgorithm.Bilinear)]
    [InlineData(ResamplingAlgorithm.Bicubic)]
    public async Task ReadAsync_AdjacentInterpolatedWindows_ContinueTheRampAcrossTheSharedEdge(ResamplingAlgorithm resampling)
    {
        var (store, rangeReader) = BuildUnitCell4326Store(static column => column * 10f);
        var reader = new ZarrRasterSliceReader(store, new ZarrSubsetReader(), [rangeReader]);
        var request = Request(outputWidth: 8, outputHeight: 8) with
        {
            Resampling = resampling,
            Stretch = new RasterStretch { StretchType = RasterStretchType.MinMax, StatisticsMin = [0], StatisticsMax = [100] },
        };

        var left = await reader.ReadAsync(7, request with { Bounds = UnitCellBounds(2, 3) });
        var right = await reader.ReadAsync(7, request with { Bounds = UnitCellBounds(3, 4) });

        left.Status.Should().Be(ZarrRasterSliceReadStatus.Success, left.Error);
        right.Status.Should().Be(ZarrRasterSliceReadStatus.Success, right.Error);
        left.Rgba![7 * 4].Should().BeInRange(61, 63, "the ramp is 24.375 half an output pixel west of the shared edge");
        right.Rgba![0].Should().BeInRange(64, 66, "the ramp is 25.625 half an output pixel east of the shared edge");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadAsync_OutlierOutsideInterpolatedWindow_DoesNotChangeAutomaticContrast()
    {
        var (store, rangeReader) = BuildUnitCell4326Store(static column => column == 4 ? 1000f : (column - 1) * 5f);
        var reader = new ZarrRasterSliceReader(store, new ZarrSubsetReader(), [rangeReader]);
        var request = Request(outputWidth: 21, outputHeight: 4) with
        {
            Resampling = ResamplingAlgorithm.Bilinear,
            Bounds = UnitCellBounds(1, 3.1),
        };

        var result = await reader.ReadAsync(7, request);

        result.Status.Should().Be(ZarrRasterSliceReadStatus.Success, result.Error);
        result.Rgba![20 * 4].Should().BeInRange(196, 199, "7.75 is stretched over the requested cells' 0..10 range");
    }

    private static RasterExtent UnitCellBounds(double xMin, double xMax)
        => new() { XMin = xMin, YMin = 2, XMax = xMax, YMax = 4, Srid = 4326 };

    private static (CountingZarrStore Store, InMemoryZarrRangeReader RangeReader) BuildUnitCell4326Store(Func<int, float> sampleByColumn)
    {
        const int size = 8;
        var chunkBytes = new byte[size * size * sizeof(float)];
        for (var index = 0; index < size * size; index++)
        {
            BitConverter.GetBytes(sampleByColumn(index % size)).CopyTo(chunkBytes, index * sizeof(float));
        }

        var baseMetadata = Registration().Metadata!;
        var registration = Registration() with
        {
            Metadata = baseMetadata with
            {
                Extent = new RasterExtent { XMin = 0, YMin = 0, XMax = size, YMax = size, Srid = 4326 },
                Arrays = [baseMetadata.Arrays[0] with { Shape = [1, size, size], Chunks = [1, size, size] }],
                Axes = [new ZarrAxis("elevation", 1, [500], 500, 500)],
            },
        };
        var objects = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["vertical/temperature/0.0.0"] = chunkBytes };
        return (new CountingZarrStore([registration]), new InMemoryZarrRangeReader(objects));
    }

    private static (CountingZarrStore Store, CountingZarrRangeReader RangeReader) BuildMultiscale3857Store()
    {
        var specs = new (string Asset, string Name, int Size, double Resolution)[]
        {
            ("r0", "temperature", 1024, 100.0),
            ("r1", "r1/temperature", 512, 200.0),
            ("r2", "r2/temperature", 256, 400.0),
            ("r3", "r3/temperature", 64, 1600.0),
        };
        var extent = new RasterExtent { XMin = 0, YMin = 0, XMax = 102_400, YMax = 102_400, Srid = 3857 };
        var objects = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var arrays = new ZarrArrayMetadata[specs.Length];
        var levels = new GeoZarrMultiscaleLevel[specs.Length];

        for (var i = 0; i < specs.Length; i++)
        {
            var (asset, name, size, res) = specs[i];
            var relPath = $"{asset}/temperature";
            var chunk = new byte[size * size];
            Array.Fill(chunk, (byte)(50 + (i * 50)));
            objects[$"ms/{relPath}/0.0.0"] = chunk;
            arrays[i] = new ZarrArrayMetadata(name, ZarrFormatVersion.V2, relPath, [1, size, size], [1, size, size], "|u1", "C", null, null, ["elevation", "y", "x"]);
            levels[i] = new GeoZarrMultiscaleLevel { AssetPath = asset, ResolutionX = res, ResolutionY = res, SpatialShape = [size, size], SpatialBbox = [0, 0, 102_400, 102_400], ArrayNames = [name] };
        }

        var metadata = new ZarrStoreMetadata(
            ZarrFormatVersion.V2, 3857, extent, arrays, "temperature", "x", "y", null,
            Axes: [new ZarrAxis("elevation", 1, [500], 500, 500)])
        {
            GeoZarr = new GeoZarrConventionsMetadata
            {
                Spatial = new GeoZarrSpatialReference { ResolvedSrid = 3857, SpatialDimensions = ["y", "x"] },
                Multiscales = new GeoZarrMultiscales { Layout = levels },
            },
        };
        var reg = Registration() with { Name = "multiscale", RootPath = "ms", Metadata = metadata };
        return (new CountingZarrStore([reg]), new CountingZarrRangeReader(objects));
    }

    private static (CountingZarrStore Store, InMemoryZarrRangeReader RangeReader) BuildAntimeridian4326Store()
    {
        var chunkBytes = new byte[4 * 4 * 4 * sizeof(float)];
        for (var e = 0; e < 4; e++)
        {
            for (var r = 0; r < 4; r++)
            {
                for (var c = 0; c < 4; c++)
                {
                    var idx = ((e * 16) + (r * 4) + c) * sizeof(float);
                    // Columns 0 (-180..-90) and 3 (+90..+180) hold 100; interior columns (-90..+90) hold 0.
                    var val = c is 0 or 3 ? 100f : 0f;
                    BitConverter.GetBytes(val).CopyTo(chunkBytes, idx);
                }
            }
        }

        var objects = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["vertical/temperature/0.0.0"] = chunkBytes };
        return (new CountingZarrStore([Registration()]), new InMemoryZarrRangeReader(objects));
    }

    private static (CountingZarrStore Store, InMemoryZarrRangeReader RangeReader) BuildPopulated4326Store()
    {
        var chunkBytes = new byte[4 * 4 * 4 * sizeof(float)];
        for (var e = 0; e < 4; e++)
        {
            for (var r = 0; r < 4; r++)
            {
                for (var c = 0; c < 4; c++)
                {
                    var idx = ((e * 16) + (r * 4) + c) * sizeof(float);
                    BitConverter.GetBytes((float)((r * 10) + c)).CopyTo(chunkBytes, idx);
                }
            }
        }

        var registration = Registration() with
        {
            Metadata = Registration().Metadata! with
            {
                Extent = new RasterExtent { XMin = 0, YMin = 0, XMax = 40, YMax = 40, Srid = 4326 },
            },
        };
        var objects = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["vertical/temperature/0.0.0"] = chunkBytes,
        };
        return (new CountingZarrStore([registration]), new InMemoryZarrRangeReader(objects));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute mock setup returns ValueTask.")]
    private static ICoordinateTransformService CreateTrackingTransform(
        Func<double, double, int, int, (double X, double Y)> project,
        List<int> pointBatches)
    {
        var transform = Substitute.For<ICoordinateTransformService>();
        transform.TransformExtentAsync(
                Arg.Any<double>(), Arg.Any<double>(), Arg.Any<double>(), Arg.Any<double>(),
                Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var a = project(call.ArgAt<double>(0), call.ArgAt<double>(1), call.ArgAt<int>(4), call.ArgAt<int>(5));
                var b = project(call.ArgAt<double>(2), call.ArgAt<double>(3), call.ArgAt<int>(4), call.ArgAt<int>(5));
                return ValueTask.FromResult<(double, double, double, double)?>((Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)));
            });
        transform.TransformPointAsync(
                Arg.Any<double>(), Arg.Any<double>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => ValueTask.FromResult<(double, double)?>(project(call.ArgAt<double>(0), call.ArgAt<double>(1), call.ArgAt<int>(2), call.ArgAt<int>(3))));
        transform.TransformPointsAsync(
                Arg.Any<double[]>(), Arg.Any<double[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var xs = call.ArgAt<double[]>(0);
                var ys = call.ArgAt<double[]>(1);
                var from = call.ArgAt<int>(2);
                var to = call.ArgAt<int>(3);
                pointBatches.Add(xs.Length);
                for (var i = 0; i < xs.Length; i++)
                {
                    (xs[i], ys[i]) = project(xs[i], ys[i], from, to);
                }

                return ValueTask.FromResult(true);
            });
        return transform;
    }

    private static ZarrRasterSliceReader CreateReader(IZarrStore store)
        => new(
            store,
            new ZarrSubsetReader(),
            [new InMemoryZarrRangeReader(new Dictionary<string, byte[]>())]);

    private static ZarrRasterSliceReadRequest Request(int outputWidth = 16, int outputHeight = 16)
        => new(
            Bounds: null,
            InputSrid: 4326,
            OutputWidth: outputWidth,
            OutputHeight: outputHeight,
            Selections: [new ZarrPointSliceSelection("temperature", "elevation", 500)]);

    private static ZarrRegistration Registration()
        => new()
        {
            Id = 1,
            LayerId = 7,
            Name = "vertical",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "bucket",
            RootPath = "vertical",
            CreatedAt = DateTimeOffset.UnixEpoch,
            Metadata = new ZarrStoreMetadata(
                ZarrFormatVersion.V2,
                4326,
                new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 },
                [
                    new ZarrArrayMetadata(
                        "temperature",
                        ZarrFormatVersion.V2,
                        "temperature",
                        [4, 4, 4],
                        [4, 4, 4],
                        "<f4",
                        "C",
                        null,
                        null,
                        ["elevation", "y", "x"]),
                ],
                "temperature",
                "x",
                "y",
                null,
                Axes: [new ZarrAxis("elevation", 4, null, 0, 1000)]),
        };

    private sealed class CountingZarrStore(ZarrRegistration[] registrations) : IZarrStore
    {
        public int ListCalls { get; private set; }

        public Task<ZarrRegistration[]> ListByLayerAsync(
            int layerId,
            CancellationToken cancellationToken = default)
        {
            ListCalls++;
            return Task.FromResult(registrations);
        }

        public Task<ZarrRegistration?> GetAsync(long id, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ZarrRegistration> RegisterAsync(
            ZarrRegistrationRequest request,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> UnregisterAsync(long id, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task UpdateMetadataAsync(
            long id,
            ZarrStoreMetadata metadata,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> InvalidateMetadataIfRootVersionChangedAsync(
            long id,
            string? rootVersion,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
