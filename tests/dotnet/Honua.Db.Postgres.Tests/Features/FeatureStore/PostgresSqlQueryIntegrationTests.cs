// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[Collection("Database")]
public sealed class PostgresSqlQueryIntegrationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private static readonly ObjectPool<Dictionary<string, object?>> DictionaryPool =
        new DefaultObjectPoolProvider().Create(
            new Honua.Core.Features.Infrastructure.ServiceRegistration.DictionaryPooledObjectPolicy());

    private readonly PostgresFixture _fixture = fixture;
    private string _schema = null!;

    public async Task InitializeAsync()
    {
        _schema = await _fixture.CreateIsolatedSchemaAsync(nameof(PostgresSqlQueryIntegrationTests));
        await _fixture.ExecuteAsync($"""
            CREATE TABLE {_schema}.cities (
                id integer PRIMARY KEY,
                name text NOT NULL,
                region text NOT NULL,
                population integer NOT NULL,
                secret_note text NOT NULL,
                geom geometry(Point, 4326) NOT NULL
            );

            INSERT INTO {_schema}.cities (id, name, region, population, secret_note, geom) VALUES
                (1, 'Honolulu', 'oahu', 350000, 'classified-1', ST_SetSRID(ST_MakePoint(-157.8583, 21.3069), 4326)),
                (2, 'Kailua', 'oahu', 40000, 'classified-2', ST_SetSRID(ST_MakePoint(-157.7394, 21.4022), 4326)),
                (3, 'Kahului', 'maui', 28000, 'classified-3', ST_SetSRID(ST_MakePoint(-156.4700, 20.8893), 4326)),
                (4, 'Hilo', 'hawaii', 45000, 'classified-4', ST_SetSRID(ST_MakePoint(-155.0900, 19.7297), 4326));

            CREATE TABLE {_schema}.audit_writes (written_at timestamptz DEFAULT now());

            CREATE FUNCTION {_schema}.sneaky_write() RETURNS integer
            LANGUAGE plpgsql VOLATILE AS $$
            BEGIN
                INSERT INTO {_schema}.audit_writes VALUES (now());
                RETURN 1;
            END;
            $$;
            """);
    }

    public Task DisposeAsync() => _fixture.DropSchemaAsync(_schema);

    [IntegrationTest]
    public async Task QueryAsync_WithDefaultAndExplicitSqlParameters_FiltersRowsUsingBoundNpgsqlParameters()
    {
        var reader = CreateSqlQueryReader(new MetadataV2SqlQueryBinding
        {
            Sql = $"SELECT id, name, region, population, secret_note, geom FROM {_schema}.cities WHERE population >= %min_pop% AND (:region = 'all' OR region = :region)",
            Parameters =
            [
                new SqlQueryParameterDefinition { Name = "min_pop", DefaultValue = "35000", ValidationPattern = "[0-9]+", DataType = SqlQueryParameterType.Int },
                new SqlQueryParameterDefinition { Name = "region", DefaultValue = "all", ValidationPattern = "[a-z]+", DataType = SqlQueryParameterType.Text }
            ]
        });

        var defaults = await reader.QueryAsync(1, new FeatureQuery());
        defaults.TotalCount.Should().Be(3);
        defaults.Items.Select(static f => f.Id).Should().BeEquivalentTo([1L, 2L, 4L]);

        var oahuOnly = await reader.QueryAsync(1, new FeatureQuery
        {
            SqlQueryParameters = SqlQueryParameterValues.FromDictionary(new Dictionary<string, string>
            {
                ["min_pop"] = "100000",
                ["region"] = "oahu"
            })
        });
        oahuOnly.TotalCount.Should().Be(1);
        oahuOnly.Items.Should().ContainSingle().Which.Attributes["name"].Should().Be("Honolulu");

        var count = await reader.CountAsync(1, new FeatureQuery
        {
            SqlQueryParameters = SqlQueryParameterValues.FromDictionary(new Dictionary<string, string> { ["min_pop"] = "20000", ["region"] = "maui" })
        });
        count.Should().Be(1);

        var extent = await reader.GetExtentAsync(1, new FeatureQuery
        {
            SqlQueryParameters = SqlQueryParameterValues.FromDictionary(new Dictionary<string, string> { ["min_pop"] = "100000", ["region"] = "oahu" })
        });
        extent.Should().NotBeNull();
        extent!.Value.MinX.Should().BeApproximately(-157.8583, 0.001);
    }

    [IntegrationTest]
    public async Task QueryAsync_SqlInjectionPayloadInBoundTextParameter_CannotEscapeParameterBoundary()
    {
        var reader = CreateSqlQueryReader(new MetadataV2SqlQueryBinding
        {
            Sql = $"SELECT id, name, region, population, secret_note, geom FROM {_schema}.cities WHERE name = :city_name",
            Parameters =
            [
                new SqlQueryParameterDefinition { Name = "city_name", DefaultValue = "Honolulu", DataType = SqlQueryParameterType.Text }
            ]
        });

        var injection = SqlQueryParameterValues.FromDictionary(new Dictionary<string, string>
        {
            ["city_name"] = "Honolulu' OR '1'='1'; DROP TABLE " + _schema + ".cities; --"
        });

        var result = await reader.QueryAsync(1, new FeatureQuery { SqlQueryParameters = injection });

        result.TotalCount.Should().Be(0);
        result.Items.Should().BeEmpty();

        var intact = await reader.QueryAsync(1, new FeatureQuery());
        intact.TotalCount.Should().Be(1);
    }

    [IntegrationTest]
    public async Task QueryAsync_VolatileFunctionAttemptingWrite_IsBlockedByReadOnlyTransaction()
    {
        var reader = CreateSqlQueryReader(new MetadataV2SqlQueryBinding
        {
            Sql = $"SELECT id, name, region, population, secret_note, geom FROM {_schema}.cities WHERE id = {_schema}.sneaky_write()",
            Parameters = []
        });

        var action = async () => await reader.QueryAsync(1, new FeatureQuery());

        var ex = await action.Should().ThrowAsync<PostgresException>();
        ex.Which.SqlState.Should().Be(PostgresErrorCodes.ReadOnlySqlTransaction);

        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var countCmd = new NpgsqlCommand($"SELECT COUNT(*)::bigint FROM {_schema}.audit_writes", conn);
        var writes = (long)(await countCmd.ExecuteScalarAsync())!;
        writes.Should().Be(0);
    }

    [IntegrationTest]
    public async Task QueryAsync_OuterRlsPermanentFilterAndFieldMask_AlwaysApplyOverSqlQuerySubquery()
    {
        var reader = CreateSqlQueryReader(new MetadataV2SqlQueryBinding
        {
            Sql = $"SELECT id, name, region, population, secret_note, geom FROM {_schema}.cities WHERE population >= :min_pop",
            Parameters =
            [
                new SqlQueryParameterDefinition { Name = "min_pop", DefaultValue = "0", ValidationPattern = "[0-9]+", DataType = SqlQueryParameterType.Int }
            ]
        });

        var query = new FeatureQuery
        {
            SqlQueryParameters = SqlQueryParameterValues.FromDictionary(new Dictionary<string, string> { ["min_pop"] = "0" }),
            EnforcedSqlFilter = new SqlFragment("region = @p0", ["oahu"]),
            EnforcedMaskedFields = ImmutableArray.Create("secret_note"),
            OrderBy = ImmutableArray.Create(OrderByClause.Desc("population"))
        };

        var result = await reader.QueryAsync(1, query);

        result.TotalCount.Should().Be(2);
        result.Items.Select(static f => f.Attributes["name"]).Should().Equal("Honolulu", "Kailua");
        result.Items.Should().AllSatisfy(feature => feature.Attributes.Should().NotContainKey("secret_note"));
    }

    [IntegrationTest]
    public async Task CaptureSnapshotTokenAsync_SqlQueryBinding_ReturnsStableDigestWithoutPhysicalTable()
    {
        var reader = CreateSqlQueryReader(new MetadataV2SqlQueryBinding
        {
            Sql = $"SELECT id, name, region, population, secret_note, geom FROM {_schema}.cities WHERE population >= :min_pop",
            Parameters = [new SqlQueryParameterDefinition { Name = "min_pop", DefaultValue = "30000", DataType = SqlQueryParameterType.Int }]
        });

        var token = await reader.CaptureSnapshotTokenAsync();

        token.Should().StartWith("pg-sqlq:3:");
    }

    [IntegrationTest]
    public async Task IntrospectAsync_ValidAndInvalidSqlQueries_ValidatesSchemaIntegerKeyAndReadOnlyEnforcement()
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        var valid = await PostgreSqlSqlQueryIntrospectionService.IntrospectAsync(
            connection,
            new SqlQueryIntrospectionRequest(
                new MetadataV2SqlQueryBinding
                {
                    Sql = $"SELECT id, name, population, geom FROM {_schema}.cities WHERE population >= :min_pop",
                    Parameters = [new SqlQueryParameterDefinition { Name = "min_pop", DefaultValue = "1000", DataType = SqlQueryParameterType.Int }]
                },
                RequestedPrimaryKey: "id",
                RequestedGeometryColumn: "geom"));

        valid.PrimaryKeyColumn.Name.Should().Be("id");
        valid.GeometryColumn.Should().NotBeNull();
        valid.GeometryColumn!.Name.Should().Be("geom");
        valid.Columns.Select(static c => c.Name).Should().Equal("id", "name", "population", "geom");

        var textKeyAction = async () => await PostgreSqlSqlQueryIntrospectionService.IntrospectAsync(
            connection,
            new SqlQueryIntrospectionRequest(
                new MetadataV2SqlQueryBinding { Sql = $"SELECT name, geom FROM {_schema}.cities" },
                RequestedPrimaryKey: "name"));
        await textKeyAction.Should().ThrowAsync<LayerPublishingException>()
            .WithMessage("*integer*");

        var mutatingAction = async () => await PostgreSqlSqlQueryIntrospectionService.IntrospectAsync(
            connection,
            new SqlQueryIntrospectionRequest(
                new MetadataV2SqlQueryBinding { Sql = $"SELECT id, {_schema}.sneaky_write() AS w FROM {_schema}.cities" },
                RequestedPrimaryKey: "id"));
        await mutatingAction.Should().ThrowAsync<LayerPublishingException>();

        await using var countCmd = new NpgsqlCommand($"SELECT COUNT(*)::bigint FROM {_schema}.audit_writes", connection);
        ((long)(await countCmd.ExecuteScalarAsync())!).Should().Be(0);
    }

    [IntegrationTest]
    public async Task PublishLayerAsync_SqlQueryUnderTenantContextWithoutPlatformAdmin_IsRefused()
    {
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns("tenant-a");
        var publisher = new PostgreSqlLayerPublishingService(
            Substitute.For<Honua.Core.Features.Admin.Abstractions.ITableDiscoveryService>(),
            Substitute.For<Honua.Core.Features.Metadata.Abstractions.IMetadataV2GraphStore>(),
            NullLogger<PostgreSqlLayerPublishingService>.Instance,
            tenantContext: tenantContext);

        var request = CreateSqlQueryPublishRequest();
        var tenantAction = async () => await publisher.PublishLayerAsync(_fixture.ConnectionString, request);
        await tenantAction.Should().ThrowAsync<UnauthorizedAccessException>();

        var editableRequest = new LayerPublishRequest
        {
            Schema = "sql_query",
            Table = "cities_query",
            LayerName = "Cities Query",
            CreateEditableCopy = true,
            PlatformAdminAuthorizedForSqlQuery = true,
            SqlQuery = request.SqlQuery
        };
        var editableAction = async () => await publisher.PublishLayerAsync(_fixture.ConnectionString, editableRequest);
        await editableAction.Should().ThrowAsync<LayerPublishingException>().WithMessage("*read-only*");
    }

    private LayerPublishRequest CreateSqlQueryPublishRequest()
        => new()
        {
            Schema = "sql_query",
            Table = "cities_query",
            LayerName = "Cities Query",
            PrimaryKey = "id",
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            SqlQuery = new MetadataV2SqlQueryBinding
            {
                Sql = $"SELECT id, name, geom FROM {_schema}.cities WHERE population >= :min_pop",
                Parameters = [new SqlQueryParameterDefinition { Name = "min_pop", DefaultValue = "0", DataType = SqlQueryParameterType.Int }]
            }
        };

    private PostgresStorageMappedFeatureReader CreateSqlQueryReader(MetadataV2SqlQueryBinding sqlQuery)
    {
        var resource = CreateCitiesResource();
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "bind-cities-sqlq", Name = "bind-cities-sqlq" },
            ResourceId = resource.Metadata.Id,
            StorageType = MetadataV2StorageType.SqlQuery,
            StorageLayerId = 1,
            SqlQuery = sqlQuery
        };

        var mapping = FeatureStorageMapping.FromMetadata(resource, binding);
        return new PostgresStorageMappedFeatureReader(
            new FixtureConnectionProvider(_fixture.ConnectionString),
            DictionaryPool,
            resource,
            mapping,
            connection: null,
            connectionEncryptionService: null,
            readSecurity: new LayerReadSecurityResolver(null, null, null, null));
    }

    private static MetadataV2Object CreateCitiesResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-cities-sqlq", Name = "cities_sqlq" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "geom"
            },
            SchemaFields =
            [
                new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "region", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "population", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "secret_note", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "geom", Type = MetadataV2FieldType.Geometry }
            ]
        };

    private sealed class FixtureConnectionProvider(string connectionString) : IPrimaryDatabaseConnectionProvider
    {
        public string GetConnectionString() => connectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        {
            var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }

        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var connection = (NpgsqlConnection)await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var transaction = await connection.BeginTransactionAsync(isolationLevel, cancellationToken).ConfigureAwait(false);
            return (connection, transaction);
        }

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
            => operation();
    }
}
