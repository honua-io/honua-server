// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[Collection("Database")]
public sealed class PostgresRasterMapRendererTests(PostgresFixture fixture)
{
    private const int LayerId = 9001;

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_WhenRasterTableIsMissingWithRasterStorageInstalled_Fails()
    {
        // The shared fixture has postgis_raster, so a missing raster table is a broken schema.
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            var renderer = new PostgresRasterMapRenderer(
                new FixtureConnectionProvider(fixture.DataSource),
                NullLogger<PostgresRasterMapRenderer>.Instance,
                schemaName);

            var render = () => renderer.RenderCollectionMapAsync(0, WorldPngRequest());

            (await render.Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.UndefinedTable);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_WithInstantUpperBound_SelectsNewestRasterBeforeTimestamp()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await InsertRasterAsync(
                schemaName,
                "february",
                DateTimeOffset.Parse("2024-02-01T00:00:00Z", CultureInfo.InvariantCulture),
                11);
            await InsertRasterAsync(
                schemaName,
                "march",
                DateTimeOffset.Parse("2024-03-01T00:00:00Z", CultureInfo.InvariantCulture),
                22);

            var renderer = new PostgresRasterMapRenderer(
                new FixtureConnectionProvider(fixture.DataSource),
                NullLogger<PostgresRasterMapRenderer>.Instance,
                schemaName);

            var result = await renderer.RenderCollectionMapAsync(
                LayerId,
                new MapRenderRequest
                {
                    BoundingBox = new[] { 0d, 0d, 1d, 1d },
                    BoundingBoxCrs = 4326,
                    Crs = 4326,
                    Width = 1,
                    Height = 1,
                    Format = RasterFormat.PNG,
                    DateTime = DateTimeOffset.Parse("2024-02-15T00:00:00Z", CultureInfo.InvariantCulture),
                    DateTimeFrom = null
                });

            result.Data.Should().NotBeEmpty();
            result.ContentType.Should().Be("image/png");
            result.Width.Should().Be(1);
            result.Height.Should().Be(1);
            result.Srid.Should().Be(4326);
            DecodeSingleGrayscalePngPixel(result.Data).Should().Be(
                11, "the February raster (value 11) must be selected instead of March (value 22)");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private static byte DecodeSingleGrayscalePngPixel(byte[] png)
    {
        png.Take(8).Should().Equal(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A);
        var (width, height, bitDepth, colourType, idatBytes) = ParsePngHeaderAndIdat(png);
        width.Should().Be(1);
        height.Should().Be(1);
        bitDepth.Should().Be(8);
        colourType.Should().Be(0);
        using var idat = new MemoryStream(idatBytes);
        using var zlib = new ZLibStream(idat, CompressionMode.Decompress);
        var raw = new byte[2];
        zlib.ReadExactly(raw);
        raw[0].Should().Be(0, "1x1 uncompressed row uses filter type None");
        return raw[1];
    }

    private static (int Width, int Height, byte BitDepth, byte ColourType, byte[] Idat) ParsePngHeaderAndIdat(byte[] png)
    {
        int pos = 8, width = 0, height = 0;
        byte bitDepth = 0, colourType = 0;
        using var idat = new MemoryStream();
        while (pos + 8 <= png.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos, 4));
            var type = Encoding.ASCII.GetString(png, pos + 4, 4);
            var data = png.AsSpan(pos + 8, length);
            if (type == "IHDR")
            {
                width = BinaryPrimitives.ReadInt32BigEndian(data[..4]);
                height = BinaryPrimitives.ReadInt32BigEndian(data[4..8]);
                bitDepth = data[8];
                colourType = data[9];
            }
            else if (type == "IDAT")
            {
                idat.Write(data);
            }
            else if (type == "IEND")
            {
                break;
            }

            pos += 12 + length;
        }

        return (width, height, bitDepth, colourType, idat.ToArray());
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_WithDatetimeAndBbox_UsesUnwindowedLayerSnapshot()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await InsertRasterAsync(
                schemaName,
                "older-local",
                DateTimeOffset.Parse("2024-02-01T00:00:00Z", CultureInfo.InvariantCulture),
                11,
                upperLeftX: 0,
                upperLeftY: 1);
            await InsertRasterAsync(
                schemaName,
                "newer-remote",
                DateTimeOffset.Parse("2024-03-01T00:00:00Z", CultureInfo.InvariantCulture),
                22,
                upperLeftX: 10,
                upperLeftY: 1);

            var renderer = new PostgresRasterMapRenderer(
                new FixtureConnectionProvider(fixture.DataSource),
                NullLogger<PostgresRasterMapRenderer>.Instance,
                schemaName);

            var result = await renderer.RenderCollectionMapAsync(
                LayerId,
                new MapRenderRequest
                {
                    BoundingBox = new[] { 0d, 0d, 1d, 1d },
                    BoundingBoxCrs = 4326,
                    Crs = 4326,
                    Width = 1,
                    Height = 1,
                    Format = RasterFormat.PNG,
                    DateTime = DateTimeOffset.Parse("2024-04-01T00:00:00Z", CultureInfo.InvariantCulture),
                    DateTimeFrom = null
                });

            result.Data.Should().BeEmpty(
                "the newest layer snapshot before the datetime has no raster in the requested bbox");
            result.ContentType.Should().Be("image/png");
            result.Width.Should().Be(1);
            result.Height.Should().Be(1);
            result.Srid.Should().Be(4326);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderDatasetMapAsync_WithMisalignedRasterLayers_ReturnsRenderedMap()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await InsertRasterAsync(
                schemaName,
                "aligned-layer",
                DateTimeOffset.Parse("2024-03-01T00:00:00Z", CultureInfo.InvariantCulture),
                11,
                layerId: LayerId,
                upperLeftX: 0,
                upperLeftY: 1);
            await InsertRasterAsync(
                schemaName,
                "offset-layer",
                DateTimeOffset.Parse("2024-03-01T00:00:00Z", CultureInfo.InvariantCulture),
                22,
                layerId: LayerId + 1,
                upperLeftX: 0.25,
                upperLeftY: 1);

            var renderer = new PostgresRasterMapRenderer(
                new FixtureConnectionProvider(fixture.DataSource),
                NullLogger<PostgresRasterMapRenderer>.Instance,
                schemaName);

            var result = await renderer.RenderDatasetMapAsync(
                [LayerId, LayerId + 1],
                new MapRenderRequest
                {
                    BoundingBox = [0d, 0d, 1.25d, 1d],
                    BoundingBoxCrs = 4326,
                    Crs = 4326,
                    Width = 64,
                    Height = 64,
                    Format = RasterFormat.PNG
                });

            result.Data.Should().NotBeEmpty(
                "dataset maps must normalize heterogeneous source grids before mosaicking (#2487)");
            result.ContentType.Should().Be("image/png");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_WithPartialOverlapBbox_FramesOntoRequestedExtentWithoutStretching()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await InsertRasterAsync(
                schemaName, "left-half", DateTimeOffset.Parse("2024-03-01T00:00:00Z", CultureInfo.InvariantCulture),
                200, layerId: LayerId, upperLeftX: 0, upperLeftY: 1);

            var result = await CreateRenderer(schemaName).RenderCollectionMapAsync(
                LayerId,
                new MapRenderRequest
                {
                    BoundingBox = [0d, 0d, 2d, 1d],
                    BoundingBoxCrs = 4326,
                    Crs = 4326,
                    Width = 2,
                    Height = 1,
                    Format = RasterFormat.TIFF
                });

            result.Data.Should().NotBeEmpty();
            result.Extent.Should().Be(new RasterExtent { XMin = 0d, YMin = 0d, XMax = 2d, YMax = 1d, Srid = 4326 });

            var (leftVal, rightIsNull, width, height) = await InspectTwoByOneGdalRasterAsync(schemaName, result.Data);
            leftVal.Should().Be(200d);
            rightIsNull.Should().BeTrue("uncovered half of bbox must be NoData rather than stretched raster pixels");
            width.Should().Be(2);
            height.Should().Be(1);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderDatasetMapAsync_PreservesRequestedLayerIdsZOrder()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            var newerLayer = LayerId;
            var olderLayer = LayerId + 1;
            await InsertRasterAsync(
                schemaName, "newer-layer", DateTimeOffset.Parse("2024-06-01T00:00:00Z", CultureInfo.InvariantCulture),
                111, layerId: newerLayer);
            await InsertRasterAsync(
                schemaName, "older-layer", DateTimeOffset.Parse("2024-01-01T00:00:00Z", CultureInfo.InvariantCulture),
                222, layerId: olderLayer);

            var renderer = CreateRenderer(schemaName);
            var request = new MapRenderRequest
            {
                BoundingBox = [0d, 0d, 1d, 1d],
                BoundingBoxCrs = 4326,
                Crs = 4326,
                Width = 1,
                Height = 1,
                Format = RasterFormat.TIFF
            };

            var olderOnTop = await renderer.RenderDatasetMapAsync([newerLayer, olderLayer], request);
            var newerOnTop = await renderer.RenderDatasetMapAsync([olderLayer, newerLayer], request);

            (await ReadTopLeftPixelAsync(schemaName, olderOnTop.Data))
                .Should().Be(222d, "second layer in layerIds must paint on top regardless of older acquisition date");
            (await ReadTopLeftPixelAsync(schemaName, newerOnTop.Data))
                .Should().Be(111d, "reversing layerIds must reverse compositing z-order");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private PostgresRasterMapRenderer CreateRenderer(string schemaName)
        => new(new FixtureConnectionProvider(fixture.DataSource), NullLogger<PostgresRasterMapRenderer>.Instance, schemaName);

    private async Task<(double LeftValue, bool RightIsNull, int Width, int Height)> InspectTwoByOneGdalRasterAsync(
        string schemaName,
        byte[] data)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var inspect = connection.CreateCommand();
        inspect.CommandText = """
            WITH r AS (SELECT ST_FromGDALRaster(@data) AS rast)
            SELECT ST_Value(rast, 1, 1, 1), ST_Value(rast, 1, 2, 1), ST_Width(rast), ST_Height(rast)
            FROM r
            """;
        inspect.Parameters.AddWithValue("data", data);
        await using var reader = await inspect.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.GetDouble(0), reader.IsDBNull(1), reader.GetInt32(2), reader.GetInt32(3));
    }

    private async Task<double> ReadTopLeftPixelAsync(string schemaName, byte[] data)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ST_Value(ST_FromGDALRaster(@data), 1, 1, 1)";
        command.Parameters.AddWithValue("data", data);
        return Convert.ToDouble(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_FourBandPng_DropsFourthBandNotRecordedAsAlpha()
        => (await CountFourBandCollectionMapBandsAsync()).Should().Be(3);

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_FourBandPng_KeepsFourthBandRecordedAsAlpha()
        => (await CountFourBandCollectionMapBandsAsync(RecordFourthBandAsAlphaSql)).Should().Be(4);

    private const string RecordFourthBandAsAlphaSql = "UPDATE raster_data SET fourth_band_is_alpha = TRUE";

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_SixteenBitWithStats_AppliesDefaultDisplayStretch()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await SeedSixteenBitRasterWithStatsAsync(schemaName);
            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, new MapRenderRequest
            {
                BoundingBox = [0d, 0d, 1d, 1d],
                BoundingBoxCrs = 4326,
                Crs = 4326,
                Width = 1,
                Height = 1,
                Format = RasterFormat.PNG
            });

            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var read = connection.CreateCommand();
            read.CommandText = "SELECT ST_Value(ST_FromGDALRaster(@png), 1, 1, 1)";
            read.Parameters.AddWithValue("png", map.Data);
            var pixel = Convert.ToDouble(await read.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            pixel.Should().BeApproximately(127.5, 1.5,
                "16-bit value 1000 with layer range [0..2000] must stretch into 8-bit PNG instead of rendering near black");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_UnstretchedSixteenBitRgb_EncodesEightBitPng()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await fixture.ExecuteAsync($"""
                SELECT insert_raster_data({LayerId.ToString(CultureInfo.InvariantCulture)}, 'u16-rgb',
                    ST_AddBand(
                        ST_AddBand(
                            ST_AddBand(ST_MakeEmptyRaster(1, 1, 0, 1, 1, -1, 0, 0, 4326), '16BUI'::text, 200, NULL),
                            '16BUI'::text, 150, NULL),
                        '16BUI'::text, 100, NULL));
                """, schemaName);

            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, SinglePixelPngRequest());

            var (pixelType, numBands, values) = await InspectPngAsync(schemaName, map.Data, [(1, 1, 1), (2, 1, 1), (3, 1, 1)]);
            pixelType.Should().Be("8BUI");
            numBands.Should().Be(3);
            values.Should().Equal(200d, 150d, 100d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task RenderCollectionMapAsync_UnstretchedSixteenBitSingleBand_EncodesEightBitPng()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await fixture.ExecuteAsync($"""
                SELECT insert_raster_data({LayerId.ToString(CultureInfo.InvariantCulture)}, 'u16-gray',
                    ST_AddBand(ST_MakeEmptyRaster(1, 1, 0, 1, 1, -1, 0, 0, 4326), '16BUI'::text, 200, NULL));
                """, schemaName);

            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, SinglePixelPngRequest());

            var (pixelType, _, values) = await InspectPngAsync(schemaName, map.Data, [(1, 1, 1)]);
            pixelType.Should().Be("8BUI");
            values.Should().Equal(200d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData("16BSI")]
    [InlineData("32BF")]
    public async Task RenderCollectionMapAsync_SignedOrFloatWithNegativeNoData_EncodesTransparentAlpha(string pixelType)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await fixture.ExecuteAsync($"""
                SELECT insert_raster_data({LayerId.ToString(CultureInfo.InvariantCulture)}, 'signed-{pixelType}',
                    ST_SetValues(
                        ST_AddBand(ST_MakeEmptyRaster(2, 2, 0, 2, 1, -1, 0, 0, 4326), '{pixelType}'::text, 0, -9999),
                        1, 1, 1, ARRAY[ARRAY[0.0, -9999.0], ARRAY[128.0, 255.0]]::double precision[][]));
                """, schemaName);

            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, new MapRenderRequest
            {
                BoundingBox = [0d, 0d, 2d, 2d],
                BoundingBoxCrs = 4326,
                Crs = 4326,
                Width = 2,
                Height = 2,
                Format = RasterFormat.PNG
            });

            var (encodedType, numBands, values) = await InspectPngAsync(
                schemaName, map.Data, [(1, 1, 1), (2, 1, 1), (2, 2, 1)]);
            encodedType.Should().Be("8BUI");
            numBands.Should().Be(2);
            values[0].Should().Be(0d);
            values[1].Should().Be(255d);
            values[2].Should().Be(0d);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private static MapRenderRequest SinglePixelPngRequest() => new()
    {
        BoundingBox = [0d, 0d, 1d, 1d],
        BoundingBoxCrs = 4326,
        Crs = 4326,
        Width = 1,
        Height = 1,
        Format = RasterFormat.PNG
    };

    private async Task<(string PixelType, int NumBands, double[] Values)> InspectPngAsync(
        string schemaName,
        byte[] png,
        (int Band, int X, int Y)[] samples)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        var projections = samples.Select(sample => $"ST_Value(rast, {sample.Band}, {sample.X}, {sample.Y}, FALSE)");
        command.CommandText = $"""
            WITH r AS (SELECT ST_FromGDALRaster(@png) AS rast)
            SELECT ST_BandPixelType(rast, 1), ST_NumBands(rast), {string.Join(", ", projections)}
            FROM r
            """;
        command.Parameters.AddWithValue("png", png);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        var values = Enumerable.Range(2, samples.Length)
            .Select(i => reader.IsDBNull(i) ? double.NaN : reader.GetDouble(i))
            .ToArray();
        return (reader.GetString(0), reader.GetInt32(1), values);
    }

    private async Task SeedSixteenBitRasterWithStatsAsync(string schemaName)
    {
        await CreateRasterTableAsync(schemaName);
        await fixture.ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS raster_statistics (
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
            """, schemaName);
        await using var conn = await fixture.GetConnectionAsync(schemaName);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH ins AS (
                SELECT insert_raster_data(@layerId, 'u16', ST_AddBand(
                    ST_MakeEmptyRaster(1, 1, 0, 1, 1, -1, 0, 0, 4326),
                    '16BUI'::text, 1000, NULL)) AS id
            )
            INSERT INTO raster_statistics
                (raster_data_id, band_number, min_value, max_value, mean_value, std_dev, valid_pixel_count, nodata_pixel_count)
            SELECT id, 1, 0, 2000, 1000, 0, 1, 0 FROM ins;
            """;
        cmd.Parameters.AddWithValue("layerId", LayerId);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<int> CountFourBandCollectionMapBandsAsync(params string[] rasterUpdates)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterMapRendererTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await fixture.ExecuteAsync($"""
                SELECT insert_raster_data({LayerId.ToString(CultureInfo.InvariantCulture)}, 'four-band', ST_AddBand(
                    ST_MakeEmptyRaster(1, 1, 0, 1, 1, -1, 0, 0, 4326),
                    ARRAY(SELECT ROW(NULL, '8BUI', n * 10, NULL)::addbandarg FROM generate_series(1, 4) n ORDER BY n)));
                """, schemaName);
            foreach (var update in rasterUpdates)
            {
                await fixture.ExecuteAsync(update, schemaName);
            }

            var map = await CreateRenderer(schemaName).RenderCollectionMapAsync(LayerId, WorldPngRequest());

            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT ST_NumBands(ST_FromGDALRaster(@png))";
            command.Parameters.AddWithValue("png", map.Data);
            return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task CreateRasterTableAsync(string schemaName)
        => await fixture.CreateRasterDataTableAsync(schemaName);

    private async Task InsertRasterAsync(
        string schemaName,
        string name,
        DateTimeOffset acquisitionDate,
        int value,
        int layerId = LayerId,
        double upperLeftX = 0,
        double upperLeftY = 1)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT insert_raster_data(
                @layerId,
                @name,
                ST_AddBand(
                    ST_MakeEmptyRaster(1, 1, @upperLeftX, @upperLeftY, 1, -1, 0, 0, 4326),
                    '8BUI'::text,
                    @value,
                    NULL
                ),
                NULL,
                @acquisitionDate,
                FALSE,
                @createdAt);
            """;
        command.Parameters.AddWithValue("layerId", layerId);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("value", value);
        command.Parameters.AddWithValue("upperLeftX", upperLeftX);
        command.Parameters.AddWithValue("upperLeftY", upperLeftY);
        command.Parameters.AddWithValue("acquisitionDate", acquisitionDate.UtcDateTime);
        command.Parameters.AddWithValue("createdAt", acquisitionDate.UtcDateTime);
        await command.ExecuteNonQueryAsync();
    }

    internal sealed class FixtureConnectionProvider(NpgsqlDataSource dataSource, Action? onRelease = null) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => dataSource.ConnectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        {
            var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            if (onRelease is null)
            {
                return connection;
            }

            return new SemaphoreReleasingConnection(connection, onRelease);
        }

        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var connection = await OpenConnectionAsync(cancellationToken);
            try
            {
                var transaction = await connection.BeginTransactionAsync(isolationLevel, cancellationToken);
                return (connection, transaction);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        public async Task<T> ExecuteWithDeadlockRetryAsync<T>(
            Func<Task<T>> operation,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await operation();
        }

        public async Task ExecuteWithDeadlockRetryAsync(
            Func<Task> operation,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await operation();
        }
    }

    internal static MapRenderRequest WorldPngRequest() => new()
    {
        BoundingBox = new[] { -180d, -90d, 180d, 90d },
        BoundingBoxCrs = 4326,
        Crs = 4326,
        Width = 256,
        Height = 256,
        Format = RasterFormat.PNG
    };
}
