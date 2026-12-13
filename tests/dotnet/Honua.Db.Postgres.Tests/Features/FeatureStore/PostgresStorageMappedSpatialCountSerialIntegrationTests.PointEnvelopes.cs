// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Transactions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.ObjectPool;
using NetTopologySuite.IO;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedSpatialCountSerialIntegrationTests
{
    private static MetadataV2Bbox PointExtent => new() { West = -32, South = -32, East = 32, North = 32 };

    private PostgresStorageMappedFeatureReader CreatePointReader(
        MetadataV2Bbox? extent, MetadataV2SpatialReference? crs = null, string? planner = null) => new(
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
        connection: null, connectionEncryptionService: null,
        preferSerialBoundedSpatialReads: false, disableJitForSourceSpatialCounts: planner == "jit-off",
        preferSerialSourceSpatialCounts: planner switch
        {
            "serial" => true,
            "opt-out" => false,
            _ => null
        });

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

    private static MetadataV2Bbox RegionalExtent => new() { West = -9, East = 9, South = -2.5, North = 2.5 };

    [IntegrationTheory]
    [InlineData(null)]
    [InlineData("1=1")]
    public async Task CountAsync_RegionalPointWindow_BindsFreshBoundsOncePerStandaloneCount(string? where)
    {
        var reader = CreatePointReader(RegionalExtent);
        var query = BboxQuery() with { Where = where };
        (await reader.CountAsync(1, query)).Should().Be(3);
        var shifted = query with
        {
            SpatialFilter = query.SpatialFilter!.Value with { EnvelopeMinX = 0, EnvelopeMaxX = 1.5 }
        };
        (await reader.CountAsync(1, shifted)).Should().Be(2);
        (await reader.QueryObjectIdsAsync(1, shifted)).Should().Equal(2L, 3L);

        var statements = await ReadPointEnvelopeStatementsAsync();
        statements.Single(sql => sql.Contains("COUNT(*)", StringComparison.Ordinal)).Should()
            .Contain("ST_Intersects(").And.Contain("(SELECT ST_MakeEnvelope($1, $2, $3, $4, 4326))");
        statements.Single(sql => !sql.Contains("COUNT(*)", StringComparison.Ordinal)).Should()
            .NotContain("(SELECT ST_MakeEnvelope(");
    }

    [IntegrationTheory]
    [InlineData("jit-off")]
    [InlineData("serial")]
    [InlineData("opt-out")]
    public async Task CountAsync_ExplicitPointCountPolicy_PreservesInlineEnvelope(string policy)
    {
        var reader = CreatePointReader(RegionalExtent, planner: policy);
        var query = BboxQuery();
        (await reader.CountAsync(1, query)).Should().Be(3);
        await AssertInlinePointStatementsAsync(reader);
    }

    private async Task AssertInlinePointStatementsAsync(PostgresStorageMappedFeatureReader reader)
    {
        (await reader.QueryObjectIdsAsync(1, BboxQuery())).Should().Equal(1L, 2L, 3L);

        var statements = await ReadPointEnvelopeStatementsAsync();
        statements.Should().AllSatisfy(statement =>
            statement.Should().Contain("ST_MakeEnvelope(").And.NotContain("(SELECT ST_MakeEnvelope("));
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task CountAsync_BorrowedPointTransaction_KeepsInlineEnvelope()
    {
        var reader = CreatePointReader(RegionalExtent);
        await PostgresMutationTransaction.ExecuteAsync(_provider, async () =>
        {
            (await reader.CountAsync(1, BboxQuery())).Should().Be(3);
            return true;
        }, _ => true, CancellationToken.None);

        await AssertInlinePointStatementsAsync(reader);
    }

    [IntegrationTest]
    public async Task CountAsync_AmbientPointTransaction_KeepsInlineEnvelope()
    {
        var reader = CreatePointReader(RegionalExtent);
        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            (await reader.CountAsync(1, BboxQuery())).Should().Be(3);
            scope.Complete();
        }

        await AssertInlinePointStatementsAsync(reader);
    }

    [IntegrationTest]
    public async Task QueryAsync_RegionalPointPage_AssociatedCountRetainsInlineEnvelope()
    {
        var reader = CreatePointReader(RegionalExtent);
        var page = await reader.QueryAsync(1, BboxQuery() with { Limit = 2 });
        page.TotalCount.Should().Be(3);
        page.Items.Select(item => item.Id).Should().Equal(1L, 2L);

        var statements = await ReadPointEnvelopeStatementsAsync();
        statements.Single(sql => sql.Contains("COUNT(*)", StringComparison.Ordinal)).Should()
            .Contain("ST_MakeEnvelope(").And.NotContain("(SELECT ST_MakeEnvelope(");
    }

    [IntegrationTest]
    public async Task CountAsync_FilteredRegionalPointWindow_KeepsEnvelopeVisibleToPlanner()
    {
        var reader = CreatePointReader(RegionalExtent);
        var query = BboxQuery() with { EnforcedSqlFilter = new SqlFragment("\"id\" >= @p0", [2L]) };
        (await reader.CountAsync(1, query)).Should().Be(2);
        (await reader.QueryObjectIdsAsync(1, query)).Should().Equal(2L, 3L);

        var statements = await ReadPointEnvelopeStatementsAsync();
        statements.Should().AllSatisfy(statement => statement.Should().Contain("ST_MakeEnvelope($2")
            .And.NotContain("(SELECT ST_MakeEnvelope("));
    }

    [IntegrationTheory]
    [InlineData("missing")]
    [InlineData("wrapped")]
    [InlineData("nonfinite")]
    [InlineData("different-crs")]
    [InlineData("full")]
    [InlineData("regional")]
    [InlineData("half")]
    [InlineData("strip")]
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
            "regional" => RegionalExtent,
            "half" => new MetadataV2Bbox { West = -2, East = 2, South = -2, North = 2 },
            "strip" => PointExtent with { West = -1, East = 1 },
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
        var countSql = statements.Single(sql => sql.Contains("COUNT(*)", StringComparison.Ordinal));
        countSql.Contains("(SELECT ST_MakeEnvelope(", StringComparison.Ordinal).Should()
            .Be(coverage is "regional" or "wide" or "tall");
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
