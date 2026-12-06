// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Metadata;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database.CoreFeatureStore")]
[Protocol(TestProtocols.Admin)]
public sealed class ServerOwnedTableGuardTests : IAsyncLifetime
{
    private DefaultInstallDatabase _database = null!;

    public async Task InitializeAsync()
        => _database = await DefaultInstallDatabase.CreateAsync(nameof(ServerOwnedTableGuardTests));

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.TableDiscovery)]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task DiscoverPostGisTablesAsync_DefaultInstall_DoesNotListServerFeaturesTable()
    {
        var discovery = CreateDiscovery();

        var listed = await discovery.DiscoverPostGisTablesAsync(_database.ConnectionString);
        var lookup = await discovery.DiscoverPostGisTableAsync(_database.ConnectionString, "public", "features");

        listed.Select(table => $"{table.Schema}.{table.Table}").Should().NotContain("public.features");
        lookup.Should().BeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishLayerAsync_DefaultInstall_RefusesServerFeaturesTableAsSource()
    {
        var publisher = CreatePublisher(CreateDiscovery());

        var publish = () => publisher.PublishLayerAsync(_database.ConnectionString, new LayerPublishRequest
        {
            Schema = "public",
            Table = "features",
            LayerName = "Everything",
            ServiceName = "open_data",
            PrimaryKey = "objectid",
            GeometryColumn = "geometry",
            GeometryType = "Point",
            Srid = 4326,
            StorageMode = LayerStorageMode.Source,
            Enabled = true,
            AllowEmptyTable = true
        });

        var refusal = await publish.Should().ThrowAsync<LayerPublishingException>();
        refusal.Which.ErrorKind.Should().Be(LayerPublishingErrorKind.Validation);
        refusal.Which.Message.Should().Be("'public.features' is a server-owned table and cannot be published as a source.");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task CountSourceRowsAsync_DefaultInstall_RefusesServerFeaturesTableBeforeAdmission()
    {
        var publisher = CreatePublisher(CreateDiscovery());

        var count = () => publisher.CountSourceRowsAsync(_database.ConnectionString, "public", "features");

        var refusal = await count.Should().ThrowAsync<LayerPublishingException>();
        refusal.Which.ErrorKind.Should().Be(LayerPublishingErrorKind.Validation);
    }

    [IntegrationTest]
    [Operation(Operations.Validation)]
    [Endpoint("POST /api/v1/admin/connections/{id}/tables/validate")]
    public async Task ValidateTableForPublishAsync_DefaultInstall_RefusesServerFeaturesTable()
    {
        var publisher = CreatePublisher(CreateDiscovery());

        var validate = () => publisher.ValidateTableForPublishAsync(_database.ConnectionString, new TablePublishValidationRequest
        {
            Schema = "public",
            Table = "features",
            ServiceName = "open_data",
            GeometryColumn = "geometry",
            AllowEmptyTable = true
        });

        var refusal = await validate.Should().ThrowAsync<LayerPublishingException>();
        refusal.Which.ErrorKind.Should().Be(LayerPublishingErrorKind.Validation);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishLayerAsync_CustomerTableNamedFeatures_IsListedAndPublishes()
    {
        await _database.ExecuteAsync("""
            CREATE TABLE honua_data.features (id integer PRIMARY KEY, name text, geom geometry(Point,4326));
            INSERT INTO honua_data.features VALUES (1, 'kept', ST_SetSRID(ST_MakePoint(-157.85, 21.30), 4326));
            """);
        var discovery = CreateDiscovery();
        var publisher = CreatePublisher(discovery);

        var listed = await discovery.DiscoverPostGisTablesAsync(_database.ConnectionString);
        var layer = await publisher.PublishLayerAsync(_database.ConnectionString, new LayerPublishRequest
        {
            Schema = "honua_data",
            Table = "features",
            LayerName = "Customer features",
            ServiceName = "customer",
            PrimaryKey = "id",
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            StorageMode = LayerStorageMode.Source,
            Enabled = true
        });

        listed.Select(table => $"{table.Schema}.{table.Table}").Should().Contain("honua_data.features");
        layer.Schema.Should().Be("honua_data");
        layer.Table.Should().Be("features");
    }

    [IntegrationTest]
    [Operation(Operations.TableDiscovery)]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task DiscoverPostGisTablesAsync_RoutingTopologyTables_AreHiddenAndRefusedButCustomerWaysIsListed()
    {
        await _database.ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS public.ways (gid bigint PRIMARY KEY, the_geom geometry(LineString,4326));
            CREATE TABLE IF NOT EXISTS public.ways_vertices_pgr (id bigint PRIMARY KEY, the_geom geometry(Point,4326));
            CREATE TABLE honua_data.ways (id integer PRIMARY KEY, geom geometry(LineString,4326));
            """);
        var discovery = CreateDiscovery();

        var listed = (await discovery.DiscoverPostGisTablesAsync(_database.ConnectionString))
            .Select(table => $"{table.Schema}.{table.Table}").ToList();
        var lookup = await discovery.DiscoverPostGisTableAsync(_database.ConnectionString, "public", "ways");
        var count = () => CreatePublisher(discovery).CountSourceRowsAsync(_database.ConnectionString, "public", "ways_vertices_pgr");

        listed.Should().NotContain(new[] { "public.ways", "public.ways_vertices_pgr" }).And.Contain("honua_data.ways");
        lookup.Should().BeNull();
        (await count.Should().ThrowAsync<LayerPublishingException>()).Which.Message
            .Should().Be("'public.ways_vertices_pgr' is a server-owned table and cannot be published as a source.");
    }

    [IntegrationTest]
    [Operation(Operations.TableDiscovery)]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task DiscoverPostGisTablesAsync_ExtensionMemberTable_IsHiddenWhateverItsName()
    {
        await _database.ExecuteAsync("""
            CREATE TABLE honua_data.parcels_cache (id integer PRIMARY KEY, geom geometry(Point,4326));
            ALTER EXTENSION postgis ADD TABLE honua_data.parcels_cache;
            """);
        var discovery = CreateDiscovery();

        var listed = await discovery.DiscoverPostGisTablesAsync(_database.ConnectionString);
        var lookup = await discovery.DiscoverPostGisTableAsync(_database.ConnectionString, "honua_data", "parcels_cache");

        listed.Select(table => $"{table.Schema}.{table.Table}").Should().NotContain("honua_data.parcels_cache");
        lookup.Should().BeNull();
    }

    private PostgreSqlTableDiscoveryService CreateDiscovery()
        => new(
            NullLogger<PostgreSqlTableDiscoveryService>.Instance,
            new PostgreSqlTableDiscoveryOptions(SchemaConfiguration: _database.SchemaConfiguration)
            {
                ServerFeatureTable = new ServerFeatureTable(_database.ServerConnections, metadataSchema: null)
            });

    private PostgreSqlLayerPublishingService CreatePublisher(PostgreSqlTableDiscoveryService discovery)
    {
        var connections = _database.ServerConnections;
        var graphStore = new PostgresMetadataV2GraphStore(
            connections, "guard", FixtureBypassDatabaseSchemaGuard.Instance, schemaName: null);
        return new PostgreSqlLayerPublishingService(
            discovery,
            graphStore,
            NullLogger<PostgreSqlLayerPublishingService>.Instance,
            metadataSchema: null,
            featureStoreConnections: connections,
            schemaConfiguration: _database.SchemaConfiguration);
    }
}
