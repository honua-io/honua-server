// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterStoreQueryTests
{
    [IntegrationTest]
    public async Task ExportAndIdentifyMosaicAsync_OldestStrategyWithDefaultOrdering_OldestRasterWinsOverlapPixel()
    {
        var (schemaName, ids) = await SeedMosaicStackAsync();
        try
        {
            var store = CreateStore(schemaName);

            var winner = await ExportAndSampleOverlapPixelAsync(
                store, [ids.West, ids.OverlapNewest, ids.East],
                RasterMergeStrategy.Oldest, RasterMosaicOrdering.AcquisitionNewest);

            winner.Should().Be(20);

            var identify = await store.IdentifyMosaicAsync(
                LayerId, [ids.West, ids.OverlapNewest, ids.East],
                RasterMergeStrategy.Oldest, x: 1.5, y: 1.5, srid: 4326,
                ordering: RasterMosaicOrdering.AcquisitionNewest);

            identify.HasData.Should().BeTrue();
            Convert.ToDouble(identify.BandValues[1], CultureInfo.InvariantCulture).Should().Be(20);
            identify.ContributingRasterIds.Should().Equal([ids.West]);

            var reversedWinner = await ExportAndSampleOverlapPixelAsync(
                store, [ids.West, ids.OverlapNewest, ids.East],
                RasterMergeStrategy.Oldest, RasterMosaicOrdering.AcquisitionOldest);

            reversedWinner.Should().Be(5);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task CreateRasterStatisticsTableAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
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
    }
}
