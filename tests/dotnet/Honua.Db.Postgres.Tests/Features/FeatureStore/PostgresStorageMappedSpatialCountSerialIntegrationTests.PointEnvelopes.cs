// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.ObjectPool;
using NetTopologySuite.IO;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedSpatialCountSerialIntegrationTests
{
    private static MetadataV2Bbox PointExtent => new() { West = -32, South = -32, East = 32, North = 32 };

    private PostgresStorageMappedFeatureReader CreatePointReader(
        MetadataV2Bbox? extent, MetadataV2SpatialReference? crs = null) => new(
        _provider,
        new DefaultObjectPoolProvider().Create(new DefaultPooledObjectPolicy<Dictionary<string, object?>>()),
        CreateResource(true) with
        {
            Spatial = new MetadataV2ObjectSpatial
            {
                GeometryType = MetadataV2GeometryType.Point,
                SpatialReference = crs ?? MetadataV2SpatialReference.Wgs84,
                Bbox = extent
            }
        },
        CreateMapping(true) with { TableName = "points" },
        connection: null, connectionEncryptionService: null, readSecurity: new(null, null, null, null),
        preferSerialBoundedSpatialReads: false, preferSerialSourceSpatialCounts: false);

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
        var reader = CreatePointReader(PointExtent);
        var query = BboxQuery();
        (await reader.CountAsync(1, query)).Should().Be(7);
        (await reader.QueryObjectIdsAsync(1, query)).Should().Equal(1L, 2L, 3L, 9L, 10L, 11L, 13L);

        var statements = await ReadPointEnvelopeStatementsAsync();
        statements.Should().AllSatisfy(statement =>
            statement.Should().Contain("&&").And.Contain("ST_X(").And.Contain("ST_Y(").And.Contain("ST_Intersects("));
    }

    [IntegrationTheory]
    [InlineData("missing")]
    [InlineData("wrapped")]
    [InlineData("nonfinite")]
    [InlineData("different-crs")]
    [InlineData("full")]
    [InlineData("regional")]
    [InlineData("wide")]
    [InlineData("tall")]
    public async Task PointEnvelope_LargeOrUnknownCoverage_RetainsPostgisIntersection(string coverage)
    {
        var reader = CreatePointReader(coverage switch
        {
            "missing" => null,
            "wrapped" => PointExtent with { West = 179, East = -179 },
            "nonfinite" => PointExtent with { East = double.PositiveInfinity },
            "different-crs" => PointExtent,
            "regional" => new MetadataV2Bbox { West = -9, East = 9, South = -2.5, North = 2.5 },
            "wide" => PointExtent with { East = 31.9 },
            "tall" => PointExtent with { North = 31.9 },
            _ => new MetadataV2Bbox { West = -1, East = 1, South = -1, North = 1 }
        }, coverage == "different-crs" ? MetadataV2SpatialReference.WebMercator : null);
        var query = BboxQuery();
        (await reader.CountAsync(1, query)).Should().Be(3);
        (await reader.QueryObjectIdsAsync(1, query)).Should().Equal(1L, 2L, 3L);

        var statements = await ReadPointEnvelopeStatementsAsync();
        statements.Should().AllSatisfy(statement =>
            statement.Should().Contain("ST_Intersects(").And.NotContain("ST_X(").And.NotContain("ST_Y("));
    }

    private async Task<List<string>> ReadPointEnvelopeStatementsAsync()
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
        return statements;
    }

    [IntegrationTest]
    public async Task PointEnvelope_DifferentFilterSrid_TransformsBoundsBeforeTestingIntersections()
    {
        var query = BboxQuery();
        var metres = query with { SpatialFilter = query.SpatialFilter!.Value with { Srid = 3857 } };
        var reader = CreatePointReader(PointExtent);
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
        var count = () => CreatePointReader(PointExtent).CountAsync(1, BboxQuery());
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
        var reader = CreatePointReader(PointExtent);
        (await reader.CountAsync(1, query)).Should().Be(2);
        (await reader.QueryObjectIdsAsync(1, query)).Should().Equal(7L, 8L);
    }
}
