// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Warp;
using Honua.Core.Features.Rasters.Warp;
using Honua.Core.Features.Tiles;
using Honua.Server.Features.Protocols.Cog;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Protocols.Cog;

[Protocol(TestProtocols.Cog)]
public sealed class CogReprojectionAccuracyTests : IDisposable
{
    private const int OutputSize = 256;
    private readonly CogControlGridCache _cache = new();
    private readonly Utm33TransformService _transforms = new();

    public static TheoryData<string> ReferenceTileFiles()
        => new(ReprojectedCogFixtures.ReadManifest().ReferenceTiles.Select(static tile => tile.File));

    public static TheoryData<string> LineTileMatrixSets()
        => new(ReprojectedCogFixtures.ReadManifest().LinePositions.Select(static positions => positions.TileMatrixSet));

    public void Dispose() => _cache.Dispose();

    // protects=reprojected samples agree with an independent renderer; fails_when=the control grid, overview choice,
    // pixel registration or kernel drifts; no_claim=other projections or band layouts.
    [UnitTheory]
    [MemberData(nameof(ReferenceTileFiles))]
    public async Task ReadTileAsync_ReferenceTile_MatchesTheIndependentRenderer(string file)
    {
        var tile = ReprojectedCogFixtures.ReadManifest().ReferenceTiles.Single(candidate => candidate.File == file);
        var reference = ReprojectedCogFixtures.ReadReference(tile);
        var nearest = tile.Resampling == "nearest";
        var (registration, reader) = await ReprojectedCogFixtures.OpenAsync(ReprojectedCogFixtures.RgbUint16);

        var block = await ReadBlockAsync(
            reader,
            registration,
            Window((tile.TileMatrixSet, tile.Level, tile.Row, tile.Col), nearest ? RasterResampling.Nearest : RasterResampling.Bilinear));

        var difference = Compare(block!, reference);
        difference.MaskMismatches.Should().BeLessThanOrEqualTo(OutputSize * OutputSize / 200);
        difference.ComparedPixels.Should().BeGreaterThan(1000);
        if (nearest)
        {
            difference.IdenticalShare.Should().BeGreaterThanOrEqualTo(0.995);
        }
        else
        {
            difference.Mean.Should().BeLessThanOrEqualTo(1.0);
            difference.Maximum.Should().BeLessThanOrEqualTo(4.0);
        }
    }

    // protects=features land where the projection puts them; fails_when=lines move by more than half an output pixel;
    // no_claim=accuracy where PostGIS and PROJ disagree on a datum shift.
    [UnitTheory]
    [MemberData(nameof(LineTileMatrixSets))]
    public async Task ReadTileAsync_OnePixelLines_LandWithinHalfAnOutputPixel(string tileMatrixSetId)
    {
        var expected = ReprojectedCogFixtures.ReadManifest().LinePositions.Single(positions => positions.TileMatrixSet == tileMatrixSetId);
        var (registration, reader) = await ReprojectedCogFixtures.OpenAsync(ReprojectedCogFixtures.Lines);

        var block = await ReadBlockAsync(
            reader, registration, Window((tileMatrixSetId, expected.Level, expected.Row, expected.Col), RasterResampling.Bilinear));

        expected.Points.Should().HaveCountGreaterThan(10);
        foreach (var point in expected.Points)
        {
            Math.Abs(LineOffset(block!, point)).Should().BeLessThanOrEqualTo(0.5, "{0}", point);
        }
    }

    // protects=nodata pixels stay transparent and never blend into valid ones; fails_when=a nodata neighbour
    // contributes to a bilinear sample or a valid pixel is masked; no_claim=nodata declared as NaN.
    [UnitTheory]
    [InlineData(RasterResampling.Nearest)]
    [InlineData(RasterResampling.Bilinear)]
    public async Task ReadTileAsync_CheckerboardNoData_MasksExactlyTheNoDataSamples(RasterResampling resampling)
    {
        var (registration, reader) = await ReprojectedCogFixtures.OpenAsync(ReprojectedCogFixtures.Checkerboard);

        var block = await ReadBlockAsync(reader, registration, Window(TileOver(registration, 14), resampling));

        var valid = Enumerable.Range(0, block!.Mask.Length).Where(i => block.Mask[i] != 0).ToArray();
        valid.Should().HaveCountGreaterThan(1000);
        valid.Should().OnlyContain(i => Math.Abs(block.Bands[0][i] - 200.0) < 1e-9);
        Enumerable.Range(0, block.Mask.Length).Where(i => block.Mask[i] == 0).Should().OnlyContain(i => Math.Abs(block.Bands[0][i]) < 1e-9);
        if (resampling == RasterResampling.Nearest)
        {
            AssertMaskFollowsCheckerboard(block, registration, TileOver(registration, 14));
        }
    }

    // protects=a repeated tile costs no database transform; fails_when=control grids or outlines are not cached;
    // no_claim=reuse across server processes.
    [UnitTest]
    public async Task ReadTileAsync_SecondRequestForSameTile_MakesNoTransformCalls()
    {
        var (registration, reader) = await ReprojectedCogFixtures.OpenAsync(ReprojectedCogFixtures.RgbUint16);
        var window = Window(TileOver(registration, 13), RasterResampling.Bilinear);
        (await ReadBlockAsync(reader, registration, window)).Should().NotBeNull();
        var callsForFirstTile = _transforms.BatchCount;

        (await ReadBlockAsync(reader, registration, window)).Should().NotBeNull();

        callsForFirstTile.Should().BeInRange(1, 4);
        _transforms.BatchCount.Should().Be(callsForFirstTile);
    }

    // protects=neighbouring source tiles are fetched together; fails_when=four adjacent tiles need more than two reads;
    // no_claim=files whose tiles are not stored in row order.
    [UnitTest]
    public async Task ReadTileAsync_TileAcrossFourSourceTiles_IssuesAtMostTwoRangeReads()
    {
        var (registration, reader) = await ReprojectedCogFixtures.OpenAsync(ReprojectedCogFixtures.NoOverviews);
        var corner = Utm33TransformService.Transform(
            (ReprojectedCogFixtures.OriginEasting + (4 * 256 * ReprojectedCogFixtures.PixelSize),
                ReprojectedCogFixtures.OriginNorthing - (4 * 256 * ReprojectedCogFixtures.PixelSize)),
            (32633, 3857));

        var block = await ReadBlockAsync(reader, registration, Window(TileAt(corner, 15), RasterResampling.Bilinear));

        block.Should().NotBeNull();
        reader.ReadCount.Should().BeInRange(1, 2);
    }

    // protects=clients learn that the projection cannot be computed; fails_when=a failed transform is cached or
    // reported as a missing tile; no_claim=why the database refused the transform.
    [UnitTest]
    public async Task ReadTileAsync_TransformFails_ReportsUnavailableAndDoesNotCacheIt()
    {
        var (registration, reader) = await ReprojectedCogFixtures.OpenAsync(ReprojectedCogFixtures.RgbUint16);
        var window = Window(TileOver(registration, 13), RasterResampling.Bilinear);
        var failing = NewReader(reader, new Utm33TransformService { Fails = true });

        var failed = await failing.ReadTileAsync(new WarpedTileReadRequest { Registration = registration, Window = window }, CancellationToken.None);

        failed.Failure!.Code.Should().Be("crs_transform_unavailable");
        (await ReadBlockAsync(reader, registration, window)).Should().NotBeNull("the failure must not be cached");
    }

    // protects=a tile outside the image is missing, not an error; fails_when=distant tiles are transformed or fail;
    // no_claim=tiles whose corner alone touches the image.
    [UnitTheory]
    [InlineData(8, 0, 0)]
    [InlineData(14, 0, 0)]
    public async Task ReadTileAsync_TileFarOutsideSource_ReturnsNoBlockAndReadsNothing(int level, int row, int col)
    {
        var (registration, reader) = await ReprojectedCogFixtures.OpenAsync(ReprojectedCogFixtures.RgbUint16);

        var block = await ReadBlockAsync(reader, registration, Window(("WebMercatorQuad", level, row, col), RasterResampling.Bilinear));

        block.Should().BeNull();
        reader.ReadCount.Should().Be(0);
    }

    // protects=each per-tile limit stops work before the object is read; fails_when=a configured limit is ignored;
    // no_claim=total memory of concurrent requests.
    [UnitTheory]
    [InlineData(1, 1024, 1024)]
    [InlineData(64, 0, 1024)]
    [InlineData(64, 1024, 1)]
    public async Task ReadTileAsync_LimitExceeded_FailsBeforeReading(int sourceTiles, int compressedMegabytes, int decodedMegabytes)
    {
        var (registration, reader) = await ReprojectedCogFixtures.OpenAsync(ReprojectedCogFixtures.RgbUint16);
        var limited = NewReader(reader, _transforms, new RasterDynamicTilingOptions
        {
            MaxSourceTilesPerOutputTile = sourceTiles,
            MaxCompressedBytesPerOutputTile = Math.Max(1, compressedMegabytes * 1024L * 1024L),
            MaxDecodedBytesPerOutputTile = decodedMegabytes * 1024L * 1024L,
        });

        var result = await limited.ReadTileAsync(
            new WarpedTileReadRequest { Registration = registration, Window = Window(TileOver(registration, 13), RasterResampling.Bilinear) },
            CancellationToken.None);

        result.Block.Should().BeNull();
        result.Failure!.Code.Should().Be("raster_budget_exceeded");
        reader.ReadCount.Should().Be(0);
    }

    // protects=validity masks and overviews stored in smaller tiles are honoured; fails_when=masked pixels are drawn or
    // overview pixels come from the wrong place; no_claim=masks on tiles served as they are stored.
    [UnitTheory]
    [InlineData(14)]
    [InlineData(12)]
    public async Task ReadTileAsync_MaskAndSmallOverviewTiles_PlaceEveryPixelAndHideTheMaskedHalf(int level)
    {
        const double half = 512 * ReprojectedCogFixtures.PixelSize;
        var (registration, reader) = await ReprojectedCogFixtures.OpenAsync(ReprojectedCogFixtures.MaskedSmallOverviewTiles);
        var center = Utm33TransformService.Transform(
            (ReprojectedCogFixtures.OriginEasting + half, ReprojectedCogFixtures.OriginNorthing - half), (32633, 3857));
        var target = TileAt(center, level);

        var block = await ReadBlockAsync(reader, registration, Window(target, RasterResampling.Nearest));

        var bounds = TileMath.GetTileBounds(target.Col, target.Row, level);
        var step = (bounds.XMax - bounds.XMin) / OutputSize;
        int visible = 0, hidden = 0;
        for (var i = 0; i < block!.Mask.Length; i++)
        {
            var ground = Utm33TransformService.Transform(
                (bounds.XMin + ((i % OutputSize) + 0.5) * step, bounds.YMax - ((i / OutputSize) + 0.5) * step), (3857, 32633));
            var column = (ground.X - ReprojectedCogFixtures.OriginEasting) / ReprojectedCogFixtures.PixelSize;
            var row = (ReprojectedCogFixtures.OriginNorthing - ground.Y) / ReprojectedCogFixtures.PixelSize;
            if (row is < 8 or > 1016 || column is < 8 or > 1016 || Math.Abs(column - 512) < 8)
            {
                continue;
            }

            (block.Mask[i] == 255).Should().Be(column > 512);
            visible += column > 512 ? 1 : 0;
            hidden += column > 512 ? 0 : 1;
            if (column > 512)
            {
                block.Bands[0][i].Should().BeApproximately(1000 + column, 4);
            }
        }

        visible.Should().BeGreaterThan(1000);
        hidden.Should().BeGreaterThan(1000);
    }

    // protects=a wide floating-point image is served inside the default memory limit and refused above it; fails_when=the
    // planes are not counted or a tile over the limit is decoded; no_claim=rendering of sixteen-band images.
    [UnitTheory]
    [InlineData(2, null)]
    [InlineData(1, "raster_budget_exceeded")]
    public async Task ReadTileAsync_SixteenBandFloat64At512Pixels_StaysWithinTheDecodedLimit(int zoomInFactor, string? failure)
    {
        const int size = 1024;
        const int tile = 256;
        var bounds = TileMath.GetTileBounds(0, 0, 1);
        var span = (bounds.XMax - bounds.XMin) * size * zoomInFactor / 512;
        var tileBytes = tile * tile * 16 * sizeof(double);
        const int tileCount = size / tile * (size / tile);
        var (template, _) = await ReprojectedCogFixtures.OpenAsync(ReprojectedCogFixtures.NoOverviews);
        var registration = template with
        {
            ObjectSizeBytes = (long)tileBytes * tileCount,
            Metadata = template.Metadata! with
            {
                Width = size,
                Height = size,
                BandCount = 16,
                PixelType = "float64",
                BitsPerSample = 64,
                Srid = 3857,
                Compression = "NONE",
                Predictor = 1,
                Extent = new RasterExtent { XMin = bounds.XMin, YMin = bounds.YMax - span, XMax = bounds.XMin + span, YMax = bounds.YMax, Srid = 3857 },
                OverviewLevels =
                [
                    new CogOverviewLevel(
                        0,
                        size,
                        size,
                        0,
                        [.. Enumerable.Range(0, tileCount).Select(index => (long)index * tileBytes)],
                        [.. Enumerable.Repeat(tileBytes, tileCount)]),
                ],
            },
        };
        var reader = new CountingRangeReader(new byte[(long)tileBytes * tileCount]);

        var result = await NewReader(reader, _transforms).ReadTileAsync(
            new WarpedTileReadRequest
            {
                Registration = registration,
                Window = Window(("WebMercatorQuad", 1, 0, 0), RasterResampling.Nearest) with { TileSize = 512 },
            },
            CancellationToken.None);

        result.Failure?.Code.Should().Be(failure);
        (result.Block?.Bands.Count).Should().Be(failure is null ? 16 : null);
    }

    private static (double IdenticalShare, double Mean, double Maximum, int MaskMismatches, int ComparedPixels) Compare(
        RasterBlock block,
        ReferenceSamples reference)
    {
        double total = 0, maximum = 0;
        int identical = 0, compared = 0, maskMismatches = 0;
        for (var i = 0; i < block.Mask.Length; i++)
        {
            if ((block.Mask[i] != 0) != (reference.Mask[i] != 0))
            {
                maskMismatches++;
                continue;
            }

            if (block.Mask[i] == 0)
            {
                continue;
            }

            compared++;
            var worst = Enumerable.Range(0, 3).Max(band => Math.Abs(block.Bands[band][i] - reference.Samples[(i * 3) + band]));
            identical += worst < 1e-9 ? 1 : 0;
            total += worst;
            maximum = Math.Max(maximum, worst);
        }

        return ((double)identical / compared, total / compared, maximum, maskMismatches, compared);
    }

    // Intensity-weighted centre of the line across its direction, relative to the expected position.
    private static double LineOffset(RasterBlock block, LinePoint point)
    {
        var vertical = point.Line == "vertical";
        var (across, along) = vertical ? (point.X, point.Y) : (point.Y, point.X);
        double weight = 0, weighted = 0;
        for (var i = (int)across - 6; i <= (int)across + 6; i++)
        {
            var index = vertical ? ((int)along * OutputSize) + i : (i * OutputSize) + (int)along;
            weight += block.Bands[0][index];
            weighted += block.Bands[0][index] * (i + 0.5);
        }

        weight.Should().BeGreaterThan(0, "the line must be visible at {0}", point);
        return (weighted / weight) - across;
    }

    private static void AssertMaskFollowsCheckerboard(RasterBlock block, CogRegistration registration, (string Set, int Level, int Row, int Col) tile)
    {
        var bounds = TileMath.GetTileBounds(tile.Col, tile.Row, tile.Level);
        var extent = registration.Metadata!.Extent;
        var mismatches = 0;
        for (var i = 0; i < block.Mask.Length; i++)
        {
            var x = bounds.XMin + (((i % OutputSize) + 0.5) * (bounds.XMax - bounds.XMin) / OutputSize);
            var y = bounds.YMax - (((i / OutputSize) + 0.5) * (bounds.YMax - bounds.YMin) / OutputSize);
            var source = Utm33TransformService.Transform((x, y), (3857, 32633));
            var column = (int)Math.Floor((source.X - extent.XMin) / ReprojectedCogFixtures.PixelSize);
            var row = (int)Math.Floor((extent.YMax - source.Y) / ReprojectedCogFixtures.PixelSize);
            var expected = column is >= 0 and < 512 && row is >= 0 and < 512 && ((row / 4) + (column / 4)) % 2 == 0;
            mismatches += expected == (block.Mask[i] != 0) ? 0 : 1;
        }

        mismatches.Should().BeLessThanOrEqualTo(block.Mask.Length / 200, "only samples on a cell edge may differ");
    }

    private static (string Set, int Level, int Row, int Col) TileOver(CogRegistration registration, int level)
    {
        var extent = registration.Metadata!.Extent;
        var center = Utm33TransformService.Transform(
            ((extent.XMin + extent.XMax) / 2, (extent.YMin + extent.YMax) / 2), (32633, 3857));
        return TileAt(center, level);
    }

    private static (string Set, int Level, int Row, int Col) TileAt((double X, double Y) mercator, int level)
    {
        const double limit = 20_037_508.342789244;
        var span = 2 * limit / (1 << level);
        return ("WebMercatorQuad", level, (int)((limit - mercator.Y) / span), (int)((mercator.X + limit) / span));
    }

    private static RasterWindowRequest Window((string Set, int Level, int Row, int Col) tile, RasterResampling resampling) => new()
    {
        Target = new RasterWindowTileTarget { TileMatrixSetId = tile.Set, TileMatrix = tile.Level, TileRow = tile.Row, TileCol = tile.Col },
        TileSize = OutputSize,
        Resampling = resampling,
    };

    private async Task<RasterBlock?> ReadBlockAsync(CountingRangeReader reader, CogRegistration registration, RasterWindowRequest window)
    {
        var result = await NewReader(reader, _transforms).ReadTileAsync(
            new WarpedTileReadRequest { Registration = registration, Window = window }, CancellationToken.None);
        result.Failure.Should().BeNull();
        return result.Block;
    }

    private CogWarpedTileReader NewReader(CountingRangeReader reader, Utm33TransformService transforms, RasterDynamicTilingOptions? options = null)
        => new(
            [reader],
            new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions())),
            new CogControlGridTransformer(transforms, _cache.Entries),
            Options.Create(options ?? new RasterDynamicTilingOptions()));
}
