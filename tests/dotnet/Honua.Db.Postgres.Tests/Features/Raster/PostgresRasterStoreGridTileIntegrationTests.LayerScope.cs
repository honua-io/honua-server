// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterStoreGridTileIntegrationTests
{
    [IntegrationTest]
    public async Task GetImageTileAsync_CachedTileRequestedThroughAnotherLayer_IsNotServed()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreGridTileIntegrationTests));
        try
        {
            await CreateSchemaAsync(schemaName);
            var rasterId = await SeedConstant3857RasterAsync(schemaName, "cache-owner",
                -500000, 6500000, 50000, -55000, 100);
            await SeedCurrentCachedTileAsync(schemaName, rasterId);
            var store = CreateStore(schemaName);

            var throughOtherLayer = await store.GetImageTileAsync(LayerId + 1, rasterId, 15, 16383, 16384);
            var throughOwnLayer = await store.GetImageTileAsync(LayerId, rasterId, 15, 16383, 16384);

            throughOtherLayer.Should().BeNull("a raster id from another layer must not unlock that layer's cached tiles");
            throughOwnLayer.Should().NotBeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData(PictureRequest.MosaicTile)]
    [InlineData(PictureRequest.MosaicExport)]
    [InlineData(PictureRequest.StretchedMosaicExport)]
    public async Task RenderMosaicPng_ForeignRasterId_DoesNotAffectAlphaOrStretchRange(PictureRequest request)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreGridTileIntegrationTests));
        try
        {
            await CreateSchemaAsync(schemaName);
            var (ownRasterId, foreignRasterId) = await SeedOwnAndForeignFourBandRastersAsync(schemaName);

            var png = await RequestPngAsync(schemaName, [ownRasterId, foreignRasterId], request);
            var bright = await ReadBandsAsync(schemaName, png, 1);
            var dark = await ReadBandsAsync(schemaName, png, 2);
            bright.Should().Equal(255, 255, 255, 128);
            dark.Should().Equal(0, 0, 0, 255);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task GetMosaicImageTileAsync_WebMercatorForeignRasterId_KeepsAlphaBand()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreGridTileIntegrationTests));
        try
        {
            await CreateSchemaAsync(schemaName);
            var (ownRasterId, foreignRasterId) = await SeedOwnAndForeignFourBandRastersAsync(schemaName);

            var tile = await CreateStore(schemaName).GetMosaicImageTileAsync(
                LayerId, [ownRasterId, foreignRasterId], RasterMergeStrategy.Newest, level: 15, col: 16384, row: 16383);

            tile.Should().NotBeNull();
            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT ST_NumBands(ST_FromGDALRaster(@png))";
            command.Parameters.AddWithValue("png", tile!.Value.Data);
            ((int)(await command.ExecuteScalarAsync())!).Should().Be(4);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task<(long OwnRasterId, long ForeignRasterId)> SeedOwnAndForeignFourBandRastersAsync(string schemaName)
    {
        var ownRasterId = await SeedSixteenBitFourBandRasterAsync(schemaName, upperLeftX: 0);
        var foreignRasterId = await SeedSixteenBitFourBandRasterAsync(schemaName, upperLeftX: FourBandSide);
        await fixture.ExecuteAsync(
            $"UPDATE raster_data SET fourth_band_is_alpha = TRUE WHERE id = {ownRasterId}", schemaName);
        await fixture.ExecuteAsync(
            $"UPDATE raster_data SET layer_id = {LayerId + 1}, fourth_band_is_alpha = FALSE WHERE id = {foreignRasterId}", schemaName);
        await fixture.ExecuteAsync(
            $"""
            INSERT INTO raster_statistics
                (raster_data_id, band_number, min_value, max_value, mean_value, std_dev, valid_pixel_count, nodata_pixel_count)
            VALUES
                ({foreignRasterId}, 1, 0, 65535, 1000, 0, 16, 0),
                ({foreignRasterId}, 2, 0, 65535, 1000, 0, 16, 0),
                ({foreignRasterId}, 3, 0, 65535, 1000, 0, 16, 0),
                ({foreignRasterId}, 4, 0, 65535, 65535, 0, 16, 0)
            """,
            schemaName);
        return (ownRasterId, foreignRasterId);
    }

    [IntegrationTest]
    public async Task GetMosaicImageTileAsync_SubsetRasterIds_UsesFullLayerDisplayRange()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreGridTileIntegrationTests));
        try
        {
            await CreateSchemaAsync(schemaName);
            long raster1;
            long raster2;
            await using (var conn = await fixture.GetConnectionAsync(schemaName))
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    WITH r1 AS (
                        SELECT insert_raster_data(@layerId, 'tile-a', ST_AddBand(
                            ST_MakeEmptyRaster(2, 2, 0, 1000000, 100000, -100000, 0, 0, 3857),
                            '16BUI'::text, 1000, NULL)) AS id
                    ),
                    r2 AS (
                        SELECT insert_raster_data(@layerId, 'tile-b', ST_AddBand(
                            ST_MakeEmptyRaster(2, 2, 500000, 1000000, 100000, -100000, 0, 0, 3857),
                            '16BUI'::text, 2000, NULL)) AS id
                    )
                    SELECT r1.id, r2.id FROM r1, r2;
                    """;
                cmd.Parameters.AddWithValue("layerId", LayerId);
                await using var reader = await cmd.ExecuteReaderAsync();
                (await reader.ReadAsync()).Should().BeTrue();
                raster1 = reader.GetInt64(0);
                raster2 = reader.GetInt64(1);
            }

            await fixture.ExecuteAsync(
                $"""
                INSERT INTO raster_statistics
                    (raster_data_id, band_number, min_value, max_value, mean_value, std_dev, valid_pixel_count, nodata_pixel_count)
                VALUES
                    ({raster1}, 1, 0, 1000, 1000, 0, 4, 0),
                    ({raster2}, 1, 0, 2000, 2000, 0, 4, 0);
                """,
                schemaName);

            var tile = await CreateStore(schemaName).GetMosaicImageTileAsync(
                LayerId, [raster1], RasterMergeStrategy.Newest,
                new RasterTileWindow
                {
                    MinX = 0,
                    MinY = 800000,
                    MaxX = 200000,
                    MaxY = 1000000,
                    Srid = 3857,
                    TileWidth = 4,
                    TileHeight = 4
                },
                RasterFormat.TIFF);

            tile.Should().NotBeNull();
            var value = await SampleGeoTiffAtWorldPointAsync(schemaName, tile!.Value.Data, lon: 0.9, lat: 8.1);
            value.Should().BeApproximately(127.5, 1.0,
                "a tile touching only raster1 [0..1000] must stretch over the full layer range [0..2000]");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task SeedCurrentCachedTileAsync(string schemaName, long rasterId)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var seed = connection.CreateCommand();
        seed.CommandText = """
            CREATE TABLE raster_tiles (
                raster_data_id bigint, zoom_level integer, tile_x integer, tile_y integer,
                tile_data bytea, content_type text, renderer_version integer DEFAULT 0,
                renderer_payload_sha256 bytea);
            WITH body AS (
                SELECT ST_AsPNG(ST_AddBand(ST_MakeEmptyRaster(256, 256, 0, 0, 1, -1, 0, 0, 3857),
                    '8BUI'::text, 17, NULL)) AS bytes
            )
            INSERT INTO raster_tiles
            SELECT @id, 15, 16384, 16383, bytes, 'image/png', @version, sha256(bytes)
            FROM body;
            """;
        seed.Parameters.AddWithValue("id", rasterId);
        seed.Parameters.AddWithValue("version", RasterCorrectedNearestSql.RendererVersion);
        await seed.ExecuteNonQueryAsync();
    }
}
