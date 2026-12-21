// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterStoreGridTileIntegrationTests
{
    private const int FourBandSide = 4;
    private const string RecordFourthBandAsAlphaSql = "UPDATE raster_data SET fourth_band_is_alpha = TRUE";

    public enum PictureRequest
    {
        Tile,
        MosaicTile,
        Export,
        StretchedExport,
        MosaicExport,
        StretchedMosaicExport
    }

    [IntegrationTheory]
    [InlineData(PictureRequest.Tile)]
    [InlineData(PictureRequest.MosaicTile)]
    [InlineData(PictureRequest.Export)]
    [InlineData(PictureRequest.StretchedExport)]
    [InlineData(PictureRequest.MosaicExport)]
    [InlineData(PictureRequest.StretchedMosaicExport)]
    public async Task RenderPng_FourthBandNotRecordedAsAlpha_DrawsOpaqueRgb(PictureRequest request)
    {
        var (bright, dark) = await RenderFourBandPngAsync(request);

        bright.Should().Equal(255, 255, 255);
        dark.Should().Equal(0, 0, 0);
    }

    [IntegrationTheory]
    [InlineData(PictureRequest.Tile)]
    [InlineData(PictureRequest.MosaicTile)]
    [InlineData(PictureRequest.Export)]
    [InlineData(PictureRequest.StretchedExport)]
    [InlineData(PictureRequest.MosaicExport)]
    [InlineData(PictureRequest.StretchedMosaicExport)]
    public async Task RenderPng_FourthBandRecordedAsAlpha_KeepsAbsoluteOpacity(PictureRequest request)
    {
        var (bright, dark) = await RenderFourBandPngAsync(request, RecordFourthBandAsAlphaSql);

        bright.Should().Equal(255, 255, 255, 128);
        dark.Should().Equal(0, 0, 0, 255);
    }

    private async Task<(double[] Bright, double[] Dark)> RenderFourBandPngAsync(
        PictureRequest request, params string[] rasterUpdates)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreGridTileIntegrationTests));
        try
        {
            await CreateSchemaAsync(schemaName);
            long[] rasterIds =
            [
                await SeedSixteenBitFourBandRasterAsync(schemaName, upperLeftX: 0),
                await SeedSixteenBitFourBandRasterAsync(schemaName, upperLeftX: FourBandSide)
            ];
            foreach (var update in rasterUpdates)
            {
                await fixture.ExecuteAsync(update, schemaName);
            }

            var png = await RequestPngAsync(schemaName, rasterIds, request);
            return (await ReadBandsAsync(schemaName, png, 1), await ReadBandsAsync(schemaName, png, 2));
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task<byte[]> RequestPngAsync(string schemaName, long[] rasterIds, PictureRequest request)
    {
        var store = CreateStore(schemaName);
        var query = new RasterQuery
        {
            OutputFormat = RasterFormat.PNG,
            Stretch = request is PictureRequest.StretchedExport or PictureRequest.StretchedMosaicExport
                ? new RasterStretch { StretchType = RasterStretchType.MinMax }
                : null
        };
        return request switch
        {
            PictureRequest.Tile => (await store.GetImageTileAsync(LayerId, rasterIds[0], FourBandWindow()))!.Value.Data,
            PictureRequest.MosaicTile => (await store.GetMosaicImageTileAsync(
                LayerId, rasterIds, RasterMergeStrategy.Newest, FourBandWindow()))!.Value.Data,
            PictureRequest.Export or PictureRequest.StretchedExport =>
                (await store.ExportImageAsync(LayerId, rasterIds[0], query)).Data,
            _ => (await store.ExportMosaicAsync(LayerId, rasterIds, RasterMergeStrategy.Newest, query)).Data
        };
    }

    private static RasterTileWindow FourBandWindow() => new()
    {
        MinX = 0,
        MinY = 0,
        MaxX = FourBandSide,
        MaxY = FourBandSide,
        Srid = 3857,
        TileWidth = FourBandSide,
        TileHeight = FourBandSide
    };

    // The first cell is bright and half opaque as alpha; every other cell is dark and fully opaque.
    private async Task<long> SeedSixteenBitFourBandRasterAsync(string schemaName, double upperLeftX)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT insert_raster_data(@layerId, 'four-band',
                ST_SetValue(ST_SetValue(ST_SetValue(ST_SetValue(
                    ST_AddBand(ST_MakeEmptyRaster(@side, @side, @upperLeftX, @side, 1, -1, 0, 0, 3857), ARRAY(
                        SELECT ROW(NULL, '16BUI', CASE WHEN n = 4 THEN 65535 ELSE 1000 END, NULL)::addbandarg
                        FROM generate_series(1, 4) n ORDER BY n)),
                    1, 1, 1, 3000), 2, 1, 1, 3000), 3, 1, 1, 3000), 4, 1, 1, 32896));
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        command.Parameters.AddWithValue("side", FourBandSide);
        command.Parameters.AddWithValue("upperLeftX", upperLeftX);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<double[]> ReadBandsAsync(string schemaName, byte[] png, int diagonalCell)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH image AS (SELECT ST_FromGDALRaster(@png) AS rast)
            SELECT ARRAY(
                SELECT ST_Value(rast, n, @cell, @cell, FALSE)
                FROM image, generate_series(1, ST_NumBands(rast)) n ORDER BY n);
            """;
        command.Parameters.AddWithValue("png", png);
        command.Parameters.AddWithValue("cell", diagonalCell);
        return (double[])(await command.ExecuteScalarAsync())!;
    }
}
