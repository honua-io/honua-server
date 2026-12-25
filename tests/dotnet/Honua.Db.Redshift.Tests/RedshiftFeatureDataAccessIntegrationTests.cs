// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Redshift.Features.FeatureStore;
using Honua.Db.Redshift.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Honua.Tests.ProviderUnitSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Testcontainers.PostgreSql;

namespace Honua.Db.Redshift.Tests;

[Trait("Category", "RedshiftStandIn")]
[Trait("Evidence", "PostGISWireCompatibility")]
public sealed class RedshiftFeatureDataAccessIntegrationTests : IAsyncLifetime
{
    private const string TestRedshiftEnvVar = "HONUA_TEST_REDSHIFT";

    private static readonly ParcelsLayerFixture StatisticsParcels = new(DataProviderNames.Redshift, "public.parcels")
    {
        ObjectIdField = "id",
        GeometryField = "geom",
        GeometryType = MetadataV2GeometryType.Point,
        AttributeFields =
        [
            new MetadataV2Field { Name = "type", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "area", Type = MetadataV2FieldType.Double }
        ],
        ConnectionName = "stand-in"
    };

    private PostgreSqlContainer _container = null!;
    private RedshiftFeatureDataAccess _dataAccess = null!;
    private RedshiftFeatureStore _store = null!;
    private RedshiftLayerMapping _mapping = null!;
    private DataConnection _standInConnection = null!;
    private static readonly string[] _attributes = ["name", "area", "type"];

    public async Task InitializeAsync()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(TestRedshiftEnvVar), "1", StringComparison.Ordinal))
        {
            return;
        }

        _container = new PostgreSqlBuilder()
            .WithImage(PostgresDefaultImage.Value)
            .WithDatabase("honua_test")
            .WithUsername("test")
            .WithPassword("test")
            .Build();
        await _container.StartAsync();

        var connectionString = _container.GetConnectionString();

        await using (var conn = new Npgsql.NpgsqlConnection(connectionString))
        {
            await conn.OpenAsync();
            await using (var ext = conn.CreateCommand())
            {
                ext.CommandText = "CREATE EXTENSION IF NOT EXISTS postgis";
                await ext.ExecuteNonQueryAsync();
            }

            await using (var create = conn.CreateCommand())
            {
                create.CommandText = """
                    CREATE TABLE parcels (
                        id BIGINT PRIMARY KEY,
                        geom geometry(Point, 4326) NOT NULL,
                        name VARCHAR(64),
                        area DOUBLE PRECISION,
                        type VARCHAR(32)
                    )
                    """;
                await create.ExecuteNonQueryAsync();
            }

            for (var i = 1; i <= 10; i++)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO parcels (id, geom, name, area, type)
                    VALUES (@id, ST_SetSRID(ST_MakePoint(@lon, @lat), 4326), @name, @area, @type)
                    """;
                cmd.Parameters.AddWithValue("id", i);
                cmd.Parameters.AddWithValue("lon", -122.0 + i * 0.01);
                cmd.Parameters.AddWithValue("lat", 37.0 + i * 0.01);
                cmd.Parameters.AddWithValue("name", $"Parcel {i}");
                cmd.Parameters.AddWithValue("area", i * 100.5);
                cmd.Parameters.AddWithValue("type", i % 2 == 0 ? "residential" : "commercial");
                await cmd.ExecuteNonQueryAsync();
            }
        }

        _standInConnection = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Name = StatisticsParcels.ConnectionName,
            Provider = DataProviderNames.Redshift,
            IsEncrypted = false,
            ConnectionString = connectionString
        };

        var options = Options.Create(new RedshiftOptions { ConnectionString = connectionString });
        var factory = new RedshiftConnectionFactory(options);
        _dataAccess = new RedshiftFeatureDataAccess(factory, options, NullLogger<RedshiftFeatureDataAccess>.Instance);
        _store = new RedshiftFeatureStore(_dataAccess, new LayerReadSecurityResolver(null, null, null, null));

        _mapping = new RedshiftLayerMapping
        {
            LayerId = 1,
            TableName = "parcels",
            GeometryColumn = "geom",
            PrimaryKeyColumn = "id",
            Srid = 4326,
            GeometryColumnType = RedshiftGeometryColumnType.Geometry
        };
    }

    public async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    [RequiredEnvironmentFact(TestRedshiftEnvVar, "1", skipReason: "stand-in-not-enabled:HONUA_TEST_REDSHIFT")]
    public async Task Count_Select_ObjectIds_Extent_RoundTripOverNpgsql()
    {
        var query = new FeatureQuery();

        var count = await _dataAccess.ExecuteCountAsync(
            _mapping, RedshiftFeatureQueryBuilder.BuildCountQuery(_mapping, query), dataConnection: null, CancellationToken.None);
        Assert.Equal(10, count);

        var features = await _dataAccess.ExecuteSelectAsync(
            _mapping, RedshiftFeatureQueryBuilder.BuildSelectQuery(_mapping, query, _attributes), _attributes,
            dataConnection: null, CancellationToken.None);
        Assert.Equal(10, features.Length);
        Assert.NotNull(features[0].Geometry);
        Assert.True(features[0].Attributes.ContainsKey("name"));

        var ids = await _dataAccess.ExecuteObjectIdsAsync(
            _mapping, RedshiftFeatureQueryBuilder.BuildObjectIdsQuery(_mapping, query), dataConnection: null, CancellationToken.None);
        Assert.Equal(10, ids.Length);

        var extent = await _dataAccess.ExecuteExtentAsync(
            _mapping, RedshiftFeatureQueryBuilder.BuildExtentQuery(_mapping, query), dataConnection: null, CancellationToken.None);
        Assert.NotNull(extent);
        var extentValue = extent!.Value;
        Assert.Equal(4326, extentValue.SpatialReference);
        Assert.True(extentValue.MinX < extentValue.MaxX);
        Assert.True(extentValue.MinY < extentValue.MaxY);
    }

    [RequiredEnvironmentFact(TestRedshiftEnvVar, "1", skipReason: "stand-in-not-enabled:HONUA_TEST_REDSHIFT")]
    public async Task Select_WithWhereFilter_ReturnsSubset()
    {
        var query = new FeatureQuery { Where = "type = 'commercial'" };

        var count = await _dataAccess.ExecuteCountAsync(
            _mapping, RedshiftFeatureQueryBuilder.BuildCountQuery(_mapping, query), dataConnection: null, CancellationToken.None);

        Assert.True(count is > 0 and < 10);
    }

    [RequiredEnvironmentFact(TestRedshiftEnvVar, "1", skipReason: "stand-in-not-enabled:HONUA_TEST_REDSHIFT")]
    public async Task QueryStatistics_HavingOrderByLimitAndOffset_ReturnsThePagedGroup()
    {
        if (_store is null || _container is null)
        {
            throw new InvalidOperationException(
                "Redshift stand-in did not start. This test must execute the statistics query, not pass without a database.");
        }

        // A bound layer reads only through its own connection; the store never falls back to the default one.
        var reader = _store.CreateReaderForBinding(StatisticsParcels.CreateBinding(_store, _standInConnection));
        var grouped = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "id",
                    OutStatisticFieldName = "n"
                },
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Sum,
                    OnStatisticField = "area",
                    OutStatisticFieldName = "area_sum"
                }),
            GroupByFields = ImmutableArray.Create("type")
        };

        var havingRows = await reader.QueryStatisticsAsync(1, grouped with
        {
            Having = ImmutableArray.Create(new HavingCondition
            {
                StatisticType = StatisticType.Sum,
                OnStatisticField = "area",
                Operator = HavingComparisonOperator.GreaterThan,
                Value = 2600
            })
        });

        // Odds are commercial (sum 2512.5); evens are residential (sum 3015). The threshold
        // keeps only residential. Two rows would mean HAVING never reached the database.
        Assert.Single(havingRows);
        Assert.Equal("residential", havingRows[0]["type"]);
        Assert.Equal(5L, Convert.ToInt64(havingRows[0]["n"], CultureInfo.InvariantCulture));
        Assert.Equal(3015d, Convert.ToDouble(havingRows[0]["area_sum"], CultureInfo.InvariantCulture));

        var pagedRows = await reader.QueryStatisticsAsync(1, grouped with
        {
            OrderBy = ImmutableArray.Create(new OrderByClause("type", ascending: true)),
            Limit = 1,
            Offset = 1
        });

        // type ASC is commercial then residential. OFFSET 1 LIMIT 1 is the second group.
        Assert.Single(pagedRows);
        Assert.Equal("residential", pagedRows[0]["type"]);
        Assert.Equal(5L, Convert.ToInt64(pagedRows[0]["n"], CultureInfo.InvariantCulture));
    }
}

[Trait("Category", "RedshiftLive")]
[Trait("Evidence", "RealWarehouse")]
public sealed class RedshiftLiveIntegrationTests
{
    internal const string ConnectionEnvVar = "HONUA_REDSHIFT_TEST_CONNECTION";

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_REDSHIFT_TEST_CONNECTION")]
    public async Task SpatialRoundTrip_ExecutesOnAmazonRedshift()
    {
        var connectionString = Environment.GetEnvironmentVariable(ConnectionEnvVar)!;
        await using var connection = new Npgsql.NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        await using var versionCommand = connection.CreateCommand();
        versionCommand.CommandText = "SELECT version()";
        var version = Assert.IsType<string>(await versionCommand.ExecuteScalarAsync());
        Assert.Contains("Redshift", version, StringComparison.OrdinalIgnoreCase);

        await using var spatialCommand = connection.CreateCommand();
        spatialCommand.CommandText = "SELECT ST_AsText(ST_GeomFromText('POINT(-122.335167 47.608013)', 4326))";
        var roundTrip = Assert.IsType<string>(await spatialCommand.ExecuteScalarAsync());
        Assert.Contains("POINT", roundTrip, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("-122.335167", roundTrip, StringComparison.Ordinal);
        Assert.Contains("47.608013", roundTrip, StringComparison.Ordinal);
    }
}
