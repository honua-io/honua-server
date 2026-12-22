// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Raster;

// Batched point samples and exports that read native blocks.
public sealed partial class PostgresRasterStoreQueryTests
{
    [IntegrationTest]
    public async Task TrySampleSingleRasterAsync_NativePoints_PreservesOrderBandsAndCoverage()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            var rasterId = await InsertMultiBandRasterAsync(schemaName);
            var store = CreateStore(schemaName);
            // The right edge intersects the footprint but falls outside the last pixel.
            var points = new RasterSampleCoordinates(4326, [0.5, 9, 2, 0.5], [1.5, 9, 1.5, 1.5]);
            var batch = await store.TrySampleSingleRasterAsync(LayerId, points);

            batch.Should().NotBeNull();
            batch!.RasterId.Should().Be(rasterId);
            batch.Resolution.Should().Be(1);
            batch.BandValues.Should().HaveCount(4);
            batch.BandValues[1].Should().BeNull();
            foreach (var index in new[] { 0, 2, 3 })
            {
                var scalar = await store.IdentifyAsync(LayerId, rasterId, points.X[index], points.Y[index], points.Srid);
                batch.BandValues[index].Should().BeEquivalentTo(scalar.BandValues);
            }

            (await store.TrySampleSingleRasterAsync(LayerId, points with { Srid = 3857 })).Should().BeNull();
            await InsertQuadrantRasterAsync(schemaName);
            (await store.TrySampleSingleRasterAsync(LayerId, points)).Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task TrySampleSingleRasterAsync_SparseNativeBlocks_MatchesScalarAtSeamsGapsAndEdges()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            var rasterId = await InsertSparseSampleRasterAsync(schemaName);
            var store = CreateStore(schemaName);
            var points = new RasterSampleCoordinates(3857,
                [256, 519.5, 120, 0, 255.5, 256.5, 257, 256, 520, 30, 255.5, 256.00001, 255.99999, -1],
                [264, 0.5, 120, 520, 264.5, 263.5, 264, 264, 300, 0, 263.5, 263.5, 264.5, 42]);

            var batch = await store.TrySampleSingleRasterAsync(LayerId, points);

            batch.Should().NotBeNull();
            batch!.RasterId.Should().Be(rasterId);
            batch.Resolution.Should().Be(1);
            batch.BandValues.Should().HaveCount(points.X.Length);
            batch.BandValues[^1].Should().BeNull();
            for (var i = 0; i < points.X.Length - 1; i++)
            {
                var scalar = await store.IdentifyAsync(LayerId, rasterId, points.X[i], points.Y[i], points.Srid);
                batch.BandValues[i].Should().BeEquivalentTo(scalar.BandValues, "point {0} must match", i);
            }

            batch.BandValues[0]![1].Should().BeNull();
            batch.BandValues[0]![2].Should().Be(0d);
            batch.BandValues[2].Should().BeEquivalentTo(new Dictionary<int, object?> { [1] = null, [2] = null });
            batch.BandValues[6]![1].Should().Be(42d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task TrySampleSingleRasterAsync_DecimalGridAtPixelBoundary_MatchesScalarWindow()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT insert_raster_data(@layerId, 'decimal-grid', ST_SetValue(ST_SetValue(
                    ST_AddBand(ST_MakeEmptyRaster(512, 10, -123, 39, 0.0000144, -0.0000144, 0, 0, 4326),
                        '8BUI'::text, 7::float8, 255::float8),
                    1, 257, 1, 21::float8), 1, 258, 1, 33::float8))
                """;
            command.Parameters.AddWithValue("layerId", LayerId);
            var rasterId = (long)(await command.ExecuteScalarAsync())!;
            var store = CreateStore(schemaName);
            // Column 258 starts exactly one cell inside the second block. Moving the grid
            // origin to that block can round the same coordinate down to column 257.
            var points = new RasterSampleCoordinates(4326,
                [-122.9962992, -122.996292], [38.9999928, 38.9999928]);
            var batch = await store.TrySampleSingleRasterAsync(LayerId, points);

            batch.Should().NotBeNull();
            for (var i = 0; i < points.X.Length; i++)
            {
                var scalar = await store.IdentifyAsync(LayerId, rasterId, points.X[i], points.Y[i], points.Srid);
                batch!.BandValues[i].Should().BeEquivalentTo(scalar.BandValues, "point {0} must match", i);
            }
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task<long> InsertSparseSampleRasterAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT insert_raster_data(@layerId, 'sparse-samples', ST_SetValue(ST_SetValue(
                ST_AddBand(ST_AddBand(ST_MakeEmptyRaster(520, 520, 0, 520, 1, -1, 0, 0, 3857),
                    '8BUI'::text, 7::float8, 255::float8), '8BUI'::text, 0::float8, NULL::float8),
                1, 257, 257, 255::float8), 1, 258, 257, 42::float8))
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        var rasterId = (long)(await command.ExecuteScalarAsync())!;
        command.CommandText = """
            DELETE FROM raster_blocks WHERE raster_data_id = @id AND overview_factor = 1
                AND extent && ST_MakePoint(120, 120)
            """;
        command.Parameters.AddWithValue("id", rasterId);
        (await command.ExecuteNonQueryAsync()).Should().Be(1);
        return rasterId;
    }

    [IntegrationTheory]
    [InlineData(256, 256)]
    [InlineData(257, 256)]
    [InlineData(256, 257)]
    public async Task TrySampleSingleRasterAsync_SourceDimensions_OnlyLimitSinglePointRequests(int width, int height)
    {
        var singlePointEligible = width <= 256 && height <= 256;
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            var rasterId = await InsertImageServerProbeRasterAsync(schemaName, width, height);
            var store = CreateStore(schemaName);
            var points = new RasterSampleCoordinates(4326, [-122.984375], [38.984375]);

            var batch = await store.TrySampleSingleRasterAsync(LayerId, points);
            var scalar = await store.IdentifyAsync(LayerId, rasterId, points.X[0], points.Y[0], points.Srid);

            scalar.BandValues[1].Should().Be(7d);
            if (singlePointEligible)
            {
                batch.Should().NotBeNull();
                batch!.BandValues.Should().ContainSingle().Which.Should().BeEquivalentTo(scalar.BandValues);
            }
            else
            {
                batch.Should().BeNull();
            }

            var corners = new RasterSampleCoordinates(4326,
                [points.X[0], -123 + (width - 0.5) * 0.03125], [points.Y[0], 39 - (height - 0.5) * 0.03125]);
            var samples = await store.TrySampleSingleRasterAsync(LayerId, corners);
            samples.Should().NotBeNull();
            samples!.BandValues.Should().HaveCount(2);
            samples.BandValues.Should().AllSatisfy(values => values.Should().BeEquivalentTo(scalar.BandValues));
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task IdentifyAsync_WithSelectedBands_RendersOnlyThoseBandsInOrder()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await CreateRasterStatisticsTableAsync(schemaName);
            var rasterId = await InsertMultiBandRasterAsync(schemaName);
            var store = CreateStore(schemaName);
            var colormap = new RasterColormap
            {
                Entries = [new(10, 40, 60, 80, 255), new(20, 80, 90, 100, 255)]
            };
            var stretch = new RasterStretch { StretchType = RasterStretchType.MinMax };
            var reversed = new RasterIdentifyRendering(null, null, null) { Bands = [2, 1] };

            var selected = await store.IdentifyAsync(LayerId, rasterId, 0.5, 1.5, 4326, reversed);
            selected.BandValues.Should().BeEquivalentTo(new Dictionary<int, object?> { [1] = 20d, [2] = 10d });

            var colored = await store.IdentifyAsync(
                LayerId, rasterId, 0.5, 1.5, 4326, new RasterIdentifyRendering(null, colormap, null) { Bands = [2] });
            colored.BandValues.Should().BeEquivalentTo(
                new Dictionary<int, object?> { [1] = 80d, [2] = 90d, [3] = 100d, [4] = 255d });

            var stretched = await store.IdentifyAsync(
                LayerId, rasterId, 0.5, 1.5, 4326, new RasterIdentifyRendering(stretch, null, null) { Bands = [2] });
            stretched.BandValues.Should().ContainSingle();

            var outside = await store.IdentifyAsync(
                LayerId, rasterId, 9, 9, 4326, new RasterIdentifyRendering(null, null, null) { Bands = [2] });
            outside.BandValues.Should().BeEquivalentTo(new Dictionary<int, object?> { [1] = null });
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task IdentifyAsync_RenderedAndMissingWindows_ReportTheExpectedBands()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            var rasterId = await InsertMultiBandRasterAsync(schemaName);
            var store = CreateStore(schemaName);
            var colormap = new RasterColormap
            {
                Entries = [new(10, 40, 60, 80, 255), new(20, 80, 90, 100, 255)]
            };
            var rendering = new RasterIdentifyRendering(null, colormap, null);

            var raw = await store.IdentifyAsync(LayerId, rasterId, 0.5, 1.5, 4326);
            raw.BandValues.Should().BeEquivalentTo(new Dictionary<int, object?> { [1] = 10d, [2] = 20d });

            var rendered = await store.IdentifyAsync(LayerId, rasterId, 0.5, 1.5, 4326, rendering);
            rendered.BandValues.Should().BeEquivalentTo(
                new Dictionary<int, object?> { [1] = 40d, [2] = 60d, [3] = 80d, [4] = 255d });

            // The right edge meets the block footprint but lies outside its last pixel.
            var edge = await store.IdentifyAsync(LayerId, rasterId, 2, 1.5, 4326, rendering);
            edge.HasData.Should().BeFalse();
            edge.BandValues.Should().BeEquivalentTo(
                new Dictionary<int, object?> { [1] = null, [2] = null, [3] = null, [4] = null });

            // With no intersecting block, the source metadata supplies the original two bands.
            var outside = await store.IdentifyAsync(LayerId, rasterId, 9, 9, 4326, rendering);
            outside.HasData.Should().BeFalse();
            outside.BandValues.Should().BeEquivalentTo(new Dictionary<int, object?> { [1] = null, [2] = null });
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData(0.5)]   // The padded clip still includes a source cell.
    [InlineData(1.001)] // The block search finds the source but the padded clip misses it.
    [InlineData(2.0)]   // The outer boundary of the block search still touches the source.
    [InlineData(2.001)] // No block reaches the search window.
    public async Task ExportImageAsync_WithCoverClipExtentOutsideRaster_ReturnsRequestedNoDataGrid(double offsetInCells)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await InsertMultiBandRasterAsync(schemaName);
            var rasterId = await InsertQuadrantRasterAsync(schemaName);
            // The quadrant raster's east edge is 10 and its native cells are 5 degrees wide.
            var west = 10 + offsetInCells * 5;
            var east = west + 10;
            var query = CreateCoverClipQuery(west, 0, east, 10, width: 32, height: 32);
            var store = CreateStore(schemaName);

            var result = await store.ExportImageAsync(LayerId, rasterId, query);

            result.Srid.Should().Be(4326);
            result.BandCount.Should().Be(1);
            result.Data.Should().NotBeEmpty();
            var probe = await ProbeExportedRasterAsync(schemaName, result.Data, 4326);
            probe.Width.Should().Be(32);
            probe.Height.Should().Be(32);
            probe.XMin.Should().BeApproximately(west, 1e-9);
            probe.XMax.Should().BeApproximately(east, 1e-9);
            probe.YMin.Should().BeApproximately(0, 1e-9);
            probe.YMax.Should().BeApproximately(10, 1e-9);
            probe.NoData.Should().Be(255);
            probe.ValidPixels.Should().Be(0);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData(255, 4, 3)] // Cross a 256-cell block seam with one source NoData cell.
    [InlineData(518, 4, 2)] // The frame extends by two cells past the coverage.
    [InlineData(522, 4, 0)] // Its two-cell search halo just touches the coverage.
    public async Task ExportImageAsync_NativeFramedTiff_PreservesValuesAndMaskAcrossEdges(int west, int width, int valid)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT insert_raster_data(
                    @layerId, 'native-seam', ST_SetValue(ST_SetValue(
                    ST_AddBand(ST_MakeEmptyRaster(520, 1, 0, 1, 1, -1, 0, 0, 4326),
                               '16BUI'::text, 7::float8, 65535::float8),
                    1, 257, 1, 65535::float8), 1, 258, 1, 0::float8), NULL, NOW(), FALSE, NOW())
                """;
            command.Parameters.AddWithValue("layerId", LayerId);
            var rasterId = (long)(await command.ExecuteScalarAsync())!;
            var query = CreateCoverClipQuery(west, 0, west + width, 1, width, 1);
            var result = await CreateStore(schemaName).ExportImageAsync(LayerId, rasterId, query);
            var cells = Enumerable.Range(west, width).Select(x => (x + 0.5, 0.5)).ToArray();
            var probe = await ProbeExportedRasterAsync(schemaName, result.Data, 4326, cells);
            probe.ValidPixels.Should().Be(valid);
            probe.NoData.Should().Be(65535);
            probe.Width.Should().Be(width);
            probe.Height.Should().Be(1);
            probe.Values.Should().Equal(cells.Select(cell => cell.Item1 switch
            {
                >= 520 or 256.5 => (double?)null,
                257.5 => 0,
                _ => 7,
            }));
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportImageAsync_WithCoverClipExtentAndNoSourceBands_ReturnsEmptyPayload()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT insert_raster_data(
                    @layerId, 'no-bands', ST_MakeEmptyRaster(2, 2, 0, 10, 5, -5, 0, 0, 4326),
                    NULL, NOW(), FALSE, NOW())
                """;
            command.Parameters.AddWithValue("layerId", LayerId);
            var noBandsId = (long)(await command.ExecuteScalarAsync())!;
            var store = CreateStore(schemaName);
            var query = CreateCoverClipQuery(20, 0, 30, 10, width: 32, height: 32);

            foreach (var id in new[] { noBandsId, long.MaxValue })
            {
                var result = await store.ExportImageAsync(LayerId, id, query);
                result.Data.Should().BeEmpty();
            }
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }
}
