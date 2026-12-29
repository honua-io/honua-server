// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;
using Xunit;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Honua.Server.Tests.Seed;

[Collection("Database.CoreEndpoints")]
[Protocol(TestProtocols.Infrastructure)]
public sealed class ClientCompatSeedSequenceTests : IAsyncLifetime
{
    private readonly PostgresFixture _postgres = new();
    private string _connectionString = null!;
    private string _databaseName = null!;

    public async Task InitializeAsync()
    {
        await _postgres.InitializeAsync();
        _connectionString = await _postgres.CreateMigratedDatabaseAsync(nameof(ClientCompatSeedSequenceTests));
        _databaseName = new NpgsqlConnectionStringBuilder(_connectionString).Database!;
    }

    public async Task DisposeAsync()
    {
        await _postgres.DropDatabaseAsync(_databaseName);
        await _postgres.DisposeAsync();
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public void PostgresFixture_WithExternalConnectionString_DoesNotStartTestcontainer()
    {
        PostgresFixture.ShouldStartContainer("Host=sidecar;Database=honua_test;Username=test;Password=test")
            .Should().BeFalse("CI exports a live sidecar connection string that must be reused, not shadowed by a redundant container");
        PostgresFixture.ShouldStartContainer(null).Should().BeTrue("no sidecar is available, so a local Testcontainer must still start");
        PostgresFixture.ShouldStartContainer("   ").Should().BeTrue("a blank connection string must not be treated as a usable sidecar");
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task McpSeedSequence_WithBaseSeed_PreservesBindingsAndPublishesPolygonOnRepeat()
    {
        await using var dataSource = NpgsqlDataSource.Create(_connectionString);
        for (var iteration = 0; iteration < 2; iteration++)
        {
            await ExecuteSqlFileAsync(dataSource, RepositoryPaths.Resolve("tests", "seed", "base-schema.sql"));
            await ExecuteYamlSqlAsync(dataSource, RepositoryPaths.Resolve("tests", "seed", "mcp.yaml"));

            await using var command = dataSource.CreateCommand("""
                SELECT service_name, layer_id, layer_order
                FROM honua.service_layers
                WHERE service_name IN ('test_service', 'test_service_mcp')
                ORDER BY service_name, layer_order;
                """);
            var bindings = new List<(string Service, int Layer, int Order)>();
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    bindings.Add((reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2)));
                }
            }
            bindings.Should().Equal(
                ("test_service", 0, 0), ("test_service", 1, 1),
                ("test_service", 10, 2), ("test_service_mcp", 10, 0));

            command.CommandText = "SELECT COUNT(*) FROM honua.features WHERE layer_id = 1";
            (await command.ExecuteScalarAsync()).Should().Be(3L, "the overlay must preserve the base mixed geometry fixture");
            command.CommandText = "SELECT COUNT(*) FROM honua.features WHERE layer_id = 10 AND ST_GeometryType(geometry) = 'ST_Polygon'";
            (await command.ExecuteScalarAsync()).Should().Be(5L, "replaying the overlay must not duplicate polygons");

            var snapshots = await ReadCurrentSnapshotsAsync(dataSource);
            snapshots.Keys.Should().BeEquivalentTo(["default", "Development", "Test", "Production"]);
            foreach (var snapshot in snapshots.Values)
            {
                var graph = JsonSerializer.Deserialize(snapshot, MetadataV2JsonContext.Default.MetadataV2Graph);
                graph.Should().NotBeNull();
                MetadataV2GraphValidator.Validate(graph!).Errors.Should().BeEmpty(
                    "a layer shared by two services must have unique resource and storage IDs");
                using var document = JsonDocument.Parse(snapshot);
                var publications = document.RootElement.GetProperty("publications").EnumerateArray()
                    .Where(publication => publication.GetProperty("publicationType").GetString() == "esri-feature-layer")
                    .Select(publication => (
                        Service: publication.GetProperty("serviceId").GetString(),
                        Layer: publication.GetProperty("layerIndex").GetInt32(),
                        Resource: publication.GetProperty("resourceId").GetString()))
                    .ToArray();
                publications.Where(publication => publication.Service == "svc-test-service-feature")
                    .Should().BeEquivalentTo([
                        ("svc-test-service-feature", 0, "res-layer-0"),
                        ("svc-test-service-feature", 1, "res-layer-1"),
                        ("svc-test-service-feature", 10, "res-layer-10")]);
                publications.Where(publication => publication.Service == "svc-test-service-mcp-feature")
                    .Should().ContainSingle().Which.Should().Be(("svc-test-service-mcp-feature", 10, "res-layer-10"));
            }
        }
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ClientCompatSeedSequence_WithBrowserCompatSeed_RefreshesMetadataV2Snapshots()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(_connectionString)
        {
            Timeout = 60,
            CommandTimeout = 120
        }.ToString();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await ExecuteSqlFileAsync(dataSource, RepositoryPaths.Resolve("tests", "seed", "client-compat-v1.sql"));
        await ExecuteYamlSqlAsync(dataSource, RepositoryPaths.Resolve("tests", "seed", "browser-compat.yaml"));

        var snapshots = await ReadCurrentSnapshotsAsync(dataSource);

        snapshots.Keys.Should().BeEquivalentTo(["default", "Development", "Test", "Production"]);

        foreach (var document in snapshots.Values.Select(snapshot => JsonDocument.Parse(snapshot)))
        {
            using (document)
            {
                AssertContainsBrowserCompatibilityMetadata(document.RootElement);
            }
        }
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task BaseSeedSequence_WithBrowserCompatSeed_EnablesTerrainProtocolOnBrowserCompatServices()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(_connectionString)
        {
            Timeout = 60,
            CommandTimeout = 120
        }.ToString();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await ExecuteSqlFileAsync(dataSource, RepositoryPaths.Resolve("tests", "seed", "base-schema.sql"));
        await ExecuteYamlSqlAsync(dataSource, RepositoryPaths.Resolve("tests", "seed", "browser-compat.yaml"));

        var snapshots = await ReadCurrentSnapshotsAsync(dataSource);
        snapshots.Keys.Should().BeEquivalentTo(["default", "Development", "Test", "Production"]);

        foreach (var document in snapshots.Values.Select(snapshot => JsonDocument.Parse(snapshot)))
        {
            using (document)
            {
                AssertContainsBrowserCompatibilityMetadata(document.RootElement);
                AssertTerrainProtocolEnabled(document.RootElement, "svc-browser-compat-feature");
                AssertTerrainProtocolEnabled(document.RootElement, "svc-browser-compat-image");
            }
        }
    }

    private static void AssertTerrainProtocolEnabled(JsonElement snapshot, string serviceId)
    {
        var service = snapshot.GetProperty("services").EnumerateArray()
            .Single(s => s.GetProperty("metadata").GetProperty("id").GetString() == serviceId);
        var protocols = service.GetProperty("protocols").EnumerateArray().Select(p => p.GetString()).ToArray();
        var enabledProtocols = service.GetProperty("enabledProtocols").EnumerateArray().Select(p => p.GetString()).ToArray();
        protocols.Should().Contain(["Terrain", "Elevation"]);
        enabledProtocols.Should().Contain(["Terrain", "Elevation"]);
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ClientCompatSeed_MetadataV2Snapshot_DeclaresBindingAndSyncCapabilities()
    {
        // Regression for the PyQGIS nightly: the certification layer binds to the shared
        // `features` table, whose physical layout stores attributes in the `attributes`
        // JSONB column and geometry in the `geometry` column (keyed by `layer_id`). The
        // resource's schema fields name the geometry field `shape` (the GSR-style client
        // facing name) and tag it `geometry.primary`. Without explicit storage-binding
        // options, FeatureStorageMapping.FromMetadata falls back to the `geometry.primary`
        // field name (`shape`) and to bare per-field column projection, producing Postgres
        // 42703 "column \"shape\" does not exist" on every OGC API Features items query.
        var connectionString = new NpgsqlConnectionStringBuilder(_connectionString)
        {
            Timeout = 60,
            CommandTimeout = 120
        }.ToString();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await ExecuteSqlFileAsync(dataSource, RepositoryPaths.Resolve("tests", "seed", "client-compat-v1.sql"));

        var snapshots = await ReadCurrentSnapshotsAsync(dataSource);

        foreach (var document in snapshots.Values.Select(snapshot => JsonDocument.Parse(snapshot)))
        {
            using (document)
            {
                var binding = document.RootElement
                    .GetProperty("storageBindings")
                    .EnumerateArray()
                    .Single(b => b.GetProperty("metadata").GetProperty("id").GetString() == "storage-layer-0");

                var options = binding.GetProperty("options");

                options.GetProperty("geometryColumn").GetString().Should().Be(
                    "geometry",
                    "the physical features table stores geometry in the `geometry` column, not the `shape` schema field");
                options.GetProperty("attributesColumn").GetString().Should().Be(
                    "attributes",
                    "declared schema fields live in the shared features.attributes JSONB document");
                options.GetProperty("layerDiscriminatorColumn").GetString().Should().Be(
                    "layer_id",
                    "the features table is shared across layers and reads must be constrained by layer_id");
                options.GetProperty("primaryKeyColumn").GetString().Should().Be("objectid");

                var resource = document.RootElement
                    .GetProperty("resources")
                    .EnumerateArray()
                    .Single(r => r.GetProperty("metadata").GetProperty("id").GetString() == "res-layer-0");

                resource.GetProperty("temporal").GetProperty("startTimeField").GetString().Should().Be(
                    "created_at",
                "the canonical client-compat layer must opt into FeatureServer time filtering (#2643)");

                var featureService = document.RootElement
                    .GetProperty("services")
                    .EnumerateArray()
                    .Single(service =>
                        service.GetProperty("metadata").GetProperty("name").GetString() == "test_service" &&
                        service.GetProperty("serviceType").GetString() == "esri-feature-service");
                var capabilities = featureService
                    .GetProperty("options")
                    .GetProperty("capabilities")
                    .EnumerateArray()
                    .Select(capability => capability.GetString())
                    .ToArray();

                capabilities.Should().Contain("Sync",
                    "the client-compat service must advertise the replica/sync surface through Metadata V2");
            }
        }
    }

    private static async Task ExecuteSqlFileAsync(NpgsqlDataSource dataSource, string path)
    {
        await ExecuteSqlAsync(dataSource, await File.ReadAllTextAsync(path));
    }

    private static async Task ExecuteYamlSqlAsync(NpgsqlDataSource dataSource, string path)
    {
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .Build();
        var seed = deserializer.Deserialize<YamlSqlSeed>(await File.ReadAllTextAsync(path));

        seed.Should().NotBeNull();
        seed!.Version.Should().Be(1);
        seed.Sql.Should().NotBeNullOrEmpty();

        foreach (var sql in seed.Sql)
        {
            await ExecuteSqlAsync(dataSource, sql);
        }
    }

    private static async Task ExecuteSqlAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 120;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Dictionary<string, string>> ReadCurrentSnapshotsAsync(NpgsqlDataSource dataSource)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.environment, s.document::text
            FROM honua.metadata_v2_current c
            JOIN honua.metadata_v2_snapshots s
              ON s.environment = c.environment
             AND s.revision = c.revision
            ORDER BY s.environment;
            """;

        var snapshots = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            snapshots.Add(reader.GetString(0), reader.GetString(1));
        }

        return snapshots;
    }

    private static void AssertContainsBrowserCompatibilityMetadata(JsonElement snapshot)
    {
        var serviceNames = snapshot
            .GetProperty("services")
            .EnumerateArray()
            .Select(service => service.GetProperty("metadata").GetProperty("name").GetString())
            .ToArray();

        serviceNames.Should().Contain("browser_compat");

        var services = snapshot
            .GetProperty("services")
            .EnumerateArray()
            .Select(service => new
            {
                Id = service.GetProperty("metadata").GetProperty("id").GetString(),
                Type = service.GetProperty("serviceType").GetString()
            })
            .ToArray();

        services.Should().Contain(service =>
            service.Id == "svc-browser-compat-feature" &&
            service.Type == "esri-feature-service");
        services.Should().Contain(service =>
            service.Id == "svc-browser-compat-map" &&
            service.Type == "esri-map-service");

        var publishedBrowserLayers = snapshot
            .GetProperty("publications")
            .EnumerateArray()
            .Where(publication =>
            {
                var serviceId = publication.GetProperty("serviceId").GetString();
                return serviceId is "svc-browser-compat-feature" or "svc-browser-compat-map";
            })
            .Select(publication => publication.GetProperty("layerIndex").GetInt32())
            .Distinct()
            .ToArray();

        publishedBrowserLayers.Should().Contain([2000, 2001, 2002]);
    }

    private sealed class YamlSqlSeed
    {
        public int Version { get; set; }

        public List<string> Sql { get; set; } = [];
    }
}
