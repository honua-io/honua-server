// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.TestKit.Attributes;
using NetTopologySuite.IO;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedSpatialCountSerialIntegrationTests
{
    [IntegrationTest]
    public async Task PointEnvelope_MixedSource_UsesExactPointRecheckAndFallsBackForOtherShapes()
    {
        await fixture.ExecuteAsync($$"""
            DROP VIEW {{_schema}}.read_points;
            ALTER TABLE {{_schema}}.points ALTER COLUMN geom TYPE geometry;
            INSERT INTO {{_schema}}.points VALUES
                (7, ST_GeomFromText('POINT(-1.00000000001 0)', 4326)),
                (8, ST_GeomFromText('POINT(0 1.00000000001)', 4326)),
                (9, ST_GeomFromText('POINT Z(1 -1 50)', 4326)),
                (10, ST_GeomFromText('POINT M(-1 1 50)', 4326)),
                (11, ST_GeomFromText('LINESTRING(-2 0, 2 0)', 4326)),
                (12, ST_GeomFromText('MULTIPOINT((-2 0),(2 0))', 4326)),
                (13, ST_GeomFromText('POLYGON((-2 -2, -2 2, 2 2, 2 -2, -2 -2))', 4326));
            CREATE INDEX ON {{_schema}}.points USING gist(geom);
            """);
        var reader = CreateReader(false, observe: false);
        var query = BboxQuery();
        (await reader.CountAsync(1, query)).Should().Be(7);
        (await reader.QueryObjectIdsAsync(1, query)).Should().Equal(1L, 2L, 3L, 9L, 10L, 11L, 13L);

        await AssertPointEnvelopeStatementsAsync();
    }

    private async Task AssertPointEnvelopeStatementsAsync()
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT statement FROM pg_prepared_statements WHERE statement LIKE $1", connection);
        command.Parameters.AddWithValue($"SELECT%FROM \"{_schema}\".\"points\"%");
        await using var results = await command.ExecuteReaderAsync();
        var statements = new List<string>();
        while (await results.ReadAsync())
        {
            statements.Add(results.GetString(0));
        }

        statements.Should().HaveCount(2);
        foreach (var statement in statements)
        {
            statement.Should().Contain("&&").And.Contain("ST_X(").And.Contain("ST_Y(").And.Contain("ST_Intersects(");
        }
    }

    [IntegrationTest]
    public async Task PointEnvelope_DifferentFilterSrid_TransformsBoundsBeforeTestingIntersections()
    {
        var query = BboxQuery();
        var metres = query with { SpatialFilter = query.SpatialFilter!.Value with { Srid = 3857 } };
        var reader = CreateReader(false, observe: false);
        (await reader.CountAsync(1, metres)).Should().Be(1);
        (await reader.QueryObjectIdsAsync(1, metres)).Should().Equal(2L);
    }

    [IntegrationTest]
    public async Task PointEnvelope_WrongRowSrid_PreservesPostgisError()
    {
        await fixture.ExecuteAsync($$"""
            DROP VIEW {{_schema}}.read_points;
            ALTER TABLE {{_schema}}.points ALTER COLUMN geom TYPE geometry;
            INSERT INTO {{_schema}}.points VALUES (7, ST_GeomFromText('POINT(0 0)', 3857));
            """);
        var count = () => CreateReader(false, observe: false).CountAsync(1, BboxQuery());
        await count.Should().ThrowAsync<PostgresException>().WithMessage("*mixed SRID*");
    }

    [IntegrationTest]
    public async Task PointEnvelope_SplitAtAntimeridian_OnlyIncludesPointsInEitherHalf()
    {
        await fixture.ExecuteAsync($$"""
            INSERT INTO {{_schema}}.points VALUES
                (7, ST_GeomFromText('POINT(-179 0)', 4326)),
                (8, ST_GeomFromText('POINT(179 0)', 4326));
            """);
        var split = new WKTReader().Read(
            "MULTIPOLYGON (((179 -1,179 1,180 1,180 -1,179 -1)),((-180 -1,-180 1,-179 1,-179 -1,-180 -1)))");
        var query = BboxQuery();
        query = query with
        {
            SpatialFilter = query.SpatialFilter!.Value with
            {
                IsSimpleEnvelope = false,
                AntimeridianSplit = true,
                Geometry = split.AsBinary()
            }
        };
        var reader = CreateReader(false, observe: false);
        (await reader.CountAsync(1, query)).Should().Be(2);
        (await reader.QueryObjectIdsAsync(1, query)).Should().Equal(7L, 8L);
    }
}
