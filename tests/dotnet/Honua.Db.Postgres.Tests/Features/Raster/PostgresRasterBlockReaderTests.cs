// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using static Honua.Db.Postgres.Tests.Features.Raster.RasterBlockCopies;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[Collection("Database")]
public sealed class PostgresRasterBlockReaderTests(PostgresFixture fixture)
{
    private readonly RasterBlockCopies _copies = new(fixture);

    [IntegrationTest]
    public Task WholeCopy_ReadsTheSourceRaster()
        => _copies.WithCopiesAsync([SingleRaster], async copies =>
            (await _copies.WholeCopyEqualsSourceAsync(copies)).Should().BeTrue());

    [IntegrationTest]
    public Task ClippedStatisticsAndHistograms_MatchTheWholeRaster()
        => _copies.WithCopiesAsync([SingleRaster], async copies =>
        {
            var store = _copies.CreateStore(copies.SchemaName);
            foreach (var aoi in Aois())
            {
                var tiledStatistics = await store.GetClippedStatisticsAsync(TiledLayer, copies.Tiled[0], aoi.Wkb, aoi.Srid);
                var wholeStatistics = await store.GetClippedStatisticsAsync(WholeLayer, copies.Whole[0], aoi.Wkb, aoi.Srid);
                tiledStatistics.Should().BeEquivalentTo(wholeStatistics, options => options.WithStrictOrdering(), aoi.Name);

                var tiledHistograms = await store.GetClippedHistogramsAsync(TiledLayer, copies.Tiled[0], aoi.Wkb, aoi.Srid);
                var wholeHistograms = await store.GetClippedHistogramsAsync(WholeLayer, copies.Whole[0], aoi.Wkb, aoi.Srid);
                tiledHistograms.Should().BeEquivalentTo(wholeHistograms, options => options.WithStrictOrdering(), aoi.Name);
            }
        });

    [IntegrationTest]
    public Task ClippedExport_MatchesTheWholeRaster()
        => _copies.WithCopiesAsync([SingleRaster], async copies =>
        {
            var store = _copies.CreateStore(copies.SchemaName);
            foreach (var aoi in Aois())
            {
                var query = new RasterQuery
                {
                    OutputFormat = RasterFormat.TIFF,
                    ClipRegion = new RasterClipRegion { Geometry = aoi.Wkb, Srid = aoi.Srid }
                };
                var tiledExport = await store.ExportImageAsync(TiledLayer, copies.Tiled[0], query);
                if (aoi.Name == "outside")
                {
                    tiledExport.Data.Should().BeEmpty("a clip that misses the raster reads no blocks");
                    continue;
                }

                var wholeExport = await store.ExportImageAsync(WholeLayer, copies.Whole[0], query);
                tiledExport.Data.Should().Equal(wholeExport.Data, aoi.Name);
            }
        });

    [IntegrationTest]
    public Task ZonalStatistics_MatchTheWholeRaster()
        => _copies.WithCopiesAsync([SingleRaster], async copies =>
        {
            await _copies.InsertZonesAsync(copies.SchemaName, Aois());
            var store = _copies.CreateStore(copies.SchemaName);
            string[] statistics = ["count", "sum", "mean", "min", "max", "stddev"];

            var tiled = await store.ComputeZonalStatisticsAsync(TiledLayer, copies.Tiled[0], ZonesLayer, 1, statistics);
            var whole = await store.ComputeZonalStatisticsAsync(WholeLayer, copies.Whole[0], ZonesLayer, 1, statistics);

            tiled.Should().HaveCount(Aois().Length);
            tiled.Should().BeEquivalentTo(whole, options => options.WithStrictOrdering());
        });

    [IntegrationTest]
    public Task MapRender_MatchesTheWholeRaster()
        => _copies.WithCopiesAsync([SingleRaster], async copies =>
        {
            var renderer = new PostgresRasterMapRenderer(
                _copies.ConnectionProvider(), NullLogger<PostgresRasterMapRenderer>.Instance, copies.SchemaName);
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
        });

    [IntegrationTest]
    public Task TerrainTiles_MatchTheWholeRaster()
        => _copies.WithCopiesAsync([SingleRaster], async copies =>
        {
            var terrain = new PostgresTerrainTileService(
                _copies.ConnectionProvider(),
                SupportedCrsRegistry(),
                _copies.CreateStore(copies.SchemaName),
                NullLogger<PostgresTerrainTileService>.Instance,
                copies.SchemaName);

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
        });

    [IntegrationTest]
    public async Task ElevationProfiles_MatchTheWholeRasters()
    {
        await AssertProfilesMatchAsync([SingleRaster], new LineString([new Coordinate(0.05, -0.05), new Coordinate(0.6, -0.4)]));
        await AssertProfilesMatchAsync([WestRaster, EastRaster], new LineString([new Coordinate(-0.15, -0.02), new Coordinate(0.35, -0.33)]));
    }

    private Task AssertProfilesMatchAsync(RasterSpec[] rasters, LineString line)
        => _copies.WithCopiesAsync(rasters, async copies =>
        {
            var elevation = new PostgresElevationService(
                _copies.ConnectionProvider(),
                SupportedCrsRegistry(),
                _copies.CreateStore(copies.SchemaName),
                NullLogger<PostgresElevationService>.Instance,
                copies.SchemaName);
            var lineWkb = new WKBWriter().Write(line);
            var options = new ProfileSamplingOptions { SampleCount = 300, DefaultSampleCount = 100, MaxSampleCount = 1000 };

            foreach (var mergeStrategy in new[] { RasterMergeStrategy.Newest, RasterMergeStrategy.Max })
            {
                var tiled = await elevation.QueryProfileAsync(TiledLayer, lineWkb, 4326, options, mergeStrategy);
                var whole = await elevation.QueryProfileAsync(WholeLayer, lineWkb, 4326, options, mergeStrategy);

                tiled.IsAllNoData.Should().BeFalse();
                tiled.Samples.Should().Equal(whole.Samples, $"{mergeStrategy} over {rasters.Length} rasters");
            }
        });
}
