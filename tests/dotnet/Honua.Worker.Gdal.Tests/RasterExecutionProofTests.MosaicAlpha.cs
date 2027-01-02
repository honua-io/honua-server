// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;

namespace Honua.Worker.Gdal.Tests;

public sealed partial class RasterExecutionProofTests
{
    private const int Opaque = 1;
    private const int WithAlpha = 2;

    [IntegrationTest]
    public Task Mosaic_OnlyTheFirstSourceHasAlpha_PublishesOneAlphaBandThatMasksTheGaps()
        => AssertOneAlphaBandMasksTheGaps(WithAlpha, Opaque);

    [IntegrationTest]
    public Task Mosaic_OnlyALaterSourceHasAlpha_PublishesOneAlphaBandThatMasksTheGaps()
        => AssertOneAlphaBandMasksTheGaps(Opaque, WithAlpha);

    private async Task AssertOneAlphaBandMasksTheGaps(int northWestBandCount, int southEastBandCount)
    {
        var northWest = await CreateDiagonalTile(new() { OriginX = 0, OriginY = 4, Value = 10, BandCount = northWestBandCount });
        var southEast = await CreateDiagonalTile(new() { OriginX = 2, OriginY = 2, Value = 50, BandCount = southEastBandCount });

        var output = await ExecuteRaster(
            "raster.mosaic", ("sources", northWest + "|" + southEast), ("resampling", "nearest"));

        int[] expectedMask = [255, 255, 0, 0, 255, 255, 0, 0, 0, 0, 255, 255, 0, 0, 255, 255];
        AssertGrid(output, 4, 4, 4326, [0, 1, 0, 4, 0, -1], 2);
        AssertBand(output, 0, [10, 10, 0, 0, 10, 10, 0, 0, 0, 0, 50, 50, 0, 0, 50, 50], "Byte", nodata: null, mask: expectedMask);
        output.GetProperty("bands")[1].GetProperty("color").GetString().Should().Be("Alpha");
        AssertBand(output, 1, expectedMask.Select(value => (double)value).ToArray(), "Byte", nodata: null, mask: Enumerable.Repeat(255, 16).ToArray());
    }

    private sealed record DiagonalTile
    {
        public required int OriginX { get; init; }

        public required int OriginY { get; init; }

        public required int Value { get; init; }

        public required int BandCount { get; init; }
    }

    private async Task<string> CreateDiagonalTile(DiagonalTile tile)
    {
        Directory.CreateDirectory(_scratch);
        await Run("python3", ["-c", $$"""
            from osgeo import gdal, osr
            band_count = {{tile.BandCount}}
            dataset = gdal.GetDriverByName('GTiff').Create('diagonal-tile.tif', 2, 2, band_count, gdal.GDT_Byte)
            crs = osr.SpatialReference()
            crs.ImportFromEPSG(4326)
            dataset.SetProjection(crs.ExportToWkt())
            dataset.SetGeoTransform([{{tile.OriginX}}, 1, 0, {{tile.OriginY}}, 0, -1])
            dataset.GetRasterBand(1).Fill({{tile.Value}})
            if band_count == 2:
                dataset.GetRasterBand(2).SetColorInterpretation(gdal.GCI_AlphaBand)
                dataset.GetRasterBand(2).Fill(255)
            dataset = None
            """]);
        return Convert.ToBase64String(await File.ReadAllBytesAsync(Path.Join(_scratch, "diagonal-tile.tif")));
    }
}
