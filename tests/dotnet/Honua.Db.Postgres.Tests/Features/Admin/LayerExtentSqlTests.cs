// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Admin;

[Collection("Database")]
public sealed class LayerExtentSqlTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task LayerExtent_StatePlaneParcelsToWgs84_ContainsEveryTransformedGeometryWithoutTransformingRows()
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var setup = new NpgsqlCommand("""
            CREATE TEMP TABLE extent_parcels (id integer, geom geometry) ON COMMIT DROP;
            INSERT INTO extent_parcels
            SELECT g, ST_Buffer(ST_SetSRID(ST_Point(6000000 + (g % 40) * 2500.0, 1900000 + (g / 40) * 2500.0), 2227), 300)
            FROM generate_series(0, 1599) AS g;
            INSERT INTO extent_parcels VALUES (0, NULL), (-1, ST_SetSRID('POLYGON EMPTY'::geometry, 2227));
            """, connection, transaction))
        {
            await setup.ExecuteNonQueryAsync();
        }

        var sql = PostgreSqlLayerPublishingService.BuildLayerExtentSql(
            new PostgreSqlLayerPublishingService.LayerExtentScan("pg_temp.extent_parcels", "geom"));
        var catalog = await ReadExtentAsync(transaction, sql, targetSrid: 4326);
        var exact = await ReadExtentAsync(
            transaction,
            "SELECT ST_XMin(e), ST_YMin(e), ST_XMax(e), ST_YMax(e) FROM (SELECT ST_Extent(ST_Transform(geom, 4326)) AS e FROM extent_parcels) s",
            targetSrid: 4326);
        var stored = await ReadExtentAsync(transaction, sql, targetSrid: 2227);

        catalog.MinX.Should().BeLessThanOrEqualTo(exact.MinX).And.BeApproximately(exact.MinX, 0.002);
        catalog.MinY.Should().BeLessThanOrEqualTo(exact.MinY).And.BeApproximately(exact.MinY, 0.002);
        catalog.MaxX.Should().BeGreaterThanOrEqualTo(exact.MaxX).And.BeApproximately(exact.MaxX, 0.002);
        catalog.MaxY.Should().BeGreaterThanOrEqualTo(exact.MaxY).And.BeApproximately(exact.MaxY, 0.002);
        stored.MinX.Should().BeApproximately(5_999_700, 1);
        stored.MinY.Should().BeApproximately(1_899_700, 1);
        stored.MaxX.Should().BeApproximately(6_097_800, 1);
        stored.MaxY.Should().BeApproximately(1_997_800, 1);
    }

    [IntegrationTest]
    public async Task LayerExtent_SinglePoint_IsThatPointInTheTargetSrid()
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var setup = new NpgsqlCommand(
            "CREATE TEMP TABLE extent_point (geom geometry) ON COMMIT DROP; INSERT INTO extent_point VALUES (ST_SetSRID(ST_Point(0, 0), 3857));",
            connection, transaction))
        {
            await setup.ExecuteNonQueryAsync();
        }

        var extent = await ReadExtentAsync(
            transaction,
            PostgreSqlLayerPublishingService.BuildLayerExtentSql(new PostgreSqlLayerPublishingService.LayerExtentScan("pg_temp.extent_point", "geom")),
            targetSrid: 4326);

        new[] { extent.MinX, extent.MinY, extent.MaxX, extent.MaxY }.Should().OnlyContain(value => Math.Abs(value) < 1e-9);
    }

    [IntegrationTheory]
    [InlineData(3413, 1)]
    [InlineData(3031, -1)]
    public async Task LayerExtent_PolarBoxAroundThePole_ReachesThePoleAcrossEveryLongitude(int polarSrid, int pole)
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var setup = new NpgsqlCommand($"""
            CREATE TEMP TABLE extent_polar (geom geometry) ON COMMIT DROP;
            INSERT INTO extent_polar VALUES
                (ST_SetSRID(ST_Point(-1000, -1000), {polarSrid})),
                (ST_SetSRID(ST_Point(1000, 1000), {polarSrid})),
                (ST_SetSRID(ST_Point(0, 0), {polarSrid}));
            """, connection, transaction))
        {
            await setup.ExecuteNonQueryAsync();
        }

        var extent = await ReadExtentAsync(
            transaction,
            PostgreSqlLayerPublishingService.BuildLayerExtentSql(new PostgreSqlLayerPublishingService.LayerExtentScan("pg_temp.extent_polar", "geom")),
            targetSrid: 4326);

        (extent.MinX, extent.MaxX).Should().Be((-180d, 180d));
        (pole > 0 ? extent.MaxY : extent.MinY).Should().Be(90d * pole);
    }

    [IntegrationTest]
    public async Task LayerExtent_ExtremumBetweenOutlineSamples_StillContainsTheFeature()
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var setup = new NpgsqlCommand("""
            CREATE TEMP TABLE extent_arc (geom geometry) ON COMMIT DROP;
            INSERT INTO extent_arc VALUES
                (ST_SetSRID(ST_Point(-1000000, 1000000), 3413)),
                (ST_SetSRID(ST_Point(2000000, 2000000), 3413)),
                (ST_SetSRID(ST_Point(0, 1000000), 3413));
            """, connection, transaction))
        {
            await setup.ExecuteNonQueryAsync();
        }

        var extent = await ReadExtentAsync(
            transaction,
            PostgreSqlLayerPublishingService.BuildLayerExtentSql(new PostgreSqlLayerPublishingService.LayerExtentScan("pg_temp.extent_arc", "geom")),
            targetSrid: 4326);
        var exact = await ReadExtentAsync(
            transaction,
            "SELECT ST_XMin(e), ST_YMin(e), ST_XMax(e), ST_YMax(e) FROM (SELECT ST_Extent(ST_Transform(geom, 4326)) AS e FROM extent_arc) s",
            targetSrid: 4326);

        extent.MaxY.Should().BeGreaterThanOrEqualTo(exact.MaxY).And.BeApproximately(exact.MaxY, 0.001);
    }

    [UnitTest]
    public void CreateLayerTimeSpanCommand_UsesExtentTimeoutBudgetInsteadOfDefault30Seconds()
    {
        var layer = new PostgreSqlLayerPublishingService.LayerExtentRefreshMetadata(
            LayerId: 42,
            LayerName: "events",
            Schema: "public",
            Table: "events",
            GeometryColumn: "geom",
            SourceSrid: 4326,
            IsManagedStore: false,
            PublishedSrid: 4326);
        var columns = new PostgreSqlLayerPublishingService.LayerTimeColumns(
            new PostgreSqlLayerPublishingService.TimeColumn("recorded_at", "recorded_at"),
            new PostgreSqlLayerPublishingService.TimeColumn("ended_at", "ended_at"));

        using var command = PostgreSqlLayerPublishingService.CreateLayerTimeSpanCommand(
            transaction: null,
            new PostgreSqlLayerPublishingService.LayerTimeScan(layer, columns));

        command.CommandTimeout.Should().Be(300);
        command.CommandText.Should().Contain("MIN(\"recorded_at\")");
        command.CommandText.Should().Contain("MAX(\"ended_at\")");
    }

    private static async Task<(double MinX, double MinY, double MaxX, double MaxY)> ReadExtentAsync(
        NpgsqlTransaction transaction, string sql, int targetSrid)
    {
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("sourceSrid", 2227);
        command.Parameters.AddWithValue("targetSrid", targetSrid);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.GetDouble(0), reader.GetDouble(1), reader.GetDouble(2), reader.GetDouble(3));
    }
}
