// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Tiles;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Formats;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using FeatureStoreStringBuilderPooledObjectPolicy = Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[Collection("Database")]
public sealed class H3TileBoundaryIntegrationTests(PostgresFixture fixture)
{
    // The test database has no h3 extension. These functions stand in for its two: like the extension,
    // the boundary is a plain PostgreSQL polygon, which has no SRID.
    private const string H3StandIn = """
        CREATE FUNCTION h3_lat_lng_to_cell(place geometry, resolution integer) RETURNS bigint
            LANGUAGE sql IMMUTABLE AS 'SELECT round(ST_X(place))::bigint';
        CREATE FUNCTION h3_cell_to_boundary(cell bigint) RETURNS polygon
            LANGUAGE sql IMMUTABLE AS 'SELECT polygon(box(point(cell - 1, -1), point(cell + 1, 1)))';
        """;

    [IntegrationTest]
    public async Task H3TileQuery_CellsWithFeatures_DrawsTheirBoundaries()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(H3TileQuery_CellsWithFeatures_DrawsTheirBoundaries));
        try
        {
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"""
                SET search_path TO {schema}, public;
                {H3StandIn}
                CREATE TABLE features (layer_id integer NOT NULL, objectid bigint NOT NULL, geometry geometry, attributes jsonb);
                INSERT INTO features VALUES
                    (1, 1, ST_SetSRID(ST_MakePoint(10, 0), 4326), jsonb_build_object()),
                    (1, 2, ST_SetSRID(ST_MakePoint(10.1, 0), 4326), jsonb_build_object()),
                    (1, 3, ST_SetSRID(ST_MakePoint(50, 0), 4326), jsonb_build_object());
                """, connection);
            await command.ExecuteNonQueryAsync();

            var tile = await ReadTileAsync(connection, schema);

            tile.Layer("h3").Features.Select(feature => feature.Attributes["feature_count"]).Should().BeEquivalentTo([2L, 1L]);
            tile.Layer("h3").Features.Should().OnlyContain(feature => feature.Rings.Count > 0);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task H3TileQuery_CellStraddlingTileBoundary_ReportsExactFullCountOnBothTiles()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(H3TileQuery_CellStraddlingTileBoundary_ReportsExactFullCountOnBothTiles));
        try
        {
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"""
                SET search_path TO {schema}, public;
                {H3StandIn}
                CREATE TABLE features (layer_id integer NOT NULL, objectid bigint NOT NULL, geometry geometry, attributes jsonb);
                INSERT INTO features VALUES
                    (1, 1, ST_SetSRID(ST_MakePoint(-0.2, 0), 4326), jsonb_build_object()),
                    (1, 2, ST_SetSRID(ST_MakePoint(-0.3, 0), 4326), jsonb_build_object()),
                    (1, 3, ST_SetSRID(ST_MakePoint(-0.4, 0), 4326), jsonb_build_object()),
                    (1, 4, ST_SetSRID(ST_MakePoint(0.2, 0), 4326), jsonb_build_object());
                """, connection);
            await command.ExecuteNonQueryAsync();

            var westTile = await ReadTileAsync(connection, schema, new TileCoord { X = 0, Y = 0, Z = 1, Resolution = 1 });
            var eastTile = await ReadTileAsync(connection, schema, new TileCoord { X = 1, Y = 0, Z = 1, Resolution = 1 });

            var westCell = westTile.Layer("h3").Features.Single(feature => Equals(feature.Attributes["cell_index"], "0"));
            var eastCell = eastTile.Layer("h3").Features.Single(feature => Equals(feature.Attributes["cell_index"], "0"));
            westCell.Attributes["feature_count"].Should().Be(4L);
            eastCell.Attributes["feature_count"].Should().Be(4L);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task H3AggregationQuery_KRingWithStatsAndMaxCells_OrdersDeterministicallyAndComputesExactStatistics()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(H3AggregationQuery_KRingWithStatsAndMaxCells_OrdersDeterministicallyAndComputesExactStatistics));
        try
        {
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await SeedKRingStatsSchemaAsync(connection, schema);

            var rows = await ExecuteKRingStatsQueryAsync(connection, schema);

            rows.Select(row => row.Cell).Should().Equal("10", "11");
            rows[0].Avg.Should().BeApproximately(1d, 1e-6);
            rows[0].Var.Should().BeApproximately(100d, 1e-6);
            rows[0].Stddev.Should().BeApproximately(10d, 1e-6);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static async Task SeedKRingStatsSchemaAsync(NpgsqlConnection connection, string schema)
    {
        await using var setup = new NpgsqlCommand($"""
            SET search_path TO {schema}, public;
            CREATE DOMAIN h3index AS bigint;
            {H3StandIn}
            CREATE FUNCTION h3_grid_disk(cell h3index, k integer) RETURNS SETOF h3index
                LANGUAGE sql IMMUTABLE AS 'SELECT (cell + offset_val)::h3index FROM generate_series(-k, k) AS offset_val';
            CREATE TABLE features (layer_id integer NOT NULL, objectid bigint NOT NULL, geometry geometry, attributes jsonb);
            INSERT INTO features VALUES (1, 1, ST_SetSRID(ST_MakePoint(10, 0), 4326), jsonb_build_object('score', '100'));
            INSERT INTO features
            SELECT 1, 1 + g, ST_SetSRID(ST_MakePoint(11, 0), 4326), jsonb_build_object('score', '0')
            FROM generate_series(1, 99) AS g;
            INSERT INTO features VALUES (1, 200, ST_SetSRID(ST_MakePoint(30, 0), 4326), jsonb_build_object('score', '5'));
            INSERT INTO features VALUES (1, 300, ST_SetSRID(ST_MakePoint(11, 0), 4326), jsonb_build_object('score', 'NaN'));
            """, connection);
        await setup.ExecuteNonQueryAsync();
    }

    private static async Task<List<(string Cell, double Avg, double Var, double Stddev)>> ExecuteKRingStatsQueryAsync(
        NpgsqlConnection connection, string schema)
    {
        var pool = new DefaultObjectPoolProvider().Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var query = new FeatureQueryBuilder(pool, new GeometryProcessor(), schema).BuildH3AggregationQuery(
            1,
            new FeatureQuery { SpatialReferenceSrid = 4326 },
            new H3AggregationQuery
            {
                Resolution = 4,
                KRingDistance = 1,
                MaxCells = 2,
                OutStatistics = ImmutableArray.Create(
                    new StatisticDefinition { StatisticType = StatisticType.Avg, OnStatisticField = "score", FieldType = MetadataV2FieldType.Double, OutStatisticFieldName = "avg_score" },
                    new StatisticDefinition { StatisticType = StatisticType.Var, OnStatisticField = "score", FieldType = MetadataV2FieldType.Double, OutStatisticFieldName = "var_score" },
                    new StatisticDefinition { StatisticType = StatisticType.Stddev, OnStatisticField = "score", FieldType = MetadataV2FieldType.Double, OutStatisticFieldName = "stddev_" + new string('x', 53) })
            });

        await using var cmd = new NpgsqlCommand(query.Sql, connection);
        cmd.Parameters.AddWithValue(1);
        foreach (var parameter in query.WhereParameters)
        {
            cmd.Parameters.AddWithValue(parameter);
        }

        var rows = new List<(string Cell, double Avg, double Var, double Stddev)>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((
                reader.GetString(0),
                Convert.ToDouble(reader.GetValue(2), CultureInfo.InvariantCulture),
                Convert.ToDouble(reader.GetValue(3), CultureInfo.InvariantCulture),
                Convert.ToDouble(reader.GetValue(4), CultureInfo.InvariantCulture)));
        }

        return rows;
    }

    private sealed class TileCoord
    {
        public int X { get; init; }

        public int Y { get; init; }

        public int Z { get; init; }

        public int Resolution { get; init; }
    }

    private static Task<MvtTile> ReadTileAsync(NpgsqlConnection connection, string schema)
        => ReadTileAsync(connection, schema, new TileCoord { X = 0, Y = 0, Z = 0, Resolution = 4 });

    private static async Task<MvtTile> ReadTileAsync(
        NpgsqlConnection connection, string schema, TileCoord tile)
    {
        var pool = new DefaultObjectPoolProvider().Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var query = new FeatureQueryBuilder(pool, new GeometryProcessor(), schema).BuildH3TileQuery(
            1, tile.X, tile.Y, tile.Z, tile.Resolution, new FeatureQuery { SpatialReferenceSrid = 4326 },
            new TileOptions { TileBuffer = 0, TileExtent = 4096 }, new TileLimits());
        await using var command = new NpgsqlCommand(query.Sql, connection);
        foreach (var parameter in query.WhereParameters)
        {
            command.Parameters.AddWithValue(parameter);
        }

        return MvtTileDecoder.Decode((byte[])(await command.ExecuteScalarAsync())!);
    }
}
