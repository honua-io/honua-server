// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Raster;

// Every raster is stored twice. The tiled copy keeps the 256x256 blocks the write trigger makes.
// The whole copy holds one native block, the whole raster, with an extent that meets every window,
// so a reader given it sees exactly the raster it read before block storage. Each reader must
// return byte-identical results for both copies.
[Collection("Database")]
public sealed class PostgresRasterBlockReaderTests(PostgresFixture fixture)
{
    private const int TiledLayer = 9081;
    private const int WholeLayer = 9082;
    private const int ZonesLayer = 9083;
    private const string Checker = "((x * 7 + y * 13) % 256)";
    private const string Diagonal = "((x * 3 + y * 5) % 251)";

    // 1024 x 1024 cells of 80 m from the EPSG:3857 origin: sixteen native blocks of 20 480 m.
    private static readonly RasterSpec Single = new("single", new RasterGrid(1024, 1024, 0, 0, 80), Checker);

    // West and East share their north edge. Around any point where they overlap, both read the
    // block spanning x 0..20 480, so only their whole bounds tell Northwest which one wins.
    private static readonly RasterSpec West = new("west", new RasterGrid(512, 512, -20480, 0, 80), Diagonal);
    private static readonly RasterSpec East = new("east", new RasterGrid(512, 512, 0, 0, 80), Checker);

    // A finer grid on another origin: the mosaic reference grid is its origin and cell size, even
    // for points it does not cover.
    private static readonly RasterSpec Fine = new("fine", new RasterGrid(200, 200, 30020, -30010, 40), Checker);

    private static readonly (double X, double Y)[] IdentifyPoints =
    [
        (10000, -10000), (5000, -3000), (20470, -20490), (19000, -19000),
        (34000, -34000), (30030, -30020), (-15000, -20000), (60000, -60000)
    ];

    private static readonly RasterMosaicOrdering[] Orderings =
        [RasterMosaicOrdering.Northwest, RasterMosaicOrdering.AcquisitionNewest];

    [IntegrationTest]
    public async Task WholeCopy_ReadsTheSourceRaster()
    {
        var schemaName = await CreateSchemaAsync();
        try
        {
            var rasters = await StoreAsync(schemaName, [Single]);

            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT bool_and(ST_AsBinary({new RasterBlockSql(schemaName).All("rd")}) = ST_AsBinary(rd.raster))
                FROM raster_data rd
                WHERE rd.id = ANY(@ids)
                """;
            command.Parameters.AddWithValue("ids", new[] { rasters.Tiled[0], rasters.Whole[0] });
            ((bool)(await command.ExecuteScalarAsync())!).Should().BeTrue();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ClippedStatisticsAndHistograms_MatchTheWholeRaster()
    {
        var schemaName = await CreateSchemaAsync();
        try
        {
            var rasters = await StoreAsync(schemaName, [Single]);
            var store = CreateStore(schemaName);

            foreach (var aoi in Aois())
            {
                var tiledStatistics = await store.GetClippedStatisticsAsync(TiledLayer, rasters.Tiled[0], aoi.Wkb, aoi.Srid);
                var wholeStatistics = await store.GetClippedStatisticsAsync(WholeLayer, rasters.Whole[0], aoi.Wkb, aoi.Srid);
                tiledStatistics.Should().BeEquivalentTo(wholeStatistics, options => options.WithStrictOrdering(), aoi.Name);

                var tiledHistograms = await store.GetClippedHistogramsAsync(TiledLayer, rasters.Tiled[0], aoi.Wkb, aoi.Srid);
                var wholeHistograms = await store.GetClippedHistogramsAsync(WholeLayer, rasters.Whole[0], aoi.Wkb, aoi.Srid);
                tiledHistograms.Should().BeEquivalentTo(wholeHistograms, options => options.WithStrictOrdering(), aoi.Name);
            }
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ZonalStatistics_MatchTheWholeRaster()
    {
        var schemaName = await CreateSchemaAsync();
        try
        {
            var rasters = await StoreAsync(schemaName, [Single]);
            await InsertZonesAsync(schemaName, Aois());
            var store = CreateStore(schemaName);
            string[] statistics = ["count", "sum", "mean", "min", "max", "stddev"];

            var tiled = await store.ComputeZonalStatisticsAsync(TiledLayer, rasters.Tiled[0], ZonesLayer, 1, statistics);
            var whole = await store.ComputeZonalStatisticsAsync(WholeLayer, rasters.Whole[0], ZonesLayer, 1, statistics);

            tiled.Should().HaveCount(Aois().Length);
            tiled.Should().BeEquivalentTo(whole, options => options.WithStrictOrdering());
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task MapRender_MatchesTheWholeRaster()
    {
        var schemaName = await CreateSchemaAsync();
        try
        {
            await StoreAsync(schemaName, [Single]);
            var renderer = new PostgresRasterMapRenderer(
                new PostgresRasterMapRendererTests.FixtureConnectionProvider(fixture.DataSource),
                NullLogger<PostgresRasterMapRenderer>.Instance,
                schemaName);
            MapRenderRequest[] requests =
            [
                new() { BoundingBox = [15000, -45000, 52000, -12000], Width = 120, Height = 100, Crs = 3857, BoundingBoxCrs = 3857, Format = RasterFormat.TIFF },
                new() { BoundingBox = [0.05, -0.5, 0.42, -0.1], Width = 90, Height = 110, Crs = 4326, BoundingBoxCrs = 4326, Format = RasterFormat.TIFF },
                new() { BoundingBox = [70000, -90000, 95000, -70000], Width = 64, Height = 64, Crs = 3857, BoundingBoxCrs = 3857, Format = RasterFormat.TIFF },
            ];

            foreach (var request in requests)
            {
                var tiled = await renderer.RenderCollectionMapAsync(TiledLayer, request);
                var whole = await renderer.RenderCollectionMapAsync(WholeLayer, request);

                tiled.Data.Should().NotBeEmpty();
                tiled.Data.Should().Equal(whole.Data, $"bbox {string.Join(',', request.BoundingBox)} reads the blocks it meets");
                tiled.Extent.Should().Be(whole.Extent);
            }
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task TerrainTiles_MatchTheWholeRaster()
    {
        var schemaName = await CreateSchemaAsync();
        try
        {
            await StoreAsync(schemaName, [Single]);
            var terrain = new PostgresTerrainTileService(
                new PostgresRasterMapRendererTests.FixtureConnectionProvider(fixture.DataSource),
                SupportedCrsRegistry(),
                CreateStore(schemaName),
                NullLogger<PostgresTerrainTileService>.Instance,
                schemaName);

            foreach (var (x, y) in new[] { (2050, 2050), (2049, 2052), (2056, 2049) })
            {
                var tiled = await terrain.GetTerrainRgbTileAsync(new TerrainTileRequest { LayerId = TiledLayer, Z = 12, X = x, Y = y });
                var whole = await terrain.GetTerrainRgbTileAsync(new TerrainTileRequest { LayerId = WholeLayer, Z = 12, X = x, Y = y });

                tiled.IsAllNoData.Should().BeFalse();
                tiled.Data.Should().Equal(whole.Data, $"terrain tile 12/{x}/{y}");
            }

            foreach (var (x, y) in new[] { (1024, 510), (1025, 511) })
            {
                var tiled = await terrain.GetGeographicElevationGridAsync(new TerrainGeographicGridRequest { LayerId = TiledLayer, Z = 10, X = x, Y = y });
                var whole = await terrain.GetGeographicElevationGridAsync(new TerrainGeographicGridRequest { LayerId = WholeLayer, Z = 10, X = x, Y = y });

                tiled.IsAllNoData.Should().BeFalse();
                tiled.Elevations.Should().Equal(whole.Elevations, $"geographic grid 10/{x}/{y}");
            }
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ElevationProfile_MatchesTheWholeMosaic()
    {
        var schemaName = await CreateSchemaAsync();
        try
        {
            await StoreAsync(schemaName, [West, East]);
            var elevation = new PostgresElevationService(
                new PostgresRasterMapRendererTests.FixtureConnectionProvider(fixture.DataSource),
                SupportedCrsRegistry(),
                CreateStore(schemaName),
                NullLogger<PostgresElevationService>.Instance,
                schemaName);
            var line = new WKBWriter().Write(new LineString([new Coordinate(-0.15, -0.02), new Coordinate(0.35, -0.33)]));
            var options = new ProfileSamplingOptions { SampleCount = 300, DefaultSampleCount = 100, MaxSampleCount = 1000 };

            foreach (var mergeStrategy in new[] { RasterMergeStrategy.Newest, RasterMergeStrategy.Max })
            {
                var tiled = await elevation.QueryProfileAsync(TiledLayer, line, 4326, options, mergeStrategy);
                var whole = await elevation.QueryProfileAsync(WholeLayer, line, 4326, options, mergeStrategy);

                tiled.IsAllNoData.Should().BeFalse();
                tiled.Samples.Should().Equal(whole.Samples, mergeStrategy.ToString());
            }
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task MosaicIdentify_MatchesWholeRasters()
    {
        var schemaName = await CreateSchemaAsync();
        try
        {
            var aligned = await StoreAsync(schemaName, [West, East]);
            var misaligned = await StoreAsync(schemaName, [Fine, West, East]);
            var store = CreateStore(schemaName);

            foreach (var rasters in new[] { aligned, misaligned })
            {
                foreach (var mosaic in MosaicCases())
                {
                    foreach (var (x, y) in IdentifyPoints)
                    {
                        var tiled = await store.IdentifyMosaicAsync(
                            TiledLayer, rasters.Tiled, mosaic.MergeStrategy, x, y, 3857, ordering: mosaic.Ordering);
                        var whole = await store.IdentifyMosaicAsync(
                            WholeLayer, rasters.Whole, mosaic.MergeStrategy, x, y, 3857, ordering: mosaic.Ordering);

                        var because = $"{mosaic} at ({x}, {y}) over {rasters.Tiled.Length} rasters";
                        tiled.BandValues.Should().Equal(whole.BandValues, because);
                        tiled.HasData.Should().Be(whole.HasData, because);
                        tiled.ContributingRasterIds.Select(rasters.WholeIdOf).Should().Equal(whole.ContributingRasterIds, because);
                    }
                }
            }
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task NorthwestIdentify_KeepsTheWesternSceneWhenWindowsShareBounds()
    {
        var schemaName = await CreateSchemaAsync();
        try
        {
            var rasters = await StoreAsync(schemaName, [West, East]);

            var pixel = await CreateStore(schemaName).IdentifyMosaicAsync(
                TiledLayer, rasters.Tiled, RasterMergeStrategy.Newest, 10000, -10000, 3857,
                ordering: RasterMosaicOrdering.Northwest);

            pixel.ContributingRasterIds.Should().Equal([rasters.Tiled[0]], "West reaches further west than East");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ClippedMosaicExportAndStatistics_MatchWholeRasters()
    {
        var schemaName = await CreateSchemaAsync();
        try
        {
            var rasters = await StoreAsync(schemaName, [Fine, West, East]);
            var store = CreateStore(schemaName);
            var aois = Aois().Where(static aoi => aoi.Srid == 3857).ToArray();

            foreach (var aoi in aois)
            {
                // Clipping every source raster away used to fail inside PostGIS; it is now an empty result.
                var meetsMosaic = aoi.Name is "triangle" or "straddle";
                foreach (var mosaic in MosaicCases().Where(_ => meetsMosaic))
                {
                    foreach (var coverClipExtent in new[] { false, true })
                    {
                        var query = new RasterQuery
                        {
                            OutputFormat = RasterFormat.TIFF,
                            ClipRegion = new RasterClipRegion { Geometry = aoi.Wkb, Srid = aoi.Srid },
                            CoverClipExtent = coverClipExtent,
                            OutputWidth = coverClipExtent ? 96 : null,
                            OutputHeight = coverClipExtent ? 80 : null
                        };
                        var because = $"{aoi.Name} {mosaic} cover={coverClipExtent}";
                        var whole = await ExportOrErrorAsync(() => store.ExportMosaicAsync(WholeLayer, rasters.Whole, mosaic.MergeStrategy, query, mosaic.Ordering));
                        var tiled = await ExportOrErrorAsync(() => store.ExportMosaicAsync(TiledLayer, rasters.Tiled, mosaic.MergeStrategy, query, mosaic.Ordering));

                        tiled.Should().Be(whole, because);
                    }
                }

                if (!meetsMosaic)
                {
                    var empty = await store.ExportMosaicAsync(
                        TiledLayer, rasters.Tiled, RasterMergeStrategy.Newest,
                        new RasterQuery { OutputFormat = RasterFormat.TIFF, ClipRegion = new RasterClipRegion { Geometry = aoi.Wkb, Srid = aoi.Srid } });
                    empty.Data.Should().BeEmpty(aoi.Name);
                    (await store.GetClippedMosaicStatisticsAsync(TiledLayer, rasters.Tiled, RasterMergeStrategy.Newest, aoi.Wkb, aoi.Srid))
                        .Should().BeEmpty(aoi.Name);
                    continue;
                }

                var tiledStatistics = await store.GetClippedMosaicStatisticsAsync(
                    TiledLayer, rasters.Tiled, RasterMergeStrategy.Newest, aoi.Wkb, aoi.Srid);
                var wholeStatistics = await store.GetClippedMosaicStatisticsAsync(
                    WholeLayer, rasters.Whole, RasterMergeStrategy.Newest, aoi.Wkb, aoi.Srid);
                tiledStatistics.Should().BeEquivalentTo(wholeStatistics, options => options.WithStrictOrdering(), aoi.Name);

                var tiledVectors = await store.ReadClippedBandVectorsAsync(
                    TiledLayer, rasters.Tiled, RasterMergeStrategy.Newest, aoi.Wkb, aoi.Srid, bands: null, maxPixels: 4_000_000);
                var wholeVectors = await store.ReadClippedBandVectorsAsync(
                    WholeLayer, rasters.Whole, RasterMergeStrategy.Newest, aoi.Wkb, aoi.Srid, bands: null, maxPixels: 4_000_000);
                tiledVectors.Should().BeEquivalentTo(wholeVectors, aoi.Name);
            }
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    // An export's bytes, or the database error it raised, so a failing case names itself.
    private static async Task<string> ExportOrErrorAsync(Func<Task<RasterResult>> export)
    {
        try
        {
            return Convert.ToHexString((await export()).Data);
        }
        catch (Npgsql.PostgresException exception)
        {
            return $"error {exception.SqlState}: {exception.MessageText}";
        }
    }

    private sealed record RasterGrid(int Width, int Height, double UpperLeftX, double UpperLeftY, double CellSize);

    private sealed record RasterSpec(string Name, RasterGrid Grid, string Values);

    private sealed record Aoi(string Name, byte[] Wkb, int Srid);

    private sealed record MosaicCase(RasterMergeStrategy MergeStrategy, RasterMosaicOrdering Ordering);

    private sealed record StoredRasters(long[] Tiled, long[] Whole)
    {
        public long WholeIdOf(long tiledId) => Whole[Array.IndexOf(Tiled, tiledId)];
    }

    private static IEnumerable<MosaicCase> MosaicCases()
        => Orderings.Select(static ordering => new MosaicCase(RasterMergeStrategy.Newest, ordering))
            .Append(new MosaicCase(RasterMergeStrategy.Oldest, RasterMosaicOrdering.Northwest))
            .Append(new MosaicCase(RasterMergeStrategy.Max, RasterMosaicOrdering.AcquisitionNewest));

    // Areas crossing block edges, one in another CRS, one past the raster edge, one far outside it.
    private static Aoi[] Aois()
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

    private static ICrsRegistry SupportedCrsRegistry()
    {
        var registry = Substitute.For<ICrsRegistry>();
        registry.IsSridSupportedAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(true);
        return registry;
    }

    private PostgresRasterStore CreateStore(string schemaName)
        => new(
            new PostgresRasterMapRendererTests.FixtureConnectionProvider(fixture.DataSource),
            NullLogger<PostgresRasterStore>.Instance,
            FixtureBypassDatabaseSchemaGuard.Instance,
            schemaName);

    private async Task<string> CreateSchemaAsync()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterBlockReaderTests));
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
    private async Task<StoredRasters> StoreAsync(string schemaName, RasterSpec[] rasters)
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

        return new StoredRasters(tiled, whole);
    }

    private sealed record RasterRow(int LayerId, RasterSpec Raster, int AcquisitionDay);

    private async Task<long> InsertRasterAsync(string schemaName, RasterRow row)
    {
        var grid = row.Raster.Grid;
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO raster_data (layer_id, name, raster, acquisition_date, created_at)
            SELECT @layerId, @name,
                   ST_SetValues(
                       ST_AddBand(ST_MakeEmptyRaster(@width, @height, @upperLeftX, @upperLeftY, @cell, -@cell, 0, 0, 3857),
                                  '8BUI'::text, 0, NULL),
                       1, 1, 1, cells.grid),
                   @acquired, @acquired
            FROM (
                SELECT array_agg(grid_row.cells ORDER BY grid_row.y) AS grid
                FROM (
                    SELECT y, array_agg(({row.Raster.Values})::double precision ORDER BY x) AS cells
                    FROM generate_series(1, @height) AS y, generate_series(1, @width) AS x
                    GROUP BY y
                ) AS grid_row
            ) AS cells
            RETURNING id
            """;
        command.Parameters.AddWithValue("layerId", row.LayerId);
        command.Parameters.AddWithValue("name", row.Raster.Name);
        command.Parameters.AddWithValue("width", grid.Width);
        command.Parameters.AddWithValue("height", grid.Height);
        command.Parameters.AddWithValue("upperLeftX", grid.UpperLeftX);
        command.Parameters.AddWithValue("upperLeftY", grid.UpperLeftY);
        command.Parameters.AddWithValue("cell", grid.CellSize);
        command.Parameters.AddWithValue("acquired", new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(row.AcquisitionDay));
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task StoreAsOneBlockAsync(string schemaName, long rasterId)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM raster_blocks WHERE raster_data_id = @rasterId;
            INSERT INTO raster_blocks (raster_data_id, overview_factor, rast, extent, band_nodata)
            SELECT rd.id, 1, rd.raster, ST_MakeEnvelope(-1e15, -1e15, 1e15, 1e15),
                   ARRAY(SELECT ST_BandNoDataValue(rd.raster, band) FROM generate_series(1, ST_NumBands(rd.raster)) AS band ORDER BY band)
            FROM raster_data rd
            WHERE rd.id = @rasterId;
            """;
        command.Parameters.AddWithValue("rasterId", rasterId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task InsertZonesAsync(string schemaName, Aoi[] zones)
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
}
