// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[Collection("Database")]
public sealed class PostgresRasterNativeBlockWindowTests(PostgresFixture fixture)
{
    private const int LayerId = 9004;
    private const double West = 100;
    private const double North = 50;
    private const double Cell = 0.5;

    [IntegrationTheory]
    [InlineData(250, 250, new[] { 12, 10 })] // Crosses both 256-cell block seams and the source NoData cell.
    [InlineData(510, 290, new[] { 20, 20 })] // Extends past the south-east corner.
    [InlineData(-5, -5, new[] { 10, 10 })] // Extends past the north-west corner.
    [InlineData(0, 0, new[] { 520, 300 })] // The whole coverage.
    public Task TryReadCanvasAsync_NativeAlignedWindow_MatchesGeneralExport(int column, int row, int[] size)
        => AssertMatchesGeneralExportAsync(CreateQuery(NativeWindow(column, row, size), 4326));

    [IntegrationTheory]
    [InlineData(new[] { 250.25, 250.25, 12, 10 }, 12, 10)] // Native cell size, a quarter cell off the stored grid.
    [InlineData(new[] { 200.0, 200, 100, 100 }, 256, 256)] // Enlarges 2.56 times across both block seams.
    [InlineData(new[] { 230.0, 230, 50, 40 }, 256, 256)] // Enlarges by different factors on each axis.
    [InlineData(new[] { 100.0, 50, 330, 231 }, 100, 70)] // Reduces 3.3 times.
    [InlineData(new[] { 480.0, 280, 100, 50 }, 256, 128)] // Enlarges past the south-east corner.
    [InlineData(new[] { -10.5, -10.5, 50, 50 }, 128, 128)] // Enlarges past the north-west corner.
    public Task TryReadCanvasAsync_ResampledWindow_MatchesGeneralExport(double[] sourceCells, int columns, int rows)
        => AssertMatchesGeneralExportAsync(CreateQuery(new Window(SourceBox(sourceCells), columns, rows), 4326));

    private async Task AssertMatchesGeneralExportAsync(RasterQuery query)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterNativeBlockWindowTests));
        try
        {
            var rasterId = await InsertPatternRasterAsync(schemaName, 4326);

            var copied = await TryCopyAsync(schemaName, rasterId, query);
            var general = await CreateStore(schemaName).ExportImageAsync(
                LayerId, rasterId, query with { TiffCompression = TiffCompression.LZW });
            var served = await CreateStore(schemaName).ExportImageAsync(LayerId, rasterId, query);

            copied.Should().NotBeNull();
            served.Data.Should().Equal(copied!.Value.Data);
            (copied.Value.Width, copied.Value.Height, copied.Value.Srid, copied.Value.BandCount, copied.Value.ContentType)
                .Should().Be((general.Width, general.Height, general.Srid, general.BandCount, general.ContentType));
            copied.Value.Extent!.Value.XMin.Should().BeApproximately(general.Extent!.Value.XMin, 1e-9);
            copied.Value.Extent!.Value.YMax.Should().BeApproximately(general.Extent!.Value.YMax, 1e-9);
            (await DescribeDifferenceAsync(schemaName, copied.Value.Data, general.Data)).Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task TryReadCanvasAsync_ProjectedCoverage_WritesProjectedCrs()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterNativeBlockWindowTests));
        try
        {
            var rasterId = await InsertPatternRasterAsync(schemaName, 3857);

            var copied = await TryCopyAsync(schemaName, rasterId, CreateQuery(NativeWindow(250, 250, [12, 10]), 3857));

            copied.Should().NotBeNull();
            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT ST_SRID(ST_FromGDALRaster(@data))";
            command.Parameters.AddWithValue("data", copied!.Value.Data);
            (await command.ExecuteScalarAsync()).Should().Be(3857);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData(0.5, 1.0)] // Output centres on source cell edges at the native size.
    [InlineData(0.0, 2.0)] // Output centres on source cell edges at twice the cell size.
    [InlineData(0.0, 400.0)] // More source cells than one request may read.
    public async Task TryReadCanvasAsync_WindowTheSamplerCannotServe_Declines(double shift, double scale)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterNativeBlockWindowTests));
        try
        {
            var rasterId = await InsertPatternRasterAsync(schemaName, 4326);
            var query = CreateQuery(new Window(SourceBox([250 + shift, 250, 12 * scale, 10 * scale]), 12, 10), 4326);

            (await TryCopyAsync(schemaName, rasterId, query)).Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData(new[] { 256.0, 256.0, 1.0, 1.0 }, 0, 0)] // NoData.
    [InlineData(new[] { 257.0, 256.0, 1.0, 1.0 }, 0, 255)] // Valid minimum.
    [InlineData(new[] { 256.95, 256.0, 0.1, 1.0 }, 0, 255)] // Decimal resolution, centred on the NoData/valid edge.
    [InlineData(new[] { 257.0, 255.75, 1.0, 0.25 }, 131, 255)] // 5/8 of 35343 and 3/8 of zero across a block seam.
    [InlineData(new[] { 257.0, 256.0, 0.25, 1.0 }, 0, 255)] // Ignore the NoData neighbour.
    [InlineData(new[] { 256.75, 256.0, 0.25, 1.0 }, 0, 0)] // The centre itself is NoData.
    [InlineData(new[] { 254.0, 254.0, 2.0, 2.0 }, 209, 255)] // Four-cell average.
    [InlineData(new[] { -1.0, -1.0, 1.5, 1.5 }, 0, 0)] // Outside the coverage.
    [InlineData(new[] { 0.0, 0.0, 0.25, 0.25 }, 1, 255)] // Inside the coverage.
    public async Task TryReadCanvasAsync_BilinearGrayPng_PreservesValidityAndSourceRange(double[] sourceCells, int gray, int alpha)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterNativeBlockWindowTests));
        try
        {
            const double cell = 0.05;
            var rasterId = await InsertPatternRasterAsync(schemaName, 4326, cell);
            await InsertRangeAsync(schemaName, rasterId);
            var query = CreateQuery(new Window(SourceBox(sourceCells, cell), 1, 1), 4326) with
            {
                OutputFormat = RasterFormat.PNG,
                OutputSrid = 4326,
                ResamplingAlgorithm = ResamplingAlgorithm.Bilinear,
            };

            var copied = await TryCopyAsync(schemaName, rasterId, query);
            copied.Should().NotBeNull();
            var served = await CreateStore(schemaName).ExportImageAsync(LayerId, rasterId, query);
            served.Data.Should().Equal(copied!.Value.Data);
            (served.Width, served.Height, served.Srid, served.ContentType).Should().Be((1, 1, 4326, "image/png"));
            await AssertGrayAlphaAsync(schemaName, served.Data, (gray, alpha));
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData(RasterFormat.PNG, ResamplingAlgorithm.Bilinear)]
    [InlineData(RasterFormat.TIFF, ResamplingAlgorithm.NearestNeighbor)]
    public async Task ExportImageAsync_CancelledAtConnectionRelease_StopsBeforeNativeEncoding(
        RasterFormat format, ResamplingAlgorithm resampling)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterNativeBlockWindowTests));
        try
        {
            var rasterId = await InsertPatternRasterAsync(schemaName, 4326);
            await InsertRangeAsync(schemaName, rasterId);
            var query = CreateQuery(NativeWindow(250, 250, [12, 10]), 4326) with
            {
                OutputFormat = format,
                ResamplingAlgorithm = resampling,
            };
            using var cancellation = new CancellationTokenSource();
            var store = CreateStore(schemaName, cancellation.Cancel);

            var export = () => store.ExportImageAsync(LayerId, rasterId, query, cancellation.Token);

            var failure = await export.Should().ThrowAsync<OperationCanceledException>();
            failure.Which.CancellationToken.Should().Be(cancellation.Token);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task InsertRangeAsync(string schemaName, long rasterId)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS raster_statistics (
                raster_data_id BIGINT, band_number INTEGER, min_value FLOAT8, max_value FLOAT8,
                UNIQUE (raster_data_id, band_number));
            INSERT INTO raster_statistics (raster_data_id, band_number, min_value, max_value)
            VALUES (@id, 1, 0, 42941)
            """;
        command.Parameters.AddWithValue("id", rasterId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task AssertGrayAlphaAsync(string schemaName, byte[] png, (int Gray, int Alpha) pixel)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ARRAY[ST_Width(r), ST_Height(r), ST_NumBands(r),
                         ST_Value(r, 1, 1, 1, FALSE)::int, ST_Value(r, 2, 1, 1, FALSE)::int]
            FROM ST_FromGDALRaster(@data) r
            """;
        command.Parameters.AddWithValue("data", png);
        ((int[])(await command.ExecuteScalarAsync())!).Should().Equal(1, 1, 2, pixel.Gray, pixel.Alpha);
    }

    [IntegrationTest]
    public async Task TryReadCanvasAsync_PngWithoutSourceStatisticsOrNoData_Declines()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterNativeBlockWindowTests));
        try
        {
            var rasterId = await InsertPatternRasterAsync(schemaName, 4326);
            await InsertRangeAsync(schemaName, rasterId);
            var query = CreateQuery(NativeWindow(250, 250, [12, 10]), 4326) with
            {
                OutputFormat = RasterFormat.PNG,
                ResamplingAlgorithm = ResamplingAlgorithm.Bilinear,
            };
            await fixture.ExecuteAsync("UPDATE raster_statistics SET min_value = NULL", schemaName);
            (await TryCopyAsync(schemaName, rasterId, query)).Should().BeNull();
            await fixture.ExecuteAsync(
                "UPDATE raster_statistics SET min_value = 0; UPDATE raster_blocks SET band_nodata = ARRAY[NULL::float8]",
                schemaName);
            (await TryCopyAsync(schemaName, rasterId, query)).Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task TryReadCanvasAsync_Wgs84ToWebMercatorPng_InverseProjectsEachRow()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterNativeBlockWindowTests));
        try
        {
            var rasterId = await InsertPatternRasterAsync(schemaName, 4326);
            await InsertRangeAsync(schemaName, rasterId);
            // Longitude 100..160, latitude 2..50. Every 21st row from row 10 is centred
            // at 45.297, 34.621, 22.374 and 8.952 degrees respectively.
            var box = new Envelope(11131949.079327356, 17811118.526923772, 222684.20850554455, 6446275.841017158);
            var query = CreateWebMercatorPngQuery(box);

            var copied = await TryCopyAsync(schemaName, rasterId, query);
            copied.Should().NotBeNull();
            var served = await CreateStore(schemaName).ExportImageAsync(LayerId, rasterId, query);
            served.Data.Should().Equal(copied!.Value.Data);
            (served.Width, served.Height, served.Srid).Should().Be((63, 84, 3857));
            served.Extent!.Value.YMax.Should().BeApproximately(box.MaxY, 1e-7);
            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT ARRAY(SELECT unnest(ST_DumpValues(ST_FromGDALRaster(@data), 1, FALSE))::int)
                """;
            command.Parameters.AddWithValue("data", served.Data);
            var gray = (int[])(await command.ExecuteScalarAsync())!;
            gray.Where((_, i) => i / 63 % 21 == 10 && i % 21 == 10)
                .Should().Equal(9, 10, 12, 25, 27, 29, 44, 46, 48, 65, 67, 68);

            (await TryCopyAsync(schemaName, rasterId, query with { OutputWidth = 59 })).Should().BeNull();
            // Average latitude step under one degree, but the southernmost row exceeds it.
            (await TryCopyAsync(schemaName, rasterId, query with { OutputHeight = 50 })).Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [UnitTest]
    public void Plan_OnlyPlainBilinearPngFrames_Accepts()
    {
        var png = CreateQuery(NativeWindow(250, 250, [12, 10]), 4326) with
        {
            OutputFormat = RasterFormat.PNG,
            ResamplingAlgorithm = ResamplingAlgorithm.Bilinear,
        };
        RasterNativeBlockWindow.Plan(png).Should().NotBeNull();
        RasterNativeBlockWindow.Plan(png with { ResamplingAlgorithm = ResamplingAlgorithm.Bicubic }).Should().BeNull();
        RasterNativeBlockWindow.Plan(png with { OutputFormat = RasterFormat.JPEG }).Should().BeNull();
        RasterNativeBlockWindow.Plan(png with { OutputSrid = 3857 }).Should().BeNull();
        RasterNativeBlockWindow.Plan(png with { Bands = [1] }).Should().BeNull();
        RasterNativeBlockWindow.Plan(png with { RenderingClip = png.ClipRegion }).Should().BeNull();
        RasterNativeBlockWindow.Plan(png with { CoverClipExtent = false }).Should().BeNull();
        RasterNativeBlockWindow.Plan(png with { PixelSize = new PixelSize { Height = 1, Width = 1 } }).Should().BeNull();
        RasterNativeBlockWindow.Plan(png with { OutputWidth = 4096, OutputHeight = 4096 }).Should().BeNull();
    }

    [UnitTest]
    public void Plan_RequestTheCopyCannotServe_Declines()
    {
        var native = CreateQuery(NativeWindow(250, 250, [12, 10]), 4326);
        var triangle = new WKBWriter().Write(new GeometryFactory().CreatePolygon(
            [new Coordinate(0, 0), new Coordinate(4, 0), new Coordinate(0, 4), new Coordinate(0, 0)]));

        RasterNativeBlockWindow.Plan(native).Should().NotBeNull();
        RasterNativeBlockWindow.Plan(native with { TiffCompression = TiffCompression.Deflate }).Should().BeNull();
        RasterNativeBlockWindow.Plan(native with { ResamplingAlgorithm = ResamplingAlgorithm.Bilinear }).Should().BeNull();
        RasterNativeBlockWindow.Plan(native with { OutputSrid = 3857 }).Should().BeNull();
        RasterNativeBlockWindow.Plan(native with { Bands = [1] }).Should().BeNull();
        RasterNativeBlockWindow.Plan(native with { ClipRegion = new RasterClipRegion { Geometry = triangle, Srid = 4326 } })
            .Should().BeNull();
        RasterNativeBlockWindow.Plan(native with { ClipRegion = new RasterClipRegion { Geometry = [1, 2, 3], Srid = 4326 } })
            .Should().BeNull();
    }

    private sealed record Window(Envelope Box, int Columns, int Rows);

    private static Window NativeWindow(int column, int row, int[] size)
        => new(SourceBox([column, row, size[0], size[1]]), size[0], size[1]);

    // The extent of source cells given as first column, first row, column count and row count.
    private static Envelope SourceBox(double[] cells, double cell = Cell)
    {
        var west = West + cells[0] * cell;
        var north = North - cells[1] * cell;
        return new Envelope(west, west + cells[2] * cell, north - cells[3] * cell, north);
    }

    private static RasterQuery CreateWebMercatorPngQuery(Envelope box)
        => CreateQuery(new Window(box, 63, 84), 3857) with
        {
            OutputFormat = RasterFormat.PNG,
            OutputSrid = 3857,
            ResamplingAlgorithm = ResamplingAlgorithm.Bilinear,
        };

    private static RasterQuery CreateQuery(Window window, int srid)
        => new()
        {
            OutputFormat = RasterFormat.TIFF,
            ClipRegion = new RasterClipRegion
            {
                Geometry = new WKBWriter().Write(new GeometryFactory().ToGeometry(window.Box)),
                Srid = srid,
            },
            CoverClipExtent = true,
            OutputWidth = window.Columns,
            OutputHeight = window.Rows,
            ResamplingAlgorithm = ResamplingAlgorithm.NearestNeighbor,
        };

    private async Task<RasterResult?> TryCopyAsync(string schemaName, long rasterId, RasterQuery query)
    {
        var copy = new RasterNativeBlockWindow(
            SchemaSearchPath.QualifyTable("raster_data", schemaName), SchemaSearchPath.QualifyTable("raster_blocks", schemaName),
            SchemaSearchPath.QualifyTable("raster_statistics", schemaName));
        RasterBlockCanvas? canvas;
        await using (var connection = await fixture.DataSource.OpenConnectionAsync())
        {
            (canvas, _) = await copy.TryReadCanvasAsync(
                connection, new NativeBlockExport(LayerId, rasterId, RasterNativeBlockWindow.Plan(query)!.Value), default);
        }

        return canvas?.ToResult(default);
    }

    private async Task<long> InsertPatternRasterAsync(string schemaName, int srid, double cell = Cell)
    {
        await fixture.CreateRasterDataTableAsync(schemaName);
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT insert_raster_data(
                @layerId, 'pattern', ST_SetValue(ST_SetValue(
                ST_MapAlgebra(
                    ST_AddBand(ST_MakeEmptyRaster(520, 300, @west, @north, @cell, -@cell, 0, 0, @srid),
                               '16BUI'::text, 1::float8, 65535::float8),
                    1, '16BUI', '([rast.x] * 7 + [rast.y] * 131) % 60000 + 1', 65535),
                1, 257, 257, 65535::float8), 1, 258, 257, 0::float8), NULL, NOW(), FALSE, NOW())
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        command.Parameters.AddWithValue("west", West);
        command.Parameters.AddWithValue("north", North);
        command.Parameters.AddWithValue("cell", cell);
        command.Parameters.AddWithValue("srid", srid);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<string> DescribeDifferenceAsync(string schemaName, byte[] copied, byte[] general)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH decoded AS (SELECT ST_FromGDALRaster(@copied) AS a, ST_FromGDALRaster(@general) AS b)
            SELECT concat_ws(', ',
                CASE WHEN ST_SRID(a) <> ST_SRID(b) THEN 'srid' END,
                CASE WHEN (ST_Width(a), ST_Height(a)) <> (ST_Width(b), ST_Height(b)) THEN 'size' END,
                CASE WHEN greatest(abs(ST_UpperLeftX(a) - ST_UpperLeftX(b)), abs(ST_UpperLeftY(a) - ST_UpperLeftY(b)),
                                   abs(ST_ScaleX(a) - ST_ScaleX(b)), abs(ST_ScaleY(a) - ST_ScaleY(b))) > 1e-9 THEN 'grid' END,
                CASE WHEN ST_BandPixelType(a, 1) <> ST_BandPixelType(b, 1) THEN 'pixel type' END,
                CASE WHEN ST_BandNoDataValue(a, 1) IS DISTINCT FROM ST_BandNoDataValue(b, 1) THEN 'nodata' END,
                CASE WHEN ST_DumpValues(a, 1) <> ST_DumpValues(b, 1) THEN 'values' END)
            FROM decoded
            """;
        command.Parameters.AddWithValue("copied", copied);
        command.Parameters.AddWithValue("general", general);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private PostgresRasterStore CreateStore(string schemaName, Action? onRelease = null)
        => new(
            new PostgresRasterMapRendererTests.FixtureConnectionProvider(fixture.DataSource, onRelease),
            NullLogger<PostgresRasterStore>.Instance,
            FixtureBypassDatabaseSchemaGuard.Instance,
            schemaName);
}
