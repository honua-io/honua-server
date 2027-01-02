// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed partial class RasterExecutionProofTests
{
    [IntegrationTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Mosaic_OnlyOneSourceHasAlpha_PublishesOneAlphaBandThatMasksTheGaps(bool firstHasAlpha)
    {
        var northWest = await CreateDiagonalTile(new(OriginX: 0, OriginY: 4, Value: 10, HasAlpha: firstHasAlpha));
        var southEast = await CreateDiagonalTile(new(OriginX: 2, OriginY: 2, Value: 50, HasAlpha: !firstHasAlpha));

        var output = await ExecuteRaster(
            "raster.mosaic", ("sources", northWest + "|" + southEast), ("resampling", "nearest"));

        int[] expectedMask = [255, 255, 0, 0, 255, 255, 0, 0, 0, 0, 255, 255, 0, 0, 255, 255];
        AssertGrid(output, 4, 4, 4326, [0, 1, 0, 4, 0, -1], 2);
        AssertBand(output, 0, [10, 10, 0, 0, 10, 10, 0, 0, 0, 0, 50, 50, 0, 0, 50, 50], "Byte", nodata: null, mask: expectedMask);
        output.GetProperty("bands")[1].GetProperty("color").GetString().Should().Be("Alpha");
        AssertBand(output, 1, expectedMask.Select(value => (double)value).ToArray(), "Byte", nodata: null, mask: Enumerable.Repeat(255, 16).ToArray());
    }

    private sealed record DiagonalTile(int OriginX, int OriginY, int Value, bool HasAlpha);

    private async Task<string> CreateDiagonalTile(DiagonalTile tile)
    {
        Directory.CreateDirectory(_scratch);
        await Run("python3", ["-c", $$"""
            from osgeo import gdal, osr
            band_count = {{(tile.HasAlpha ? 2 : 1)}}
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
