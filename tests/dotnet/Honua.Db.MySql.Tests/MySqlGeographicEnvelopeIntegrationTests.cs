// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.MySql.Features.FeatureStore.Services;
using Honua.Db.MySql.Features.Infrastructure;
using Honua.TestKit.Attributes;
using MySqlConnector;
using Testcontainers.MySql;

namespace Honua.Db.MySql.Tests;

[Trait("Category", "MySql")]
public sealed class MySqlGeographicEnvelopeIntegrationTests
{
    private const string TestMySqlEnvVar = "HONUA_TEST_MYSQL";
    private const int LayerId = 7;
    private const long InsideNearSouthEdgeId = 1;
    private const long NorthOfBoxId = 2;
    private const long InsideNearNorthEdgeId = 3;

    [RequiredEnvironmentFact(TestMySqlEnvVar, "1", skipReason: "Set HONUA_TEST_MYSQL=1 to run MySQL Testcontainers integration tests.")]
    public async Task BuildObjectIdsQuery_WideGeographicEnvelope_MatchesTheRectangle()
    {
        await using var container = new MySqlBuilder()
            .WithImage("mysql:8.0.36")
            .WithDatabase("honua_test")
            .WithUsername("test")
            .WithPassword("test")
            .Build();
        await container.StartAsync();

        await using var dataSource = new MySqlDataSourceBuilder(container.GetConnectionString()).Build();
        await using var connection = await dataSource.OpenConnectionAsync();
        await ExecuteAsync(connection, "CREATE TABLE places (id BIGINT PRIMARY KEY, geom POINT NOT NULL SRID 4326)");
        await ExecuteAsync(connection, $"""
            INSERT INTO places VALUES
                ({InsideNearSouthEdgeId}, ST_SRID(POINT(-97.5, 25.9), 4326)),
                ({NorthOfBoxId}, ST_SRID(POINT(-97.5, 50.5), 4326)),
                ({InsideNearNorthEdgeId}, ST_SRID(POINT(-97.5, 49.5), 4326))
            """);

        var builder = new MySqlFeatureQueryBuilder(new MySqlLayerMappingRegistry([new MySqlLayerMapping
        {
            LayerId = LayerId,
            TableName = "places",
            GeometryColumn = "geom",
            PrimaryKeyColumn = "id",
            Srid = 4326,
            AttributeColumns = [],
            GeometryType = GeometryType.Point
        }]));
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: EnvelopePolygonWkb(-125, 25, -65, 50),
                spatialRelationship: SpatialRelationship.Intersects,
                srid: 4326,
                isSimpleEnvelope: true,
                envelopeMinX: -125,
                envelopeMinY: 25,
                envelopeMaxX: -65,
                envelopeMaxY: 50)
        };

        var ids = await ReadIdsAsync(connection, builder.BuildObjectIdsQuery(LayerId, query));

        Assert.Equal([InsideNearSouthEdgeId, InsideNearNorthEdgeId], ids.Order());
    }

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

    private static byte[] EnvelopePolygonWkb(double minX, double minY, double maxX, double maxY)
    {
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
