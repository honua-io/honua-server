// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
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

    private static async Task<MvtTile> ReadTileAsync(NpgsqlConnection connection, string schema)
    {
        var pool = new DefaultObjectPoolProvider().Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var query = new FeatureQueryBuilder(pool, new GeometryProcessor(), schema).BuildH3TileQuery(
            1, 0, 0, 0, 4, new FeatureQuery { SpatialReferenceSrid = 4326 },
            new TileOptions { TileBuffer = 0, TileExtent = 4096 }, new TileLimits());
        await using var command = new NpgsqlCommand(query.Sql, connection);
        foreach (var parameter in query.WhereParameters)
        {
            command.Parameters.AddWithValue(parameter);
        }

        return MvtTileDecoder.Decode((byte[])(await command.ExecuteScalarAsync())!);
    }
}
