// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Db.MySql.Features.FeatureStore;
using Honua.Db.MySql.Features.FeatureStore.Services;
using Honua.Db.MySql.Features.Infrastructure;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;

namespace Honua.Db.MySql.Tests;

[Trait("Category", "MariaDb")]
public sealed class MariaDbFeatureStoreIntegrationTests : IClassFixture<MariaDbFeatureStoreFixture>
{
    private const string TestMariaDbEnvVar = "HONUA_TEST_MARIADB";
    private readonly MariaDbFeatureStoreFixture _fixture;

    public MariaDbFeatureStoreIntegrationTests(MariaDbFeatureStoreFixture fixture)
    {
        _fixture = fixture;
    }

    [RequiredEnvironmentFact(TestMariaDbEnvVar, "1", skipReason: "Set HONUA_TEST_MARIADB=1 to run MariaDB 10.6 Testcontainers integration tests.")]
    public async Task Query_Count_Extent_RoundTripAgainstMariaDb106()
    {
        var query = new FeatureQuery();

        var count = await _fixture.Store.CountAsync(MariaDbFeatureStoreFixture.LayerId, query);
        Assert.Equal(5, count);

        var result = await _fixture.Store.QueryAsync(MariaDbFeatureStoreFixture.LayerId, query);
        Assert.Equal(5, result.Items.Length);
        Assert.NotNull(result.Items[0].Geometry);
        Assert.True(result.Items[0].Attributes.ContainsKey("name"));

        var extent = await _fixture.Store.GetExtentAsync(MariaDbFeatureStoreFixture.LayerId, null);
        Assert.NotNull(extent);
        Assert.Equal(4326, extent!.Value.SpatialReference);
        Assert.Equal(-121.99, extent.Value.MinX, precision: 6);
        Assert.Equal(37.01, extent.Value.MinY, precision: 6);
        Assert.Equal(-121.95, extent.Value.MaxX, precision: 6);
        Assert.Equal(37.05, extent.Value.MaxY, precision: 6);
    }

    [RequiredEnvironmentFact(TestMariaDbEnvVar, "1", skipReason: "Set HONUA_TEST_MARIADB=1 to run MariaDB 10.6 Testcontainers integration tests.")]
    public async Task SpatialFilter_Intersects_MatchesEnvelopeSubset()
    {
        var filter = SpatialFilter.Create(
            CreateBoxPolygonWkb(new BoxBounds { MinX = -121.985, MinY = 37.015, MaxX = -121.955, MaxY = 37.045 }),
            SpatialRelationship.Intersects,
            srid: 4326);

        var ids = await _fixture.Store.QueryObjectIdsAsync(
            MariaDbFeatureStoreFixture.LayerId,
            new FeatureQuery { SpatialFilter = filter });

        Assert.Equal([2L, 3L, 4L], ids.Order());
    }

    [RequiredEnvironmentFact(TestMariaDbEnvVar, "1", skipReason: "Set HONUA_TEST_MARIADB=1 to run MariaDB 10.6 Testcontainers integration tests.")]
    public async Task SpatialFilter_WithinDistance_UsesSphereFallback()
    {
        var originPointWkb = CreatePointWkb(-121.99, 37.01);
        var filter = SpatialFilter.CreateDistanceFilter(
            originPointWkb,
            distance: 2000,
            unit: DistanceUnit.Meters,
            withinDistance: true,
            srid: 4326);

        var ids = await _fixture.Store.QueryObjectIdsAsync(
            MariaDbFeatureStoreFixture.LayerId,
            new FeatureQuery { SpatialFilter = filter });

        Assert.Equal([1L, 2L], ids.Order());
    }

    [RequiredEnvironmentFact(TestMariaDbEnvVar, "1", skipReason: "Set HONUA_TEST_MARIADB=1 to run MariaDB 10.6 Testcontainers integration tests.")]
    public async Task GetAsync_KnownId_ReturnsFeatureWithLongLatOrder()
    {
        var feature = await _fixture.Store.GetAsync(MariaDbFeatureStoreFixture.LayerId, featureId: 1);

        Assert.NotNull(feature);
        Assert.Equal(1, feature!.Value.Id);
        Assert.NotNull(feature.Value.Geometry);
        var (x, y) = ReadPointWkb(feature.Value.Geometry!);
        Assert.Equal(-121.99, x, precision: 6);
        Assert.Equal(37.01, y, precision: 6);
    }

    [RequiredEnvironmentFact(TestMariaDbEnvVar, "1", skipReason: "Set HONUA_TEST_MARIADB=1 to run MariaDB 10.6 Testcontainers integration tests.")]
    public async Task StreamFeaturesAsync_PagesThroughAllRowsInOrder()
    {
        var seen = new List<long>();
        await foreach (var feature in _fixture.Store.StreamFeaturesAsync(
            MariaDbFeatureStoreFixture.LayerId,
            new FeatureQuery { OrderBy = [new OrderByClause("id", ascending: true)] }))
        {
            seen.Add(feature.Id);
        }

        Assert.Equal([1L, 2L, 3L, 4L, 5L], seen);
    }

    internal static byte[] CreatePointWkb(double x, double y)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)1);
        writer.Write(1u);
        writer.Write(x);
        writer.Write(y);
        return stream.ToArray();
    }

    private static (double X, double Y) ReadPointWkb(byte[] wkb)
    {
        using var stream = new MemoryStream(wkb);
        using var reader = new BinaryReader(stream);
        _ = reader.ReadByte();
        _ = reader.ReadUInt32();
        return (reader.ReadDouble(), reader.ReadDouble());
    }

    private readonly record struct BoxBounds
    {
        public required double MinX { get; init; }
        public required double MinY { get; init; }
        public required double MaxX { get; init; }
        public required double MaxY { get; init; }
    }

    private static byte[] CreateBoxPolygonWkb(BoxBounds box)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)1);
        writer.Write(3u);
        writer.Write(1u);
        writer.Write(5u);
        foreach (var (x, y) in new[]
                 {
                     (box.MinX, box.MinY),
                     (box.MaxX, box.MinY),
                     (box.MaxX, box.MaxY),
                     (box.MinX, box.MaxY),
                     (box.MinX, box.MinY)
                 })
        {
            writer.Write(x);
            writer.Write(y);
        }

        return stream.ToArray();
    }
}

public sealed class MariaDbFeatureStoreFixture : IAsyncLifetime
{
    public const int LayerId = 0;
    private const string TestMariaDbEnvVar = "HONUA_TEST_MARIADB";
    private const string DatabaseName = "honua_test";
    private const string Username = "test";
    private const string Password = "test";
    private const int MariaDbPort = 3306;

    private IContainer? _container;
    private MySqlDataSource? _dataSource;

    internal MySqlFeatureStore Store { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(TestMariaDbEnvVar), "1", StringComparison.Ordinal))
        {
            return;
        }

        _container = await StartContainerAsync().ConfigureAwait(false);
        _dataSource = CreateDataSource(_container);
        await SeedParcelsAsync(_dataSource).ConfigureAwait(false);
        Store = CreateStore(_dataSource);
    }

    private static async Task<IContainer> StartContainerAsync()
    {
        var container = new ContainerBuilder("mariadb:10.6")
            .WithPortBinding(MariaDbPort, assignRandomHostPort: true)
            .WithEnvironment("MARIADB_DATABASE", DatabaseName)
            .WithEnvironment("MARIADB_USER", Username)
            .WithEnvironment("MARIADB_PASSWORD", Password)
            .WithEnvironment("MARIADB_ROOT_PASSWORD", Password)
            .WithWaitStrategy(
                Wait.ForUnixContainer()
                    .UntilCommandIsCompleted("sh", "-c", $"mysqladmin ping -h 127.0.0.1 -u{Username} -p{Password} --silent"))
            .Build();
        await container.StartAsync().ConfigureAwait(false);
        return container;
    }

    private static MySqlDataSource CreateDataSource(IContainer container)
    {
        var connectionString = new MySqlConnectionStringBuilder
        {
            Server = container.Hostname,
            Port = container.GetMappedPublicPort(MariaDbPort),
            Database = DatabaseName,
            UserID = Username,
            Password = Password,
            SslMode = MySqlSslMode.None
        }.ConnectionString;

        return new MySqlDataSourceBuilder(connectionString).Build();
    }

    private static MySqlFeatureStore CreateStore(MySqlDataSource dataSource)
    {
        var mapping = new MySqlLayerMapping
        {
            LayerId = LayerId,
            TableName = "parcels",
            GeometryColumn = "geom",
            PrimaryKeyColumn = "id",
            Srid = 4326,
            AttributeColumns = ["name", "area", "type"],
            GeometryType = GeometryType.Point
        };
        var registry = new MySqlLayerMappingRegistry([mapping]);
        var queryBuilder = new MySqlFeatureQueryBuilder(registry, MySqlEngineFlavor.MariaDb);
        var connectionProvider = new MySqlConnectionProvider(dataSource);
        var dataAccess = new MySqlFeatureDataAccess(
            connectionProvider,
            registry,
            performanceMonitor: null,
            NullLogger<MySqlFeatureDataAccess>.Instance,
            MySqlEngineFlavor.MariaDb);
        return new MySqlFeatureStore(queryBuilder, dataAccess, new LayerReadSecurityResolver(null, null, null, null));
    }

    public async Task DisposeAsync()
    {
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync().ConfigureAwait(false);
        }

        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task SeedParcelsAsync(MySqlDataSource dataSource)
    {
        await using var conn = await dataSource.OpenConnectionAsync().ConfigureAwait(false);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE parcels (
                    id BIGINT PRIMARY KEY,
                    geom POINT NOT NULL,
                    name VARCHAR(64),
                    area DOUBLE,
                    type VARCHAR(32),
                    SPATIAL INDEX(geom)
                ) ENGINE=InnoDB
                """;
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        for (var i = 1; i <= 5; i++)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO parcels (id, geom, name, area, type)
                VALUES (@id, ST_GeomFromWKB(@wkb, 4326), @name, @area, @type)
                """;
            cmd.Parameters.AddWithValue("@id", i);
            cmd.Parameters.AddWithValue("@wkb", MariaDbFeatureStoreIntegrationTests.CreatePointWkb(-122.0 + (i * 0.01), 37.0 + (i * 0.01)));
            cmd.Parameters.AddWithValue("@name", $"Parcel {i}");
            cmd.Parameters.AddWithValue("@area", i * 100.5);
            cmd.Parameters.AddWithValue("@type", i % 2 == 0 ? "residential" : "commercial");
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
    }
}
