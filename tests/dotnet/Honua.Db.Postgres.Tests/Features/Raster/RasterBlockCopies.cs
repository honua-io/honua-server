// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Raster;

internal sealed record RasterGrid((int Width, int Height) Size, (double X, double Y) UpperLeft, double CellSize);

internal sealed record RasterSpec(string Name, RasterGrid Grid, string Values);

internal sealed record Aoi(string Name, byte[] Wkb, int Srid);

internal sealed record StoredCopies(string SchemaName, long[] Tiled, long[] Whole);

// Every raster is stored twice. The tiled copy keeps the 256x256 blocks the write trigger makes.
// The whole copy holds one native block, the whole raster, with an extent that meets every window,
// so a reader given it sees exactly the raster it read before block storage. Each reader must
// return byte-identical results for both copies.
internal sealed class RasterBlockCopies(PostgresFixture fixture)
{
    internal const int TiledLayer = 9081;
    internal const int WholeLayer = 9082;
    internal const int ZonesLayer = 9083;
    private const string Checker = "((x * 7 + y * 13) % 256)";
    private const string Diagonal = "((x * 3 + y * 5) % 251)";

    // 1024 x 1024 cells of 80 m from the EPSG:3857 origin: sixteen native blocks of 20 480 m.
    internal static readonly RasterSpec SingleRaster = new("single", new RasterGrid((1024, 1024), (0, 0), 80), Checker);

    // West and East share their north edge and overlap in x 0..20 480.
    internal static readonly RasterSpec WestRaster = new("west", new RasterGrid((512, 512), (-20480, 0), 80), Diagonal);
    internal static readonly RasterSpec EastRaster = new("east", new RasterGrid((512, 512), (0, 0), 80), Checker);

    // A finer grid on another origin sets the mosaic reference grid.
    internal static readonly RasterSpec FineRaster = new("fine", new RasterGrid((200, 200), (30020, -30010), 40), Checker);

    private sealed record RasterRow(int LayerId, RasterSpec Raster, int AcquisitionDay);

    // Areas crossing block edges, one in another CRS, one past the raster edge, one far outside it.
    internal static Aoi[] Aois()
    {
        var factory = new GeometryFactory();
        var writer = new WKBWriter();
        Polygon Ring(params (double X, double Y)[] points)
            => factory.CreatePolygon(points.Append(points[0]).Select(static p => new Coordinate(p.X, p.Y)).ToArray());

        return
        [
            new("triangle", writer.Write(Ring((3000, -2000), (45000, -18000), (16000, -47000))), 3857),
            new("straddle", writer.Write(Ring((-12000, -5000), (14000, -5000), (14000, -36000), (-12000, -36000))), 3857),
            new("geographic", writer.Write(Ring((0.12, -0.08), (0.31, -0.08), (0.31, -0.27), (0.12, -0.27))), 4326),
            new("past-edge", writer.Write(Ring((70000, -70000), (95000, -70000), (95000, -95000), (70000, -95000))), 3857),
            new("outside", writer.Write(Ring((500000, -500000), (510000, -500000), (510000, -510000))), 3857),
        ];
    }

    internal static ICrsRegistry SupportedCrsRegistry()
    {
        var registry = Substitute.For<ICrsRegistry>();
        registry.IsSridSupportedAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(true);
        return registry;
    }

    internal PostgresRasterMapRendererTests.FixtureConnectionProvider ConnectionProvider()
        => new(fixture.DataSource);

    internal PostgresRasterStore CreateStore(string schemaName)
        => new(ConnectionProvider(), NullLogger<PostgresRasterStore>.Instance, FixtureBypassDatabaseSchemaGuard.Instance, schemaName);

    internal async Task WithCopiesAsync(RasterSpec[] rasters, Func<StoredCopies, Task> test)
    {
        var schemaName = await CreateSchemaAsync();
        try
        {
            await test(await StoreAsync(schemaName, rasters));
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    internal async Task<bool> WholeCopyEqualsSourceAsync(StoredCopies copies)
    {
        var blocks = new RasterBlockSql(copies.SchemaName);
        await using var connection = await fixture.GetConnectionAsync(copies.SchemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT bool_and(
                ST_AsBinary({blocks.All("tiled")}) = ST_AsBinary({blocks.All("whole")})
                AND (SELECT count(*) FROM raster_blocks WHERE raster_data_id = whole.id) = 1
                AND (SELECT count(*) FROM raster_blocks WHERE raster_data_id = tiled.id) > 1)
            FROM unnest(@tiledIds, @wholeIds) AS pair(tiled_id, whole_id)
            JOIN raster_data tiled ON tiled.id = pair.tiled_id
            JOIN raster_data whole ON whole.id = pair.whole_id
            """;
        command.Parameters.AddWithValue("tiledIds", copies.Tiled);
        command.Parameters.AddWithValue("wholeIds", copies.Whole);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    internal async Task InsertZonesAsync(string schemaName, Aoi[] zones)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        foreach (var zone in zones)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO features (layer_id, geometry) VALUES (@layerId, ST_GeomFromWKB(@wkb, @srid))";
            command.Parameters.AddWithValue("layerId", ZonesLayer);
            command.Parameters.AddWithValue("wkb", zone.Wkb);
            command.Parameters.AddWithValue("srid", zone.Srid);
            await command.ExecuteNonQueryAsync();
        }
    }

    private async Task<string> CreateSchemaAsync()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(RasterBlockCopies));
        await fixture.CreateRasterDataTableAsync(schemaName);
        await fixture.ExecuteAsync(
            """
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
            CREATE TABLE features (
                objectid BIGSERIAL PRIMARY KEY,
                layer_id INTEGER NOT NULL,
                geometry geometry
            );
            """,
            schemaName);
        await CoreMigrationTestFixture.ApplyRasterLayerStatisticsAsync(fixture, schemaName);
        return schemaName;
    }

    // Stores each raster in the tiled layer, then again in the whole layer, keeping one
    // acquisition order so mosaic ordering and its id tiebreak agree between the copies.
    private async Task<StoredCopies> StoreAsync(string schemaName, RasterSpec[] rasters)
    {
        var tiled = new long[rasters.Length];
        var whole = new long[rasters.Length];
        for (var i = 0; i < rasters.Length; i++)
        {
            tiled[i] = await InsertRasterAsync(schemaName, new RasterRow(TiledLayer, rasters[i], i));
        }

        for (var i = 0; i < rasters.Length; i++)
        {
            whole[i] = await InsertRasterAsync(schemaName, new RasterRow(WholeLayer, rasters[i], i));
            await StoreAsOneBlockAsync(schemaName, whole[i]);
        }

        return new StoredCopies(schemaName, tiled, whole);
    }

    private async Task<long> InsertRasterAsync(string schemaName, RasterRow row)
    {
        var grid = row.Raster.Grid;
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT insert_raster_data(
                @layerId, @name,
                ST_SetValues(
                    ST_AddBand(ST_MakeEmptyRaster(@width, @height, @upperLeftX, @upperLeftY, @cell, -@cell, 0, 0, 3857),
                               '8BUI'::text, 0, NULL),
                    1, 1, 1, cells.grid),
                NULL, @acquired, FALSE, @acquired)
            FROM (
                SELECT array_agg(grid_row.cells ORDER BY grid_row.y) AS grid
                FROM (
                    SELECT y, array_agg(({row.Raster.Values})::double precision ORDER BY x) AS cells
                    FROM generate_series(1, @height) AS y, generate_series(1, @width) AS x
                    GROUP BY y
                ) AS grid_row
            ) AS cells
            """;
        command.Parameters.AddWithValue("layerId", row.LayerId);
        command.Parameters.AddWithValue("name", row.Raster.Name);
        command.Parameters.AddWithValue("width", grid.Size.Width);
        command.Parameters.AddWithValue("height", grid.Size.Height);
        command.Parameters.AddWithValue("upperLeftX", grid.UpperLeft.X);
        command.Parameters.AddWithValue("upperLeftY", grid.UpperLeft.Y);
        command.Parameters.AddWithValue("cell", grid.CellSize);
        command.Parameters.AddWithValue("acquired", new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(row.AcquisitionDay));
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task StoreAsOneBlockAsync(string schemaName, long rasterId)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH assembled AS MATERIALIZED (
                SELECT rd.id, {RasterBlockStorage.AssembleRasterSql("rd")} AS rast, rd.band_nodata
                FROM raster_data rd
                WHERE rd.id = @rasterId
            ),
            cleared AS (
                DELETE FROM raster_blocks WHERE raster_data_id = @rasterId
            )
            INSERT INTO raster_blocks (raster_data_id, overview_factor, rast, extent, band_nodata)
            SELECT a.id, 1, a.rast, ST_MakeEnvelope(-1e15, -1e15, 1e15, 1e15), a.band_nodata
            FROM assembled a;
            """;
        command.Parameters.AddWithValue("rasterId", rasterId);
        await command.ExecuteNonQueryAsync();
    }
}
