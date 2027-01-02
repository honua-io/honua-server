// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[Collection("Database")]
public sealed class PostgresRasterStoreExportCorrectnessTests(PostgresFixture fixture)
{
    private const int LayerId = 9015;

    [IntegrationTest]
    public async Task ExportImageAsync_WithPixelSize_PreservesNorthUpOrientation()
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var rasterId = await InsertDistinctRowValuesRasterAsync(schemaName);
            var exported = await CreateStore(schemaName).ExportImageAsync(
                LayerId,
                rasterId,
                new RasterQuery
                {
                    OutputFormat = RasterFormat.TIFF,
                    PixelSize = new PixelSize { Width = 0.5, Height = 0.5 },
                    ResamplingAlgorithm = ResamplingAlgorithm.NearestNeighbor
                });

            var (scaleY, topLeft, bottomLeft) = await ReadScaleAndCornersAsync(schemaName, exported.Data);
            scaleY.Should().BeNegative("north-up raster must keep negative ScaleY after ST_Rescale");
            topLeft.Should().Be(10d, "top row pixel must stay on top");
            bottomLeft.Should().Be(30d, "bottom row pixel must stay on bottom");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportImageAsync_WithBilinearResamplingAndOutputDimensions_InterpolatesPixels()
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var rasterId = await InsertDistinctRowValuesRasterAsync(schemaName);
            var bilinear = await CreateStore(schemaName).ExportImageAsync(
                LayerId,
                rasterId,
                new RasterQuery
                {
                    OutputFormat = RasterFormat.TIFF,
                    OutputWidth = 4,
                    OutputHeight = 4,
                    ResamplingAlgorithm = ResamplingAlgorithm.Bilinear
                });

            var (horizontalMid, verticalMid) = await ReadBilinearMidpointsAsync(schemaName, bilinear.Data);
            (horizontalMid > 10d && horizontalMid < 20d || verticalMid > 10d && verticalMid < 30d)
                .Should().BeTrue("Bilinear resize must interpolate intermediate values rather than hardcoding NearestNeighbor");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportImageAsync_WithCoverClipExtentAndNullNoData_PreservesNullNoDataAndZeroPixels()
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var rasterId = await InsertZeroAndNonZeroNullNoDataRasterAsync(schemaName);
            var exported = await CreateStore(schemaName).ExportImageAsync(
                LayerId,
                rasterId,
                new RasterQuery
                {
                    OutputFormat = RasterFormat.TIFF,
                    ClipRegion = new RasterClipRegion { Geometry = CreateEnvelopeWkb((0, 0, 2, 2)), Srid = 4326 },
                    CoverClipExtent = true,
                    OutputWidth = 2,
                    OutputHeight = 2
                });

            var (noDataIsNull, firstIsNull, firstVal, secondVal) = await ReadNoDataAndSamplesAsync(schemaName, exported.Data);
            noDataIsNull.Should().BeTrue("bands without declared NoData must keep NoData IS NULL after clip framing");
            firstIsNull.Should().BeFalse("valid black (0) pixel must remain data rather than becoming NoData");
            firstVal.Should().Be(0d);
            secondVal.Should().Be(200d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    // The 4 x 4 grid holds 0 to 15 row by row, from the top left cell.
    [IntegrationTheory]
    [InlineData("NULL", new[] { 0d, 2d, 2d, 4d }, "{{0,1},{4,5}}")]
    [InlineData("NULL", new[] { 0.6, 1.4, 1.6, 3.6 }, "{{0,1},{4,5},{8,9}}")]
    [InlineData("NULL", new[] { 2.5, 1.5, 9d, 1.5 }, "{{10,11}}")]
    [InlineData("NULL", new[] { 4d, -1d, 4d, 0.5 }, "{{15}}")]
    [InlineData("255", new[] { 0.6, 1.4, 1.6, 3.6 }, "{{0,1},{4,5},{8,9}}")]
    public async Task ExportImageAsync_WholeCellTrim_KeepsTheTouchedCellsAndTheNoDataState(
        string noData, double[] trim, string expectedValues)
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var rasterId = await InsertGridRasterAsync(
                schemaName,
                "whole-cell-trim",
                new RasterGrid(
                    $"'8BUI'::text, 0, {noData}",
                    "ARRAY[[0,1,2,3],[4,5,6,7],[8,9,10,11],[12,13,14,15]]::double precision[][]")
                {
                    Side = 4
                });

            var exported = await CreateStore(schemaName).ExportImageAsync(
                LayerId,
                rasterId,
                new RasterQuery
                {
                    OutputFormat = RasterFormat.TIFF,
                    ClipRegion = new RasterClipRegion
                    {
                        Geometry = new WKBWriter().Write(new GeometryFactory().ToGeometry(new Envelope(trim[0], trim[2], trim[1], trim[3]))),
                        Srid = 4326,
                        WholeCells = true
                    }
                });

            var (noDataValue, values) = await ReadBandValuesAsync(schemaName, exported.Data);
            noDataValue.Should().Be(noData == "NULL" ? null : 255d);
            values.Should().Be(expectedValues);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportImageAsync_WholeCellTrimAcrossTheCentralMeridian_KeepsRowsUnderTheCurvedParallel()
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var rasterId = await InsertGridRasterAsync(
                schemaName,
                "utm-whole-cell-trim",
                new RasterGrid(
                    "'8BUI'::text, 0, NULL",
                    "ARRAY[[0,1,2,3],[4,5,6,7],[8,9,10,11],[12,13,14,15]]::double precision[][]")
                {
                    Side = 4,
                    Georeference = "300000, 4174000, 100000, -1000, 0, 0, 32610"
                });

            // Latitude 37.69 has northing 4171.4 km on the central meridian and 4173.9 km at the corners.
            var exported = await CreateStore(schemaName).ExportImageAsync(
                LayerId,
                rasterId,
                new RasterQuery
                {
                    OutputFormat = RasterFormat.TIFF,
                    ClipRegion = new RasterClipRegion
                    {
                        Geometry = CreateEnvelopeWkb((-125.3, 37.69, -120.7, 37.7)),
                        Srid = 4326,
                        WholeCells = true
                    }
                });

            var (_, values) = await ReadBandValuesAsync(schemaName, exported.Data);
            values.Should().Be("{{0,1,2,3},{4,5,6,7},{8,9,10,11}}");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportImageAsync_ClipInTwoPartsAcrossTheAntimeridian_KeepsTheGapBetweenTheParts()
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var rasterId = await InsertGridRasterAsync(
                schemaName,
                "global-two-part-clip",
                new RasterGrid(
                    "'16BSI'::text, 0, -1",
                    "ARRAY[[0,1,2,3],[4,5,6,7],[8,9,10,11],[12,13,14,15]]::double precision[][]")
                {
                    Side = 4,
                    Georeference = "-180, 90, 90, -45, 0, 0, 4326"
                });
            var eastAndWest = new GeometryFactory().BuildGeometry(
            [
                new WKBReader().Read(CreateEnvelopeWkb((90, 0, 180, 90))),
                new WKBReader().Read(CreateEnvelopeWkb((-180, 0, -90, 90)))
            ]);

            var exported = await CreateStore(schemaName).ExportImageAsync(
                LayerId,
                rasterId,
                new RasterQuery
                {
                    OutputFormat = RasterFormat.TIFF,
                    ClipRegion = new RasterClipRegion { Geometry = new WKBWriter().Write(eastAndWest), Srid = 4326 }
                });

            var (_, values) = await ReadBandValuesAsync(schemaName, exported.Data);
            values.Should().Be("{{0,-1,-1,3},{4,-1,-1,7}}");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportImageAsync_WholeCellTrimBesideTheRaster_ReturnsNoData()
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var rasterId = await InsertZeroAndNonZeroNullNoDataRasterAsync(schemaName);

            var exported = await CreateStore(schemaName).ExportImageAsync(
                LayerId,
                rasterId,
                new RasterQuery
                {
                    OutputFormat = RasterFormat.TIFF,
                    ClipRegion = new RasterClipRegion { Geometry = CreateEnvelopeWkb((5, 5, 6, 6)), Srid = 4326, WholeCells = true }
                });

            exported.Data.Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData("16BUI", "ARRAY[ARRAY[0.0, 3000.0], ARRAY[6000.0, 10000.0]]", RasterFormat.PNG)]
    [InlineData("16BUI", "ARRAY[ARRAY[0.0, 3000.0], ARRAY[6000.0, 10000.0]]", RasterFormat.JPEG)]
    [InlineData("16BSI", "ARRAY[ARRAY[-500.0, 0.0], ARRAY[1500.0, 3000.0]]", RasterFormat.PNG)]
    [InlineData("16BSI", "ARRAY[ARRAY[-500.0, 0.0], ARRAY[1500.0, 3000.0]]", RasterFormat.JPEG)]
    [InlineData("32BF", "ARRAY[ARRAY[-10.5, 100.25], ARRAY[800.0, 1500.25]]", RasterFormat.PNG)]
    [InlineData("32BF", "ARRAY[ARRAY[-10.5, 100.25], ARRAY[800.0, 1500.25]]", RasterFormat.JPEG)]
    public async Task ExportImageAsync_NonEightBitRasterAsDisplayImageWithoutRenderingRule_StretchesToTheDisplayRange(
        string pixelType,
        string valuesSql,
        RasterFormat format)
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var rasterId = await InsertGridRasterAsync(
                schemaName,
                $"display-{pixelType}",
                new RasterGrid($"'{pixelType}'::text, 0, NULL", $"{valuesSql}::double precision[][]"));

            var exported = await CreateStore(schemaName).ExportImageAsync(
                LayerId,
                rasterId,
                new RasterQuery { OutputFormat = format });

            var band = await ReadBandDistributionAsync(schemaName, exported.Data);
            band.PixelType.Should().Be("8BUI");
            band.Min.Should().BeLessThan(40d, "the lowest stored value maps to the dark end of the display range");
            band.Max.Should().BeGreaterThan(215d, "the highest stored value maps to the bright end of the display range");
            band.SaturatedPixels.Should().Be(1, "a stretch keeps intermediate values distinct, where clamping saturates them");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData("8BUI", 40, 120)]
    [InlineData("16BUI", 40, 120)]
    [InlineData("16BUI", 0, 10000)]
    [InlineData("16BSI", -500, 3000)]
    [InlineData("32BF", 0, 1)]
    [InlineData("32BF", -10.5, 1500.25)]
    public async Task GetDefaultDisplayStatisticsAsync_SingleBand_PredictsTheGreysOfTheDefaultPng(
        string pixelType, double low, double high)
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var values = FormattableString.Invariant($"ARRAY[ARRAY[{low}, {low}], ARRAY[{high}, {high}]]::double precision[][]");
            var grid = new RasterGrid($"'{pixelType}'::text, 0, NULL", values);
            long[] rasterIds =
            [
                await InsertGridRasterAsync(schemaName, $"greys-{pixelType}", grid),
                await InsertGridRasterAsync(schemaName, $"more-greys-{pixelType}", grid),
            ];
            var store = CreateStore(schemaName);
            var query = new RasterQuery { OutputFormat = RasterFormat.PNG };

            var bands = await store.GetDefaultDisplayStatisticsAsync(LayerId, rasterIds);
            var single = await store.ExportImageAsync(LayerId, rasterIds[0], query);
            var mosaic = await store.ExportMosaicAsync(LayerId, rasterIds, RasterMergeStrategy.Newest, query);

            var stretch = DefaultDisplayStretch.Resolve(bands)?[0] ?? StretchBounds.Byte;
            foreach (var exported in new[] { single, mosaic })
            {
                var drawn = await ReadBandDistributionAsync(schemaName, exported.Data);
                drawn.PixelType.Should().Be("8BUI");
                drawn.Min.Should().Be(stretch.ToDisplayByte(low));
                drawn.Max.Should().Be(stretch.ToDisplayByte(high));
            }
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData("'16BUI'::text, 0, NULL", "ARRAY[ARRAY[0, 120], ARRAY[255, 7]]", "{{0,120},{255,7}}")]
    [InlineData("'16BUI'::text, 0, 0", "ARRAY[ARRAY[0, 120], ARRAY[255, 7]]", "{{NULL,120},{255,7}}")]
    [InlineData("'16BUI'::text, 0, 65535", "ARRAY[ARRAY[0, 120], ARRAY[255, 65535]]", "{{1,120},{255,NULL}}")]
    [InlineData("'16BSI'::text, 0, NULL", "ARRAY[ARRAY[0, 120], ARRAY[255, 7]]", "{{0,120},{255,7}}")]
    [InlineData("'32BF'::text, 0, NULL", "ARRAY[ARRAY[0, 120], ARRAY[255, 7]]", "{{0,120},{255,7}}")]
    public async Task ExportImageAsync_SamplesInsideTheByteRange_KeepsValidBlackAndWhiteOpaque(
        string bandDefinition, string values, string expected)
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var grid = new RasterGrid(bandDefinition, $"{values}::double precision[][]");
            var rasterId = await InsertGridRasterAsync(schemaName, "byte-range", grid);

            var exported = await CreateStore(schemaName).ExportImageAsync(
                LayerId, rasterId, new RasterQuery { OutputFormat = RasterFormat.PNG });

            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT ST_DumpValues(ST_FromGDALRaster(@png), 1)::text";
            command.Parameters.AddWithValue("png", exported.Data);
            (await command.ExecuteScalarAsync()).Should().Be(expected);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportImageAsync_NonEightBitRasterAsTiff_KeepsTheStoredValues()
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var rasterId = await InsertGridRasterAsync(
                schemaName,
                "analytic-16BUI",
                new RasterGrid("'16BUI'::text, 0, NULL", "ARRAY[ARRAY[0.0, 3000.0], ARRAY[6000.0, 10000.0]]::double precision[][]"));

            var exported = await CreateStore(schemaName).ExportImageAsync(
                LayerId,
                rasterId,
                new RasterQuery { OutputFormat = RasterFormat.TIFF });

            var band = await ReadBandDistributionAsync(schemaName, exported.Data);
            band.PixelType.Should().Be("16BUI");
            band.Max.Should().Be(10000d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData("16BUI", "0", "ARRAY[ARRAY[1, 1024], ARRAY[2047, 0]]")]
    [InlineData("16BUI", "65535", "ARRAY[ARRAY[0, 1023], ARRAY[2046, 65535]]")]
    [InlineData("16BSI", "-32768", "ARRAY[ARRAY[-1000, 0], ARRAY[1000, -32768]]")]
    [InlineData("16BSI", "-32768", "ARRAY[ARRAY[-2047, -1024], ARRAY[-1, -32768]]")]
    [InlineData("16BUI", "65535", "ARRAY[ARRAY[0, 1023], ARRAY[2046, 65535]]", true)]
    [InlineData("32BF", "-9999", "ARRAY[ARRAY[-10.5, 500], ARRAY[1010.5, -9999]]")]
    [InlineData("16BUI", "NULL", "ARRAY[ARRAY[0, 1023], ARRAY[2046, 0]]")]
    public async Task ExportImageAsync_FramedPng_PreservesValidBlackAndTransparentPadding(
        string pixelType, string noData, string valuesSql, bool emptyBands = false)
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var id = await InsertGridRasterAsync(schemaName, "framed",
                new RasterGrid($"'{pixelType}'::text, 0, {noData}", $"{valuesSql}::double precision[][]"));
            var exported = await CreateStore(schemaName).ExportImageAsync(LayerId, id, new RasterQuery
            {
                Bands = emptyBands ? [] : null,
                OutputFormat = RasterFormat.PNG,
                ClipRegion = new RasterClipRegion { Geometry = CreateEnvelopeWkb((-1, 0, 2, 2)), Srid = 4326 },
                CoverClipExtent = true,
                OutputWidth = 3,
                OutputHeight = 2,
                ResamplingAlgorithm = ResamplingAlgorithm.NearestNeighbor
            });

            var (gray, alpha) = await ReadFramedPixelsAsync(schemaName, exported.Data);
            gray[1].Should().Be(0);
            gray[2].Should().BeInRange(127, 128);
            gray[4].Should().Be(255);
            alpha.Should().Equal(0, 255, 255, 0, 255, noData == "NULL" ? 255 : 0);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData("16BUI", "NULL", "ARRAY[ARRAY[0, 500], ARRAY[1000, 0]]")]
    [InlineData("8BUI", "NULL", "ARRAY[ARRAY[0, 127], ARRAY[255, 0]]")]
    [InlineData("16BUI", "NULL", "ARRAY[ARRAY[0, 127], ARRAY[255, 0]]")]
    [InlineData("16BUI", "65535", "ARRAY[ARRAY[1000, 1001], ARRAY[1002, 1000]]")]
    [InlineData("16BUI", "65535", "ARRAY[ARRAY[1000, 1001], ARRAY[1002, 65535]]", true)]
    public async Task ExportImageAsync_BilinearFramedPng_ResamplesValidBlackButNotPadding(
        string pixelType, string noData, string valuesSql, bool bottomRightIsNoData = false)
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var id = await InsertGridRasterAsync(schemaName, "bilinear",
                new RasterGrid($"'{pixelType}'::text, 0, {noData}", $"{valuesSql}::double precision[][]"));
            var exported = await CreateStore(schemaName).ExportImageAsync(LayerId, id, new RasterQuery
            {
                OutputFormat = RasterFormat.PNG,
                ClipRegion = new RasterClipRegion { Geometry = CreateEnvelopeWkb((-1, 0, 2, 2)), Srid = 4326 },
                CoverClipExtent = true,
                OutputWidth = 6,
                OutputHeight = 4,
                PixelSize = new PixelSize { Width = 0.5, Height = 0.5 }, // Exercise the SQL fallback even with statistics.
                ResamplingAlgorithm = ResamplingAlgorithm.Bilinear
            });

            var (gray, alpha) = await ReadFramedPixelsAsync(schemaName, exported.Data);
            gray[2].Should().Be(0);
            gray[3].Should().BeInRange(31, 32);
            gray[4].Should().BeInRange(95, 96);
            gray[20].Should().Be(255);
            gray[23].Should().Be(0);
            for (var row = 0; row < 4; row++)
            {
                var rightAlpha = bottomRightIsNoData && row >= 2 ? 0 : 255;
                alpha.Skip(row * 6).Take(6).Should().Equal(0, 0, 255, 255, rightAlpha, rightAlpha);
            }
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData(1, 4)] // Severe decimation requires a wider filter.
    [InlineData(4, 3)] // Exactly 2x still samples four source cells.
    public async Task ExportImageAsync_BilinearDownsampleBeforeStatisticsBackfill_MatchesSubsequentRequest(
        int size, int firstCell)
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var id = await InsertDownsampleRasterAsync(schemaName, firstCell);
            var query = CreateDownsampleQuery(size);

            var releases = 0;
            var store = CreateStore(schemaName, () => releases++);
            var first = await store.ExportImageAsync(LayerId, id, query);
            releases.Should().Be(1);
            var next = await store.ExportImageAsync(LayerId, id, query);
            releases.Should().Be(2);
            var before = await ReadFramedPixelsAsync(schemaName, first.Data);
            var after = await ReadFramedPixelsAsync(schemaName, next.Data);
            if (size == 1)
            {
                after.Gray.Single().Should().BeInRange(225, 235);
            }
            else
            {
                after.Gray[5].Should().Be(0);
            }

            after.Alpha.Should().OnlyContain(a => a == 255);
            before.Gray.Should().Equal(after.Gray);
            before.Alpha.Should().Equal(after.Alpha);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportImageAsync_WhenStatisticsCannotPersist_UsesSingleBackfillForBilinearPng()
    {
        var schemaName = await CreateIsolatedRasterSchemaAsync();
        try
        {
            var id = await InsertGridRasterAsync(schemaName, "readonly",
                new RasterGrid("'16BSI'::text, 255, -1", "ARRAY[ARRAY[0, 500], ARRAY[1000, -1]]::double precision[][]"));
            await fixture.ExecuteAsync("ALTER TABLE raster_statistics ADD CONSTRAINT reject_insert CHECK (false)", schemaName);
            var releases = 0;
            var store = CreateStore(schemaName, () => releases++);
            var exported = await store.ExportImageAsync(LayerId, id, new RasterQuery
            {
                OutputFormat = RasterFormat.PNG,
                ClipRegion = new RasterClipRegion { Geometry = CreateEnvelopeWkb((0, 0, 2, 2)), Srid = 4326 },
                CoverClipExtent = true,
                OutputWidth = 2,
                OutputHeight = 2,
                ResamplingAlgorithm = ResamplingAlgorithm.Bilinear
            });

            releases.Should().Be(1);
            var (gray, alpha) = await ReadFramedPixelsAsync(schemaName, exported.Data);
            gray[0].Should().Be(0);
            gray[1].Should().BeInRange(127, 128);
            gray[2].Should().Be(255);
            alpha.Should().Equal(255, 255, 255, 0);

            // BIGSERIAL sequences advance even on a rejected insert.
            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT last_value FROM raster_statistics_id_seq WHERE is_called";
            (await command.ExecuteScalarAsync()).Should().Be(1L);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task<(int[] Gray, int[] Alpha)> ReadFramedPixelsAsync(string schemaName, byte[] data)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH image AS MATERIALIZED (SELECT ST_FromGDALRaster(@data) AS rast)
            SELECT array_agg(ST_Value(rast, 1, x, y, false)::int ORDER BY y, x),
                   array_agg(ST_Value(rast, ST_NumBands(rast), x, y, false)::int ORDER BY y, x)
            FROM image, generate_series(1, ST_Width(rast)) x, generate_series(1, ST_Height(rast)) y
            """;
        command.Parameters.AddWithValue("data", data);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.GetFieldValue<int[]>(0), reader.GetFieldValue<int[]>(1));
    }

    private PostgresRasterStore CreateStore(string schemaName, Action? onRelease = null)
        => new(
            new PostgresRasterMapRendererTests.FixtureConnectionProvider(fixture.DataSource, onRelease),
            NullLogger<PostgresRasterStore>.Instance,
            FixtureBypassDatabaseSchemaGuard.Instance,
            schemaName);

    private async Task<string> CreateIsolatedRasterSchemaAsync()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreExportCorrectnessTests));
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            {RasterBlockStorage.RasterDataTableDdl}
            CREATE TABLE IF NOT EXISTS raster_statistics (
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
            """;
        await command.ExecuteNonQueryAsync();
        await fixture.InstallRasterBlocksAsync(schemaName);
        return schemaName;
    }

    private async Task<long> InsertDistinctRowValuesRasterAsync(string schemaName)
        => await InsertGridRasterAsync(
            schemaName,
            "distinct-rows",
            new RasterGrid("'32BF'::text, 0, NULL", "ARRAY[ARRAY[10.0, 20.0], ARRAY[30.0, 40.0]]::double precision[][]"));

    private async Task<long> InsertZeroAndNonZeroNullNoDataRasterAsync(string schemaName)
        => await InsertGridRasterAsync(
            schemaName,
            "null-nodata-zero",
            new RasterGrid("'8BUI'::text, 0, NULL", "ARRAY[ARRAY[0.0, 200.0], ARRAY[100.0, 200.0]]::double precision[][]"));

    // One output pixel's four nearest cells are black. A wider filter also sees white.
    private Task<long> InsertDownsampleRasterAsync(string schemaName, int firstCell)
        => InsertGridRasterAsync(schemaName, "decimate",
            new RasterGrid("'16BSI'::text, 255, -1", "ARRAY[ARRAY[0, 0], ARRAY[0, 0]]::double precision[][]")
            {
                Side = 8,
                FirstCell = firstCell
            });

    private static RasterQuery CreateDownsampleQuery(int size)
        => new()
        {
            OutputFormat = RasterFormat.PNG,
            ClipRegion = new RasterClipRegion { Geometry = CreateEnvelopeWkb((0, 0, 8, 8)), Srid = 4326 },
            CoverClipExtent = true,
            OutputWidth = size,
            OutputHeight = size,
            ResamplingAlgorithm = ResamplingAlgorithm.Bilinear
        };

    private readonly record struct RasterGrid(string BandSpecSql, string ValuesSql)
    {
        public int Side { get; init; } = 2;
        public int FirstCell { get; init; } = 1;
        public string? Georeference { get; init; }
    }

    private async Task<long> InsertGridRasterAsync(string schemaName, string name, RasterGrid grid)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT insert_raster_data(
                @layerId,
                @name,
                ST_SetValues(
                    ST_AddBand(
                        ST_MakeEmptyRaster({grid.Side}, {grid.Side}, {grid.Georeference ?? $"0, {grid.Side}, 1, -1, 0, 0, 4326"}),
                        {grid.BandSpecSql}),
                    1, {grid.FirstCell}, {grid.FirstCell},
                    {grid.ValuesSql}),
                NULL, NOW(), FALSE, NOW());
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        command.Parameters.AddWithValue("name", name);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<(double ScaleY, double TopLeft, double BottomLeft)> ReadScaleAndCornersAsync(
        string schemaName,
        byte[] data)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var inspect = connection.CreateCommand();
        inspect.CommandText = """
            WITH r AS (SELECT ST_FromGDALRaster(@data) AS rast)
            SELECT ST_ScaleY(rast), ST_Value(rast, 1, 1, 1), ST_Value(rast, 1, 1, ST_Height(rast))
            FROM r
            """;
        inspect.Parameters.AddWithValue("data", data);
        await using var reader = await inspect.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.GetDouble(0), reader.GetDouble(1), reader.GetDouble(2));
    }

    private async Task<(double HorizontalMid, double VerticalMid)> ReadBilinearMidpointsAsync(
        string schemaName,
        byte[] data)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var inspect = connection.CreateCommand();
        inspect.CommandText = """
            WITH r AS (SELECT ST_FromGDALRaster(@data) AS rast)
            SELECT ST_Value(rast, 1, 2, 1), ST_Value(rast, 1, 1, 2)
            FROM r
            """;
        inspect.Parameters.AddWithValue("data", data);
        await using var reader = await inspect.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.GetDouble(0), reader.GetDouble(1));
    }

    private async Task<(bool NoDataIsNull, bool FirstIsNull, double FirstVal, double SecondVal)> ReadNoDataAndSamplesAsync(
        string schemaName,
        byte[] data)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var inspect = connection.CreateCommand();
        inspect.CommandText = """
            WITH r AS (SELECT ST_FromGDALRaster(@data) AS rast)
            SELECT ST_BandNoDataValue(rast, 1) IS NULL, ST_Value(rast, 1, 1, 1, FALSE), ST_Value(rast, 1, 2, 1, FALSE)
            FROM r
            """;
        inspect.Parameters.AddWithValue("data", data);
        await using var reader = await inspect.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.GetBoolean(0), reader.IsDBNull(1), reader.GetDouble(1), reader.GetDouble(2));
    }

    private async Task<(double? NoData, string Values)> ReadBandValuesAsync(string schemaName, byte[] data)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var inspect = connection.CreateCommand();
        inspect.CommandText = """
            WITH r AS (SELECT ST_FromGDALRaster(@data) AS rast)
            SELECT ST_BandNoDataValue(rast, 1), ST_DumpValues(rast, 1, FALSE)::text
            FROM r
            """;
        inspect.Parameters.AddWithValue("data", data);
        await using var reader = await inspect.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.IsDBNull(0) ? null : reader.GetDouble(0), reader.GetString(1));
    }

    private async Task<(string PixelType, double Min, double Max, long SaturatedPixels)> ReadBandDistributionAsync(
        string schemaName,
        byte[] data)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var inspect = connection.CreateCommand();
        inspect.CommandText = """
            WITH r AS (SELECT ST_FromGDALRaster(@data) AS rast)
            SELECT ST_BandPixelType(rast, 1), (ST_SummaryStats(rast, 1, FALSE)).min, (ST_SummaryStats(rast, 1, FALSE)).max,
                   (SELECT count(*) FROM unnest(ST_DumpValues(rast, 1)) AS v WHERE v >= 240)
            FROM r
            """;
        inspect.Parameters.AddWithValue("data", data);
        await using var reader = await inspect.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.GetString(0), reader.GetDouble(1), reader.GetDouble(2), reader.GetInt64(3));
    }

    private static byte[] CreateEnvelopeWkb((double MinX, double MinY, double MaxX, double MaxY) box)
    {
        var factory = new GeometryFactory();
        return new WKBWriter().Write(factory.CreatePolygon(
        [
            new Coordinate(box.MinX, box.MinY),
            new Coordinate(box.MaxX, box.MinY),
            new Coordinate(box.MaxX, box.MaxY),
            new Coordinate(box.MinX, box.MaxY),
            new Coordinate(box.MinX, box.MinY)
        ]));
    }
}
