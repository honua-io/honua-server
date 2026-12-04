// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database.CoreFeatureStore")]
[Protocol(TestProtocols.Grpc)]
public sealed class DefaultInstallRasterZonalStatisticsTests : IAsyncLifetime
{
    private const int RasterLayerId = 9101;
    private const int ZonesLayerId = 9102;

    private DefaultInstallDatabase _database = null!;

    public async Task InitializeAsync()
        => _database = await DefaultInstallDatabase.CreateAsync(nameof(DefaultInstallRasterZonalStatisticsTests));

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /geospatial.v1.ProcessService/ExecutePlan")]
    public async Task ComputeZonalStatisticsAsync_DefaultInstall_ReadsZonesFromServerFeaturesTable()
    {
        await _database.ExecuteAsync($$"""
            INSERT INTO honua.layers (layer_id, layer_name, table_name, geometry_type)
            VALUES ({{RasterLayerId}}, 'dem', 'raster_data', 'Raster');
            INSERT INTO honua.raster_data (layer_id, name, raster)
            VALUES ({{RasterLayerId}}, 'dem', ST_SetValues(
                ST_AddBand(ST_MakeEmptyRaster(3, 3, 0, 3, 1, -1, 0, 0, 4326), 1, '32BF', 0, -9999),
                1, 1, 1, ARRAY[ARRAY[1.0::float8, 2.0, 3.0], ARRAY[4.0::float8, 5.0, 6.0], ARRAY[7.0::float8, 8.0, 9.0]]));
            INSERT INTO public.features (layer_id, geometry, attributes) VALUES
                ({{ZonesLayerId}}, ST_GeomFromText('POLYGON((0 0, 2 0, 2 3, 0 3, 0 0))', 4326), '{}'::jsonb),
                ({{ZonesLayerId}}, ST_GeomFromText('POLYGON((2 0, 3 0, 3 3, 2 3, 2 0))', 4326), '{}'::jsonb);
            """);
        var store = new PostgresRasterStore(
            _database.ServerConnections,
            NullLogger<PostgresRasterStore>.Instance,
            FixtureBypassDatabaseSchemaGuard.Instance,
            schemaName: null);

        var rows = await store.ComputeZonalStatisticsAsync(
            RasterLayerId, rasterId: 1, ZonesLayerId, band: 1, statistics: ["count", "mean"]);

        rows.Should().HaveCount(2);
        rows.Should().OnlyContain(row => row.PixelCount > 0);
    }
}
