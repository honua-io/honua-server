// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterStoreDisplayMaskTests
{
    private const string AnalyticValues = "ARRAY[ARRAY[100, 1000], ARRAY[2000, 3000]]";

    private sealed record BandGrid(string PixelType, params (string NoData, string Values)[] Bands)
    {
        public bool SecondBandIsAlpha { get; init; }
    }

    [IntegrationTest]
    public async Task ExportImageAsync_StretchedTwoDataBands_DrawsBandOneOpaque()
    {
        var grid = new BandGrid("16BUI", ("NULL", AnalyticValues), ("NULL", "ARRAY[ARRAY[300, 500], ARRAY[700, 900]]"));

        var (numBands, alpha) = await ExportBandTwoAsync(grid);

        numBands.Should().Be(2);
        alpha.Should().Equal(255d, 255d, 255d, 255d);
    }

    [IntegrationTest]
    public async Task ExportImageAsync_StretchedGrayWithRecordedAlpha_KeepsTheAbsoluteOpacity()
    {
        var grid = new BandGrid("16BUI", ("NULL", AnalyticValues), ("NULL", "ARRAY[ARRAY[65535, 13107], ARRAY[32896, 65535]]"))
        {
            SecondBandIsAlpha = true
        };

        var (numBands, alpha) = await ExportBandTwoAsync(grid);

        numBands.Should().Be(2);
        alpha.Should().Equal(255d, 51d, 128d, 255d);
    }

    [IntegrationTest]
    public async Task ExportMosaicAsync_NoDataDeclaredOnlyInBand1_KeepsValidZeroOfOtherBandsOpaque()
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var grid = new BandGrid(
                "16BUI",
                ("0", "ARRAY[ARRAY[100, 1000], ARRAY[2000, 0]]"),
                ("NULL", "ARRAY[ARRAY[0, 1000], ARRAY[2000, 3000]]"),
                ("NULL", AnalyticValues));
            long[] rasterIds =
            [
                await InsertBandsAsync(schemaName, "first", grid),
                await InsertBandsAsync(schemaName, "second", grid)
            ];

            var exported = await CreateStore(schemaName).ExportMosaicAsync(
                LayerId, rasterIds, RasterMergeStrategy.Newest, new RasterQuery { OutputFormat = RasterFormat.PNG });

            var bands = await ReadPngBandsAsync(schemaName, exported.Data, [(4, 1, 1), (4, 2, 1), (4, 1, 2), (4, 2, 2)]);
            bands.NumBands.Should().Be(4);
            bands.Values.Should().Equal(255d, 255d, 255d, 0d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task<(int NumBands, double[] Values)> ExportBandTwoAsync(BandGrid grid)
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var rasterId = await InsertBandsAsync(schemaName, "two-band", grid);
            var exported = await CreateStore(schemaName).ExportImageAsync(
                LayerId, rasterId, new RasterQuery { OutputFormat = RasterFormat.PNG });
            return await ReadPngBandsAsync(schemaName, exported.Data, [(2, 1, 1), (2, 2, 1), (2, 1, 2), (2, 2, 2)]);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task<long> InsertBandsAsync(string schemaName, string name, BandGrid grid)
    {
        var raster = "ST_MakeEmptyRaster(2, 2, 0, 2, 1, -1, 0, 0, 4326)";
        for (var index = 0; index < grid.Bands.Length; index++)
        {
            var (noData, values) = grid.Bands[index];
            var band = (index + 1).ToString(CultureInfo.InvariantCulture);
            raster = $"ST_SetValues(ST_AddBand({raster}, '{grid.PixelType}'::text, 0, {noData}), {band}, 1, 1, {values}::double precision[][])";
        }

        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT insert_raster_data(@layerId, @name, {raster}, NULL, NOW(), @secondBandIsAlpha, NOW());";
        command.Parameters.AddWithValue("layerId", LayerId);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("secondBandIsAlpha", grid.SecondBandIsAlpha);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
