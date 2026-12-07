// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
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
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[Collection("Database")]
public sealed class PostgresRasterStoreQueryTests(PostgresFixture fixture)
{
    private const int LayerId = 9002;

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

    [IntegrationTheory]
    [InlineData(256, 256, true)]
    [InlineData(257, 256, false)]
    [InlineData(256, 257, false)]
    public async Task TrySampleSingleRasterAsync_SourceDimensions_DetermineBatchEligibility(
        int width, int height, bool eligible)
    {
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
            if (eligible)
            {
                batch.Should().NotBeNull();
                batch!.BandValues.Should().ContainSingle().Which.Should().BeEquivalentTo(scalar.BandValues);
            }
            else
            {
                batch.Should().BeNull();
            }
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

    [Fact]
    public void TransformIfNeeded_BindsRasterExpressionOnce()
    {
        const string rasterExpression = "ST_Clip(raster, ST_MakeEnvelope(@minX, @minY, @maxX, @maxY, ST_SRID(raster)))";

        var sql = RasterProjectionSql.TransformIfNeeded(rasterExpression, "@outputSrid");

        sql.Should().Contain($"FROM (SELECT {rasterExpression} AS rast OFFSET 0) projection_source");
        sql.Split(rasterExpression, StringSplitOptions.None).Should().HaveCount(2);
        sql.Should().Contain("ST_SRID(projection_source.rast)");
        sql.Should().Contain("ST_Transform(projection_source.rast, @outputSrid)");
    }

    [IntegrationTheory]
    [InlineData("projection")]
    [InlineData("resize")]
    [InlineData("projection-and-resize")]
    public async Task RasterProjection_WithClippedInput_PlannerComputesClipOnce(string operation)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await InsertQuadrantRasterAsync(schemaName);
            const string clippedRaster = "ST_Clip(raster, ST_MakeEnvelope(0, 0, 2, 2, ST_SRID(raster)))";
            var expression = operation switch
            {
                "projection" => RasterProjectionSql.TransformIfNeeded(clippedRaster, "4326"),
                "resize" => RasterProjectionSql.ResizePreservingGrid(clippedRaster, "4", "3"),
                _ => RasterProjectionSql.ResizePreservingGrid(
                    RasterProjectionSql.TransformIfNeeded(clippedRaster, "4326"), "4", "3")
            };

            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var command = connection.CreateCommand();
            // Use a real table column so immutable raster expressions cannot be
            // constant-folded. Inspect PostgreSQL's optimized expressions, not the
            // generated SQL: a plain SELECT alias is pulled up into every CASE arm.
            command.CommandText = $"EXPLAIN (VERBOSE, FORMAT JSON, COSTS OFF) SELECT {expression} FROM raster_data";
            var planJson = (string)(await command.ExecuteScalarAsync())!;
            using var plan = JsonDocument.Parse(planJson);
            var outputs = EnumeratePlanOutputs(plan.RootElement[0].GetProperty("Plan")).ToArray();

            outputs.Sum(output => output.Split("st_clip(", StringSplitOptions.None).Length - 1)
                .Should().Be(1, "the planner must keep a single raster computation below the projection/resize consumers");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private static IEnumerable<string> EnumeratePlanOutputs(JsonElement node)
    {
        if (node.TryGetProperty("Output", out var outputs))
        {
            foreach (var output in outputs.EnumerateArray())
            {
                yield return output.GetString()!;
            }
        }

        if (node.TryGetProperty("Plans", out var children))
        {
            foreach (var child in children.EnumerateArray())
            {
                foreach (var output in EnumeratePlanOutputs(child))
                {
                    yield return output;
                }
            }
        }
    }

    [IntegrationTest]
    public async Task QueryRastersAsync_WithTimestampAndGeometry_UsesLayerSnapshotBeforeGeometryFilter()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await InsertRasterAsync(
                schemaName,
                "older-local",
                DateTimeOffset.Parse("2024-02-01T00:00:00Z", CultureInfo.InvariantCulture),
                upperLeftX: 0,
                upperLeftY: 1);
            await InsertRasterAsync(
                schemaName,
                "newer-remote",
                DateTimeOffset.Parse("2024-03-01T00:00:00Z", CultureInfo.InvariantCulture),
                upperLeftX: 10,
                upperLeftY: 1);

            var store = new PostgresRasterStore(
                new FixtureConnectionProvider(fixture.DataSource),
                NullLogger<PostgresRasterStore>.Instance,
                FixtureBypassDatabaseSchemaGuard.Instance,
                schemaName);
            var localSelection = new RasterSelectionQuery
            {
                Geometry = CreateEnvelopeWkb(0, 0, 1, 1),
                GeometrySrid = 4326
            };

            var currentSelection = await store.QueryRastersAsync(LayerId, localSelection).ConfigureAwait(false);
            currentSelection.Should().ContainSingle().Which.Name.Should().Be("older-local");

            var temporalSelection = await store.QueryRastersAsync(
                LayerId,
                localSelection with
                {
                    Timestamp = DateTimeOffset.Parse("2024-04-01T00:00:00Z", CultureInfo.InvariantCulture)
                }).ConfigureAwait(false);

            temporalSelection.Should().BeEmpty(
                "the newest layer snapshot before the timestamp has no raster in the requested geometry");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportImageAsync_WithBandSelection_ExportsRequestedBandCount()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            var rasterId = await InsertMultiBandRasterAsync(schemaName);
            var store = new PostgresRasterStore(
                new FixtureConnectionProvider(fixture.DataSource),
                NullLogger<PostgresRasterStore>.Instance,
                FixtureBypassDatabaseSchemaGuard.Instance,
                schemaName);

            var result = await store.ExportImageAsync(
                    LayerId,
                    rasterId,
                    new RasterQuery
                    {
                        OutputFormat = RasterFormat.TIFF,
                        Bands = [2]
                    })
                .ConfigureAwait(false);

            result.Data.Should().NotBeEmpty();
            result.BandCount.Should().Be(1);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportImageAsync_WithImageServerQuery_ReturnsPngInsteadOfThrowing()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await CreateRasterStatisticsTableAsync(schemaName);
            var rasterId = await InsertImageServerProbeRasterAsync(schemaName);
            var store = new PostgresRasterStore(
                new FixtureConnectionProvider(fixture.DataSource),
                NullLogger<PostgresRasterStore>.Instance,
                FixtureBypassDatabaseSchemaGuard.Instance,
                schemaName);

            var result = await store.ExportImageAsync(
                    LayerId,
                    rasterId,
                    new RasterQuery
                    {
                        OutputFormat = RasterFormat.PNG,
                        ClipRegion = new RasterClipRegion
                        {
                            Geometry = CreateEnvelopeWkb(-123, 37, -121, 39),
                            Srid = 4326,
                        },
                        OutputSrid = 4326,
                        OutputWidth = 64,
                        OutputHeight = 64,
                        ResamplingAlgorithm = ResamplingAlgorithm.Bilinear,
                    })
                .ConfigureAwait(false);

            result.Data.Should().StartWith([0x89, 0x50, 0x4E, 0x47]);
            result.ContentType.Should().Be("image/png");
            result.Width.Should().Be(64);
            result.Height.Should().Be(64);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData("single")]
    [InlineData("mosaic")]
    [InlineData("map")]
    public async Task Export_WithUnchangedCrs_PreservesNonSquarePixelGrid(string path)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            var rasterId = await InsertQuadrantRasterAsync(schemaName);
            await using (var connection = await fixture.GetConnectionAsync(schemaName))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE raster_data SET raster = ST_SetUpperLeft(ST_SetScale(raster, 2, -1), 0, 2) WHERE id = @id";
                command.Parameters.AddWithValue("id", rasterId);
                await command.ExecuteNonQueryAsync();
            }

            var store = CreateStore(schemaName);
            var query = new RasterQuery { OutputFormat = RasterFormat.TIFF, OutputSrid = 4326 };
            var result = path switch
            {
                "single" => await store.ExportImageAsync(LayerId, rasterId, query),
                "mosaic" => await store.ExportMosaicAsync(LayerId, [rasterId], RasterMergeStrategy.Newest, query),
                _ => await new PostgresRasterMapRenderer(
                    new FixtureConnectionProvider(fixture.DataSource),
                    NullLogger<PostgresRasterMapRenderer>.Instance, schemaName)
                    .RenderCollectionMapAsync(LayerId, new MapRenderRequest
                    {
                        BoundingBox = [0, 0, 4, 2],
                        BoundingBoxCrs = 4326,
                        Crs = 4326,
                        Width = 2,
                        Height = 2,
                        Format = RasterFormat.TIFF
                    })
            };

            // Decode the exported bytes to verify that same-CRS export preserves the 2x2 grid.
            var decoded = await ProbeExportedRasterAsync(schemaName, result.Data, 4326,
                (1, 1.5), (3, 1.5), (1, 0.5), (3, 0.5));
            decoded.Width.Should().Be(2);
            decoded.Height.Should().Be(2);
            decoded.XMin.Should().BeApproximately(0, 1e-9);
            decoded.XMax.Should().BeApproximately(4, 1e-9);
            decoded.YMin.Should().BeApproximately(0, 1e-9);
            decoded.YMax.Should().BeApproximately(2, 1e-9);
            decoded.Values.Should().Equal(1, 2, 3, 4);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData("single", 64, 64)]
    [InlineData("mosaic", 64, 64)]
    [InlineData("map", 64, 64)]
    [InlineData("single", 32, 16)]
    [InlineData("mosaic", 32, 16)]
    [InlineData("map", 32, 16)]
    public async Task Export_WithExplicitDimensions_PreservesGeographicGrid(string path, int width, int height)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await CreateRasterStatisticsTableAsync(schemaName);
            var rasterId = await InsertImageServerProbeRasterAsync(schemaName);
            await using (var connection = await fixture.GetConnectionAsync(schemaName))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE raster_data SET raster = ST_SetUpperLeft(ST_SetScale(raster, 0.00234375, -0.0021875), -122.5, 37.84) WHERE id = @id";
                command.Parameters.AddWithValue("id", rasterId);
                await command.ExecuteNonQueryAsync();
            }

            var store = CreateStore(schemaName);
            var query = new RasterQuery
            {
                OutputFormat = RasterFormat.TIFF,
                OutputSrid = 4326,
                OutputWidth = width,
                OutputHeight = height,
                ClipRegion = new RasterClipRegion
                {
                    Geometry = CreateEnvelopeWkb(-122.5, 37.7, -122.35, 37.84),
                    Srid = 4326
                }
            };
            var result = path switch
            {
                "single" => await store.ExportImageAsync(LayerId, rasterId, query),
                "mosaic" => await store.ExportMosaicAsync(LayerId, [rasterId], RasterMergeStrategy.Newest, query),
                _ => await new PostgresRasterMapRenderer(
                    new FixtureConnectionProvider(fixture.DataSource),
                    NullLogger<PostgresRasterMapRenderer>.Instance, schemaName)
                    .RenderCollectionMapAsync(LayerId, new MapRenderRequest
                    {
                        BoundingBox = [-122.5, 37.7, -122.35, 37.84],
                        BoundingBoxCrs = 4326,
                        Crs = 4326,
                        Width = width,
                        Height = height,
                        Format = RasterFormat.TIFF
                    })
            };

            // Decode the TIFF: metadata dimensions alone missed ST_Resize changing
            // the extent even for a 64x64 input and a requested 64x64 output.
            var decoded = await ProbeExportedRasterAsync(schemaName, result.Data, 4326,
                (-122.5 + 0.075 / width, 37.84 - 0.07 / height),
                (-122.35 - 0.075 / width, 37.7 + 0.07 / height));
            decoded.Width.Should().Be(width);
            decoded.Height.Should().Be(height);
            decoded.XMin.Should().BeApproximately(-122.5, 1e-9);
            decoded.XMax.Should().BeApproximately(-122.35, 1e-9);
            decoded.YMin.Should().BeApproximately(37.7, 1e-9);
            decoded.YMax.Should().BeApproximately(37.84, 1e-9);
            decoded.Values.Should().Equal(7, 7);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task Resize_SmallPixelScale_PreservesGridWithoutTextGeoreference()
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH source AS (
                SELECT ST_AddBand(
                    ST_MakeEmptyRaster(2, 2, -122.5, 37.84, 0.0005, -0.0005, 0, 0, 4326),
                    '8BUI'::text, 7, 0) AS rast
            )
            SELECT ST_Width(resized), ST_Height(resized), ST_SRID(resized),
                ST_ScaleX(resized), ST_ScaleY(resized),
                ST_UpperLeftX(resized), ST_UpperLeftY(resized)
            FROM (SELECT {RasterProjectionSql.ResizePreservingGrid("rast", "64", "64")} AS resized FROM source) output
            """;

        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetInt32(0).Should().Be(64);
        reader.GetInt32(1).Should().Be(64);
        reader.GetInt32(2).Should().Be(4326);
        reader.GetDouble(3).Should().BeApproximately(0.000015625, 1e-12);
        reader.GetDouble(4).Should().BeApproximately(-0.000015625, 1e-12);
        reader.GetDouble(5).Should().BeApproximately(-122.5, 1e-9);
        reader.GetDouble(6).Should().BeApproximately(37.84, 1e-9);
    }

    [IntegrationTheory]
    [InlineData(64, 64)]
    [InlineData(59, 57)]
    [InlineData(32, 16)]
    public async Task Resize_RotatedGrid_PreservesFootprintAndExpectedSamples(int width, int height)
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH pattern AS (
                SELECT ST_SetValues(ST_AddBand(
                    ST_MakeEmptyRaster(64, 64, -122.5, 37.84, 0.00234375, -0.0021875, 0.0005, 0.0003, 4326),
                    '32BF'::text, 0, -9999), 1, 1, 1,
                    ARRAY(SELECT ARRAY(SELECT (y * 1000 + x)::double precision
                        FROM generate_series(1, 64) x) FROM generate_series(1, 64) y)) AS original
            ), resized AS (
                SELECT original, {RasterProjectionSql.ResizePreservingGrid("original", "@width", "@height")} AS rast
                FROM pattern
            )
            SELECT ST_Width(rast), ST_Height(rast), ST_SRID(rast),
                ST_HausdorffDistance(ST_ConvexHull(original), ST_ConvexHull(rast)),
                (SELECT count(*) FROM generate_series(1, @width) x CROSS JOIN generate_series(1, @height) y
                 WHERE ST_Value(rast, 1, x, y) IS DISTINCT FROM
                    ((floor((y - 0.5) * 64 / @height) + 1) * 1000
                        + floor((x - 0.5) * 64 / @width) + 1)::double precision)
            FROM resized
            """;
        command.Parameters.AddWithValue("width", width);
        command.Parameters.AddWithValue("height", height);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetInt32(0).Should().Be(width);
        reader.GetInt32(1).Should().Be(height);
        reader.GetInt32(2).Should().Be(4326);
        reader.GetDouble(3).Should().BeApproximately(0, 1e-9);
        reader.GetInt64(4).Should().Be(0, "every output pixel must match center-based nearest-neighbor sampling");
    }

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportImageAsync_WithDisabledGdalDrivers_ReportsUnsupportedFormat(bool mosaic)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await CreateRasterStatisticsTableAsync(schemaName);
            var rasterId = await InsertImageServerProbeRasterAsync(schemaName);
            var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            {
                Options = "-c postgis.gdal_enabled_drivers=DISABLE_ALL",
            };
            await using var dataSource = NpgsqlDataSource.Create(connectionString.ConnectionString);
            var store = new PostgresRasterStore(
                new FixtureConnectionProvider(dataSource),
                NullLogger<PostgresRasterStore>.Instance,
                FixtureBypassDatabaseSchemaGuard.Instance,
                schemaName);

            var query = new RasterQuery
            {
                OutputFormat = RasterFormat.PNG,
                OutputWidth = 64,
                OutputHeight = 64,
            };
            var secondRasterId = mosaic ? await InsertImageServerProbeRasterAsync(schemaName) : rasterId;
            var export = () => mosaic
                ? store.ExportMosaicAsync(LayerId, [rasterId, secondRasterId], RasterMergeStrategy.Newest, query)
                : store.ExportImageAsync(LayerId, rasterId, query);

            await export.Should().ThrowAsync<NotSupportedException>()
                .WithMessage("The requested raster export format is not available on this server.");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportImageAsync_WithMinMaxStretch_RescalesFloatRasterTo8Bit()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await CreateRasterStatisticsTableAsync(schemaName);
            var rasterId = await InsertFloatRasterAsync(schemaName);
            var store = new PostgresRasterStore(
                new FixtureConnectionProvider(fixture.DataSource),
                NullLogger<PostgresRasterStore>.Instance,
                FixtureBypassDatabaseSchemaGuard.Instance,
                schemaName);

            var result = await store.ExportImageAsync(
                    LayerId,
                    rasterId,
                    new RasterQuery
                    {
                        OutputFormat = RasterFormat.TIFF,
                        Stretch = new RasterStretch { StretchType = RasterStretchType.MinMax },
                    })
                .ConfigureAwait(false);

            result.Data.Should().NotBeEmpty();

            // Re-import the exported GeoTIFF and confirm the stretch produced an 8-bit
            // band spanning the full 0..255 display range (0,10,20,30 -> 0,85,170,255).
            var (pixelType, min, max) = await SummarizeExportedRasterAsync(schemaName, result.Data);
            pixelType.Should().Be("8BUI");
            min.Should().Be(0);
            max.Should().Be(255);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task GetClippedStatisticsAsync_RestrictsAnalysisToAoiEnvelope()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            var rasterId = await InsertFloatRasterAsync(schemaName);
            var store = new PostgresRasterStore(
                new FixtureConnectionProvider(fixture.DataSource),
                NullLogger<PostgresRasterStore>.Instance,
                FixtureBypassDatabaseSchemaGuard.Instance,
                schemaName);

            // Raster pixels: x[0,1] holds 0 (top) and 20 (bottom); x[1,2] holds 10/30.
            // Clip to the left column only -> the analysis must see just {0, 20}.
            var leftColumn = CreateEnvelopeWkb(0, 0, 1, 2);

            var stats = await store.GetClippedStatisticsAsync(LayerId, rasterId, leftColumn, 4326)
                .ConfigureAwait(false);

            stats.Should().ContainSingle();
            stats[0].MinValue.Should().Be(0);
            stats[0].MaxValue.Should().Be(20);
            stats[0].ValidPixelCount.Should().Be(2);

            var histograms = await store.GetClippedHistogramsAsync(LayerId, rasterId, leftColumn, 4326, binCount: 4)
                .ConfigureAwait(false);

            histograms.Should().ContainSingle();
            histograms[0].Counts.Sum().Should().Be(2);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportImageAsync_WithColormap_ProducesRgbaImage()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await CreateRasterStatisticsTableAsync(schemaName);
            var rasterId = await InsertFloatRasterAsync(schemaName);
            var store = new PostgresRasterStore(
                new FixtureConnectionProvider(fixture.DataSource),
                NullLogger<PostgresRasterStore>.Instance,
                FixtureBypassDatabaseSchemaGuard.Instance,
                schemaName);

            var result = await store.ExportImageAsync(
                    LayerId,
                    rasterId,
                    new RasterQuery
                    {
                        OutputFormat = RasterFormat.TIFF,
                        Colormap = new RasterColormap
                        {
                            Entries =
                            [
                                new RasterColormapEntry(0, 0, 0, 0, 255),
                                new RasterColormapEntry(30, 255, 255, 255, 255),
                            ],
                        },
                    })
                .ConfigureAwait(false);

            result.Data.Should().NotBeEmpty();

            // ST_ColorMap maps the single band to a 4-band RGBA image.
            var bandCount = await GetExportedBandCountAsync(schemaName, result.Data);
            bandCount.Should().Be(4);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportMosaicAsync_ByDateNewestOrdering_NewestRasterWinsOverlapPixel()
    {
        var (schemaName, ids) = await SeedMosaicStackAsync();
        try
        {
            var store = CreateStore(schemaName);

            // The west↔overlap-newest overlap column is x[1,2]; sample the pixel at (1.5, 1.5).
            // The newest acquisition (overlap-newest, value 5, 2024-02-01) must win.
            var winner = await ExportAndSampleOverlapPixelAsync(
                store, [ids.West, ids.OverlapNewest, ids.East],
                RasterMergeStrategy.Newest, RasterMosaicOrdering.AcquisitionNewest);

            winner.Should().Be(5);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportMosaicAsync_ByDateOldestOrdering_OldestRasterWinsOverlapPixel()
    {
        var (schemaName, ids) = await SeedMosaicStackAsync();
        try
        {
            var store = CreateStore(schemaName);

            // In the x[1,2] overlap, the oldest acquisition (west, value 20, 2024-01-01) must win.
            var winner = await ExportAndSampleOverlapPixelAsync(
                store, [ids.West, ids.OverlapNewest, ids.East],
                RasterMergeStrategy.Oldest, RasterMosaicOrdering.AcquisitionOldest);

            winner.Should().Be(20);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportMosaicAsync_NorthwestOrdering_UpperLeftMostRasterWinsOverlapPixel()
    {
        var (schemaName, ids) = await SeedMosaicStackAsync();
        try
        {
            var store = CreateStore(schemaName);

            // west and overlap-newest share the same YMax; west sits further west (XMin 0 vs 1)
            // so the Northwest ordering keeps west (value 20) in the overlap pixel.
            var winner = await ExportAndSampleOverlapPixelAsync(
                store, [ids.West, ids.OverlapNewest, ids.East],
                RasterMergeStrategy.Newest, RasterMosaicOrdering.Northwest);

            winner.Should().Be(20);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportMosaicAsync_LockOrder_OnlyLockedRastersContribute()
    {
        var (schemaName, ids) = await SeedMosaicStackAsync();
        try
        {
            var store = CreateStore(schemaName);

            // Lock to west + east only (drop overlap-newest). In the x[1,2] overlap pixel only
            // west (value 20) contributes, so the otherwise-winning overlap value (5) must not appear.
            var winner = await ExportAndSampleOverlapPixelAsync(
                store, [ids.West, ids.East],
                RasterMergeStrategy.Newest, RasterMosaicOrdering.LockOrder);

            winner.Should().Be(20);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportMosaicAsync_ByAttributeDescending_HighestAttributeRasterWinsOverlapPixel()
    {
        var (schemaName, ids) = await SeedMosaicStackAsync();
        try
        {
            var store = CreateStore(schemaName);

            // esriMosaicAttribute over a non-date attribute: sort by the catalog "id"
            // column. west and overlap-newest are inserted first/second so overlap-newest has the
            // higher id. Descending (Esri default, highest value wins) keeps overlap-newest (5) in
            // the x[1,2] overlap pixel.
            var winner = await ExportAndSampleOverlapPixelAsync(
                store, [ids.West, ids.OverlapNewest, ids.East],
                RasterMergeStrategy.Newest, RasterMosaicOrdering.Attribute,
                new RasterMosaicAttributeSort("id", Ascending: false));

            winner.Should().Be(5);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportMosaicAsync_ByAttributeAscending_LowestAttributeRasterWinsOverlapPixel()
    {
        var (schemaName, ids) = await SeedMosaicStackAsync();
        try
        {
            var store = CreateStore(schemaName);

            // Ascending sort by "id": the lowest id (west) wins the x[1,2] overlap pixel (value 20).
            var winner = await ExportAndSampleOverlapPixelAsync(
                store, [ids.West, ids.OverlapNewest, ids.East],
                RasterMergeStrategy.Newest, RasterMosaicOrdering.Attribute,
                new RasterMosaicAttributeSort("id", Ascending: true));

            winner.Should().Be(20);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportMosaicAsync_NadirOrdering_LowestOffNadirRasterWinsOverlapPixel()
    {
        var (schemaName, ids) = await SeedMosaicStackAsync();
        try
        {
            await CreateSensorMetadataTableAsync(schemaName);

            // esriMosaicNadir: rank by off-nadir angle, lowest (closest to straight-down)
            // wins. Give west the most-nadir view (2 deg) and overlap-newest a steep off-nadir
            // (25 deg). Default newest-wins would keep overlap-newest (value 5) at the contested
            // pixel; the nadir ordering must instead keep west (value 20), proving off-nadir — not
            // acquisition — drives selection.
            await InsertSensorOffNadirAsync(schemaName, ids.West, offNadirAngle: 2);
            await InsertSensorOffNadirAsync(schemaName, ids.OverlapNewest, offNadirAngle: 25);

            var store = CreateStore(schemaName);

            var winner = await ExportAndSampleOverlapPixelAsync(
                store, [ids.West, ids.OverlapNewest, ids.East],
                RasterMergeStrategy.Newest, RasterMosaicOrdering.Nadir);

            winner.Should().Be(20, "the most-nadir raster wins the contested pixel");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportMosaicAsync_NadirOrdering_RasterWithoutSensorMetadataRanksLast()
    {
        var (schemaName, ids) = await SeedMosaicStackAsync();
        try
        {
            await CreateSensorMetadataTableAsync(schemaName);

            // Only overlap-newest carries an off-nadir angle; west has no sensor row (unknown
            // off-nadir). A known off-nadir must outrank an unknown one, so overlap-newest (value 5)
            // wins the contested pixel even though west would otherwise be selectable.
            await InsertSensorOffNadirAsync(schemaName, ids.OverlapNewest, offNadirAngle: 15);

            var store = CreateStore(schemaName);

            var winner = await ExportAndSampleOverlapPixelAsync(
                store, [ids.West, ids.OverlapNewest, ids.East],
                RasterMergeStrategy.Newest, RasterMosaicOrdering.Nadir);

            winner.Should().Be(5, "a raster with a known off-nadir angle outranks one with none");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportMosaicAsync_SeamlineOrdering_RasterClippedToSeamlineYieldsSeamWinner()
    {
        var (schemaName, ids) = await SeedMosaicStackAsync();
        try
        {
            await CreateFootprintsTableAsync(schemaName);

            // Default newest-wins gives 5 (overlap-newest) at the contested (1.5, 1.5) pixel.
            // Constrain overlap-newest's seamline to x[2,3] so it no longer covers the overlap
            // column; the seamline mosaic must then fall through to west (value 20).
            await InsertFootprintAsync(schemaName, ids.West, seamlineEnvelope: (0, 1, 2, 3));
            await InsertFootprintAsync(schemaName, ids.OverlapNewest, seamlineEnvelope: (2, 1, 3, 3));
            await InsertFootprintAsync(schemaName, ids.East, seamlineEnvelope: (2, 1, 4, 3));

            var store = CreateStore(schemaName);

            var winner = await ExportAndSampleOverlapPixelAsync(
                store, [ids.West, ids.OverlapNewest, ids.East],
                RasterMergeStrategy.Newest, RasterMosaicOrdering.Seamline);

            winner.Should().Be(20, "the seamline clips overlap-newest out of the contested column");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportMosaicAsync_SeamlineOrdering_MissingSeamlineContributesFullFootprint()
    {
        var (schemaName, ids) = await SeedMosaicStackAsync();
        try
        {
            await CreateFootprintsTableAsync(schemaName);
            // No footprint rows at all: every raster contributes its full pixels, so the seamline
            // ordering degrades to the default newest-wins result (5).
            var store = CreateStore(schemaName);

            var winner = await ExportAndSampleOverlapPixelAsync(
                store, [ids.West, ids.OverlapNewest, ids.East],
                RasterMergeStrategy.Newest, RasterMosaicOrdering.Seamline);

            winner.Should().Be(5, "with no seamline rows the newest raster still wins the overlap");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportImageAsync_WithSlopeTerrainFunction_ProducesSingleAnalyticBand()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            var rasterId = await InsertFloatRasterAsync(schemaName);
            var store = CreateStore(schemaName);

            // The 2x2 elevation gradient (0/10/20/30) yields a non-flat slope surface. The
            // inline terrain function must collapse it to one analytic band via ST_Slope.
            var result = await store.ExportImageAsync(
                    LayerId,
                    rasterId,
                    new RasterQuery
                    {
                        OutputFormat = RasterFormat.TIFF,
                        Terrain = new RasterTerrainFunction { Method = RasterTerrainMethod.Slope },
                    })
                .ConfigureAwait(false);

            result.Data.Should().NotBeEmpty();
            var bandCount = await GetExportedBandCountAsync(schemaName, result.Data);
            bandCount.Should().Be(1);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ExportMosaicAsync_WithBandArithmeticNdvi_CollapsesToSingleAnalyticBand()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            // Two overlapping 2-band rasters so the mosaic path (not the single-raster path) runs.
            var first = await InsertTwoBandRasterAsync(schemaName, upperLeftX: 0, visible: 50, infrared: 200);
            var second = await InsertTwoBandRasterAsync(schemaName, upperLeftX: 1, visible: 60, infrared: 180);
            var store = CreateStore(schemaName);

            // NDVI over visible band1 and infrared band2 must export a single analytic band.
            var result = await store.ExportMosaicAsync(
                    LayerId,
                    [first, second],
                    RasterMergeStrategy.Newest,
                    new RasterQuery
                    {
                        OutputFormat = RasterFormat.TIFF,
                        BandArithmetic = new RasterBandArithmetic
                        {
                            VisibleBand = 1,
                            InfraredBand = 2,
                            Method = RasterBandArithmeticMethod.Ndvi,
                        },
                    })
                .ConfigureAwait(false);

            result.Data.Should().NotBeEmpty();
            var bandCount = await GetExportedBandCountAsync(schemaName, result.Data);
            bandCount.Should().Be(1);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task<long> InsertTwoBandRasterAsync(
        string schemaName, double upperLeftX, double visible, double infrared)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO raster_data (layer_id, name, raster, acquisition_date, created_at)
            SELECT @layerId,
                   'two-band',
                   ST_AddBand(
                       ST_AddBand(
                           ST_MakeEmptyRaster(2, 2, @upperLeftX, 2, 1, -1, 0, 0, 4326),
                           '32BF'::text, @visible, NULL),
                       '32BF'::text, @infrared, NULL),
                   NOW(),
                   NOW()
            RETURNING id;
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        command.Parameters.AddWithValue("upperLeftX", upperLeftX);
        command.Parameters.AddWithValue("visible", visible);
        command.Parameters.AddWithValue("infrared", infrared);
        return (long)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    private PostgresRasterStore CreateStore(string schemaName)
        => new(
            new FixtureConnectionProvider(fixture.DataSource),
            NullLogger<PostgresRasterStore>.Instance,
            FixtureBypassDatabaseSchemaGuard.Instance,
            schemaName);

    private async Task CreateFootprintsTableAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS raster_footprints (
                raster_data_id BIGINT PRIMARY KEY,
                footprint geometry NOT NULL,
                seamline geometry,
                srid INTEGER NOT NULL,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                updated_at TIMESTAMPTZ
            );
            """;
        await command.ExecuteNonQueryAsync();
    }

    private async Task InsertFootprintAsync(
        string schemaName,
        long rasterId,
        (double MinX, double MinY, double MaxX, double MaxY) seamlineEnvelope)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO raster_footprints (raster_data_id, footprint, seamline, srid)
            VALUES (
                @rasterId,
                ST_MakeEnvelope(@minX, @minY, @maxX, @maxY, 4326),
                ST_MakeEnvelope(@minX, @minY, @maxX, @maxY, 4326),
                4326
            );
            """;
        command.Parameters.AddWithValue("rasterId", rasterId);
        command.Parameters.AddWithValue("minX", seamlineEnvelope.MinX);
        command.Parameters.AddWithValue("minY", seamlineEnvelope.MinY);
        command.Parameters.AddWithValue("maxX", seamlineEnvelope.MaxX);
        command.Parameters.AddWithValue("maxY", seamlineEnvelope.MaxY);
        await command.ExecuteNonQueryAsync();
    }

    private async Task CreateSensorMetadataTableAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS raster_sensor_metadata (
                raster_data_id BIGINT PRIMARY KEY,
                sensor_name VARCHAR(255),
                camera_model VARCHAR(255),
                interior_orientation JSONB,
                exterior_orientation JSONB,
                rpc JSONB,
                dem_source VARCHAR(512),
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            """;
        await command.ExecuteNonQueryAsync();
    }

    private async Task InsertSensorOffNadirAsync(string schemaName, long rasterId, double offNadirAngle)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO raster_sensor_metadata (raster_data_id, exterior_orientation)
            VALUES (@rasterId, jsonb_build_object('offNadirAngle', @angle));
            """;
        command.Parameters.AddWithValue("rasterId", rasterId);
        command.Parameters.AddWithValue("angle", offNadirAngle);
        await command.ExecuteNonQueryAsync();
    }

    // Exports the full mosaic (no clip, so original raster envelopes drive Northwest ordering),
    // re-imports the GeoTIFF, and samples the contested pixel in the west↔overlap-newest overlap
    // column at world point (1.5, 1.5).
    private async Task<double> ExportAndSampleOverlapPixelAsync(
        PostgresRasterStore store,
        long[] rasterIds,
        RasterMergeStrategy mergeStrategy,
        RasterMosaicOrdering ordering,
        RasterMosaicAttributeSort? attributeSort = null)
    {
        var result = await store.ExportMosaicAsync(
                LayerId,
                rasterIds,
                mergeStrategy,
                new RasterQuery { OutputFormat = RasterFormat.TIFF },
                ordering,
                attributeSort)
            .ConfigureAwait(false);

        result.Data.Should().NotBeEmpty();
        return await SamplePixelAsync(_currentSchema!, result.Data, x: 1.5, y: 1.5);
    }

    private async Task<double> SamplePixelAsync(string schemaName, byte[] exportedRaster, double x, double y)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ST_Value(ST_FromGDALRaster(@data), 1, ST_SetSRID(ST_MakePoint(@x, @y), 4326));
            """;
        command.Parameters.AddWithValue("data", exportedRaster);
        command.Parameters.AddWithValue("x", x);
        command.Parameters.AddWithValue("y", y);
        return Convert.ToDouble(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private string? _currentSchema;

    private async Task<(string SchemaName, (long West, long OverlapNewest, long East) Ids)> SeedMosaicStackAsync()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        _currentSchema = schemaName;
        await CreateRasterTableAsync(schemaName);

        // Three 2x2 float rasters with offset extents and distinct acquisition dates, mirroring
        // the shared HoldIssue522MosaicAsync fixture: west [0,2] value 20 (oldest), overlap-newest
        // [1,3] value 5 (newest), east [2,4] value 40.
        var west = await InsertConstantRasterAsync(
            schemaName, "west", upperLeftX: 0, value: 20,
            acquisition: DateTimeOffset.Parse("2024-01-01T00:00:00Z", CultureInfo.InvariantCulture));
        var overlapNewest = await InsertConstantRasterAsync(
            schemaName, "overlap-newest", upperLeftX: 1, value: 5,
            acquisition: DateTimeOffset.Parse("2024-02-01T00:00:00Z", CultureInfo.InvariantCulture));
        var east = await InsertConstantRasterAsync(
            schemaName, "east", upperLeftX: 2, value: 40,
            acquisition: DateTimeOffset.Parse("2024-01-15T00:00:00Z", CultureInfo.InvariantCulture));

        return (schemaName, (west, overlapNewest, east));
    }

    private async Task<long> InsertConstantRasterAsync(
        string schemaName,
        string name,
        double upperLeftX,
        double value,
        DateTimeOffset acquisition)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO raster_data (layer_id, name, raster, acquisition_date, created_at)
            SELECT @layerId,
                   @name,
                   ST_AddBand(
                       ST_MakeEmptyRaster(2, 2, @upperLeftX, 2, 1, -1, 0, 0, 4326),
                       '32BF'::text,
                       @value,
                       NULL
                   ),
                   @acquisition,
                   @acquisition
            RETURNING id;
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("upperLeftX", upperLeftX);
        command.Parameters.AddWithValue("value", value);
        command.Parameters.AddWithValue("acquisition", acquisition.UtcDateTime);
        return (long)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    private async Task<int> GetExportedBandCountAsync(string schemaName, byte[] exportedRaster)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ST_NumBands(ST_FromGDALRaster(@data));";
        command.Parameters.AddWithValue("data", exportedRaster);
        return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    [IntegrationTest]
    public async Task ExportImageAsync_WithRenderingClip_MasksOutputToClipGeometry()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            var rasterId = await InsertFloatRasterAsync(schemaName);
            var store = new PostgresRasterStore(
                new FixtureConnectionProvider(fixture.DataSource),
                NullLogger<PostgresRasterStore>.Instance,
                FixtureBypassDatabaseSchemaGuard.Instance,
                schemaName);

            // Raster x[0,1] holds 0 (top) / 20 (bottom); x[1,2] holds 10 / 30.
            // A renderingRule Clip to the left column must keep only {0, 20}.
            var result = await store.ExportImageAsync(
                    LayerId,
                    rasterId,
                    new RasterQuery
                    {
                        OutputFormat = RasterFormat.TIFF,
                        RenderingClip = new RasterClipRegion
                        {
                            Geometry = CreateEnvelopeWkb(0, 0, 1, 2),
                            Srid = 4326,
                        },
                    })
                .ConfigureAwait(false);

            result.Data.Should().NotBeEmpty();

            var (count, min, max) = await SummarizeValidPixelsAsync(schemaName, result.Data);
            count.Should().Be(2);
            min.Should().Be(0);
            max.Should().Be(20);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    // Esri clients paint exportImage pixels across the requested bbox, so a bbox reaching past
    // the raster must return an image covering the whole bbox with NoData outside the data.
    // Fixture: a 2x2 8BUI raster over x[0,10] y[0,10] (5-degree pixels, NoData 255) holding 1 2 / 3 4.
    // bbox [-10,10] at 40x40 gives 0.5-degree output pixels whose grid lines land on 0, so the data is
    // exactly the upper-right 20x20 pixels (400 valid) and the other three quadrants are NoData.
    [IntegrationTest]
    public async Task ExportImageAsync_WithCoverClipExtent_CoversRequestedBboxWithNoDataOutsideRaster()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            var rasterId = await InsertQuadrantRasterAsync(schemaName);
            var store = CreateStore(schemaName);
            var query = CreateCoverClipQuery(-10, -10, 10, 10, width: 40, height: 40);

            var result = await store.ExportImageAsync(LayerId, rasterId, query).ConfigureAwait(false);

            result.Width.Should().Be(40);
            result.Height.Should().Be(40);
            result.Srid.Should().Be(4326);
            var extent = result.Extent ?? throw new InvalidOperationException("export extent was not produced");
            extent.XMin.Should().BeApproximately(-10, 1e-9);
            extent.YMin.Should().BeApproximately(-10, 1e-9);
            extent.XMax.Should().BeApproximately(10, 1e-9);
            extent.YMax.Should().BeApproximately(10, 1e-9);

            var probe = await ProbeExportedRasterAsync(
                schemaName,
                result.Data,
                srid: 4326,
                (2.25, 7.25), (7.25, 7.25), (2.25, 2.25), (7.25, 2.25),
                (-4.75, 4.75), (4.75, -4.75), (-4.75, -4.75));

            probe.Width.Should().Be(40);
            probe.Height.Should().Be(40);
            probe.XMin.Should().BeApproximately(-10, 1e-9);
            probe.YMin.Should().BeApproximately(-10, 1e-9);
            probe.XMax.Should().BeApproximately(10, 1e-9);
            probe.YMax.Should().BeApproximately(10, 1e-9);
            probe.NoData.Should().Be(255);
            probe.ValidPixels.Should().Be(400);
            probe.Values.Should().Equal(1, 2, 3, 4, null, null, null);

            // Without CoverClipExtent the store keeps trim semantics (WCS/Coverages): the output is
            // the bbox-raster intersection only.
            var trimmed = await store.ExportImageAsync(LayerId, rasterId, query with { CoverClipExtent = false }).ConfigureAwait(false);
            var trimmedExtent = trimmed.Extent ?? throw new InvalidOperationException("trimmed export extent was not produced");
            trimmedExtent.XMin.Should().BeApproximately(0, 1e-9);
            trimmedExtent.YMin.Should().BeApproximately(0, 1e-9);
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
                INSERT INTO raster_data (layer_id, name, raster, acquisition_date, created_at)
                SELECT @layerId, 'native-seam', ST_SetValue(ST_SetValue(
                    ST_AddBand(ST_MakeEmptyRaster(520, 1, 0, 1, 1, -1, 0, 0, 4326),
                               '16BUI'::text, 7::float8, 65535::float8),
                    1, 257, 1, 65535::float8), 1, 258, 1, 0::float8), NOW(), NOW()
                RETURNING id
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
                INSERT INTO raster_data (layer_id, name, raster, acquisition_date, created_at)
                VALUES (@layerId, 'no-bands', ST_MakeEmptyRaster(2, 2, 0, 10, 5, -5, 0, 0, 4326), NOW(), NOW())
                RETURNING id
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

    // Cover clip with imageSR: the bbox is reprojected into the output SRID and the image covers that
    // envelope. Expected Web Mercator ordinates use the spherical closed form, independent of PostGIS.
    [IntegrationTest]
    public async Task ExportImageAsync_WithCoverClipExtentAndOutputSrid_CoversReprojectedBbox()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            var rasterId = await InsertQuadrantRasterAsync(schemaName);
            var store = CreateStore(schemaName);

            var result = await store.ExportImageAsync(
                    LayerId,
                    rasterId,
                    CreateCoverClipQuery(-10, -10, 10, 10, width: 64, height: 64) with { OutputSrid = 3857 })
                .ConfigureAwait(false);

            var (minX, minY) = ToWebMercator(-10, -10);
            var (maxX, maxY) = ToWebMercator(10, 10);
            var upperLeftData = ToWebMercator(2.5, 7.5);
            var lowerRightData = ToWebMercator(7.5, 2.5);
            var outsideData = ToWebMercator(-5, -5);

            result.Width.Should().Be(64);
            result.Height.Should().Be(64);
            result.Srid.Should().Be(3857);

            var probe = await ProbeExportedRasterAsync(
                schemaName, result.Data, srid: 3857, upperLeftData, lowerRightData, outsideData);

            probe.XMin.Should().BeApproximately(minX, 1e-3);
            probe.YMin.Should().BeApproximately(minY, 1e-3);
            probe.XMax.Should().BeApproximately(maxX, 1e-3);
            probe.YMax.Should().BeApproximately(maxY, 1e-3);

            // The data quadrant is exactly half of each axis (Mercator maps 0 to 0), so 32x32 pixels.
            probe.ValidPixels.Should().Be(32 * 32);
            probe.Values.Should().Equal(1, 4, null);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    // Cover clip on the mosaic path: west x[0,2] = 20, overlap-newest x[1,3] = 5 (newest), east x[2,4] = 40,
    // all y[0,2]. bbox [-4,-2,4,2] at 80x40 gives 0.1-degree pixels; the data covers x[0,4] y[0,2],
    // i.e. 40x20 = 800 valid pixels, and the newest raster wins the overlaps.
    [IntegrationTest]
    public async Task ExportMosaicAsync_WithCoverClipExtent_CoversRequestedBboxWithNoDataOutsideRasters()
    {
        var (schemaName, ids) = await SeedMosaicStackAsync();
        try
        {
            var store = CreateStore(schemaName);

            var result = await store.ExportMosaicAsync(
                    LayerId,
                    [ids.West, ids.OverlapNewest, ids.East],
                    RasterMergeStrategy.Newest,
                    CreateCoverClipQuery(-4, -2, 4, 2, width: 80, height: 40),
                    RasterMosaicOrdering.AcquisitionNewest)
                .ConfigureAwait(false);

            result.Width.Should().Be(80);
            result.Height.Should().Be(40);

            var probe = await ProbeExportedRasterAsync(
                schemaName,
                result.Data,
                srid: 4326,
                (0.55, 1.05), (1.55, 1.05), (2.55, 1.05), (3.55, 1.05),
                (-2.05, 1.05), (2.05, -1.05));

            probe.Width.Should().Be(80);
            probe.Height.Should().Be(40);
            probe.XMin.Should().BeApproximately(-4, 1e-9);
            probe.YMin.Should().BeApproximately(-2, 1e-9);
            probe.XMax.Should().BeApproximately(4, 1e-9);
            probe.YMax.Should().BeApproximately(2, 1e-9);
            probe.ValidPixels.Should().Be(800);
            probe.Values.Should().Equal(20, 5, 5, 40, null, null);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    // A bbox strictly inside the raster must still come back at exactly the requested size and
    // extent, fully covered. Fixture: the 2x2 quadrant raster over x[0,10] y[0,10] (5-degree pixels,
    // 1 2 / 3 4). bbox [3,9] at 12x12 gives 0.5-degree output pixels. Every edge of the bbox cuts
    // through a source pixel, and only the upper-right source pixel has its centre inside the bbox.
    [IntegrationTest]
    public async Task ExportImageAsync_WithCoverClipExtentInsideRaster_ReturnsRequestedSizeAndExtentFullyCovered()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            var rasterId = await InsertQuadrantRasterAsync(schemaName);
            var store = CreateStore(schemaName);

            var result = await store.ExportImageAsync(
                    LayerId, rasterId, CreateCoverClipQuery(3, 3, 9, 9, width: 12, height: 12))
                .ConfigureAwait(false);

            result.Width.Should().Be(12);
            result.Height.Should().Be(12);
            var extent = result.Extent ?? throw new InvalidOperationException("export extent was not produced");
            extent.XMin.Should().BeApproximately(3, 1e-9);
            extent.YMin.Should().BeApproximately(3, 1e-9);
            extent.XMax.Should().BeApproximately(9, 1e-9);
            extent.YMax.Should().BeApproximately(9, 1e-9);

            var probe = await ProbeExportedRasterAsync(
                schemaName,
                result.Data,
                srid: 4326,
                (3.25, 8.75), (8.75, 8.75), (3.25, 3.25), (8.75, 3.25));

            probe.Width.Should().Be(12);
            probe.Height.Should().Be(12);
            probe.XMin.Should().BeApproximately(3, 1e-9);
            probe.YMin.Should().BeApproximately(3, 1e-9);
            probe.XMax.Should().BeApproximately(9, 1e-9);
            probe.YMax.Should().BeApproximately(9, 1e-9);
            probe.ValidPixels.Should().Be(12 * 12, "the bbox lies inside the raster, so no output pixel is NoData");
            probe.Values.Should().Equal(1, 2, 3, 4);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    // Inside-raster bbox, mosaic path: west x[0,2] = 20, overlap-newest x[1,3] = 5 (newest), east x[2,4] = 40,
    // all y[0,2] with 1-degree pixels. bbox [0.6,0.6,3.4,1.4] at 28x8 gives 0.1-degree pixels. No source
    // pixel centre lies inside the bbox vertically, yet the bbox is fully covered by data.
    [IntegrationTest]
    public async Task ExportMosaicAsync_WithCoverClipExtentInsideRasters_ReturnsRequestedSizeAndExtentFullyCovered()
    {
        var (schemaName, ids) = await SeedMosaicStackAsync();
        try
        {
            var store = CreateStore(schemaName);

            var result = await store.ExportMosaicAsync(
                    LayerId,
                    [ids.West, ids.OverlapNewest, ids.East],
                    RasterMergeStrategy.Newest,
                    CreateCoverClipQuery(0.6, 0.6, 3.4, 1.4, width: 28, height: 8),
                    RasterMosaicOrdering.AcquisitionNewest)
                .ConfigureAwait(false);

            result.Width.Should().Be(28);
            result.Height.Should().Be(8);

            var probe = await ProbeExportedRasterAsync(
                schemaName,
                result.Data,
                srid: 4326,
                (0.65, 1.05), (1.55, 1.05), (2.55, 0.65), (3.35, 1.35));

            probe.Width.Should().Be(28);
            probe.Height.Should().Be(8);
            probe.XMin.Should().BeApproximately(0.6, 1e-9);
            probe.YMin.Should().BeApproximately(0.6, 1e-9);
            probe.XMax.Should().BeApproximately(3.4, 1e-9);
            probe.YMax.Should().BeApproximately(1.4, 1e-9);
            probe.ValidPixels.Should().Be(28 * 8, "the bbox lies inside the mosaic, so no output pixel is NoData");
            probe.Values.Should().Equal(20, 5, 5, 40);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportImageAsync_WithRotatedRaster_RetainsPixelsTouchingTheFrame(bool mosaic)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            long rasterId;
            await using (var connection = await fixture.GetConnectionAsync(schemaName))
            await using (var command = connection.CreateCommand())
            {
                // Forty-five-degree rotation with unequal pixel dimensions: columns
                // span (1,1), rows (10,-10). The bbox is inside pixels in the first row
                // and columns 5/6, whose centres have X=9.5/10.5. Expanding the bbox's
                // X range by ST_PixelWidth (sqrt(2)) discards both required pixels.
                command.CommandText = """
                    INSERT INTO raster_data (layer_id, name, raster, acquisition_date, created_at)
                    VALUES (@layerId, 'rotated',
                        ST_AddBand(ST_MakeEmptyRaster(10, 5, 0, 20, 1, -10, 10, 1, 4326),
                            '8BUI'::text, 42, 255), NOW(), NOW())
                    RETURNING id;
                    """;
                command.Parameters.AddWithValue("layerId", LayerId);
                rasterId = (long)(await command.ExecuteScalarAsync())!;
            }

            var store = CreateStore(schemaName);
            var query = CreateCoverClipQuery(5.8, 23.8, 6.2, 24.2, width: 10, height: 20);
            var result = mosaic
                ? await store.ExportMosaicAsync(LayerId, [rasterId], RasterMergeStrategy.Newest, query, RasterMosaicOrdering.AcquisitionNewest)
                : await store.ExportImageAsync(LayerId, rasterId, query);

            result.Width.Should().Be(10);
            result.Height.Should().Be(20);
            var probe = await ProbeExportedRasterAsync(schemaName, result.Data, 4326, (5.82, 24.18), (6.18, 23.82));
            probe.XMin.Should().BeApproximately(5.8, 1e-9);
            probe.YMin.Should().BeApproximately(23.8, 1e-9);
            probe.XMax.Should().BeApproximately(6.2, 1e-9);
            probe.YMax.Should().BeApproximately(24.2, 1e-9);
            probe.ValidPixels.Should().Be(200, "the requested frame lies entirely inside the rotated raster");
            probe.Values.Should().Equal(42, 42);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    // An Esri start,end time extent selects the newest acquisition batch inside the window.
    [IntegrationTest]
    public async Task QueryRastersAsync_WithTimeExtent_SelectsNewestBatchInsideWindow()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreQueryTests));
        try
        {
            await CreateRasterTableAsync(schemaName);
            await InsertRasterAsync(schemaName, "jan", DateTimeOffset.Parse("2024-01-01T00:00:00Z", CultureInfo.InvariantCulture), 0, 1);
            await InsertRasterAsync(schemaName, "feb", DateTimeOffset.Parse("2024-02-01T00:00:00Z", CultureInfo.InvariantCulture), 0, 1);
            await InsertRasterAsync(schemaName, "mar", DateTimeOffset.Parse("2024-03-01T00:00:00Z", CultureInfo.InvariantCulture), 0, 1);
            var store = CreateStore(schemaName);

            async Task<string[]> SelectAsync(string? start, string? end)
            {
                var rasters = await store.QueryRastersAsync(
                    LayerId,
                    new RasterSelectionQuery
                    {
                        TimeStart = start is null ? null : DateTimeOffset.Parse(start, CultureInfo.InvariantCulture),
                        Timestamp = end is null ? null : DateTimeOffset.Parse(end, CultureInfo.InvariantCulture)
                    }).ConfigureAwait(false);
                return rasters.Select(raster => raster.Name).ToArray();
            }

            (await SelectAsync("2024-01-15T00:00:00Z", "2024-02-15T00:00:00Z")).Should().Equal("feb");
            (await SelectAsync("2024-02-15T00:00:00Z", null)).Should().Equal("mar");
            (await SelectAsync(null, "2024-02-15T00:00:00Z")).Should().Equal("feb");
            (await SelectAsync("2024-01-02T00:00:00Z", "2024-01-20T00:00:00Z")).Should().BeEmpty(
                "no acquisition falls inside the window, so an older batch must not leak in");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private static RasterQuery CreateCoverClipQuery(double minX, double minY, double maxX, double maxY, int width, int height)
        => new()
        {
            OutputFormat = RasterFormat.TIFF,
            ClipRegion = new RasterClipRegion
            {
                Geometry = CreateEnvelopeWkb(minX, minY, maxX, maxY),
                Srid = 4326,
            },
            CoverClipExtent = true,
            OutputWidth = width,
            OutputHeight = height,
            ResamplingAlgorithm = ResamplingAlgorithm.NearestNeighbor,
        };

    private static (double X, double Y) ToWebMercator(double lon, double lat)
    {
        const double earthRadius = 6378137.0;
        return (
            lon * Math.PI / 180.0 * earthRadius,
            Math.Log(Math.Tan(Math.PI / 4.0 + lat * Math.PI / 360.0)) * earthRadius);
    }

    private sealed record ExportedRasterProbe(
        int Width,
        int Height,
        double XMin,
        double YMin,
        double XMax,
        double YMax,
        long ValidPixels,
        double? NoData,
        double?[] Values);

    private async Task<ExportedRasterProbe> ProbeExportedRasterAsync(
        string schemaName,
        byte[] exportedRaster,
        int srid,
        params (double X, double Y)[] points)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH decoded AS (SELECT ST_FromGDALRaster(@data, @srid) AS rast)
            SELECT ST_Width(rast),
                   ST_Height(rast),
                   ST_XMin(ST_Envelope(rast)),
                   ST_YMin(ST_Envelope(rast)),
                   ST_XMax(ST_Envelope(rast)),
                   ST_YMax(ST_Envelope(rast)),
                   COALESCE((ST_SummaryStats(rast, 1, true)).count, 0),
                   ST_BandNoDataValue(rast, 1),
                   ARRAY(
                       SELECT ST_Value(rast, 1, ST_SetSRID(ST_MakePoint(p.x, p.y), @srid))
                       FROM unnest(@xs, @ys) WITH ORDINALITY AS p(x, y, ord)
                       ORDER BY p.ord)
            FROM decoded;
            """;
        command.Parameters.AddWithValue("data", exportedRaster);
        command.Parameters.AddWithValue("srid", srid);
        command.Parameters.AddWithValue("xs", points.Select(point => point.X).ToArray());
        command.Parameters.AddWithValue("ys", points.Select(point => point.Y).ToArray());
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return new ExportedRasterProbe(
            reader.GetInt32(0),
            reader.GetInt32(1),
            reader.GetDouble(2),
            reader.GetDouble(3),
            reader.GetDouble(4),
            reader.GetDouble(5),
            reader.GetInt64(6),
            reader.IsDBNull(7) ? null : reader.GetDouble(7),
            reader.GetFieldValue<double?[]>(8));
    }

    private async Task<long> InsertQuadrantRasterAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO raster_data (layer_id, name, raster, acquisition_date, created_at)
            SELECT @layerId,
                   'quadrant',
                   ST_SetValues(
                       ST_AddBand(ST_MakeEmptyRaster(2, 2, 0, 10, 5, -5, 0, 0, 4326), '8BUI'::text, 0, 255),
                       1, 1, 1, ARRAY[[1, 2], [3, 4]]::double precision[][]),
                   NOW(),
                   NOW()
            RETURNING id;
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        return (long)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    private async Task<(long Count, double Min, double Max)> SummarizeValidPixelsAsync(string schemaName, byte[] exportedRaster)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (stats).count AS pixel_count, (stats).min AS min_value, (stats).max AS max_value
            FROM (SELECT ST_SummaryStats(ST_FromGDALRaster(@data), 1, true) AS stats) summarized;
            """;
        command.Parameters.AddWithValue("data", exportedRaster);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt64(0), reader.GetDouble(1), reader.GetDouble(2));
    }

    private async Task CreateRasterStatisticsTableAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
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
    }

    private async Task<long> InsertFloatRasterAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO raster_data (layer_id, name, raster, acquisition_date, created_at)
            SELECT @layerId,
                   'float-stretch',
                   ST_SetValue(
                       ST_SetValue(
                           ST_SetValue(
                               ST_SetValue(
                                   ST_AddBand(
                                       ST_MakeEmptyRaster(2, 2, 0, 2, 1, -1, 0, 0, 4326),
                                       '32BF'::text, 0, NULL),
                                   1, 1, 1, 0::double precision),
                               1, 2, 1, 10::double precision),
                           1, 1, 2, 20::double precision),
                       1, 2, 2, 30::double precision),
                   NOW(),
                   NOW()
            RETURNING id;
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        return (long)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    private async Task<long> InsertImageServerProbeRasterAsync(string schemaName, int width = 64, int height = 64)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO raster_data (layer_id, name, raster, acquisition_date, created_at)
            SELECT @layerId,
                   'image-server-probe',
                   ST_AddBand(
                       ST_MakeEmptyRaster(@width, @height, -123, 39, 0.03125, -0.03125, 0, 0, 4326),
                       '8BUI'::text,
                       7,
                       NULL
                   ),
                   NOW(),
                   NOW()
            RETURNING id;
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        command.Parameters.AddWithValue("width", width);
        command.Parameters.AddWithValue("height", height);
        return (long)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    private async Task<(string PixelType, double Min, double Max)> SummarizeExportedRasterAsync(
        string schemaName,
        byte[] exportedRaster)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ST_BandPixelType(rast, 1) AS pixel_type,
                   (stats).min AS min_value,
                   (stats).max AS max_value
            FROM (
                SELECT rast, ST_SummaryStats(rast, 1, false) AS stats
                FROM (SELECT ST_FromGDALRaster(@data) AS rast) decoded
            ) summarized;
            """;
        command.Parameters.AddWithValue("data", exportedRaster);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetString(0), reader.GetDouble(1), reader.GetDouble(2));
    }

    private async Task CreateRasterTableAsync(string schemaName)
    {
        await fixture.CreateRasterDataTableAsync(schemaName);
    }

    private async Task InsertRasterAsync(
        string schemaName,
        string name,
        DateTimeOffset acquisitionDate,
        double upperLeftX,
        double upperLeftY)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO raster_data (layer_id, name, raster, acquisition_date, created_at)
            SELECT @layerId,
                   @name,
                   ST_AddBand(
                       ST_MakeEmptyRaster(1, 1, @upperLeftX, @upperLeftY, 1, -1, 0, 0, 4326),
                       '8BUI'::text,
                       7,
                       NULL
                   ),
                   @acquisitionDate,
                   @createdAt;
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("upperLeftX", upperLeftX);
        command.Parameters.AddWithValue("upperLeftY", upperLeftY);
        command.Parameters.AddWithValue("acquisitionDate", acquisitionDate.UtcDateTime);
        command.Parameters.AddWithValue("createdAt", acquisitionDate.UtcDateTime);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> InsertMultiBandRasterAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO raster_data (layer_id, name, raster, acquisition_date, created_at)
            SELECT @layerId,
                   'multi-band',
                   ST_AddBand(
                       ST_AddBand(
                           ST_MakeEmptyRaster(2, 2, 0, 2, 1, -1, 0, 0, 4326),
                           '8BUI'::text,
                           10,
                           NULL
                       ),
                       '8BUI'::text,
                       20,
                       NULL
                   ),
                   NOW(),
                   NOW()
            RETURNING id;
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        return (long)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    private static byte[] CreateEnvelopeWkb(double minX, double minY, double maxX, double maxY)
    {
        var factory = new GeometryFactory();
        return new WKBWriter().Write(factory.CreatePolygon(
        [
            new Coordinate(minX, minY),
            new Coordinate(maxX, minY),
            new Coordinate(maxX, maxY),
            new Coordinate(minX, maxY),
            new Coordinate(minX, minY)
        ]));
    }

    private sealed class FixtureConnectionProvider(NpgsqlDataSource dataSource) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => dataSource.ConnectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
            => await dataSource.OpenConnectionAsync(cancellationToken);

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
}
