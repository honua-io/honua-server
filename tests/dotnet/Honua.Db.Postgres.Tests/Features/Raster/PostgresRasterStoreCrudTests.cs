// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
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
public sealed class PostgresRasterStoreCrudTests(PostgresFixture fixture)
{
    private const int LayerId = 9050;

    [IntegrationTest]
    public async Task GetPrimaryRasterInfoAsync_WithRasterSchema_ReturnsOnlyExistingRaster()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("rasterprimary");
        try
        {
            await CreateRasterSchemaAsync(schemaName);
            var store = CreateStore(schemaName);
            (await store.GetPrimaryRasterInfoAsync(LayerId)).Should().BeNull();

            var rasterId = await InsertRasterAsync(schemaName, "primary");
            var raster = await store.GetPrimaryRasterInfoAsync(LayerId);
            raster.Should().NotBeNull();
            raster!.Value.Id.Should().Be(rasterId);
            raster.Value.NoDataValue.Should().BeNull();
            raster.Value.HasUniformNoDataValue.Should().BeTrue();

            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE raster_data
                SET raster = ST_AddBand(raster, '8BUI'::text, 7, 255)
                WHERE id = @id
                """;
            command.Parameters.AddWithValue("id", rasterId);
            await command.ExecuteNonQueryAsync();

            var multiband = await store.GetPrimaryRasterInfoAsync(LayerId);
            multiband!.Value.NoDataValue.Should().BeNull();
            multiband.Value.HasUniformNoDataValue.Should().BeFalse();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task QueryRastersAsync_WithStaleBandCount_ReadsNoDataFromRasterBands()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("rasterselection");
        try
        {
            await CreateRasterSchemaAsync(schema);
            var store = CreateStore(schema);
            var id = await InsertRasterAsync(schema, "selection");
            (await ReadRowsAsync()).Should().OnlyContain(row => row.HasUniformNoDataValue);

            await using var connection = await fixture.GetConnectionAsync(schema);
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE raster_data SET raster = ST_AddBand(raster, '8BUI'::text, 7, 255) WHERE id = @id";
            command.Parameters.AddWithValue("id", id);
            await command.ExecuteNonQueryAsync();
            (await ReadRowsAsync()).Should().OnlyContain(row => !row.HasUniformNoDataValue);

            async Task<RasterInfo[]> ReadRowsAsync()
            {
                RasterInfo[] rows =
                [
                    (await store.GetRasterInfoAsync(LayerId, id))!.Value,
                    (await store.QueryRastersAsync(LayerId, new RasterSelectionQuery())).Single(),
                    (await store.ListRastersAsync(LayerId)).Single(),
                    (await store.QueryCatalogAsync(LayerId, new RasterCatalogQuery())).Rasters.Single(),
                ];
                rows.Should().AllSatisfy(row =>
                {
                    row.Id.Should().Be(id);
                    row.NoDataValue.Should().BeNull();
                });
                return rows;
            }
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task QueryRastersAsync_OmittingBandNoData_PreservesOrderedSelectionAndGrid()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("rasterselectiongrid");
        try
        {
            await CreateRasterSchemaAsync(schema);
            var store = CreateStore(schema);
            await InsertRasterAsync(schema, "older");
            var newer = await InsertRasterAsync(schema, "newer");
            await using var connection = await fixture.GetConnectionAsync(schema);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE raster_data SET acquisition_date = '2099-01-01',
                    raster = ST_SetSkew(ST_SetBandNoDataValue(raster, 1, 255), 0.1, 0.2)
                WHERE id = @id
                """;
            command.Parameters.AddWithValue("id", newer);
            await command.ExecuteNonQueryAsync();

            var query = new RasterSelectionQuery();
            var full = await store.QueryRastersAsync(LayerId, query);
            full.Should().HaveCount(2);
            full.Single(r => r.Id == newer).NoDataValue.Should().Be(255);
            var grids = await store.QueryRastersAsync(LayerId, query with { OmitBandNoData = true });
            grids.Should().BeEquivalentTo(
                full.Select(r => r with { NoDataValue = null, HasUniformNoDataValue = false }),
                options => options.WithStrictOrdering());
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task GetPrimaryRasterGridAsync_WithMultipleRasters_ReturnsLatestGridWithoutNoData()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("rastergrid");
        try
        {
            await CreateRasterSchemaAsync(schemaName);
            var store = CreateStore(schemaName);
            (await store.GetPrimaryRasterGridAsync(LayerId)).Should().BeNull();
            var latest = await InsertRasterAsync(schemaName, "latest");
            await InsertRasterAsync(schemaName, "other");
            await using var connection = await fixture.GetConnectionAsync(schemaName);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE raster_data SET acquisition_date = '2099-01-01',
                    raster = ST_SetBandNoDataValue(raster, 1, 255) WHERE id = @id
                """;
            command.Parameters.AddWithValue("id", latest);
            await command.ExecuteNonQueryAsync();

            var full = (await store.GetPrimaryRasterInfoAsync(LayerId))!.Value;
            full.Id.Should().Be(latest);
            full.NoDataValue.Should().Be(255);
            full.HasUniformNoDataValue.Should().BeTrue();
            var grid = await store.GetPrimaryRasterGridAsync(LayerId);
            grid.Should().BeEquivalentTo(full with { NoDataValue = null, HasUniformNoDataValue = false });
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task GetPrimaryRasterInfoAsync_WithRasterExtensionButMissingTable_Throws()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("rasterdiscovery");
        try
        {
            // With postgis_raster installed a missing raster table is a broken schema, not
            // "no rasters": every lookup that tolerates a feature-only install must still fail.
            var store = CreateStore(schemaName);
            Func<Task>[] lookups =
            [
                () => store.GetPrimaryRasterInfoAsync(LayerId),
                () => store.GetPrimaryRasterGridAsync(LayerId),
                () => store.GetRasterInfoAsync(LayerId, 1),
                () => store.ListRastersAsync(LayerId),
                () => store.QueryRastersAsync(LayerId, new RasterSelectionQuery { TimeStart = DateTimeOffset.UnixEpoch }),
                () => store.QueryCatalogAsync(LayerId, new RasterCatalogQuery()),
                () => store.GetRasterLayerIdAsync(1),
                () => store.ExportEmptyExtentAsync(LayerId, OnePixelFramedPng()),
            ];
            foreach (var act in lookups)
            {
                await act.Should().ThrowAsync<PostgresException>()
                    .Where(exception => exception.SqlState == PostgresErrorCodes.UndefinedTable);
            }
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private static RasterQuery OnePixelFramedPng()
        => new()
        {
            OutputFormat = RasterFormat.PNG,
            OutputWidth = 1,
            OutputHeight = 1,
            CoverClipExtent = true,
            ClipRegion = new RasterClipRegion
            {
                Geometry = new WKBWriter().Write(new GeometryFactory().ToGeometry(new Envelope(0, 1, 0, 1))),
                Srid = 3857,
            },
        };

    [IntegrationTest]
    public async Task DeleteRasterAsync_RemovesRowAndReturnsTrue()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreCrudTests));
        try
        {
            await CreateRasterSchemaAsync(schemaName);
            var rasterId = await InsertRasterAsync(schemaName, "to-delete");
            var store = CreateStore(schemaName);

            var deleted = await store.DeleteRasterAsync(LayerId, rasterId);
            deleted.Should().BeTrue();

            (await store.GetRasterInfoAsync(LayerId, rasterId)).Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task DeleteRasterAsync_MissingRaster_ReturnsFalse()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreCrudTests));
        try
        {
            await CreateRasterSchemaAsync(schemaName);
            var store = CreateStore(schemaName);

            (await store.DeleteRasterAsync(LayerId, 987654)).Should().BeFalse();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task DeleteRasterAsync_CascadesSensorMetadata()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreCrudTests));
        try
        {
            await CreateRasterSchemaAsync(schemaName);
            var rasterId = await InsertRasterAsync(schemaName, "with-sensor");
            await InsertSensorMetadataAsync(schemaName, rasterId, "WorldView-3", offNadir: 9.0, demSource: "42");
            var store = CreateStore(schemaName);

            await store.DeleteRasterAsync(LayerId, rasterId);

            var remaining = await store.GetSensorMetadataAsync([rasterId]);
            remaining.Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task UpdateRasterMetadataAsync_UpdatesNameAndAcquisitionDate()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreCrudTests));
        try
        {
            await CreateRasterSchemaAsync(schemaName);
            var rasterId = await InsertRasterAsync(schemaName, "original");
            var store = CreateStore(schemaName);

            var newDate = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);
            var update = new RasterMetadataUpdate
            {
                Name = "renamed",
                AcquisitionDate = Optional.Of<DateTimeOffset?>(newDate),
            };

            var updated = await store.UpdateRasterMetadataAsync(LayerId, rasterId, update);
            updated.Should().NotBeNull();
            var updatedMetadata = updated is { } m ? m : throw new InvalidOperationException("Expected updated raster metadata.");
            updatedMetadata.Name.Should().Be("renamed");
            updatedMetadata.AcquisitionDate!.Value.UtcDateTime.Should().Be(newDate.UtcDateTime);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task UpdateRasterMetadataAsync_MissingRaster_ReturnsNull()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreCrudTests));
        try
        {
            await CreateRasterSchemaAsync(schemaName);
            var store = CreateStore(schemaName);

            var update = new RasterMetadataUpdate { Name = "x" };
            (await store.UpdateRasterMetadataAsync(LayerId, 55555, update)).Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task GetRasterLayerIdAsync_ResolvesOwningLayer()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreCrudTests));
        try
        {
            await CreateRasterSchemaAsync(schemaName);
            var rasterId = await InsertRasterAsync(schemaName, "owned");
            var store = CreateStore(schemaName);

            (await store.GetRasterLayerIdAsync(rasterId)).Should().Be(LayerId);
            (await store.GetRasterLayerIdAsync(424242)).Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task GetSensorMetadataAsync_HydratesModeledFields()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreCrudTests));
        try
        {
            await CreateRasterSchemaAsync(schemaName);
            var rasterId = await InsertRasterAsync(schemaName, "sensor");
            await InsertSensorMetadataAsync(schemaName, rasterId, "Pleiades", offNadir: 14.0, demSource: "77");
            var store = CreateStore(schemaName);

            var metadata = await store.GetSensorMetadataAsync([rasterId]);
            metadata.Should().ContainKey(rasterId);
            var sensor = metadata[rasterId];
            sensor.SensorName.Should().Be("Pleiades");
            sensor.DemSource.Should().Be("77");
            sensor.ExteriorOrientationJson.Should().Contain("14");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task GetSensorMetadataAsync_EmptyInput_ReturnsEmpty()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterStoreCrudTests));
        try
        {
            await CreateRasterSchemaAsync(schemaName);
            var store = CreateStore(schemaName);

            (await store.GetSensorMetadataAsync(Array.Empty<long>())).Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private PostgresRasterStore CreateStore(string schemaName)
        => new(
            new FixtureConnectionProvider(fixture.DataSource),
            NullLogger<PostgresRasterStore>.Instance,
            FixtureBypassDatabaseSchemaGuard.Instance,
            schemaName);

    private async Task CreateRasterSchemaAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS raster_data (
                id BIGSERIAL PRIMARY KEY,
                layer_id INTEGER NOT NULL,
                name VARCHAR(255) NOT NULL,
                description TEXT,
                raster raster NOT NULL,
                acquisition_date TIMESTAMPTZ,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                updated_at TIMESTAMPTZ,
                width INTEGER GENERATED ALWAYS AS (ST_Width(raster)) STORED,
                height INTEGER GENERATED ALWAYS AS (ST_Height(raster)) STORED,
                band_count INTEGER GENERATED ALWAYS AS (ST_NumBands(raster)) STORED,
                pixel_type VARCHAR(10) GENERATED ALWAYS AS (ST_BandPixelType(raster, 1)) STORED,
                srid INTEGER GENERATED ALWAYS AS (ST_SRID(raster)) STORED
            );
            CREATE TABLE IF NOT EXISTS raster_sensor_metadata (
                raster_data_id BIGINT PRIMARY KEY REFERENCES raster_data(id) ON DELETE CASCADE,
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
        await fixture.InstallRasterBlocksAsync(schemaName);
    }

    private async Task<long> InsertRasterAsync(string schemaName, string name)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO raster_data (layer_id, name, raster, created_at)
            SELECT @layerId, @name,
                   ST_AddBand(ST_MakeEmptyRaster(1, 1, 0, 1, 1, -1, 0, 0, 4326), '8BUI'::text, 7, NULL),
                   NOW()
            RETURNING id;
            """;
        command.Parameters.AddWithValue("layerId", LayerId);
        command.Parameters.AddWithValue("name", name);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task InsertSensorMetadataAsync(
        string schemaName, long rasterId, string sensorName, double offNadir, string demSource)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO raster_sensor_metadata (raster_data_id, sensor_name, exterior_orientation, dem_source)
            VALUES (@id, @name, jsonb_build_object('offNadirAngle', @angle), @dem);
            """;
        command.Parameters.AddWithValue("id", rasterId);
        command.Parameters.AddWithValue("name", sensorName);
        command.Parameters.AddWithValue("angle", offNadir);
        command.Parameters.AddWithValue("dem", demSource);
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
            Func<Task<T>> operation, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await operation();
        }

        public async Task ExecuteWithDeadlockRetryAsync(
            Func<Task> operation, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await operation();
        }
    }
}
