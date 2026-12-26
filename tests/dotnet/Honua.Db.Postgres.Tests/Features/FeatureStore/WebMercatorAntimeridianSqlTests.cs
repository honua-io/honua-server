// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[Collection("Database")]
[Protocol(ProtocolNames.TestQuality)]
[Operation(Operations.Project)]
public sealed class WebMercatorAntimeridianSqlTests(PostgresFixture fixture)
{
    private const double DegreeMeters = 20037508.342789244 / 180d;

    // Expected holds the longitudes of each part, west to east.
    [IntegrationTheory]
    [InlineData("POLYGON((179 0,181 0,181 1,179 1,179 0))", new[] { -180d, -179d, 179d, 180d })]
    [InlineData("LINESTRING(-181 0,-179 0)", new[] { -180d, -179d, 179d, 180d })]
    [InlineData("LINESTRING(190 0,200 1)", new[] { -170d, -160d })]
    [InlineData("LINESTRING(179 0,180 0,180 5,181 5)", new[] { -180d, -179d, 179d, 180d })]
    [InlineData("LINESTRING Z(170 0 1,190 0 1)", new[] { -180d, -170d, 170d, 180d })]
    [InlineData("POLYGON ZM((170 0 1 2,190 0 1 2,190 5 1 2,170 5 1 2,170 0 1 2))", new[] { -180d, -170d, 170d, 180d })]
    [InlineData("POLYGON((-180.0000000001 0,-170 0,-170 5,-180.0000000001 5,-180.0000000001 0))", new[] { -180d, -170d })]
    [InlineData("POLYGON((170 86,190 86,190 88,170 88,170 86))", new double[0])]
    [InlineData("LINESTRING(10 0,20 1)", new[] { 10d, 20d })]
    [InlineData("POLYGON((-200 0,200 0,200 1,-200 1,-200 0))", new[] { -180d, 180d })]
    public async Task GeographicShapePastTheAntimeridian_IsMovedToTheOtherEdge(string wkt, double[] expected)
    {
        var expression = DatumTransformSql.BuildTransformExpression("ST_GeomFromText(@wkt, 4326)", 3857, selection: null, fromSrid: 4326);
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT ST_AsBinary({expression})";
        command.Parameters.AddWithValue("wkt", wkt);

        var projected = new WKBReader().Read((byte[])(await command.ExecuteScalarAsync())!);

        projected.Should().NotBeOfType<GeometryCollection>();
        var edges = Enumerable.Range(0, projected.IsEmpty ? 0 : projected.NumGeometries)
            .Select(part => projected.GetGeometryN(part).EnvelopeInternal)
            .OrderBy(part => part.MinX)
            .SelectMany(part => new[] { part.MinX / DegreeMeters, part.MaxX / DegreeMeters })
            .ToArray();
        edges.Should().Equal(expected, (actual, wanted) => Math.Abs(actual - wanted) < 1e-6);
    }

    [IntegrationTheory]
    [InlineData("POLYGON((179 0,181 0,181 1,179 1,179 0))", 0, 1)]
    [InlineData("LINESTRING(190 0,200 1)", 0, 1)]
    [InlineData("LINESTRING(-181 0,-179 0)", 3, 1)]
    public Task WebMercatorTile_FarSideOfAntimeridian_SelectsMovedPartWithIndex(string wkt, int x, int y)
        => AssertTileMatchCountUsesIndexAsync(wkt, (x, y), expectedCount: 1);

    [IntegrationTest]
    public Task WebMercatorTile_MidMap_SkipsAntimeridianShapeWithIndex()
        => AssertTileMatchCountUsesIndexAsync("POLYGON((179 0,181 0,181 1,179 1,179 0))", (2, 1), expectedCount: 0);

    private async Task AssertTileMatchCountUsesIndexAsync(string wkt, (int X, int Y) tile, long expectedCount)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(WebMercatorTile_FarSideOfAntimeridian_SelectsMovedPartWithIndex));
        try
        {
            await fixture.ExecuteAsync($$"""
                CREATE TABLE {{schema}}.shapes (objectid bigint PRIMARY KEY, geom geometry(Geometry, 4326));
                CREATE INDEX idx_shapes_geom ON {{schema}}.shapes USING GIST (geom);
                INSERT INTO {{schema}}.shapes (objectid, geom) VALUES (1, ST_GeomFromText('{{wkt}}', 4326));
                """);

            var envelope = $"(SELECT ST_Transform(ST_Intersection(ST_TileEnvelope(2, {tile.X}, {tile.Y}), ST_TileEnvelope(0, 0, 0)), 4326))";
            var predicate = MvtTileFilterSql.BuildWrappedTileIntersectsClause("geom", envelope);

            await using var connection = await fixture.DataSource.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"SELECT COUNT(*) FROM {schema}.shapes WHERE {predicate}";
            var count = (long)(await command.ExecuteScalarAsync())!;

            count.Should().Be(expectedCount);

            command.CommandText = "SET LOCAL enable_seqscan = off";
            await command.ExecuteNonQueryAsync();
            command.CommandText = $"EXPLAIN SELECT objectid FROM {schema}.shapes WHERE {predicate}";
            await using var reader = await command.ExecuteReaderAsync();
            var plan = new System.Text.StringBuilder();
            while (await reader.ReadAsync())
            {
                plan.AppendLine(reader.GetString(0));
            }

            plan.ToString().Should().Contain("idx_shapes_geom");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }
}
