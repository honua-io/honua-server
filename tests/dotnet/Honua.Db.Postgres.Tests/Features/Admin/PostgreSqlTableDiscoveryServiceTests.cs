// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Admin;

[Collection("Database")]
public sealed class PostgreSqlTableDiscoveryServiceTests
{
    private readonly PostgresFixture _fixture;

    public PostgreSqlTableDiscoveryServiceTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task DiscoverPostGisTablesAsync_InvalidCredentials_ThrowsServiceUnavailable()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Username = "missing_discovery_user",
            Password = "do-not-disclose",
            Pooling = false
        }.ConnectionString;
        var service = new PostgreSqlTableDiscoveryService(NullLogger<PostgreSqlTableDiscoveryService>.Instance);

        var discover = () => service.DiscoverPostGisTablesAsync(connectionString);

        var failure = await discover.Should().ThrowAsync<ServiceUnavailableException>();
        failure.Which.Message.Should().NotContain("do-not-disclose").And.NotContain("missing_discovery_user");
        failure.Which.InnerException.Should().BeAssignableTo<NpgsqlException>();
    }

    [Fact]
    public async Task DiscoverNonSpatialTableAsync_PreservesExclusionsAndUnwrapsProviderConnection()
    {
        var schema = await _fixture.CreateIsolatedSchemaAsync("table_discovery");
        try
        {
            var inner = await _fixture.DataSource.OpenConnectionAsync();
            await using var connection = new SemaphoreReleasingConnection(inner, static () => { });
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = $"""
                    CREATE TABLE "{schema}".attributes (id integer PRIMARY KEY, name text);
                    CREATE TABLE "{schema}".__honua_wfs_stage_attributes (id integer PRIMARY KEY);
                    """;
                await command.ExecuteNonQueryAsync();
            }
            var service = new PostgreSqlTableDiscoveryService(NullLogger<PostgreSqlTableDiscoveryService>.Instance,
                schemaConfiguration: new PostgresSchemaConfiguration("honua", schema, [schema, "public"]));
            var table = await service.DiscoverNonSpatialTableAsync(connection, schema, "attributes");
            table.Should().NotBeNull();
            table!.GeometryColumn.Should().BeNull();
            table.Columns.Should().Contain(column => column.Name == "id" && column.IsPrimaryKey);
            (await service.DiscoverNonSpatialTableAsync(connection, schema, "__honua_wfs_stage_attributes")).Should().BeNull();
            (await service.DiscoverNonSpatialTableAsync(connection, "pg_catalog", "pg_class")).Should().BeNull();
            (await service.DiscoverNonSpatialTableAsync(connection, "information_schema", "sql_features")).Should().BeNull();
            (await service.DiscoverNonSpatialTableAsync(connection, "honua", "layers")).Should().BeNull();

            var configured = new PostgreSqlTableDiscoveryService(
                NullLogger<PostgreSqlTableDiscoveryService>.Instance,
                schemaConfiguration: new PostgresSchemaConfiguration(schema, "public", ["public"]));
            (await configured.DiscoverNonSpatialTableAsync(connection, schema, "attributes")).Should().BeNull();
        }
        finally
        {
            await _fixture.DropSchemaAsync(schema);
        }
    }

    [Fact]
    public async Task DiscoverNonSpatialTableAsync_RoleReadsNoColumn_FindsNoTableUntilAColumnIsGranted()
    {
        var schema = await _fixture.CreateIsolatedSchemaAsync("table_privilege");
        var role = $"reader_{Guid.NewGuid():N}";
        try
        {
            await using var connection = await _fixture.DataSource.OpenConnectionAsync();
            await ExecuteAsync(connection, $"""
                CREATE TABLE "{schema}".attributes (id integer PRIMARY KEY, name text);
                CREATE ROLE {role};
                GRANT USAGE ON SCHEMA "{schema}" TO {role};
                """);
            var service = new PostgreSqlTableDiscoveryService(NullLogger<PostgreSqlTableDiscoveryService>.Instance,
                schemaConfiguration: new PostgresSchemaConfiguration("honua", schema, [schema, "public"]));

            await ExecuteAsync(connection, $"SET ROLE {role}");
            (await service.DiscoverNonSpatialTableAsync(connection, schema, "attributes")).Should().BeNull();

            await ExecuteAsync(connection, $"RESET ROLE; GRANT SELECT (id) ON \"{schema}\".attributes TO {role}; SET ROLE {role}");
            var table = await service.DiscoverNonSpatialTableAsync(connection, schema, "attributes");
            await ExecuteAsync(connection, "RESET ROLE");

            table!.Columns.Select(column => column.Name).Should().Equal("id");
        }
        finally
        {
            await _fixture.DropSchemaAsync(schema);
            await using var connection = await _fixture.DataSource.OpenConnectionAsync();
            await ExecuteAsync(connection, $"DROP ROLE IF EXISTS {role}");
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task DiscoverNonSpatialTableAsync_OnlyColumnMarkersIdentifyImportBookkeeping()
    {
        var schema = await _fixture.CreateIsolatedSchemaAsync("column_ownership");
        try
        {
            await using var connection = await _fixture.DataSource.OpenConnectionAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                CREATE TABLE "{schema}".attributes (id integer PRIMARY KEY, properties jsonb, created_at timestamptz);
                COMMENT ON TABLE "{schema}".attributes IS 'honua:import-owned:v1';
                """;
            await command.ExecuteNonQueryAsync();
            var service = new PostgreSqlTableDiscoveryService(NullLogger<PostgreSqlTableDiscoveryService>.Instance,
                schemaConfiguration: new PostgresSchemaConfiguration("honua", schema, [schema, "public"]));
            var businessTable = await service.DiscoverNonSpatialTableAsync(connection, schema, "attributes");
            businessTable!.Columns.Should().OnlyContain(column => !column.IsInternalImportColumn);
            command.CommandText = $"""
                COMMENT ON COLUMN "{schema}".attributes.properties IS 'honua:import-bookkeeping:v1';
                COMMENT ON COLUMN "{schema}".attributes.created_at IS 'honua:import-bookkeeping:v1';
                """;
            await command.ExecuteNonQueryAsync();
            var importTable = await service.DiscoverNonSpatialTableAsync(connection, schema, "attributes");
            importTable!.Columns.Where(column => column.IsInternalImportColumn).Select(column => column.Name)
                .Should().BeEquivalentTo("properties", "created_at");
        }
        finally
        {
            await _fixture.DropSchemaAsync(schema);
        }
    }

    [Fact]
    public async Task DiscoverTables_OnlyOperationalSchemasReachSpatialAndAttributeIntrospection()
    {
        var schema = await _fixture.CreateIsolatedSchemaAsync("schema_policy");
        try
        {
            await using var connection = await _fixture.DataSource.OpenConnectionAsync();
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = $"""
                    CREATE TABLE "{schema}".spatial (id integer PRIMARY KEY, geom geometry(Point, 4326));
                    CREATE TABLE "{schema}".attributes (id integer PRIMARY KEY, name text);
                    """;
                await command.ExecuteNonQueryAsync();
            }
            var restricted = new PostgreSqlTableDiscoveryService(NullLogger<PostgreSqlTableDiscoveryService>.Instance);
            (await restricted.DiscoverPostGisTableAsync(_fixture.ConnectionString, schema, "spatial")).Should().BeNull();
            (await restricted.DiscoverNonSpatialTableAsync(connection, schema, "attributes")).Should().BeNull();
            (await restricted.DiscoverPostGisTablesAsync(connection)).Should().NotContain(table => table.Schema == schema);

            var allowed = new PostgreSqlTableDiscoveryService(NullLogger<PostgreSqlTableDiscoveryService>.Instance,
                schemaConfiguration: new PostgresSchemaConfiguration("honua", schema, [schema, "public"]));
            (await allowed.DiscoverPostGisTableAsync(_fixture.ConnectionString, schema, "spatial")).Should().NotBeNull();
            (await allowed.DiscoverNonSpatialTableAsync(connection, schema, "attributes")).Should().NotBeNull();
            (await allowed.DiscoverPostGisTablesAsync(connection)).Should().Contain(table => table.Schema == schema && table.Table == "spatial");
        }
        finally
        {
            await _fixture.DropSchemaAsync(schema);
        }
    }

    [Fact]
    public async Task DiscoverPostGisTablesAsync_AcceptsSemaphoreReleasingConnectionWrapper()
    {
        // Regression — passing a provider-opened connection (wrapped in
        // SemaphoreReleasingConnection) through the public DbConnection
        // overload must not throw; the wrapper must be unwrapped transparently.
        var service = new PostgreSqlTableDiscoveryService(
            NullLogger<PostgreSqlTableDiscoveryService>.Instance);

        await using var unwrapped = await _fixture.DataSource.OpenConnectionAsync();
        var expected = await service.DiscoverPostGisTablesAsync(unwrapped, CancellationToken.None);

        var inner = await _fixture.DataSource.OpenConnectionAsync();
        await using var wrapped = new SemaphoreReleasingConnection(inner, static () => { });

        var tables = await service.DiscoverPostGisTablesAsync(wrapped, CancellationToken.None);

        tables.Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task DiscoverPostGisTablesAsync_ExcludesWfsOverwriteStagingTables()
    {
        var schemaName = await _fixture.CreateIsolatedSchemaAsync("wfs_stage_discovery");
        try
        {
            await using var connection = await _fixture.DataSource.OpenConnectionAsync();
            await using (var command = connection.CreateCommand())
            {
                command.CommandText =
                    $"CREATE TABLE \"{schemaName}\".\"__honua_wfs_stage_cities\" (geom geometry(Point, 4326)); " +
                    $"CREATE TABLE \"{schemaName}\".\"cities_control\" (geom geometry(Point, 4326))";
                await command.ExecuteNonQueryAsync();
            }

            var service = new PostgreSqlTableDiscoveryService(
                NullLogger<PostgreSqlTableDiscoveryService>.Instance,
                schemaConfiguration: new PostgresSchemaConfiguration(
                    PostgresSchemaConfiguration.DefaultMetadataSchema,
                    schemaName,
                    [schemaName]));

            var tables = await service.DiscoverPostGisTablesAsync(connection, CancellationToken.None);

            tables.Should().Contain(table => table.Schema == schemaName && table.Table == "cities_control");
            tables.Should().NotContain(table => table.Schema == schemaName && table.Table == "__honua_wfs_stage_cities");
        }
        finally
        {
            await _fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task DiscoverPostGisTables_GeographyAndGeometryColumns_DistinguishesIsGeography()
    {
        var schema = await _fixture.CreateIsolatedSchemaAsync("geog_discovery");
        try
        {
            await using var connection = await _fixture.DataSource.OpenConnectionAsync();
            await CreateGeographyDiscoveryTablesAsync(connection, schema);
            var service = new PostgreSqlTableDiscoveryService(
                NullLogger<PostgreSqlTableDiscoveryService>.Instance,
                schemaConfiguration: new PostgresSchemaConfiguration("honua", schema, [schema, "public"]));

            var allTables = await service.DiscoverPostGisTablesAsync(connection, CancellationToken.None);
            allTables.Single(table => table.Schema == schema && table.Table == "planar_sites").IsGeography.Should().BeFalse();
            allTables.Single(table => table.Schema == schema && table.Table == "geodesic_sites").IsGeography.Should().BeTrue();

            var planarLookup = await service.DiscoverPostGisTableAsync(
                connection, new PostGisTableLookup { Schema = schema, Table = "planar_sites" }, CancellationToken.None);
            planarLookup!.IsGeography.Should().BeFalse();

            var geodesicLookup = await service.DiscoverPostGisTableAsync(
                connection, new PostGisTableLookup { Schema = schema, Table = "geodesic_sites" }, CancellationToken.None);
            geodesicLookup!.IsGeography.Should().BeTrue();
            geodesicLookup.GeometryColumn.Should().Be("geog");

            var dualGeom = await service.DiscoverPostGisTableAsync(
                connection, new PostGisTableLookup { Schema = schema, Table = "dual_spatial_sites", GeometryColumn = "geom" }, CancellationToken.None);
            dualGeom!.IsGeography.Should().BeFalse();

            var dualGeog = await service.DiscoverPostGisTableAsync(
                connection, new PostGisTableLookup { Schema = schema, Table = "dual_spatial_sites", GeometryColumn = "geog" }, CancellationToken.None);
            dualGeog!.IsGeography.Should().BeTrue();
        }
        finally
        {
            await _fixture.DropSchemaAsync(schema);
        }
    }

    private static async Task CreateGeographyDiscoveryTablesAsync(NpgsqlConnection connection, string schema)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE "{schema}".planar_sites (id integer PRIMARY KEY, name text, geom geometry(Point, 4326));
            CREATE TABLE "{schema}".geodesic_sites (id integer PRIMARY KEY, name text, geog geography(Point, 4326));
            CREATE TABLE "{schema}".dual_spatial_sites (
                id integer PRIMARY KEY,
                geom geometry(Point, 4326),
                geog geography(Point, 4326)
            );
            """;
        await command.ExecuteNonQueryAsync();
    }
}
