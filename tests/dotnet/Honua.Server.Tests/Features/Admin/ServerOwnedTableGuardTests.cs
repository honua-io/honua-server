// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.Geoprocessing;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Metadata;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Npgsql;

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
        var lookup = await discovery.DiscoverPostGisTableAsync(_database.ConnectionString, "honua", "features");
        await using var connection = await _database.ServerDataSource.OpenConnectionAsync();
        await using var check = new NpgsqlCommand(
            "SELECT to_regclass('public.features') IS NULL, to_regclass('honua.features') IS NOT NULL",
            connection);
        await using var reader = await check.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetBoolean(0).Should().BeTrue("a default install must not create public.features");
        reader.GetBoolean(1).Should().BeTrue("a default install creates the managed feature store in honua.features");

        listed.Select(table => $"{table.Schema}.{table.Table}")
            .Should().NotContain("honua.features").And.NotContain("public.features");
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
            Schema = "honua",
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
        refusal.Which.Message.Should().Be("Table 'features' cannot be published: schema 'honua' is reserved for the database system or this server's metadata.");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task CountSourceRowsAsync_DefaultInstall_RefusesServerFeaturesTableBeforeAdmission()
    {
        var publisher = CreatePublisher(CreateDiscovery());

        var count = () => publisher.CountSourceRowsAsync(_database.ConnectionString, "honua", "features");

        var refusal = await count.Should().ThrowAsync<LayerPublishingException>();
        refusal.Which.ErrorKind.Should().Be(LayerPublishingErrorKind.Validation);
    }

    [IntegrationTest]
    [Operation(Operations.Validation)]
    [Endpoint("POST /api/v1/admin/connections/{id}/tables/validate")]
    public async Task ValidateTableForPublishAsync_DefaultInstall_RefusesServerFeaturesTable()
    {
        var publisher = CreatePublisher(CreateDiscovery());

        var validation = await publisher.ValidateTableForPublishAsync(_database.ConnectionString, new TablePublishValidationRequest
        {
            Schema = "honua",
            Table = "features",
            ServiceName = "open_data",
            GeometryColumn = "geometry",
            AllowEmptyTable = true
        });

        validation.IsValid.Should().BeFalse();
        validation.Checks.Should().Contain(check =>
            check.Severity == "error" &&
            check.Message.Contains("schema 'honua' is reserved", StringComparison.Ordinal));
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
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task DefaultInstall_WithPreExistingCustomerPublicFeatures_MigratesCleanlyAndPublishesCustomerTable()
    {
        await using var existingCustomerDb = await DefaultInstallDatabase.CreateAsync(
            nameof(DefaultInstall_WithPreExistingCustomerPublicFeatures_MigratesCleanlyAndPublishesCustomerTable),
            beforeMigrate: async connectionString =>
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    CREATE EXTENSION IF NOT EXISTS postgis;
                    CREATE TABLE public.features (
                        id integer PRIMARY KEY,
                        label text NOT NULL,
                        geom geometry(Point, 4326) NOT NULL
                    );
                    INSERT INTO public.features (id, label, geom)
                    VALUES (1, 'existing-customer-row', ST_SetSRID(ST_MakePoint(-157.85, 21.30), 4326));
                    """, connection);
                await command.ExecuteNonQueryAsync();
            });

        (await existingCustomerDb.CountAsync("public.features")).Should().Be(1);
        (await existingCustomerDb.CountAsync("honua.features")).Should().Be(0);

        var discovery = CreateDiscovery(existingCustomerDb);
        var publisher = CreatePublisher(existingCustomerDb, discovery);

        var listed = await discovery.DiscoverPostGisTablesAsync(existingCustomerDb.ConnectionString);
        listed.Select(table => $"{table.Schema}.{table.Table}")
            .Should().Contain("public.features").And.NotContain("honua.features");

        var layer = await publisher.PublishLayerAsync(existingCustomerDb.ConnectionString, new LayerPublishRequest
        {
            Schema = "public",
            Table = "features",
            LayerName = "Pre-existing public features",
            ServiceName = "customer_public",
            PrimaryKey = "id",
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            StorageMode = LayerStorageMode.Source,
            Enabled = true
        });

        layer.Schema.Should().Be("public");
        layer.Table.Should().Be("features");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    public async Task HonuaLayerSink_DefaultInstallServerFeaturesTable_RefusedAsInvalidInputAndUnchanged()
    {
        var before = await _database.CountAsync("honua.features");

        var result = await RunHonuaLayerSinkAsync("honua", "features", _database.ServerDataSource);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.IsRetryable.Should().BeFalse();
        result.ErrorMessage.Should().Contain("schema 'honua' is reserved for the server");
        (await _database.CountAsync("honua.features")).Should().Be(before);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    public async Task HonuaLayerSink_CustomerTableNamedFeatures_IsAppended()
    {
        await _database.ExecuteAsync(
            "CREATE TABLE honua_data.features (id bigserial PRIMARY KEY, geom geometry(Geometry, 4326), attributes jsonb NOT NULL);");

        var result = await RunHonuaLayerSinkAsync("honua_data", "features", _database.ServerDataSource);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        (await _database.CountAsync("honua_data.features")).Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    public async Task HonuaLayerSink_SingleConnectionPool_ChecksOwnershipWithoutWaitingOnItsOwnWriter()
    {
        await _database.ExecuteAsync(
            "CREATE TABLE honua_data.features (id bigserial PRIMARY KEY, geom geometry(Geometry, 4326), attributes jsonb NOT NULL);");
        await using var singleConnection = NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(_database.ConnectionString) { MaxPoolSize = 1, Timeout = 5 });

        var result = await RunHonuaLayerSinkAsync("honua_data", "features", singleConnection);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        (await _database.CountAsync("honua_data.features")).Should().Be(1);
    }

    private async Task<JobExecutionResult> RunHonuaLayerSinkAsync(string schema, string table, NpgsqlDataSource dataSource)
    {
        using var submitter = JobSecurityScope.Begin(new JobSecurityContext(
            PrincipalId: "sink-guard-test", TenantId: null, Claims: [new JobSecurityClaim(ClaimTypes.Role, "admin")]));
        var scopes = SinkScopeFactory(dataSource);
        var options = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        options.CurrentValue.Returns(new GeoprocessingExecutorOptions());
        var executor = new HonuaLayerSinkExecutor(
            options,
            NullLogger<HonuaLayerSinkExecutor>.Instance,
            new PostgresHonuaLayerSink(dataSource, scopes, _database.SchemaConfiguration),
            scopes);
        const string input = """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Point","coordinates":[-157.85,21.3]},"properties":{"name":"kept"}}]}""";
        return await executor.ExecuteAsync(
            SinkJob(new Dictionary<string, string>
            {
                ["schema"] = schema,
                ["layer"] = table,
                ["targetSrid"] = "4326",
                ["input"] = "data:application/geo+json;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(input)),
            }),
            Substitute.For<IJobExecutionContext>(),
            CancellationToken.None);
    }

    private static IServiceScopeFactory SinkScopeFactory(NpgsqlDataSource dataSource)
    {
        var catalog = Substitute.For<IMetadataV2GraphProvider>();
        catalog.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(
            new MetadataV2GraphSnapshot(new MetadataV2Graph { Revision = 1 }, "\"empty\"", DateTimeOffset.UnixEpoch));
        var services = new ServiceCollection();
        services.AddSingleton(catalog);
        services.AddScoped<IServerOwnedTableCheck>(_ => new ServerFeatureTable(new TestDatabaseConnectionProvider(dataSource), metadataSchema: null));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static ExecutionJobRecord SinkJob(Dictionary<string, string> stepInputs)
    {
        var parameters = new Dictionary<string, string>
        {
            ["protocolProcessId"] = "sink.honua-layer",
            [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = "sink.honua-layer"
        };
        foreach (var (key, value) in stepInputs)
        {
            parameters[ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0." + key] = value;
        }

        return new ExecutionJobRecord
        {
            OperationId = "sink-guard-operation",
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "geoprocessing:sink.honua-layer",
                Parameters = parameters
            }
        };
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

    private PostgreSqlTableDiscoveryService CreateDiscovery() => CreateDiscovery(_database);

    private static PostgreSqlTableDiscoveryService CreateDiscovery(DefaultInstallDatabase database)
        => new(
            NullLogger<PostgreSqlTableDiscoveryService>.Instance,
            new PostgreSqlTableDiscoveryOptions(SchemaConfiguration: database.SchemaConfiguration)
            {
                ServerFeatureTable = new ServerFeatureTable(database.ServerConnections, metadataSchema: null)
            });

    private PostgreSqlLayerPublishingService CreatePublisher(PostgreSqlTableDiscoveryService discovery)
        => CreatePublisher(_database, discovery);

    private static PostgreSqlLayerPublishingService CreatePublisher(
        DefaultInstallDatabase database,
        PostgreSqlTableDiscoveryService discovery)
    {
        var connections = database.ServerConnections;
        var graphStore = new PostgresMetadataV2GraphStore(
            connections, "guard", FixtureBypassDatabaseSchemaGuard.Instance, schemaName: null);
        return new PostgreSqlLayerPublishingService(
            discovery,
            graphStore,
            NullLogger<PostgreSqlLayerPublishingService>.Instance,
            metadataSchema: null,
            featureStoreConnections: connections,
            schemaConfiguration: database.SchemaConfiguration);
    }
}
