// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.DuckDB.Queries.Filters;
using Honua.TestKit.Attributes;
using NetTopologySuite;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Npgsql;

namespace Honua.Db.DuckDB.Tests;

[Trait("Category", "Integration")]
public sealed class DuckDbPostgresDifferentialQueryTests(DuckDbPostgresDifferentialFixture fixture)
    : IClassFixture<DuckDbPostgresDifferentialFixture>
{
    private const string SkipReason = "Set HONUA_TEST_POSTGRES=1 to run DuckDB vs PostGIS differential query tests.";

    private static readonly GeometryFactory Wgs84Factory = NtsGeometryServices.Instance.CreateGeometryFactory(srid: 4326);
    private static readonly WKBWriter WkbWriter = new(ByteOrder.LittleEndian, handleSRID: false);

    [RequiredEnvironmentFact(DuckDbPostgresDifferentialFixture.EnvVar, "1", skipReason: SkipReason)]
    public async Task FilterPredicates_MatchPostgres()
    {
        var whereClauses = new[]
        {
            "category = 'residential'",
            "score = 0",
            "score > 0 AND price <= 500.00",
            "name LIKE 'Parcel%'"
        };

        foreach (var whereClause in whereClauses)
        {
            var query = new FeatureQuery { Where = whereClause, OrderBy = [new OrderByClause("id")] };
            var duckIds = (await fixture.Store.QueryAsync(DuckDbPostgresDifferentialFixture.LayerId, query))
                .Items.Select(f => f.Id).ToArray();
            var pgIds = await QueryPostgresIdsAsync($"SELECT id FROM public.parcels WHERE {whereClause} ORDER BY id ASC");

            Assert.Equal(pgIds, duckIds);
        }
    }

    [RequiredEnvironmentFact(DuckDbPostgresDifferentialFixture.EnvVar, "1", skipReason: SkipReason)]
    public async Task SqlFilterTranslator_InAndEscapedQuotes_MatchPostgres()
    {
        var resource = CreateResource();
        var translator = new DuckDbSqlFilterTranslator();
        var cases = new (FilterExpression Filter, string PgWhere)[]
        {
            (new BinaryExpression(new PropertyReference("id"), BinaryOperator.In,
                new ValueList([new Literal(1L, LiteralType.Number), new Literal(3L, LiteralType.Number), new Literal(5L, LiteralType.Number), new Literal(7L, LiteralType.Number)])),
                "id IN (1, 3, 5, 7)"),
            (new BinaryExpression(new PropertyReference("name"), BinaryOperator.Equal, new Literal("O'Connor", LiteralType.Text)),
                "name = 'O''Connor'"),
            (new BinaryExpression(new PropertyReference("category"), BinaryOperator.In,
                new ValueList([new Literal("commercial", LiteralType.Text), new Literal("industrial", LiteralType.Text)])),
                "category IN ('commercial', 'industrial')")
        };

        foreach (var (filter, pgWhere) in cases)
        {
            var sqlFilter = translator.Translate(filter, resource);
            var query = new FeatureQuery { SqlFilter = sqlFilter, OrderBy = [new OrderByClause("id")] };
            var duckIds = (await fixture.Store.QueryAsync(DuckDbPostgresDifferentialFixture.LayerId, query))
                .Items.Select(f => f.Id).ToArray();
            var pgIds = await QueryPostgresIdsAsync($"SELECT id FROM public.parcels WHERE {pgWhere} ORDER BY id ASC");

            Assert.Equal(pgIds, duckIds);
        }
    }

    [RequiredEnvironmentFact(DuckDbPostgresDifferentialFixture.EnvVar, "1", skipReason: SkipReason)]
    public async Task NullHandling_ThreeValuedLogicAndNullGeometry_MatchPostgres()
    {
        var cases = new[] { "name IS NULL", "name IS NOT NULL", "score > -100", "category IS NULL" };
        foreach (var whereClause in cases)
        {
            var query = new FeatureQuery { Where = whereClause, OrderBy = [new OrderByClause("id")] };
            var duckIds = (await fixture.Store.QueryAsync(DuckDbPostgresDifferentialFixture.LayerId, query))
                .Items.Select(f => f.Id).ToArray();
            var pgIds = await QueryPostgresIdsAsync($"SELECT id FROM public.parcels WHERE {whereClause} ORDER BY id ASC");
            Assert.Equal(pgIds, duckIds);
        }

        var allDuckIds = (await fixture.Store.QueryAsync(
            DuckDbPostgresDifferentialFixture.LayerId,
            new FeatureQuery { OrderBy = [new OrderByClause("id")] })).Items.Select(f => f.Id).ToArray();
        var allPgIds = await QueryPostgresIdsAsync("SELECT id FROM public.parcels ORDER BY id ASC");
        Assert.Equal(allPgIds, allDuckIds);

        var row8 = await fixture.Store.GetAsync(DuckDbPostgresDifferentialFixture.LayerId, 8);
        Assert.NotNull(row8);
        Assert.Null(row8.Value.Geometry);
    }

    [RequiredEnvironmentFact(DuckDbPostgresDifferentialFixture.EnvVar, "1", skipReason: SkipReason)]
    public async Task OrderBy_AscendingAndDescending_MatchPostgres()
    {
        var ascIds = (await fixture.Store.QueryAsync(
            DuckDbPostgresDifferentialFixture.LayerId,
            new FeatureQuery { OrderBy = [new OrderByClause("id", ascending: true)] })).Items.Select(f => f.Id).ToArray();
        var pgAscIds = await QueryPostgresIdsAsync("SELECT id FROM public.parcels ORDER BY id ASC");
        Assert.Equal(pgAscIds, ascIds);

        var descIds = (await fixture.Store.QueryAsync(
            DuckDbPostgresDifferentialFixture.LayerId,
            new FeatureQuery { OrderBy = [new OrderByClause("id", ascending: false)] })).Items.Select(f => f.Id).ToArray();
        var pgDescIds = await QueryPostgresIdsAsync("SELECT id FROM public.parcels ORDER BY id DESC");
        Assert.Equal(pgDescIds, descIds);

        // Compare non-null subset order so engine-default NULLS FIRST vs NULLS LAST does not mask sort order.
        var duckScores = (await fixture.Store.QueryAsync(
            DuckDbPostgresDifferentialFixture.LayerId,
            new FeatureQuery { Where = "score IS NOT NULL", OrderBy = [new OrderByClause("score"), new OrderByClause("id")] }))
            .Items.Select(f => f.Id).ToArray();
        var pgScores = await QueryPostgresIdsAsync(
            "SELECT id FROM public.parcels WHERE score IS NOT NULL ORDER BY score ASC, id ASC");
        Assert.Equal(pgScores, duckScores);

        var duckPrices = (await fixture.Store.QueryAsync(
            DuckDbPostgresDifferentialFixture.LayerId,
            new FeatureQuery { Where = "price IS NOT NULL", OrderBy = [new OrderByClause("price", ascending: false)] }))
            .Items.Select(f => f.Id).ToArray();
        var pgPrices = await QueryPostgresIdsAsync(
            "SELECT id FROM public.parcels WHERE price IS NOT NULL ORDER BY price DESC");
        Assert.Equal(pgPrices, duckPrices);
    }

    [RequiredEnvironmentFact(DuckDbPostgresDifferentialFixture.EnvVar, "1", skipReason: SkipReason)]
    public async Task OrderBy_ExplicitNullOrdering_MatchesPostgres()
    {
        var ascNullsFirstDuck = (await fixture.Store.QueryAsync(
            DuckDbPostgresDifferentialFixture.LayerId,
            new FeatureQuery
            {
                OrderBy =
                [
                    new OrderByClause("score", ascending: true) { NullOrdering = NullOrdering.NullsFirst },
                    new OrderByClause("id")
                ]
            })).Items.Select(f => f.Id).ToArray();
        var ascNullsFirstPg = await QueryPostgresIdsAsync(
            "SELECT id FROM public.parcels ORDER BY score ASC NULLS FIRST, id ASC");
        Assert.Equal(ascNullsFirstPg, ascNullsFirstDuck);

        var descNullsLastDuck = (await fixture.Store.QueryAsync(
            DuckDbPostgresDifferentialFixture.LayerId,
            new FeatureQuery
            {
                OrderBy =
                [
                    new OrderByClause("score", ascending: false) { NullOrdering = NullOrdering.NullsLast },
                    new OrderByClause("id")
                ]
            })).Items.Select(f => f.Id).ToArray();
        var descNullsLastPg = await QueryPostgresIdsAsync(
            "SELECT id FROM public.parcels ORDER BY score DESC NULLS LAST, id ASC");
        Assert.Equal(descNullsLastPg, descNullsLastDuck);
    }

    [RequiredEnvironmentFact(DuckDbPostgresDifferentialFixture.EnvVar, "1", skipReason: SkipReason)]
    public async Task Paging_WithPrimaryKeyOrder_MatchesPostgres()
    {
        // Caller-supplied OrderBy with ties and no primary-key tiebreaker is excluded from this suite.
        var pages = new[] { (Offset: 0, Limit: 3), (Offset: 3, Limit: 3), (Offset: 6, Limit: 5), (Offset: 20, Limit: 3) };
        var total = await QueryPostgresScalarAsync("SELECT COUNT(*) FROM public.parcels");

        foreach (var (offset, limit) in pages)
        {
            var query = new FeatureQuery
            {
                OrderBy = [new OrderByClause("id", ascending: true)],
                Offset = offset,
                Limit = limit
            };

            var result = await fixture.Store.QueryAsync(DuckDbPostgresDifferentialFixture.LayerId, query);
            var pgIds = await QueryPostgresIdsAsync(
                FormattableString.Invariant($"SELECT id FROM public.parcels ORDER BY id ASC LIMIT {limit} OFFSET {offset}"));

            Assert.Equal(pgIds, result.Items.Select(f => f.Id).ToArray());
            Assert.Equal(offset + limit < total, result.HasMoreResults);
        }
    }

    [RequiredEnvironmentFact(DuckDbPostgresDifferentialFixture.EnvVar, "1", skipReason: SkipReason)]
    public async Task SpatialPredicates_MatchPostgres()
    {
        var polygon = CreateSearchPolygon(new SearchBox { MinX = -122.055, MinY = 37.015, MaxX = -122.015, MaxY = 37.055 });
        var wkb = WkbWriter.Write(polygon);
        var cases = new[]
        {
            (SpatialRelationship.EnvelopeIntersects, "ST_Intersects(ST_Envelope(geom), ST_Envelope(ST_GeomFromWKB(@wkb, 4326)))"),
            (SpatialRelationship.Intersects, "ST_Intersects(geom, ST_GeomFromWKB(@wkb, 4326))"),
            (SpatialRelationship.Contains, "ST_Contains(ST_GeomFromWKB(@wkb, 4326), geom)"),
            (SpatialRelationship.Within, "ST_Within(ST_GeomFromWKB(@wkb, 4326), geom)"),
            (SpatialRelationship.Disjoint, "ST_Disjoint(geom, ST_GeomFromWKB(@wkb, 4326))")
        };

        foreach (var (relationship, pgPredicate) in cases)
        {
            var query = new FeatureQuery
            {
                SpatialFilter = SpatialFilter.Create(wkb, relationship, 4326),
                OrderBy = [new OrderByClause("id")]
            };

            var duckIds = (await fixture.Store.QueryAsync(DuckDbPostgresDifferentialFixture.LayerId, query))
                .Items.Select(f => f.Id).ToArray();
            var pgIds = await QueryPostgresIdsAsync(
                $"SELECT id FROM public.parcels WHERE {pgPredicate} ORDER BY id ASC",
                ("@wkb", wkb));

            Assert.Equal(pgIds, duckIds);
        }
    }

    [RequiredEnvironmentFact(DuckDbPostgresDifferentialFixture.EnvVar, "1", skipReason: SkipReason)]
    public async Task Count_MatchesPostgres()
    {
        var box = WkbWriter.Write(CreateSearchPolygon(new SearchBox { MinX = -122.045, MinY = 37.015, MaxX = -122.015, MaxY = 37.045 }));
        var cases = new (FeatureQuery Query, string PgSql, (string, object)[] Params)[]
        {
            (new FeatureQuery(), "SELECT COUNT(*) FROM public.parcels", []),
            (new FeatureQuery { Where = "category = 'residential'" }, "SELECT COUNT(*) FROM public.parcels WHERE category = 'residential'", []),
            (new FeatureQuery { Where = "score IS NULL" }, "SELECT COUNT(*) FROM public.parcels WHERE score IS NULL", []),
            (new FeatureQuery { SpatialFilter = SpatialFilter.Create(box, SpatialRelationship.Intersects, 4326) },
                "SELECT COUNT(*) FROM public.parcels WHERE ST_Intersects(geom, ST_GeomFromWKB(@wkb, 4326))",
                [("@wkb", box)])
        };

        foreach (var (query, pgSql, parameters) in cases)
        {
            var duckCount = await fixture.Store.CountAsync(DuckDbPostgresDifferentialFixture.LayerId, query);
            var pgCount = await QueryPostgresScalarAsync(pgSql, parameters);
            Assert.Equal(pgCount, duckCount);
        }
    }

    [RequiredEnvironmentFact(DuckDbPostgresDifferentialFixture.EnvVar, "1", skipReason: SkipReason)]
    public async Task GetExtent_MatchesPostgres()
    {
        var duckExtent = await fixture.Store.GetExtentAsync(DuckDbPostgresDifferentialFixture.LayerId);
        Assert.NotNull(duckExtent);

        await using var conn = new NpgsqlConnection(fixture.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT ST_XMin(ext), ST_YMin(ext), ST_XMax(ext), ST_YMax(ext) FROM (SELECT ST_Extent(geom) AS ext FROM public.parcels) t",
            conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());

        Assert.InRange(Math.Abs(duckExtent.Value.MinX - reader.GetDouble(0)), 0, 1e-9);
        Assert.InRange(Math.Abs(duckExtent.Value.MinY - reader.GetDouble(1)), 0, 1e-9);
        Assert.InRange(Math.Abs(duckExtent.Value.MaxX - reader.GetDouble(2)), 0, 1e-9);
        Assert.InRange(Math.Abs(duckExtent.Value.MaxY - reader.GetDouble(3)), 0, 1e-9);
    }

    [RequiredEnvironmentFact(DuckDbPostgresDifferentialFixture.EnvVar, "1", skipReason: SkipReason)]
    public async Task Distinct_ThrowsNotSupportedExplicitly()
    {
        var query = new FeatureQuery { Distinct = true, OutFields = ["category"] };
        await Assert.ThrowsAsync<NotSupportedException>(
            () => fixture.Store.QueryAsync(DuckDbPostgresDifferentialFixture.LayerId, query));
    }

    [RequiredEnvironmentFact(DuckDbPostgresDifferentialFixture.EnvVar, "1", skipReason: SkipReason)]
    public async Task DecimalPrecision_MatchesPostgresExactly()
    {
        var duckResult = await fixture.Store.QueryAsync(
            DuckDbPostgresDifferentialFixture.LayerId,
            new FeatureQuery { OrderBy = [new OrderByClause("id")] });

        var pgPrices = new Dictionary<long, decimal?>();
        await using var conn = new NpgsqlConnection(fixture.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT id, price FROM public.parcels ORDER BY id ASC", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            pgPrices[reader.GetInt64(0)] = reader.IsDBNull(1) ? null : reader.GetDecimal(1);
        }

        Assert.Equal(pgPrices.Count, duckResult.Items.Length);
        foreach (var feature in duckResult.Items)
        {
            var expected = pgPrices[feature.Id];
            var actualObj = feature.Attributes["price"];
            if (expected is null)
            {
                Assert.Null(actualObj);
            }
            else
            {
                var actual = Assert.IsType<decimal>(actualObj);
                Assert.Equal(expected.Value, actual);
            }
        }
    }

    [RequiredEnvironmentFact(DuckDbPostgresDifferentialFixture.EnvVar, "1", skipReason: SkipReason)]
    public async Task QueryObjectIds_WithFilterAndOrder_MatchesPostgres()
    {
        var sqlFilter = new DuckDbSqlFilterTranslator().Translate(
            new BinaryExpression(
                new PropertyReference("category"),
                BinaryOperator.In,
                new ValueList([new Literal("commercial", LiteralType.Text), new Literal("industrial", LiteralType.Text)])),
            CreateResource());
        var query = new FeatureQuery
        {
            SqlFilter = sqlFilter,
            OrderBy = [new OrderByClause("id")]
        };

        var duckIds = await fixture.Store.QueryObjectIdsAsync(DuckDbPostgresDifferentialFixture.LayerId, query);
        var pgIds = await QueryPostgresIdsAsync(
            "SELECT id FROM public.parcels WHERE category IN ('commercial', 'industrial') ORDER BY id ASC");

        Assert.Equal(pgIds, duckIds.ToArray());
    }

    private static MetadataV2Object CreateResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "duckdb.parcels", Name = "parcels" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "geom",
                SpatialReference = MetadataV2SpatialReference.Wgs84
            },
            SchemaFields =
            [
                new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "geom", Type = MetadataV2FieldType.Geometry, Nullable = true },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "category", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "price", Type = MetadataV2FieldType.Double },
                new MetadataV2Field { Name = "score", Type = MetadataV2FieldType.Integer }
            ]
        };

    private readonly record struct SearchBox
    {
        public required double MinX { get; init; }
        public required double MinY { get; init; }
        public required double MaxX { get; init; }
        public required double MaxY { get; init; }
    }

    private static Polygon CreateSearchPolygon(SearchBox box)
        => Wgs84Factory.CreatePolygon(
        [
            new Coordinate(box.MinX, box.MinY),
            new Coordinate(box.MaxX, box.MinY),
            new Coordinate(box.MaxX, box.MaxY),
            new Coordinate(box.MinX, box.MaxY),
            new Coordinate(box.MinX, box.MinY)
        ]);

    private async Task<long[]> QueryPostgresIdsAsync(string sql, params (string Name, object Value)[] parameters)
    {
        var ids = new List<long>();
        await using var conn = new NpgsqlConnection(fixture.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt64(0));
        }

        return [.. ids];
    }

    private async Task<long> QueryPostgresScalarAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(fixture.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}
