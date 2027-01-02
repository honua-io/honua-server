// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.GeoServicesSql;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Queries.Filters;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.ObjectPool;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[Collection("Database")]
public sealed class PostgresRc3ParityIntegrationTests(PostgresFixture fixture)
{
    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task ProjectedEnvelope_AlbersCurvedEdgesAndPolarBoxes_SelectExpectedWgs84Rows()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(ProjectedEnvelope_AlbersCurvedEdgesAndPolarBoxes_SelectExpectedWgs84Rows));
        try
        {
            await CreateFeatureTableAsync(schema);
            await InsertPointsAsync(schema,
            [
                // EPSG:5070 CONUS Albers: box [-1500000, 1500000] x [1500000, 2800000] bows northward at lon=-96.
                // Corners sit near lat ~45.8, while center-north edge arches above lat 47.0.
                (1, -96.0, 46.5),
                (2, -96.0, 30.0),
                // North Polar (EPSG:3413 box [-500000, 500000] x [-500000, 500000]):
                (10, 0.0, 90.0),
                (11, 170.0, 87.0),
                (12, -170.0, 87.0),
                (13, 45.0, 86.0),
                (14, 0.0, 75.0),
                // South Polar (EPSG:3031 box [-500000, 500000] x [-500000, 500000]):
                (20, 0.0, -90.0),
                (21, 150.0, -86.0),
                (22, -150.0, -86.0),
                (23, 0.0, -75.0)
            ]);

            var albersIds = await QueryEnvelopeIdsAsync(schema, 5070, new Envelope(-1_500_000, 1_500_000, 1_500_000, 2_800_000));
            albersIds.Should().Contain(1).And.NotContain(2);

            var northIds = await QueryEnvelopeIdsAsync(schema, 3413, new Envelope(-500_000, 500_000, -500_000, 500_000));
            northIds.Should().Contain([10, 11, 12, 13]).And.NotContain(14);

            var southIds = await QueryEnvelopeIdsAsync(schema, 3031, new Envelope(-500_000, 500_000, -500_000, 500_000));
            southIds.Should().Contain([20, 21, 22]).And.NotContain(23);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task RelationAndBufferedNonIntersectsFilters_ExecuteCorrectlyInPostgis()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(RelationAndBufferedNonIntersectsFilters_ExecuteCorrectlyInPostgis));
        try
        {
            await CreateFeatureTableAsync(schema);
            await InsertPointsAsync(schema, [(1, 0.005, 0.0), (2, 0.5, 0.0)]);
            var originWkb = new WKBWriter().Write(new Point(0, 0) { SRID = 4326 });
            var boxWkb = CreateBoxWkb(new Envelope(-0.1, 0.1, -0.1, 0.1), 4326);

            (await QuerySpatialIdsAsync(schema, CreateBufferedFilter(originWkb, SpatialRelationship.Contains))).Should().Equal(1);
            (await QuerySpatialIdsAsync(schema, CreateBufferedFilter(originWkb, SpatialRelationship.Disjoint))).Should().Equal(2);
            (await QuerySpatialIdsAsync(schema, CreateRelationFilter(boxWkb, "T********"))).Should().Equal(1);
            (await QuerySpatialIdsAsync(schema, CreateRelationFilter(boxWkb, "FF*FF****"))).Should().Equal(2);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static SpatialFilter CreateBufferedFilter(byte[] wkb, SpatialRelationship relationship)
        => new()
        {
            Geometry = wkb,
            Srid = 4326,
            SpatialRelationship = relationship,
            Distance = 5_000,
            DistanceUnit = DistanceUnit.Meters
        };

    private static SpatialFilter CreateRelationFilter(byte[] wkb, string pattern)
        => new()
        {
            Geometry = wkb,
            Srid = 4326,
            SpatialRelationship = SpatialRelationship.Relation,
            RelationPattern = pattern
        };

    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task WhereClauseParity_OrdinaryColumnsIntervalRangeCharLengthTimeNationalAndDecimal_ExecuteInPostgis()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(WhereClauseParity_OrdinaryColumnsIntervalRangeCharLengthTimeNationalAndDecimal_ExecuteInPostgis));
        try
        {
            await SeedWhereParityRowsAsync(schema);
            var resource = CreateParityResource();
            var where = "shape = 'circle' AND object_id = 'EXT-1' AND CHAR_LENGTH(name) = 5 AND name = N'Tokyo' "
                + "AND open_time >= time '09:00:00' "
                + "AND created_at >= TIMESTAMP '2025-01-01 00:00:00' + INTERVAL '1 02:03:04' DAY TO SECOND "
                + "AND amount = 12.34";
            var normalized = FilterExpressionNormalizer.Normalize(new GeoServicesSqlParser().Parse(where), resource);
            var fragment = new PostgresSqlFilterTranslator(useJsonAttributes: true).Translate(normalized, resource);

            (await QueryWhereIdsAsync(schema, fragment)).Should().Equal(1);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private async Task SeedWhereParityRowsAsync(string schema)
    {
        await CreateFeatureTableAsync(schema);
        await fixture.ExecuteAsync($"""
            INSERT INTO {schema}.features (layer_id, objectid, geometry, attributes)
            VALUES
                (1, 1, ST_SetSRID(ST_MakePoint(0, 0), 4326),
                 jsonb_build_object('shape', 'circle', 'object_id', 'EXT-1', 'name', 'Tokyo', 'open_time', '09:30:00', 'created_at', '2025-01-03T12:00:00Z', 'amount', '12.34')),
                (1, 2, ST_SetSRID(ST_MakePoint(1, 1), 4326),
                 jsonb_build_object('shape', 'square', 'object_id', 'EXT-2', 'name', 'OsakaBay', 'open_time', '07:00:00', 'created_at', '2025-01-01T01:00:00Z', 'amount', '-2.50'));
            """);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task TimeAttributeWithoutSeconds_FilterAndOrderBy_ExecuteWithoutErrorInPostgis()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(TimeAttributeWithoutSeconds_FilterAndOrderBy_ExecuteWithoutErrorInPostgis));
        try
        {
            await CreateFeatureTableAsync(schema);
            await fixture.ExecuteAsync($"""
                INSERT INTO {schema}.features (layer_id, objectid, geometry, attributes)
                VALUES
                    (1, 1, ST_SetSRID(ST_MakePoint(0, 0), 4326), jsonb_build_object('open_time', '12:30')),
                    (1, 2, ST_SetSRID(ST_MakePoint(1, 1), 4326), jsonb_build_object('open_time', '09:15:30')),
                    (1, 3, ST_SetSRID(ST_MakePoint(2, 2), 4326), jsonb_build_object('open_time', ''));
                """);
            var resource = CreateParityResource();
            var normalized = FilterExpressionNormalizer.Normalize(
                new GeoServicesSqlParser().Parse("open_time >= time '12:00:00'"),
                resource);
            var fragment = new PostgresSqlFilterTranslator(useJsonAttributes: true).Translate(normalized, resource);

            (await QueryWhereIdsAsync(schema, fragment)).Should().Equal(1);

            var builtOrder = CreateQueryBuilder(schema).BuildObjectIdsQuery(1, new FeatureQuery
            {
                SpatialReferenceSrid = 4326,
                OrderBy = [new OrderByClause("open_time", ascending: true, fieldType: MetadataV2FieldType.Time)]
            });
            (await ExecuteLongColumnAsync(builtOrder.Sql, [1, .. builtOrder.WhereParameters])).Should().Equal(2, 1, 3);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    public async Task StatisticsHaving_AggregateNotInOutStatistics_FiltersGroupsInPostgis()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(StatisticsHaving_AggregateNotInOutStatistics_FiltersGroupsInPostgis));
        try
        {
            await SeedHavingScoreRowsAsync(schema);
            var built = CreateQueryBuilder(schema).BuildStatisticsQuery(1, CreateHavingStatisticsQuery());
            var categories = await ExecuteStringColumnAsync(built.Sql, [1, .. built.WhereParameters]);
            categories.Should().Equal("high");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private async Task SeedHavingScoreRowsAsync(string schema)
    {
        await CreateFeatureTableAsync(schema);
        await fixture.ExecuteAsync($"""
            INSERT INTO {schema}.features (layer_id, objectid, geometry, attributes)
            VALUES
                (1, 1, ST_SetSRID(ST_MakePoint(0, 0), 4326), jsonb_build_object('category', 'high', 'score', 80)),
                (1, 2, ST_SetSRID(ST_MakePoint(0, 0), 4326), jsonb_build_object('category', 'high', 'score', 90)),
                (1, 3, ST_SetSRID(ST_MakePoint(0, 0), 4326), jsonb_build_object('category', 'low', 'score', 10));
            """);
    }

    private static FeatureQuery CreateHavingStatisticsQuery()
        => new()
        {
            GroupByFields = ["category"],
            OutStatistics =
            [
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "objectid",
                    OutStatisticFieldName = "row_count",
                    FieldType = MetadataV2FieldType.BigInteger
                }
            ],
            Having =
            [
                new HavingCondition
                {
                    StatisticType = StatisticType.Avg,
                    OnStatisticField = "score",
                    Operator = HavingComparisonOperator.GreaterThan,
                    Value = 50,
                    FieldType = MetadataV2FieldType.Integer
                }
            ]
        };

    private async Task CreateFeatureTableAsync(string schema)
        => await fixture.ExecuteAsync($"""
            CREATE TABLE {schema}.features (
                layer_id integer NOT NULL,
                objectid bigint NOT NULL,
                geometry geometry,
                attributes jsonb
            );
            """);

    private async Task InsertPointsAsync(string schema, IReadOnlyList<(long Id, double Lon, double Lat)> points)
    {
        var values = string.Join(", ", points.Select(static p =>
            string.Create(CultureInfo.InvariantCulture,
                $"(1, {p.Id}, ST_SetSRID(ST_MakePoint({p.Lon}, {p.Lat}), 4326), jsonb_build_object())")));
        await fixture.ExecuteAsync(
            $"INSERT INTO {schema}.features (layer_id, objectid, geometry, attributes) VALUES {values};");
    }

    private Task<List<long>> QueryEnvelopeIdsAsync(string schema, int srid, Envelope envelope)
        => QuerySpatialIdsAsync(schema, new SpatialFilter
        {
            Geometry = CreateBoxWkb(envelope, srid),
            Srid = srid,
            SpatialRelationship = SpatialRelationship.Intersects,
            IsSimpleEnvelope = true,
            EnvelopeMinX = envelope.MinX,
            EnvelopeMinY = envelope.MinY,
            EnvelopeMaxX = envelope.MaxX,
            EnvelopeMaxY = envelope.MaxY
        });

    private async Task<List<long>> QuerySpatialIdsAsync(string schema, SpatialFilter filter)
    {
        var builder = CreateQueryBuilder(schema);
        var built = builder.BuildObjectIdsQuery(1, new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = filter
        });
        return await ExecuteLongColumnAsync(built.Sql, [1, .. built.WhereParameters]);
    }

    private async Task<List<long>> QueryWhereIdsAsync(string schema, SqlFragment sqlFilter)
    {
        var builder = CreateQueryBuilder(schema);
        var built = builder.BuildObjectIdsQuery(1, new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SqlFilter = sqlFilter
        });
        return await ExecuteLongColumnAsync(built.Sql, [1, .. built.WhereParameters]);
    }

    private static FeatureQueryBuilder CreateQueryBuilder(string schema)
    {
        var pool = new DefaultObjectPoolProvider().Create(
            new Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy());
        return new FeatureQueryBuilder(pool, new GeometryProcessor(), schema);
    }

    private async Task<List<long>> ExecuteLongColumnAsync(string sql, IReadOnlyList<object?> parameters)
    {
        await using var conn = await fixture.DataSource.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var param in parameters)
        {
            cmd.Parameters.AddWithValue(param ?? DBNull.Value);
        }

        var results = new List<long>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            results.Add(reader.GetInt64(0));
        }

        return results;
    }

    private async Task<List<string>> ExecuteStringColumnAsync(string sql, IReadOnlyList<object?> parameters)
    {
        await using var conn = await fixture.DataSource.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var param in parameters)
        {
            cmd.Parameters.AddWithValue(param ?? DBNull.Value);
        }

        var results = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            results.Add(reader.GetString(0));
        }

        return results;
    }

    private static byte[] CreateBoxWkb(Envelope envelope, int srid)
    {
        var factory = new GeometryFactory(new PrecisionModel(), srid);
        var box = factory.ToGeometry(envelope);
        return new WKBWriter().Write(box);
    }

    private static MetadataV2Object CreateParityResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "parity", Name = "parity" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "fid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "geom", Type = MetadataV2FieldType.Geometry, SemanticRoles = ["geometry.primary"] },
                new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "object_id", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "open_time", Type = MetadataV2FieldType.Time },
                new MetadataV2Field { Name = "created_at", Type = MetadataV2FieldType.DateTime },
                new MetadataV2Field { Name = "amount", Type = MetadataV2FieldType.Decimal }
            ]
        };
}
