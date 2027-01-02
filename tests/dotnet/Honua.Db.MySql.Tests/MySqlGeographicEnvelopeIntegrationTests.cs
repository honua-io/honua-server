// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Db.MySql.Features.FeatureStore.Services;
using Honua.Db.MySql.Features.Infrastructure;
using Honua.Db.MySql.Queries.Filters;
using Honua.TestKit.Attributes;
using MySqlConnector;
using Testcontainers.MySql;

namespace Honua.Db.MySql.Tests;

[Trait("Category", "MySql")]
public sealed class MySqlGeographicEnvelopeIntegrationTests
{
    private const string TestMySqlEnvVar = "HONUA_TEST_MYSQL";
    private const int LayerId = 7;
    private const int NullableLayerId = 8;
    private const long InsideNearSouthEdgeId = 1;
    private const long NorthOfBoxId = 2;
    private const long InsideNearNorthEdgeId = 3;
    private const long NullGeometryId = 4;

    private const int SpreadLayerId = 9;
    private const long OnCentreMeridianId = 11;
    private const long CrossingCentreMeridianId = 12;
    private const long AwayFromCentreMeridianId = 13;
    private const long EastOfAntimeridianId = 14;
    private const long WestOfAntimeridianId = 15;

    private static readonly long[] TropicsIds = [OnCentreMeridianId, CrossingCentreMeridianId, AwayFromCentreMeridianId];
    private static readonly long[] AllSpreadIds = [.. TropicsIds, EastOfAntimeridianId, WestOfAntimeridianId];
    private static readonly BoundingBox WorldBox = BoundingBox.Create(-180, -90, 180, 90);
    private static readonly BoundingBox WideTropicsBox = BoundingBox.Create(-100, -20, 100, 20);

    private static readonly (double MinX, double MinY, double MaxX, double MaxY) WideBox = (-125, 25, -65, 50);

    [RequiredEnvironmentFact(TestMySqlEnvVar, "1", skipReason: "Set HONUA_TEST_MYSQL=1 to run MySQL Testcontainers integration tests.")]
    public async Task BuildObjectIdsQuery_WideGeographicEnvelope_MatchesTheRectangle()
    {
        await using var container = await StartMySqlAsync();

        await using var dataSource = new MySqlDataSourceBuilder(container.GetConnectionString()).Build();
        await using var connection = await dataSource.OpenConnectionAsync();
        await CreatePlacesAsync(connection);

        await AssertSpatialBuilderCasesAsync(connection);
        await AssertCql2EnvelopeCasesAsync(connection);
    }

    [RequiredEnvironmentFact(TestMySqlEnvVar, "1", skipReason: "Set HONUA_TEST_MYSQL=1 to run MySQL Testcontainers integration tests.")]
    public async Task BuildObjectIdsQuery_EnvelopeWiderThanHalfTheWorld_KeepsFeaturesOnTheCentreMeridian()
    {
        await using var container = await StartMySqlAsync();
        await using var dataSource = new MySqlDataSourceBuilder(container.GetConnectionString()).Build();
        await using var connection = await dataSource.OpenConnectionAsync();
        await CreateSpreadFeaturesAsync(connection);

        await AssertSpreadFeaturesAsync(connection, EnvelopeWkb.Polygon(WorldBox), AllSpreadIds);
        await AssertSpreadFeaturesAsync(connection, EnvelopeWkb.Polygon(WideTropicsBox), TropicsIds);
    }

    [RequiredEnvironmentFact(TestMySqlEnvVar, "1", skipReason: "Set HONUA_TEST_MYSQL=1 to run MySQL Testcontainers integration tests.")]
    public async Task BuildObjectIdsQuery_AntimeridianCrossingBox_MatchesBothSides()
    {
        await using var container = await StartMySqlAsync();
        await using var dataSource = new MySqlDataSourceBuilder(container.GetConnectionString()).Build();
        await using var connection = await dataSource.OpenConnectionAsync();
        await CreateSpreadFeaturesAsync(connection);

        var halves = EnvelopeWkb.MultiPolygon(BoundingBox.Create(170, -20, 180, 20), BoundingBox.Create(-180, -20, -170, 20));

        await AssertSpreadFeaturesAsync(connection, halves, [EastOfAntimeridianId, WestOfAntimeridianId]);
    }

    private static async Task<MySqlContainer> StartMySqlAsync()
    {
        var container = new MySqlBuilder()
            .WithImage("mysql:8.0.36")
            .WithDatabase("honua_test")
            .WithUsername("test")
            .WithPassword("test")
            .Build();
        await container.StartAsync();
        return container;
    }

    private static async Task AssertSpreadFeaturesAsync(MySqlConnection connection, byte[] boxWkb, long[] insideIds)
    {
        var outsideIds = AllSpreadIds.Except(insideIds);
        Assert.Equal(insideIds, await ReadSpreadIdsAsync(connection, BoxFilter(boxWkb, SpatialRelationship.Intersects)));
        Assert.Equal(insideIds, await ReadSpreadIdsAsync(connection, BoxFilter(boxWkb, SpatialRelationship.EnvelopeIntersects)));
        Assert.Equal(insideIds, await ReadSpreadIdsAsync(connection, BoxFilter(boxWkb, SpatialRelationship.Contains)));
        Assert.Equal(outsideIds, await ReadSpreadIdsAsync(connection, BoxFilter(boxWkb, SpatialRelationship.Disjoint)));
        Assert.Empty(await ReadSpreadIdsAsync(connection, BoxFilter(boxWkb, SpatialRelationship.Touches)));

        var column = new PropertyReference("geom");
        var box = new GeometryLiteral(boxWkb, 4326, "BBOX");
        Assert.Equal(insideIds, await ReadSpreadIdsAsync(connection, new SpatialPredicate(SpatialOperator.Intersects, column, box)));
        Assert.Equal(insideIds, await ReadSpreadIdsAsync(connection, new SpatialPredicate(SpatialOperator.Within, column, box)));
        Assert.Equal(insideIds, await ReadSpreadIdsAsync(connection, new SpatialPredicate(SpatialOperator.Contains, box, column)));
        Assert.Empty(await ReadSpreadIdsAsync(connection, new SpatialPredicate(SpatialOperator.Touches, column, box)));
    }

    private static Task<long[]> ReadSpreadIdsAsync(MySqlConnection connection, SpatialPredicate predicate)
        => ReadSpreadIdsAsync(connection, new FeatureQuery { SqlFilter = new MySqlSqlFilterTranslator().Translate(predicate, CreatePlacesResource()) });

    private static async Task<long[]> ReadSpreadIdsAsync(MySqlConnection connection, FeatureQuery query)
    {
        var ids = await ReadIdsAsync(connection, PlacesQueryBuilder().BuildObjectIdsQuery(SpreadLayerId, query));
        return [.. ids.Order()];
    }

    private static FeatureQuery BoxFilter(byte[] boxWkb, SpatialRelationship relationship)
    {
        var envelope = MySqlGeographicEnvelope.TryExtractAxisAlignedEnvelope(boxWkb);
        return new FeatureQuery
        {
            SpatialFilter = new SpatialFilter
            {
                Geometry = boxWkb,
                SpatialRelationship = relationship,
                Srid = 4326,
                IsSimpleEnvelope = envelope is not null,
                EnvelopeMinX = envelope?.MinX,
                EnvelopeMinY = envelope?.MinY,
                EnvelopeMaxX = envelope?.MaxX,
                EnvelopeMaxY = envelope?.MaxY,
                AntimeridianSplit = envelope is null
            }
        };
    }

    private static async Task CreateSpreadFeaturesAsync(MySqlConnection connection)
    {
        await ExecuteAsync(connection, "CREATE TABLE spread (id BIGINT PRIMARY KEY, geom GEOMETRY NOT NULL SRID 4326)");
        await ExecuteAsync(connection, $"""
            INSERT INTO spread VALUES
                ({OnCentreMeridianId}, ST_GeomFromText('POINT(0 10)', 4326, 'axis-order=long-lat')),
                ({CrossingCentreMeridianId}, ST_GeomFromText('POLYGON((-5 -5, 5 -5, 5 5, -5 5, -5 -5))', 4326, 'axis-order=long-lat')),
                ({AwayFromCentreMeridianId}, ST_GeomFromText('POINT(30 10)', 4326, 'axis-order=long-lat')),
                ({EastOfAntimeridianId}, ST_GeomFromText('POINT(-175 10)', 4326, 'axis-order=long-lat')),
                ({WestOfAntimeridianId}, ST_GeomFromText('POINT(175 10)', 4326, 'axis-order=long-lat'))
            """);
    }

    private static async Task AssertSpatialBuilderCasesAsync(MySqlConnection connection)
    {
        var builder = PlacesQueryBuilder();
        var intersectsIds = await ReadIdsAsync(connection, builder.BuildObjectIdsQuery(LayerId, EnvelopeQuery(WideBox, SpatialRelationship.Intersects)));
        Assert.Equal([InsideNearSouthEdgeId, InsideNearNorthEdgeId], intersectsIds.Order());

        var containsIds = await ReadIdsAsync(connection, builder.BuildObjectIdsQuery(LayerId, EnvelopeQuery(WideBox, SpatialRelationship.Contains)));
        Assert.Equal([InsideNearSouthEdgeId, InsideNearNorthEdgeId], containsIds.Order());

        var withNulls = EnvelopeQuery(WideBox, SpatialRelationship.Intersects) with { IncludeNullGeometry = true };
        var nullableIds = await ReadIdsAsync(connection, builder.BuildObjectIdsQuery(NullableLayerId, withNulls));
        Assert.Equal([InsideNearSouthEdgeId, InsideNearNorthEdgeId, NullGeometryId], nullableIds.Order());
    }

    private static async Task AssertCql2EnvelopeCasesAsync(MySqlConnection connection)
    {
        var builder = PlacesQueryBuilder();
        var translator = new MySqlSqlFilterTranslator();
        var resource = CreatePlacesResource();
        var wideCql2 = translator.Translate(
            new SpatialPredicate(SpatialOperator.Intersects, new PropertyReference("geom"), new GeometryLiteral(EnvelopePolygonWkb((-180, -90, 2.8125, 90)), 4326, "BBOX")),
            resource);
        var wideCql2Ids = await ReadIdsAsync(connection, builder.BuildObjectIdsQuery(LayerId, new FeatureQuery { SqlFilter = wideCql2 }));
        Assert.Equal([InsideNearSouthEdgeId, NorthOfBoxId, InsideNearNorthEdgeId], wideCql2Ids.Order());

        var worldCql2 = translator.Translate(
            new SpatialPredicate(SpatialOperator.Intersects, new PropertyReference("geom"), new GeometryLiteral(EnvelopePolygonWkb((-180, -90, 180, 90)), 4326, "BBOX")),
            resource);
        var worldCql2Ids = await ReadIdsAsync(connection, builder.BuildObjectIdsQuery(LayerId, new FeatureQuery { SqlFilter = worldCql2 }));
        Assert.Equal([InsideNearSouthEdgeId, NorthOfBoxId, InsideNearNorthEdgeId], worldCql2Ids.Order());
    }

    private static MetadataV2Object CreatePlacesResource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-places", Name = "places" },
        Type = MetadataV2ObjectType.FeatureDataset,
        Spatial = new MetadataV2ObjectSpatial
        {
            SpatialReference = new MetadataV2SpatialReference { Srid = 4326, Crs = "EPSG:4326", IsGeographic = true },
            GeometryType = MetadataV2GeometryType.Point,
            PrimaryGeometryField = "geom",
        },
        SchemaFields =
        [
            new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
            new MetadataV2Field { Name = "geom", Type = MetadataV2FieldType.Geometry, Nullable = false, SemanticRoles = ["geometry.primary"] },
        ],
    };

    private static async Task CreatePlacesAsync(MySqlConnection connection)
    {
        await ExecuteAsync(connection, "CREATE TABLE places (id BIGINT PRIMARY KEY, geom POINT NOT NULL SRID 4326)");
        await ExecuteAsync(connection, $"""
            INSERT INTO places VALUES
                ({InsideNearSouthEdgeId}, ST_SRID(POINT(-97.5, 25.9), 4326)),
                ({NorthOfBoxId}, ST_SRID(POINT(-97.5, 50.5), 4326)),
                ({InsideNearNorthEdgeId}, ST_SRID(POINT(-97.5, 49.5), 4326))
            """);
        await ExecuteAsync(connection, "CREATE TABLE nullable_places (id BIGINT PRIMARY KEY, geom POINT NULL SRID 4326)");
        await ExecuteAsync(connection, $"""
            INSERT INTO nullable_places VALUES
                ({InsideNearSouthEdgeId}, ST_SRID(POINT(-97.5, 25.9), 4326)),
                ({NorthOfBoxId}, ST_SRID(POINT(-97.5, 50.5), 4326)),
                ({InsideNearNorthEdgeId}, ST_SRID(POINT(-97.5, 49.5), 4326)),
                ({NullGeometryId}, NULL)
            """);
    }

    private static MySqlFeatureQueryBuilder PlacesQueryBuilder()
        => new(new MySqlLayerMappingRegistry(
        [
            new MySqlLayerMapping
            {
                LayerId = LayerId,
                TableName = "places",
                GeometryColumn = "geom",
                PrimaryKeyColumn = "id",
                Srid = 4326,
                AttributeColumns = [],
                GeometryType = GeometryType.Point
            },
            new MySqlLayerMapping
            {
                LayerId = NullableLayerId,
                TableName = "nullable_places",
                GeometryColumn = "geom",
                PrimaryKeyColumn = "id",
                Srid = 4326,
                AttributeColumns = [],
                GeometryType = GeometryType.Point
            },
            new MySqlLayerMapping
            {
                LayerId = SpreadLayerId,
                TableName = "spread",
                GeometryColumn = "geom",
                PrimaryKeyColumn = "id",
                Srid = 4326,
                AttributeColumns = [],
                GeometryType = GeometryType.Polygon
            }
        ]));

    private static FeatureQuery EnvelopeQuery((double MinX, double MinY, double MaxX, double MaxY) box, SpatialRelationship relationship)
        => new()
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: EnvelopePolygonWkb(box),
                spatialRelationship: relationship,
                srid: 4326,
                isSimpleEnvelope: true,
                envelopeMinX: box.MinX,
                envelopeMinY: box.MinY,
                envelopeMaxX: box.MaxX,
                envelopeMaxY: box.MaxY)
        };

    private static async Task<ImmutableArray<long>> ReadIdsAsync(MySqlConnection connection, ParameterizedQuery query)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = query.Sql;
        for (var i = 0; i < query.WhereParameters.Count; i++)
        {
            command.Parameters.AddWithValue($"@p{i}", query.WhereParameters[i]);
        }

        var ids = ImmutableArray.CreateBuilder<long>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids.ToImmutable();
    }

    private static async Task ExecuteAsync(MySqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static byte[] EnvelopePolygonWkb((double MinX, double MinY, double MaxX, double MaxY) box)
    {
        var (minX, minY, maxX, maxY) = box;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)1);
        writer.Write(3u);
        writer.Write(1u);
        writer.Write(5u);
        foreach (var (x, y) in new[] { (minX, minY), (maxX, minY), (maxX, maxY), (minX, maxY), (minX, minY) })
        {
            writer.Write(x);
            writer.Write(y);
        }

        return stream.ToArray();
    }
}
