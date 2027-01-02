// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterStoreCrudTests
{
    [IntegrationTest]
    public async Task UpdateRasterMetadataAsync_WhenStatisticsInvalidationFails_RollsBackMetadataUpdate()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreCrudTests));
        try
        {
            await CreateRasterSchemaAsync(schemaName);
            await CreateLayerStatisticsTableWithFailingDeleteTriggerAsync(schemaName);
            var rasterId = await InsertRasterAsync(schemaName, "original");
            var store = CreateStore(schemaName);

            var update = new RasterMetadataUpdate
            {
                Name = "should-roll-back",
                AcquisitionDate = Optional.Of<DateTimeOffset?>(new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero)),
            };

            var act = () => store.UpdateRasterMetadataAsync(LayerId, rasterId, update);

            var exception = await act.Should().ThrowAsync<PostgresException>();
            exception.Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);

            var persisted = await store.GetRasterInfoAsync(LayerId, rasterId);
            persisted.Should().NotBeNull();
            persisted!.Value.Name.Should().Be("original", "a failed statistics invalidation must roll back the metadata update");
            persisted.Value.AcquisitionDate.Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task UpdateRasterMetadataAsync_WithMissingOptionalLayerStatsTable_UsesSingleConnection()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreCrudTests));
        try
        {
            await CreateRasterSchemaAsync(schemaName);
            var rasterId = await InsertRasterAsync(schemaName, "single-conn-original");
            var provider = new SingleConnectionTrackingProvider(fixture.DataSource);
            var store = new PostgresRasterStore(
                provider,
                NullLogger<PostgresRasterStore>.Instance,
                FixtureBypassDatabaseSchemaGuard.Instance,
                schemaName);

            var newDate = new DateTimeOffset(2025, 7, 15, 0, 0, 0, TimeSpan.Zero);
            var update = new RasterMetadataUpdate
            {
                Name = "single-conn-updated",
                AcquisitionDate = Optional.Of<DateTimeOffset?>(newDate),
            };

            var updated = await store.UpdateRasterMetadataAsync(LayerId, rasterId, update);

            updated.Should().NotBeNull();
            updated!.Value.Name.Should().Be("single-conn-updated");
            updated.Value.AcquisitionDate!.Value.UtcDateTime.Should().Be(newDate.UtcDateTime);
            provider.MaxConcurrentConnections.Should().Be(1);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task CreateLayerStatisticsTableWithFailingDeleteTriggerAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS raster_layer_statistics (
                layer_id INTEGER NOT NULL,
                merge_strategy VARCHAR(32) NOT NULL,
                raster_signature TEXT NOT NULL,
                band_number INTEGER NOT NULL,
                min_value DOUBLE PRECISION,
                max_value DOUBLE PRECISION,
                mean_value DOUBLE PRECISION,
                std_dev DOUBLE PRECISION,
                valid_pixel_count BIGINT,
                nodata_pixel_count BIGINT,
                computed_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                PRIMARY KEY (layer_id, merge_strategy, raster_signature, band_number)
            );

            INSERT INTO raster_layer_statistics
                (layer_id, merge_strategy, raster_signature, band_number, min_value, max_value, mean_value, std_dev, valid_pixel_count, nodata_pixel_count)
            VALUES (@layerId, 'Newest', '1:seed', 1, 7, 7, 7, 0, 1, 0);

            CREATE OR REPLACE FUNCTION reject_layer_stats_delete()
            RETURNS trigger AS $$
            BEGIN
                RAISE EXCEPTION 'simulated statistics invalidation failure' USING ERRCODE = '42501';
            END;
            $$ LANGUAGE plpgsql;

            CREATE TRIGGER trg_reject_layer_stats_delete
                BEFORE DELETE ON raster_layer_statistics
                FOR EACH STATEMENT
                EXECUTE FUNCTION reject_layer_stats_delete();
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        await command.ExecuteNonQueryAsync();
    }
}
