// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Raster;

// The fixture raster is 1024x1024 cells of 80 m in EPSG:3857 with its upper-left corner at the
// origin, which is a WebMercatorQuad tile corner at every zoom. Native blocks are 256 cells
// (20 480 m) wide, so z12 tiles (about 9 784 m) meet one to four of its sixteen native blocks.
[Collection("Database")]
public sealed class PostgresRasterBlockStorageTests(PostgresFixture fixture)
{
    private const int LayerId = 9071;
    private const string CheckerValues = "((x * 7 + y * 13) % 256)";
    private const string RampValues = "LEAST(255, (x + y) / 8)";

    private const string SchemaDdl = """
        CREATE TABLE raster_data (
            id BIGSERIAL PRIMARY KEY,
            layer_id INTEGER NOT NULL,
            name VARCHAR(255) NOT NULL,
            raster raster NOT NULL,
            acquisition_date TIMESTAMPTZ,
            created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            second_band_is_alpha BOOLEAN NOT NULL DEFAULT FALSE
        );
        CREATE TABLE raster_statistics (
            id BIGSERIAL PRIMARY KEY,
            raster_data_id BIGINT NOT NULL,
            band_number INTEGER NOT NULL,
            min_value DOUBLE PRECISION,
            max_value DOUBLE PRECISION,
            mean_value DOUBLE PRECISION,
            std_dev DOUBLE PRECISION,
            valid_pixel_count BIGINT,
            nodata_pixel_count BIGINT,
            computed_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            CONSTRAINT raster_statistics_unique_band UNIQUE (raster_data_id, band_number)
        );
        CREATE TABLE raster_tiles (
            id BIGSERIAL PRIMARY KEY,
            raster_data_id BIGINT NOT NULL,
            zoom_level INTEGER NOT NULL,
            tile_x INTEGER NOT NULL,
            tile_y INTEGER NOT NULL,
            tile_data BYTEA NOT NULL,
            content_type VARCHAR(50) NOT NULL DEFAULT 'image/png',
            renderer_version INTEGER NOT NULL DEFAULT 0,
            renderer_payload_sha256 BYTEA
        );
        """;

    [IntegrationTest]
    public async Task InsertedRaster_IsStoredAsFixedSizeBlocksWithOverviews()
    {
        var schemaName = await CreateSchemaAsync();
        try
        {
            var rasterId = await InsertRasterAsync(schemaName, CheckerValues);

            (await ReadBlockLevelsAsync(schemaName, rasterId))
                .Should().Equal((1, 16, 256, 256), (2, 4, 256, 256), (4, 1, 256, 256));

            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var command = connection.CreateCommand();
            command.Parameters.AddWithValue("rasterId", rasterId);
            command.CommandText = $"""
                WITH expected AS ({BuildExpectedCheckerRasterSql()})
                SELECT ST_AsBinary(restore_block_nodata(ST_Union(b.rast), max(b.band_nodata))) = ST_AsBinary(e.rast)
                    AND NOT EXISTS (
                        SELECT 1 FROM pg_catalog.pg_attribute a
                        WHERE a.attrelid = 'raster_data'::regclass AND a.attname = 'raster' AND NOT a.attisdropped)
                FROM raster_data rd
                JOIN raster_blocks b ON b.raster_data_id = rd.id AND b.overview_factor = 1
                CROSS JOIN expected e
                WHERE rd.id = @rasterId
                GROUP BY e.rast
                """;
            ((bool)(await command.ExecuteScalarAsync())!).Should().BeTrue(
                "the native blocks reassemble the imported raster exactly without retaining raster_data.raster");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task DropPayloadMigration_BackfillsLegacyRowHeadersAndBlocksThenDropsRasterColumn()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterBlockStorageTests));
        try
        {
            var rasterId = await SeedLegacyRasterRowAsync(schemaName);
            await fixture.InstallRasterBlocksAsync(schemaName);

            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var command = connection.CreateCommand();
            command.Parameters.AddWithValue("rasterId", rasterId);
            command.CommandText = """
                SELECT width, height, band_count, srid, upper_left_x, upper_left_y, scale_x, scale_y, band_nodata[1],
                       EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a WHERE a.attrelid = 'raster_data'::regclass AND a.attname = 'raster' AND NOT a.attisdropped)
                FROM raster_data WHERE id = @rasterId;
                """;
            await using var reader = await command.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();
            (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)).Should().Be((300, 300, 1, 3857));
            (reader.GetDouble(4), reader.GetDouble(5), reader.GetDouble(6), reader.GetDouble(7), reader.GetDouble(8)).Should().Be((10d, 20d, 5d, -5d, 0d));
            reader.GetBoolean(9).Should().BeFalse("migration 260 must drop raster_data.raster");
            (await ReadBlockLevelsAsync(schemaName, rasterId)).Should().Equal((1, 4, 256, 256), (2, 1, 150, 150));
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private static string BuildExpectedCheckerRasterSql() => $"""
        SELECT ST_SetValues(
            ST_AddBand(ST_MakeEmptyRaster(1024, 1024, 0, 0, 80, -80, 0, 0, 3857), '8BUI'::text, 0, NULL),
            1, 1, 1, grid.cells) AS rast
        FROM (
            SELECT array_agg(grid_row.cells ORDER BY grid_row.y) AS cells
            FROM (
                SELECT y, array_agg(({CheckerValues})::double precision ORDER BY x) AS cells
                FROM generate_series(1, 1024) AS y, generate_series(1, 1024) AS x
                GROUP BY y
            ) AS grid_row
        ) AS grid
        """;

    private async Task<long> SeedLegacyRasterRowAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE raster_data (
                id BIGSERIAL PRIMARY KEY, layer_id INTEGER NOT NULL, name VARCHAR(255) NOT NULL,
                raster raster NOT NULL, acquisition_date TIMESTAMPTZ,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(), updated_at TIMESTAMPTZ,
                width INTEGER GENERATED ALWAYS AS (ST_Width(raster)) STORED,
                height INTEGER GENERATED ALWAYS AS (ST_Height(raster)) STORED,
                band_count INTEGER GENERATED ALWAYS AS (ST_NumBands(raster)) STORED,
                pixel_type VARCHAR(10) GENERATED ALWAYS AS (ST_BandPixelType(raster, 1)) STORED,
                srid INTEGER GENERATED ALWAYS AS (ST_SRID(raster)) STORED
            );
            INSERT INTO raster_data (layer_id, name, raster)
            VALUES (@layerId, 'legacy', ST_AddBand(ST_MakeEmptyRaster(300, 300, 10, 20, 5, -5, 0, 0, 3857), '8BUI'::text, 77, 0))
            RETURNING id;
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [IntegrationTest]
    public async Task SkewedRaster_IsStoredAtNativeResolutionOnly()
    {
        var schemaName = await CreateSchemaAsync();
        try
        {
            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var command = connection.CreateCommand();
            command.Parameters.AddWithValue("layerId", LayerId);
            command.CommandText = """
                SELECT insert_raster_data(
                    @layerId, 'skewed',
                    ST_AddBand(ST_MakeEmptyRaster(600, 600, 0, 0, 80, -80, 4, 4, 3857), '8BUI'::text, 200, NULL))
                """;
            var rasterId = (long)(await command.ExecuteScalarAsync())!;
            command.Parameters.AddWithValue("rasterId", rasterId);
            command.CommandText = "SELECT array_agg(DISTINCT overview_factor) FROM raster_blocks WHERE raster_data_id = @rasterId";

            ((int[])(await command.ExecuteScalarAsync())!).Should().Equal([1],
                "an axis-aligned overview would add valid cells outside a skewed footprint");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ZoomTwelveTile_ReadsOnlyTheBlocksItIntersects()
    {
        var schemaName = await CreateSchemaAsync();
        try
        {
            var rasterId = await InsertRasterAsync(schemaName, CheckerValues);
            var tile = new TileAddress(12, 2050, 2050);

            var read = await CountBlocksReadAsync(schemaName, rasterId, tile);
            var intersecting = await CountIntersectingBlocksAsync(schemaName, rasterId, new BlockLevelRequest(tile, OverviewFactor: 1));

            intersecting.Should().Be(4, "this tile straddles one block corner");
            read.Should().Be(intersecting, "the tile must read only the native blocks it meets, not all sixteen");

            var rendered = await CreateStore(schemaName).GetImageTileAsync(LayerId, rasterId, tile.Zoom, tile.Row, tile.Column);
            rendered.Should().NotBeNull();
            rendered!.Value.Data.Should().NotBeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task NativeZoomTiles_MatchTilesSampledFromTheWholeRaster()
    {
        var schemaName = await CreateSchemaAsync();
        try
        {
            var rasterId = await InsertRasterAsync(schemaName, CheckerValues);
            var store = CreateStore(schemaName);
            TileAddress[] tiles =
            [
                new(10, 512, 512),
                new(10, 513, 513),
                new(11, 1025, 1024),
                new(12, 2050, 2050),
                new(12, 2056, 2056),
                new(13, 4100, 4103),
            ];

            foreach (var tile in tiles)
            {
                var blockTile = await store.GetImageTileAsync(LayerId, rasterId, tile.Zoom, tile.Row, tile.Column);
                var wholeRasterTile = await RenderFromWholeRasterAsync(schemaName, rasterId, tile);

                blockTile.Should().NotBeNull($"tile {tile} covers the raster");
                blockTile!.Value.Data.Should().Equal(wholeRasterTile, $"tile {tile} reads native blocks");
            }
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task LowZoomTile_ReadsTheOverviewAndStaysWithinOneGreyLevel()
    {
        var schemaName = await CreateSchemaAsync();
        try
        {
            var rasterId = await InsertRasterAsync(schemaName, RampValues);
            var tile = new TileAddress(9, 256, 256);

            var read = await CountBlocksReadAsync(schemaName, rasterId, tile);
            read.Should().Be(await CountIntersectingBlocksAsync(schemaName, rasterId, new BlockLevelRequest(tile, OverviewFactor: 2)),
                "a z9 tile asks for about 306 m cells, so it reads the 160 m overview");

            var blockTile = await CreateStore(schemaName).GetImageTileAsync(LayerId, rasterId, tile.Zoom, tile.Row, tile.Column);
            var wholeRasterTile = await RenderFromWholeRasterAsync(schemaName, rasterId, tile);

            blockTile.Should().NotBeNull();
            (await MaximumBandDifferenceAsync(schemaName, blockTile!.Value.Data, wholeRasterTile)).Should().BeLessThanOrEqualTo(1);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private sealed record TileAddress(int Zoom, int Column, int Row);

    private sealed record BlockLevelRequest(TileAddress Tile, int OverviewFactor);

    private async Task<List<(int Factor, int Blocks, int Width, int Height)>> ReadBlockLevelsAsync(string schemaName, long rasterId)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("rasterId", rasterId);
        command.CommandText = """
            SELECT overview_factor, count(*)::integer, max(ST_Width(rast)), max(ST_Height(rast))
            FROM raster_blocks
            WHERE raster_data_id = @rasterId
            GROUP BY overview_factor
            ORDER BY overview_factor
            """;
        var levels = new List<(int Factor, int Blocks, int Width, int Height)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            levels.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)));
        }

        return levels;
    }

    private async Task<long> CountBlocksReadAsync(string schemaName, long rasterId, TileAddress tile)
    {
        var commandText = CreateStore(schemaName).BuildImageTileCommandText(
            new ImageTileCommand(PostgresRasterStore.WebMercatorTileCtes, RasterFormat.PNG, null) { TileFormat = "PNG" });
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN (ANALYZE, VERBOSE, FORMAT JSON) " + commandText;
        AddTileParameters(command, rasterId, tile);
        using var plan = JsonDocument.Parse((string)(await command.ExecuteScalarAsync())!);
        return CountBlockPayloadRows(plan.RootElement[0].GetProperty("Plan"));
    }

    // Only scans that output the block payload read raster bytes; the level lookup reads factors only.
    private static long CountBlockPayloadRows(JsonElement node)
    {
        var rows = 0L;
        if (node.TryGetProperty("Relation Name", out var relation) && relation.GetString() == "raster_blocks"
            && node.TryGetProperty("Output", out var output)
            && output.EnumerateArray().Any(static column => column.GetString() == "b.rast"))
        {
            // PostgreSQL 18 reports Actual Rows as a per-loop average with two decimals.
            rows += (long)Math.Round(node.GetProperty("Actual Rows").GetDouble() * node.GetProperty("Actual Loops").GetDouble());
        }

        if (node.TryGetProperty("Plans", out var children))
        {
            rows += children.EnumerateArray().Sum(CountBlockPayloadRows);
        }

        return rows;
    }

    private async Task<long> CountIntersectingBlocksAsync(string schemaName, long rasterId, BlockLevelRequest request)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT count(*)
            FROM raster_blocks
            WHERE raster_data_id = @rasterId AND overview_factor = @factor
              AND ST_Intersects(extent, ST_SetSRID(ST_TileEnvelope(@level, @col, @row), 0))
            """;
        AddTileParameters(command, rasterId, request.Tile);
        command.Parameters.AddWithValue("factor", request.OverviewFactor);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<byte[]> RenderFromWholeRasterAsync(string schemaName, long rasterId, TileAddress tile)
    {
        var sampled = RasterCorrectedNearestSql.Sample(RasterBlockStorage.AssembleRasterSql("rd"), "tile_ref.rast");
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            {PostgresRasterStore.WebMercatorTileCtes}
            SELECT ST_AsGDALRaster(
                {PostgresRasterStore.BuildTileDisplayRasterExpression(sampled, "tile_ref.rast", RasterFormat.PNG, null)},
                'PNG')
            FROM raster_data rd, tile_bounds tb, tile_ref
            WHERE rd.layer_id = @layerId AND rd.id = @rasterId
            """;
        AddTileParameters(command, rasterId, tile);
        return (byte[])(await command.ExecuteScalarAsync())!;
    }

    private async Task<double> MaximumBandDifferenceAsync(string schemaName, byte[] first, byte[] second)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH decoded AS (
                SELECT ST_FromGDALRaster(@first) AS a, ST_FromGDALRaster(@second) AS b
            )
            SELECT max((ST_SummaryStats(ST_MapAlgebra(a, band, b, band, 'abs([rast1] - [rast2])', '16BSI'))).max)
            FROM decoded, generate_series(1, ST_NumBands(a)) AS band
            """;
        command.Parameters.AddWithValue("first", first);
        command.Parameters.AddWithValue("second", second);
        return (double)(await command.ExecuteScalarAsync())!;
    }

    private static void AddTileParameters(NpgsqlCommand command, long rasterId, TileAddress tile)
    {
        command.Parameters.AddWithValue("layerId", LayerId);
        command.Parameters.AddWithValue("rasterId", rasterId);
        command.Parameters.AddWithValue("level", tile.Zoom);
        command.Parameters.AddWithValue("col", tile.Column);
        command.Parameters.AddWithValue("row", tile.Row);
    }

    private PostgresRasterStore CreateStore(string schemaName)
        => new(
            new PostgresRasterMapRendererTests.FixtureConnectionProvider(fixture.DataSource),
            NullLogger<PostgresRasterStore>.Instance,
            FixtureBypassDatabaseSchemaGuard.Instance,
            schemaName);

    private async Task<string> CreateSchemaAsync()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterBlockStorageTests));
        await fixture.ExecuteAsync(SchemaDdl, schemaName);
        await fixture.InstallRasterBlocksAsync(schemaName);
        return schemaName;
    }

    private async Task<long> InsertRasterAsync(string schemaName, string values)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT insert_raster_data(
                @layerId, 'blocks',
                ST_SetValues(
                    ST_AddBand(ST_MakeEmptyRaster(1024, 1024, 0, 0, 80, -80, 0, 0, 3857), '8BUI'::text, 0, NULL),
                    1, 1, 1, grid.cells))
            FROM (
                SELECT array_agg(grid_row.cells ORDER BY grid_row.y) AS cells
                FROM (
                    SELECT y, array_agg(({values})::double precision ORDER BY x) AS cells
                    FROM generate_series(1, 1024) AS y, generate_series(1, 1024) AS x
                    GROUP BY y
                ) AS grid_row
            ) AS grid
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
