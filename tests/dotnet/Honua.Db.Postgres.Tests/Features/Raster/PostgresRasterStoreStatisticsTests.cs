// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[Collection("Database")]
public sealed partial class PostgresRasterStoreStatisticsTests(PostgresFixture fixture)
{
    private const int LayerId = 1639;

    [IntegrationTest]
    public async Task GetStatisticsAsync_WithoutPersistedRows_BackfillsAndServesPersistedValues()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var rasterId = await InsertConstantRasterAsync(schemaName, "single", value: 7, upperLeftX: 0);
            var store = CreateStore(schemaName);

            var first = await store.GetStatisticsAsync(LayerId, rasterId);

            first.Should().ContainSingle();
            first[0].Band.Should().Be(1);
            first[0].MinValue.Should().Be(7);
            first[0].MaxValue.Should().Be(7);
            first[0].MeanValue.Should().Be(7);
            first[0].ValidPixelCount.Should().Be(4);
            first[0].NoDataPixelCount.Should().Be(0);

            (await CountAsync(schemaName, "SELECT COUNT(*) FROM raster_statistics WHERE raster_data_id = " + rasterId))
                .Should().Be(1, "the first read must persist the computed statistics");

            // Tamper with the persisted row: a second read must serve the tampered value,
            // proving it does not recompute from the raster pixels.
            await ExecuteAsync(schemaName, $"UPDATE raster_statistics SET min_value = -123 WHERE raster_data_id = {rasterId}");

            var second = await store.GetStatisticsAsync(LayerId, rasterId);

            second.Should().ContainSingle();
            second[0].MinValue.Should().Be(-123);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task GetStatisticsAsync_RasterIdBelongingToDifferentLayer_ReturnsEmpty()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var rasterId = await InsertConstantRasterAsync(schemaName, "owned-raster", value: 7, upperLeftX: 0);
            var store = CreateStore(schemaName);

            // Seed persisted statistics under the owning layer first.
            (await store.GetStatisticsAsync(LayerId, rasterId)).Should().ContainSingle();

            var fromOtherLayer = await store.GetStatisticsAsync(LayerId + 1, rasterId);

            fromOtherLayer.Should().BeEmpty("persisted statistics must remain scoped to the raster's own layer");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task GetStatisticsAsync_WhenPersistenceFails_StillCountsNoData()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            await ExecuteAsync(schemaName, "ALTER TABLE raster_statistics ADD CONSTRAINT reject_insert CHECK (false)");
            var rasterId = await InsertConstantRasterAsync(schemaName, "partial", value: 7, upperLeftX: 0);
            await ExecuteAsync(schemaName, RasterBlockStorage.ReplaceRasterSql(
                "ST_SetValue(ST_SetBandNoDataValue(rd.raster, 1, -1), 1, 1, 1, -1)", $"rd.id = {rasterId}"));

            var stats = await CreateStore(schemaName).GetStatisticsAsync(LayerId, rasterId);

            stats.Should().ContainSingle();
            stats[0].MeanValue.Should().Be(7);
            stats[0].ValidPixelCount.Should().Be(3);
            stats[0].NoDataPixelCount.Should().Be(1);
            (await CountAsync(schemaName, "SELECT COUNT(*) FROM raster_statistics")).Should().Be(0);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task GetStatisticsAsync_ConcurrentColdReads_PersistExactlyOneRowSetPerBand()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            await ExecuteAsync(schemaName, "ALTER TABLE raster_statistics ADD COLUMN computation text DEFAULT current_query()");
            var rasterId = await InsertTwoBandRasterAsync(schemaName);
            var store = CreateStore(schemaName);

            var results = await Task.WhenAll(
                Enumerable.Range(0, 4).Select(_ => store.GetStatisticsAsync(LayerId, rasterId)));

            foreach (var result in results)
            {
                result.Should().HaveCount(2);
                result[0].MeanValue.Should().Be(10);
                result[1].MeanValue.Should().Be(20);
            }

            (await CountAsync(schemaName, "SELECT COUNT(*) FROM raster_statistics WHERE raster_data_id = " + rasterId))
                .Should().Be(2, "the advisory lock must guard against a thundering herd of writers");
            (await CountAsync(schemaName, "SELECT COUNT(*) FROM raster_statistics WHERE computation ILIKE '%ST_Union(%'"))
                .Should().Be(0, "cold reads should compute band statistics without stitching the source blocks together");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task GetMosaicStatisticsAsync_WithoutPersistedRows_BackfillsLayerStatisticsAndServesPersistedValues()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            await CoreMigrationTestFixture.ApplyRasterLayerStatisticsAsync(fixture, schemaName);
            var west = await InsertConstantRasterAsync(schemaName, "west", value: 10, upperLeftX: 0);
            var east = await InsertConstantRasterAsync(schemaName, "east", value: 30, upperLeftX: 2);
            var store = CreateStore(schemaName);

            var first = await store.GetMosaicStatisticsAsync(LayerId, [west, east], RasterMergeStrategy.Newest);

            first.Should().ContainSingle();
            first[0].MinValue.Should().Be(10);
            first[0].MaxValue.Should().Be(30);
            first[0].MeanValue.Should().Be(20);

            (await CountAsync(schemaName, $"SELECT COUNT(*) FROM raster_layer_statistics WHERE layer_id = {LayerId}"))
                .Should().Be(1, "the first mosaic read must persist the layer-level statistics");

            await ExecuteAsync(schemaName, $"UPDATE raster_layer_statistics SET max_value = 999 WHERE layer_id = {LayerId}");

            var second = await store.GetMosaicStatisticsAsync(LayerId, [west, east], RasterMergeStrategy.Newest);

            second.Should().ContainSingle();
            second[0].MaxValue.Should().Be(999, "repeat reads must serve the persisted snapshot, not recompute the mosaic");

            // The band filter must also be applied to persisted rows.
            var filtered = await store.GetMosaicStatisticsAsync(LayerId, [west, east], RasterMergeStrategy.Newest, bands: [2]);
            filtered.Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task GetMosaicStatisticsAsync_WhenRasterSetChanges_RecomputesAndPrunesStaleRows()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            await CoreMigrationTestFixture.ApplyRasterLayerStatisticsAsync(fixture, schemaName);
            var west = await InsertConstantRasterAsync(schemaName, "west", value: 10, upperLeftX: 0);
            var east = await InsertConstantRasterAsync(schemaName, "east", value: 30, upperLeftX: 2);
            var store = CreateStore(schemaName);

            var initial = await store.GetMosaicStatisticsAsync(LayerId, [west, east], RasterMergeStrategy.Newest);
            initial.Should().ContainSingle().Which.MaxValue.Should().Be(30);

            // A new raster joins the layer: the signature changes, the persisted snapshot
            // must be recomputed and stale rows for the old raster set pruned.
            var north = await InsertConstantRasterAsync(schemaName, "north", value: 50, upperLeftX: 4);

            var updated = await store.GetMosaicStatisticsAsync(LayerId, [west, east, north], RasterMergeStrategy.Newest);

            updated.Should().ContainSingle();
            updated[0].MaxValue.Should().Be(50);

            (await CountAsync(schemaName, $"SELECT COUNT(DISTINCT raster_signature) FROM raster_layer_statistics WHERE layer_id = {LayerId}"))
                .Should().Be(1, "stale signatures must be pruned when a new snapshot is persisted");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task UpdateRasterMetadataAsync_AcquisitionDateChange_InvalidatesCachedMosaicStatistics()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            await CoreMigrationTestFixture.ApplyRasterLayerStatisticsAsync(fixture, schemaName);
            var older = await InsertConstantRasterAsync(schemaName, "older", value: 10, upperLeftX: 0);
            var newer = await InsertConstantRasterAsync(schemaName, "newer", value: 40, upperLeftX: 0);
            await ExecuteAsync(schemaName, $"UPDATE raster_data SET acquisition_date = '2024-01-01T00:00:00Z' WHERE id = {older}");
            await ExecuteAsync(schemaName, $"UPDATE raster_data SET acquisition_date = '2025-01-01T00:00:00Z' WHERE id = {newer}");
            var store = CreateStore(schemaName);

            var before = await store.GetMosaicStatisticsAsync(LayerId, [older, newer], RasterMergeStrategy.Newest);
            before.Should().ContainSingle().Which.MaxValue.Should().Be(40);
            (await CountAsync(schemaName, $"SELECT COUNT(*) FROM raster_layer_statistics WHERE layer_id = {LayerId}")).Should().Be(1);

            await store.UpdateRasterMetadataAsync(
                LayerId,
                older,
                new RasterMetadataUpdate { AcquisitionDate = Optional.Of<DateTimeOffset?>(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)) });

            (await CountAsync(schemaName, $"SELECT COUNT(*) FROM raster_layer_statistics WHERE layer_id = {LayerId}")).Should().Be(0);
            var after = await store.GetMosaicStatisticsAsync(LayerId, [older, newer], RasterMergeStrategy.Newest);
            after.Should().ContainSingle().Which.MaxValue.Should().Be(10);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task GetClippedMosaicStatisticsAsync_MultibandRasters_ReturnsPerBandStatisticsForClip()
    {
        // The clipped-mosaic compute path (computeStatisticsHistograms over multiple rasters
        // with an AOI geometry) must not fail with Postgres 42703 ("column
        // effective_acquisition does not exist"): the clip `source` CTE has to project the
        // columns the ST_Union ORDER BY references.
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var west = await InsertThreeBandRasterAsync(schemaName, "west", band1: 200, band2: 120, band3: 60, upperLeftX: 0);
            var east = await InsertThreeBandRasterAsync(schemaName, "east", band1: 210, band2: 130, band3: 70, upperLeftX: 2);
            var store = CreateStore(schemaName);

            // AOI envelope falling strictly inside the west raster's footprint (one pixel),
            // so the clipped mosaic resolves to west's constant per-band values only.
            var clip = await MakeEnvelopeAsync(schemaName, 0, 0, 1, 1);

            var statistics = await store.GetClippedMosaicStatisticsAsync(
                LayerId,
                [west, east],
                RasterMergeStrategy.Newest,
                clip,
                clipSrid: 4326);

            statistics.Should().HaveCount(3, "the clipped mosaic must report all three bands");
            statistics[0].Band.Should().Be(1);
            statistics[0].MeanValue.Should().Be(200);
            statistics[1].Band.Should().Be(2);
            statistics[1].MeanValue.Should().Be(120);
            statistics[2].Band.Should().Be(3);
            statistics[2].MeanValue.Should().Be(60);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task GetStatisticsAsync_WithStretchRendering_ComputesStatsOverRenderedPixels()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var rasterId = await InsertGradientRasterAsync(schemaName);
            var store = CreateStore(schemaName);

            // Raw source statistics span the gradient 0..300.
            var raw = await store.GetStatisticsAsync(LayerId, rasterId);
            raw.Should().ContainSingle();
            raw[0].MinValue.Should().Be(0);
            raw[0].MaxValue.Should().Be(300);

            // A MinMax stretch rescales the band to 8-bit, so the rendered statistics must
            // be bounded to [0, 255] — proving the renderingRule was applied BEFORE stats.
            var rendering = new RasterIdentifyRendering(
                new RasterStretch { StretchType = RasterStretchType.MinMax }, null, null);
            var rendered = await store.GetStatisticsAsync(LayerId, rasterId, bands: null, rendering: rendering);

            rendered.Should().ContainSingle();
            rendered[0].MaxValue.Should().Be(255);
            rendered[0].MinValue.Should().BeInRange(0, 255);
            rendered[0].MinValue.Should().BeLessThan(255);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task GetClippedMosaicHistogramsAsync_MultibandRasters_ReturnsPerBandHistogramsForClip()
    {
        // The clipped-mosaic histogram path must not throw the same 42703 error.
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var west = await InsertThreeBandRasterAsync(schemaName, "west", band1: 200, band2: 120, band3: 60, upperLeftX: 0);
            var east = await InsertThreeBandRasterAsync(schemaName, "east", band1: 210, band2: 130, band3: 70, upperLeftX: 2);
            var store = CreateStore(schemaName);

            var clip = await MakeEnvelopeAsync(schemaName, 0, 0, 4, 2);

            var histograms = await store.GetClippedMosaicHistogramsAsync(
                LayerId,
                [west, east],
                RasterMergeStrategy.Newest,
                clip,
                clipSrid: 4326,
                bands: null,
                binCount: 16);

            histograms.Should().HaveCount(3, "the clipped mosaic must report all three bands");
            histograms.Select(h => h.Band).Should().Equal(1, 2, 3);
            histograms.Should().OnlyContain(h => h.Counts.Sum() > 0);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task GetHistogramsAsync_WithStretchRendering_BinsRenderedPixels()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var rasterId = await InsertGradientRasterAsync(schemaName);
            var store = CreateStore(schemaName);

            var rendering = new RasterIdentifyRendering(
                new RasterStretch { StretchType = RasterStretchType.MinMax }, null, null);
            var histograms = await store.GetHistogramsAsync(
                LayerId, rasterId, bands: null, binCount: 4, rendering: rendering);

            histograms.Should().ContainSingle();
            // The rendered (8-bit) histogram is bounded to 0..255, not the raw 0..300 source range,
            // proving the renderingRule was applied before binning.
            histograms[0].Max.Should().BeLessThanOrEqualTo(255);
            histograms[0].Counts.Sum().Should().BeGreaterThan(0, "the rendered gradient pixels are binned");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData(RasterMergeStrategy.Newest)]
    [InlineData(RasterMergeStrategy.Oldest)]
    [InlineData(RasterMergeStrategy.Average)]
    [InlineData(RasterMergeStrategy.Max)]
    [InlineData(RasterMergeStrategy.Min)]
    public async Task GetMosaicStatisticsAsync_WideGapRejectsBeforeUnionAndReleasesTransaction(RasterMergeStrategy strategy)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            await CoreMigrationTestFixture.ApplyRasterLayerStatisticsAsync(fixture, schemaName);
            var west = await InsertConstantRasterAsync(schemaName, "west", 10, 0);
            var far = await InsertConstantRasterAsync(schemaName, "far", 30, 200_000_000);
            var store = CreateStore(schemaName);

            var compute = () => store.GetMosaicStatisticsAsync(LayerId, [west, far], strategy);
            await compute.Should().ThrowAsync<RasterStatisticsBudgetExceededException>();
            (await CountAsync(schemaName, "SELECT COUNT(*) FROM raster_layer_statistics")).Should().Be(0);

            // Inspect exactly the SQL used in production, not an alternate simulated guard.
            await using (var connection = await fixture.GetConnectionAsync(schemaName))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "EXPLAIN (ANALYZE, FORMAT JSON) " + store.CreateMosaicStatisticsCommandText(strategy);
                command.Parameters.AddWithValue("layerId", LayerId);
                command.Parameters.AddWithValue("rasterIds", new[] { west, far });
                command.Parameters.AddWithValue("maximumStatisticsSampleSlots", PostgresRasterStatisticsOptions.MaximumDenseSampleSlots);
                using var plan = JsonDocument.Parse((string)(await command.ExecuteScalarAsync())!);
                var admittedScans = PlanNodes(plan.RootElement[0].GetProperty("Plan"))
                    .Where(node => node.TryGetProperty("CTE Name", out var name) && name.GetString() == "admitted_source")
                    .ToArray();
                admittedScans.Should().NotBeEmpty();
                admittedScans.Should().OnlyContain(node => node.GetProperty("Actual Rows").GetDouble() == 0,
                    "the aggregate must receive zero rows before any per-row alignment or ST_Union allocation");
            }

            var east = await InsertConstantRasterAsync(schemaName, "east", 30, 2);
            var admitted = await store.GetMosaicStatisticsAsync(LayerId, [west, east], strategy);
            admitted.Should().ContainSingle();
            admitted[0].ValidPixelCount.Should().Be(8);
            admitted[0].MinValue.Should().Be(10);
            admitted[0].MaxValue.Should().Be(30);
            admitted[0].MeanValue.Should().Be(20);
            admitted[0].StandardDeviation.Should().Be(10);
            (await CountAsync(schemaName, "SELECT COUNT(*) FROM raster_layer_statistics")).Should().Be(1);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData(RasterMergeStrategy.Newest, 10, 30, 25, 75)]
    [InlineData(RasterMergeStrategy.Oldest, 0, 10, 7.5, 18.75)]
    [InlineData(RasterMergeStrategy.Average, 10, 20, 16.25, 17.1875)]
    [InlineData(RasterMergeStrategy.Max, 10, 30, 25, 75)]
    [InlineData(RasterMergeStrategy.Min, 0, 10, 7.5, 18.75)]
    public async Task GetMosaicStatisticsAsync_AdmittedOverlapRetainsMergeNoDataAndValidZero(
        RasterMergeStrategy strategy, double minimum, double maximum, double mean, double variance)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            await CoreMigrationTestFixture.ApplyRasterLayerStatisticsAsync(fixture, schemaName);
            var west = await InsertConstantRasterAsync(schemaName, "west", 10, 0);
            var east = await InsertConstantRasterAsync(schemaName, "east", 30, 0);
            await using (var connection = await fixture.GetConnectionAsync(schemaName))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = $"""
                    {RasterBlockStorage.ReplaceRasterSql("ST_SetBandNoDataValue(rd.raster, 1, -9999)")};
                    {RasterBlockStorage.ReplaceRasterSql("ST_SetValue(rd.raster, 1, 2, 1, 0)", "rd.id = @west")};
                    UPDATE raster_data SET acquisition_date = '2024-01-01' WHERE id = @west;
                    {RasterBlockStorage.ReplaceRasterSql("ST_SetValue(rd.raster, 1, 1, 1, -9999)", "rd.id = @east")};
                    UPDATE raster_data SET acquisition_date = '2024-01-02' WHERE id = @east;
                    """;
                command.Parameters.AddWithValue("west", west);
                command.Parameters.AddWithValue("east", east);
                await command.ExecuteNonQueryAsync();
            }

            var result = await CreateStore(schemaName).GetMosaicStatisticsAsync(LayerId, [west, east], strategy);
            result.Should().ContainSingle();
            result[0].ValidPixelCount.Should().Be(4);
            result[0].MinValue.Should().Be(minimum);
            result[0].MaxValue.Should().Be(maximum);
            result[0].MeanValue.Should().BeApproximately(mean, 1e-7);
            result[0].StandardDeviation.Should().BeApproximately(Math.Sqrt(variance), 1e-7);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData(71, false)]
    [InlineData(72, true)]
    public async Task GetMosaicStatisticsAsync_BudgetCountsEveryBandAndAdmitsEquality(int limit, bool expectedAdmission)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            await CoreMigrationTestFixture.ApplyRasterLayerStatisticsAsync(fixture, schemaName);
            var west = await InsertThreeBandRasterAsync(schemaName, "west", 10, 20, 30, 0);
            var east = await InsertThreeBandRasterAsync(schemaName, "east", 30, 40, 50, 2);
            var store = CreateStore(schemaName, limit);
            if (!expectedAdmission)
            {
                var compute = () => store.GetMosaicStatisticsAsync(LayerId, [west, east], RasterMergeStrategy.Newest);
                await compute.Should().ThrowAsync<RasterStatisticsBudgetExceededException>();
                (await CountAsync(schemaName, "SELECT COUNT(*) FROM raster_layer_statistics")).Should().Be(0);
            }
            else
            {
                var result = await store.GetMosaicStatisticsAsync(LayerId, [west, east], RasterMergeStrategy.Newest);
                result.Should().HaveCount(3);
                result.Select(band => band.MeanValue).Should().Equal(20, 30, 40);
                result.Should().OnlyContain(band => band.ValidPixelCount == 8 && band.StandardDeviation == 10);
                // A persisted snapshot remains available even when a later operator lowers the limit.
                var cached = await CreateStore(schemaName, 1).GetMosaicStatisticsAsync(LayerId, [west, east], RasterMergeStrategy.Newest);
                cached.Should().BeEquivalentTo(result);
            }
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData("0", "1", "0")]
    [InlineData("NaN", "1", "0")]
    [InlineData("Infinity", "1", "0")]
    [InlineData("1", "1", "Infinity")]
    public async Task GetMosaicStatisticsAsync_InvalidHeaderRejectsWithoutDivisionOrUnion(string scaleX, string scaleY, string upperLeftX)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var raster = await InsertConstantRasterAsync(schemaName, "invalid", 10, 0);
            await using (var connection = await fixture.GetConnectionAsync(schemaName))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = RasterBlockStorage.ReplaceRasterSql(
                    "ST_SetUpperLeft(ST_SetScale(rd.raster, @sx::double precision, @sy::double precision), @x::double precision, 2)",
                    "rd.id = @id");
                command.Parameters.AddWithValue("sx", scaleX);
                command.Parameters.AddWithValue("sy", scaleY);
                command.Parameters.AddWithValue("x", upperLeftX);
                command.Parameters.AddWithValue("id", raster);
                await command.ExecuteNonQueryAsync();
            }

            var compute = () => CreateStore(schemaName).GetMosaicStatisticsAsync(LayerId, [raster], RasterMergeStrategy.Newest);
            await compute.Should().ThrowAsync<RasterStatisticsBudgetExceededException>();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData("1e-200", "-1e-200", "0", "SELECT '1e-200'::double precision * '1e-200'::double precision")]
    [InlineData("1", "-1", "1e-200", "SELECT power('1e-200'::double precision, 2)")]
    public async Task GetMosaicStatisticsAsync_TinyComponentRejectsBeforeFloatingUnderflow(
        string scaleX, string scaleY, string skewX, string originalUnsafeExpression)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            await CoreMigrationTestFixture.ApplyRasterLayerStatisticsAsync(fixture, schemaName);
            var raster = await InsertConstantRasterAsync(schemaName, "tiny", 10, 0);
            await using (var connection = await fixture.GetConnectionAsync(schemaName))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = originalUnsafeExpression;
                var unsafeCalculation = async () => await command.ExecuteScalarAsync();
                (await unsafeCalculation.Should().ThrowAsync<PostgresException>())
                    .Which.SqlState.Should().Be(PostgresErrorCodes.NumericValueOutOfRange);

                command.CommandText = RasterBlockStorage.ReplaceRasterSql(
                    "ST_SetUpperLeft(ST_SetSkew(ST_SetScale(rd.raster, @sx::double precision, @sy::double precision), @skew::double precision, 0), 0, 0)",
                    "rd.id = @id");
                command.Parameters.AddWithValue("sx", scaleX);
                command.Parameters.AddWithValue("sy", scaleY);
                command.Parameters.AddWithValue("skew", skewX);
                command.Parameters.AddWithValue("id", raster);
                await command.ExecuteNonQueryAsync();
            }

            var store = CreateStore(schemaName);
            var compute = () => store.GetMosaicStatisticsAsync(LayerId, [raster], RasterMergeStrategy.Newest);
            await compute.Should().ThrowAsync<RasterStatisticsBudgetExceededException>();
            (await CountAsync(schemaName, "SELECT COUNT(*) FROM raster_layer_statistics")).Should().Be(0);

            await using var planConnection = await fixture.GetConnectionAsync(schemaName);
            await using var planCommand = planConnection.CreateCommand();
            planCommand.CommandText = "EXPLAIN (ANALYZE, FORMAT JSON) "
                + store.CreateMosaicStatisticsCommandText(RasterMergeStrategy.Newest);
            planCommand.Parameters.AddWithValue("layerId", LayerId);
            planCommand.Parameters.AddWithValue("rasterIds", new[] { raster });
            planCommand.Parameters.AddWithValue("maximumStatisticsSampleSlots", PostgresRasterStatisticsOptions.MaximumDenseSampleSlots);
            using var plan = JsonDocument.Parse((string)(await planCommand.ExecuteScalarAsync())!);
            var admittedScans = PlanNodes(plan.RootElement[0].GetProperty("Plan"))
                .Where(node => node.TryGetProperty("CTE Name", out var name) && name.GetString() == "admitted_source")
                .ToArray();
            admittedScans.Should().NotBeEmpty();
            admittedScans.Should().OnlyContain(node => node.GetProperty("Actual Rows").GetDouble() == 0);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData("1e-69", "-1e-69", "2.5e-70")]
    [InlineData("1e69", "-1e69", "2.5e68")]
    public async Task GetMosaicStatisticsAsync_SafeExtremeComponentsRemainAdmitted(string scaleX, string scaleY, string skewX)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var raster = await InsertConstantRasterAsync(schemaName, "safe-extreme", 10, 0);
            await using (var connection = await fixture.GetConnectionAsync(schemaName))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = RasterBlockStorage.ReplaceRasterSql(
                    "ST_SetUpperLeft(ST_SetSkew(ST_SetScale(rd.raster, @sx::double precision, @sy::double precision), @skew::double precision, 0), 0, 0)",
                    "rd.id = @id");
                command.Parameters.AddWithValue("sx", scaleX);
                command.Parameters.AddWithValue("sy", scaleY);
                command.Parameters.AddWithValue("skew", skewX);
                command.Parameters.AddWithValue("id", raster);
                await command.ExecuteNonQueryAsync();
            }

            var result = await CreateStore(schemaName).GetMosaicStatisticsAsync(LayerId, [raster], RasterMergeStrategy.Newest);
            result.Should().ContainSingle();
            result[0].ValidPixelCount.Should().Be(4);
            result[0].MeanValue.Should().Be(10);
            result[0].StandardDeviation.Should().Be(0);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTheory]
    [InlineData("negative-x")]
    [InlineData("positive-y")]
    [InlineData("skew")]
    [InlineData("mixed-resolution")]
    [InlineData("fractional-origin")]
    public async Task AllocationEstimate_BoundsActualSmallPostgisMosaic(string gridCase)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var west = await InsertConstantRasterAsync(schemaName, "west", 10, 0);
            var east = await InsertConstantRasterAsync(schemaName, "east", 30, 2);
            var change = gridCase switch
            {
                "negative-x" => RasterBlockStorage.ReplaceRasterSql("ST_SetScale(rd.raster, -1, -1)"),
                "positive-y" => RasterBlockStorage.ReplaceRasterSql("ST_SetScale(rd.raster, 1, 1)"),
                "skew" => RasterBlockStorage.ReplaceRasterSql("ST_SetUpperLeft(ST_SetSkew(rd.raster, 0.25, 0.125), ST_UpperLeftX(rd.raster), CASE WHEN rd.name = 'east' THEN 2.25 ELSE 2 END)"),
                "mixed-resolution" => RasterBlockStorage.ReplaceRasterSql("ST_SetScale(rd.raster, 0.5, -0.5)", "rd.name = 'east'"),
                "fractional-origin" => RasterBlockStorage.ReplaceRasterSql("ST_SetUpperLeft(rd.raster, 2.25, 2)", "rd.name = 'east'"),
                _ => throw new ArgumentOutOfRangeException(nameof(gridCase))
            };
            await ExecuteAsync(schemaName, change);
            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                WITH source AS MATERIALIZED (
                    SELECT {RasterBlockStorage.AssembleRasterSql("rd")} AS rast, rd.id, rd.created_at,
                           COALESCE(rd.acquisition_date, rd.created_at) AS effective_acquisition
                    FROM raster_data rd WHERE rd.id = ANY(@ids)
                ),
                {RasterStatisticsAllocationSql.CreateCtes()},
                merged AS (
                    SELECT {RasterMosaicSql.CreateMosaicAggregateExpression(
                        RasterMergeStrategy.Newest,
                        new RasterMosaicExpressionOptions { AlignToSourceCte = "source" })} AS rast
                    FROM admitted_source
                )
                SELECT a.admitted, a.width, a.height, ST_Width(m.rast), ST_Height(m.rast)
                FROM allocation a CROSS JOIN merged m
                """;
            command.Parameters.AddWithValue("ids", new[] { west, east });
            command.Parameters.AddWithValue("maximumStatisticsSampleSlots", PostgresRasterStatisticsOptions.MaximumDenseSampleSlots);
            await using var reader = await command.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();
            reader.GetBoolean(0).Should().BeTrue();
            reader.GetDecimal(1).Should().BeGreaterThanOrEqualTo(reader.GetInt32(3));
            reader.GetDecimal(2).Should().BeGreaterThanOrEqualTo(reader.GetInt32(4));
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task GetMosaicStatisticsAsync_MissingSources_ReturnsEmptyWithoutBudgetFailure()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreStatisticsTests));
        try
        {
            await CreateRasterTablesAsync(schemaName);
            var result = await CreateStore(schemaName).GetMosaicStatisticsAsync(LayerId, [long.MaxValue], RasterMergeStrategy.Newest);
            result.Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private static IEnumerable<JsonElement> PlanNodes(JsonElement node)
    {
        yield return node;
        if (node.TryGetProperty("Plans", out var children))
        {
            foreach (var child in children.EnumerateArray())
            {
                foreach (var descendant in PlanNodes(child))
                {
                    yield return descendant;
                }
            }
        }
    }

    private PostgresRasterStore CreateStore(string schemaName, int maximumSampleSlots = PostgresRasterStatisticsOptions.MaximumDenseSampleSlots)
        => new(
            new FixtureConnectionProvider(fixture.DataSource),
            NullLogger<PostgresRasterStore>.Instance,
            FixtureBypassDatabaseSchemaGuard.Instance,
            schemaName,
            new PostgresRasterStatisticsOptions { MaxDenseSampleSlots = maximumSampleSlots });

    // A 2x2 raster whose four pixels are 0, 100, 200, 300 so a stretch has a real range to map.
    private async Task<long> InsertGradientRasterAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT insert_raster_data(
                @layerId,
                'gradient',
                ST_SetValues(
                    ST_AddBand(
                        ST_MakeEmptyRaster(2, 2, 0, 2, 1, -1, 0, 0, 4326),
                        '32BF'::text,
                        0,
                        NULL
                    ),
                    1,
                    1, 1,
                    ARRAY[ARRAY[0::double precision, 100::double precision],
                          ARRAY[200::double precision, 300::double precision]]
                ),
                NULL, NOW(), FALSE, NOW());
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task CreateRasterTablesAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            {RasterBlockStorage.RasterDataTableDdl}

            CREATE TABLE IF NOT EXISTS raster_statistics (
                id BIGSERIAL PRIMARY KEY,
                raster_data_id BIGINT NOT NULL REFERENCES raster_data(id) ON DELETE CASCADE,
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
    }

    private async Task<long> InsertConstantRasterAsync(string schemaName, string name, double value, double upperLeftX)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT insert_raster_data(
                @layerId,
                @name,
                ST_AddBand(
                    ST_MakeEmptyRaster(2, 2, @upperLeftX, 2, 1, -1, 0, 0, 4326),
                    '32BF'::text,
                    @value,
                    NULL
                ),
                NULL, NOW(), FALSE, NOW());
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("upperLeftX", upperLeftX);
        command.Parameters.AddWithValue("value", value);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<long> InsertTwoBandRasterAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT insert_raster_data(
                @layerId,
                'two-band',
                ST_AddBand(
                    ST_AddBand(
                        ST_MakeEmptyRaster(2, 2, 0, 2, 1, -1, 0, 0, 4326),
                        '32BF'::text,
                        10,
                        NULL
                    ),
                    '32BF'::text,
                    20,
                    NULL
                ),
                NULL, NOW(), FALSE, NOW());
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<long> InsertThreeBandRasterAsync(
        string schemaName,
        string name,
        double band1,
        double band2,
        double band3,
        double upperLeftX)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT insert_raster_data(
                @layerId,
                @name,
                ST_AddBand(
                    ST_AddBand(
                        ST_AddBand(
                            ST_MakeEmptyRaster(2, 2, @upperLeftX, 2, 1, -1, 0, 0, 4326),
                            '32BF'::text,
                            @band1,
                            NULL
                        ),
                        '32BF'::text,
                        @band2,
                        NULL
                    ),
                    '32BF'::text,
                    @band3,
                    NULL
                ),
                NULL, NOW(), FALSE, NOW());
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("upperLeftX", upperLeftX);
        command.Parameters.AddWithValue("band1", band1);
        command.Parameters.AddWithValue("band2", band2);
        command.Parameters.AddWithValue("band3", band3);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    // Produces a clip envelope as WKB so it round-trips through the store's
    // ST_GeomFromWKB(@clipGeom, srid) parameter exactly as the handler supplies it.
    // Built via PostGIS to avoid taking a direct NetTopologySuite dependency in this project.
    private async Task<byte[]> MakeEnvelopeAsync(string schemaName, double xmin, double ymin, double xmax, double ymax)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ST_AsBinary(ST_MakeEnvelope(@xmin, @ymin, @xmax, @ymax, 4326))";
        command.Parameters.AddWithValue("xmin", xmin);
        command.Parameters.AddWithValue("ymin", ymin);
        command.Parameters.AddWithValue("xmax", xmax);
        command.Parameters.AddWithValue("ymax", ymax);
        return (byte[])(await command.ExecuteScalarAsync())!;
    }

    private async Task<long> CountAsync(string schemaName, string sql)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task ExecuteAsync(string schemaName, string sql)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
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
