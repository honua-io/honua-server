// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.Db.Postgres.Features.Metadata;
using Honua.Server.Startup;
using Honua.Server.Tests.Admin;
using Honua.Server.Tests.Features.Admin;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Mixins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Honua.Server.Tests.Features.Eval;

[Collection("Database")]
[Protocol(TestProtocols.Mcp)]
public sealed class McpIngestCatalogConnectionIntegrationTests
{
    private const string GeoJson =
        """{"type":"FeatureCollection","features":[{"type":"Feature","properties":{"name":"Honolulu"},"geometry":{"type":"Point","coordinates":[-157.86,21.31]}}]}""";

    [IntegrationTest]
    [Operation(Operations.Import)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [Endpoint("POST /mcp tools/call honua_publish_service")]
    [Endpoint("POST /api/v1/admin/connections")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/layers/{storageLayerId}")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/services/{serviceName}")]
    [Endpoint("GET /api/v1/admin/proposals/{id}")]
    public async Task FreshInstall_IngestCreatesTheImportedDataConnection_WhichFeedsPublish_AndStaysTheAnswerBesideAnotherRegistration()
    {
        var postgres = new PostgresFixture();
        await postgres.InitializeAsync();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var dataset = $"mcpingest{suffix}";
        var secondDataset = $"mcpsecond{suffix}";
        var serviceName = $"mcpingest{suffix}";
        var namedService = $"mcpnamed{suffix}";
        var aliasName = $"mcpalias{suffix}";
        string? databaseName = null;
        try
        {
            // A dedicated database gives the real registry one catalog connection
            // and installs the same role search path as docker/init-db.sql. The
            // process-wide WebAppFixture "test" row cannot be disabled safely.
            var isolatedConnection = await postgres.CreateIsolatedDatabaseAsync(nameof(McpIngestCatalogConnectionIntegrationTests));
            var connectionBuilder = new NpgsqlConnectionStringBuilder(isolatedConnection);
            databaseName = connectionBuilder.Database;
            await SetOwnedDatabaseSearchPathAsync(isolatedConnection);
            connectionBuilder.SearchPath = "honua,public";
            var catalogConnection = connectionBuilder.ConnectionString;

            var migrationRunner = new PostgresDatabaseMigrationRunner(
                new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest),
                ServerCoreSchemaMigrations.Manifest);
            var migrations = await migrationRunner.RunMigrationsAsync(catalogConnection, typeof(Program).Assembly);
            migrations.Successful.Should().BeTrue(migrations.ErrorMessage);

            using var identityProvider = AdminAuthEndpointsTests.CreateStubFactory();
            await using var factory = CreateHost(catalogConnection, identityProvider);
            using var admin = factory.CreateClient();
            await McpPublicationFixtureSetup.UseManagedPublicationKeyAsync(factory.Services, admin);
            // An agent changes admin state only through the operations API or MCP, so a person
            // registers any further connection to the same database.
            using var person = factory.CreateClient();
            person.DefaultRequestHeaders.Add("X-API-Key", WebAppFixture.SharedAdminPassword);
            using var scope = factory.Services.CreateScope();
            var registry = scope.ServiceProvider.GetRequiredService<ISecureConnectionRegistry>();
            (await registry.GetActiveConnectionsAsync()).Should().BeEmpty("this catalog is an owned isolated database");
            var store = scope.ServiceProvider.GetRequiredService<IMetadataV2GraphStore>();
            store.Should().BeOfType<PostgresMetadataV2GraphStore>();
            await store.SaveAsync(new MetadataV2Graph
            {
                Environment = "Test",
                Revision = 1,
                GeneratedAt = DateTimeOffset.UtcNow
            }, expectedEtag: null);

            var ingestProposal = await AssertAgentIngestFilesAProposalAsync(admin, new
            {
                format = "geojson",
                data = GeoJson,
                datasetName = dataset
            });
            await AssertApproverReadsAsync(person, ingestProposal, "DataImport",
                $"Create table \"{dataset}\" from inline GeoJSON data: 1 row, 1 field, source CRS as detected.");

            var ingested = await CallHumanIngestToolAsync(factory.Services, new
            {
                format = "geojson",
                data = GeoJson,
                datasetName = dataset
            });
            ingested.GetProperty("success").GetBoolean().Should().BeTrue(ingested.GetRawText());
            ingested.GetProperty("rowCount").GetInt32().Should().Be(1);
            var importedData = await registry.GetConnectionByNameAsync("Imported data");
            importedData.Should().NotBeNull("ingest creates the built-in connection on a fresh install");
            var connectionId = ingested.GetProperty("connectionId").GetString();
            connectionId.Should().Be(importedData!.ConnectionId.ToString("D"), "publish and delete look layers up by connection id");
            var schema = ingested.GetProperty("schema").GetString();
            var table = ingested.GetProperty("table").GetString();

            var published = await CallToolAsync(admin, "honua_publish_service", new
            {
                connectionId,
                schema,
                table,
                geometryColumn = ingested.GetProperty("geometryColumn").GetString(),
                primaryKey = ingested.GetProperty("primaryKey").GetString(),
                srid = ingested.GetProperty("srid").GetInt32(),
                layerName = "Honolulu",
                serviceName,
            });
            await AssertApproverReadsAsync(person, published.GetProperty("proposalId").GetString()!, "ServicePublish",
                $"Publish table \"{schema}.{table}\" as layer \"Honolulu\" in service \"{serviceName}\".");
            using var human = await HumanApprovalHttpClient.AuthenticateAsync(() => factory.CreateClient(), identityProvider);
            var completed = await McpPublicationFixtureSetup.ApprovePublicationAsync(human, admin, published);
            completed.Result!.Details["storageLayerId"].Should().NotBeNullOrWhiteSpace();
            completed.Result.Details.Should().NotContainKey("layerId");
            published.TryGetProperty("layerId", out _).Should().BeFalse();

            using var serviceResponse = await admin.GetAsync($"/rest/services/{serviceName}/FeatureServer?f=json");
            var servicePayload = await serviceResponse.Content.ReadAsStringAsync();
            serviceResponse.StatusCode.Should().Be(HttpStatusCode.OK, servicePayload);
            using var serviceMetadata = JsonDocument.Parse(servicePayload);
            var publicLayerId = serviceMetadata.RootElement.GetProperty("layers").EnumerateArray()
                .Single(layer => layer.GetProperty("name").GetString() == "Honolulu")
                .GetProperty("id").GetInt32();
            using var queryResponse = await admin.GetAsync(
                $"/rest/services/{serviceName}/FeatureServer/{publicLayerId}/query?f=json&where=1%3D1&outFields=*&returnGeometry=true");
            var queryPayload = await queryResponse.Content.ReadAsStringAsync();
            queryResponse.StatusCode.Should().Be(HttpStatusCode.OK, queryPayload);
            using var query = JsonDocument.Parse(queryPayload);
            var features = query.RootElement.GetProperty("features");
            features.GetArrayLength().Should().Be(1);
            // The GeoJSON property is published as its own field. The raw import
            // copy in `properties` is bookkeeping and stays out of the default
            // field selection.
            var attributes = features[0].GetProperty("attributes");
            attributes.GetProperty("name").GetString().Should().Be("Honolulu");
            attributes.TryGetProperty("properties", out _).Should().BeFalse();
            features[0].GetProperty("geometry").GetProperty("x").GetDouble().Should().BeApproximately(-157.86, 1e-6);
            features[0].GetProperty("geometry").GetProperty("y").GetDouble().Should().BeApproximately(21.31, 1e-6);

            using var layerDeleted = await person.DeleteAsync(
                $"/api/v1/admin/connections/{connectionId}/layers/{completed.Result.Details["storageLayerId"]}");
            layerDeleted.StatusCode.Should().Be(HttpStatusCode.OK, await layerDeleted.Content.ReadAsStringAsync());

            var publishedByName = await CallToolAsync(admin, "honua_publish_service", new
            {
                connectionId = importedData.Name,
                schema,
                table,
                geometryColumn = ingested.GetProperty("geometryColumn").GetString(),
                primaryKey = ingested.GetProperty("primaryKey").GetString(),
                srid = ingested.GetProperty("srid").GetInt32(),
                layerName = "Honolulu",
                serviceName = namedService,
            });
            await McpPublicationFixtureSetup.ApprovePublicationAsync(human, admin, publishedByName);
            using var serviceDeleted = await person.DeleteAsync($"/api/v1/admin/connections/{connectionId}/services/{namedService}");
            serviceDeleted.StatusCode.Should().Be(HttpStatusCode.OK, await serviceDeleted.Content.ReadAsStringAsync());

            // A person registers a second connection to this same database. Imported tables still
            // live behind the built-in connection, so ingest keeps naming it.
            using var created = await person.PostAsJsonAsync("/api/v1/admin/connections", new
            {
                name = aliasName,
                host = connectionBuilder.Host,
                port = connectionBuilder.Port,
                databaseName = connectionBuilder.Database,
                username = connectionBuilder.Username,
                password = connectionBuilder.Password,
                provider = "postgis",
                sslRequired = false,
                sslMode = "Disable",
            });
            created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var alias = await registry.GetConnectionByNameAsync(aliasName);
            alias.Should().NotBeNull("the API should persist its allocated registration");

            var second = await CallHumanIngestToolAsync(factory.Services, new
            {
                format = "geojson",
                data = GeoJson,
                datasetName = secondDataset
            });
            second.GetProperty("success").GetBoolean().Should().BeTrue(second.GetRawText());
            second.GetProperty("connectionId").GetString().Should().Be(connectionId);
        }
        finally
        {
            try
            {
                if (databaseName is not null)
                {
                    await postgres.DropDatabaseAsync(databaseName);
                }
            }
            finally
            {
                await postgres.DisposeAsync();
            }
        }
    }

    private static async Task SetOwnedDatabaseSearchPathAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE SCHEMA IF NOT EXISTS honua;
            DO $$
            BEGIN
                EXECUTE format(
                    'ALTER ROLE %I IN DATABASE %I SET search_path = honua, public',
                    current_user,
                    current_database());
            END $$;
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static WebApplicationFactory<Program> CreateHost(string catalogConnection, AdminAuthEndpointsTests.StubHttpClientFactory identityProvider)
        => ConfiguredWebApplicationFactory.Create(builder =>
        {
            builder.UseSetting("HONUA_SKIP_MIGRATIONS", "true");
            builder.UseSetting("HONUA_REGISTER_TEST_INFRASTRUCTURE", "true");
            HumanApprovalHttpClient.Configure(builder, identityProvider);
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("Licensing:Mode", "Disabled");
            builder.UseSetting("Operations:Policy:Enabled", "true");
            builder.UseSetting("Operations:Policy:DefaultDecision", "Deny");
            builder.UseSetting("Operations:Policy:Rules:0:Role", "admin");
            builder.UseSetting("Operations:Policy:Rules:0:Decision", "Allow");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(
                    WebAppFixturePostgresWiringMixin.BuildAppConfigurationDictionary(
                        catalogConnection,
                        new Dictionary<string, string?> { ["Metadata:Environment"] = "Test" })));
            builder.ConfigureTestServices(services =>
            {
                WebAppFixturePostgresWiringMixin.RemovePostgresBackedServices(services);
                WebAppFixturePostgresWiringMixin.RemoveBackgroundPollers(services);
                Honua.Db.Postgres.ServiceCollectionExtensions.AddPostgreSqlServices(
                    services,
                    WebAppFixturePostgresWiringMixin.BuildPostgresTestConfiguration(
                        catalogConnection,
                        new Dictionary<string, string?> { ["Metadata:Environment"] = "Test" }),
                    ServerCoreSchemaMigrations.Manifest);
                WebAppFixturePostgresWiringMixin.OverrideNonMultiplexingDataSource(services, catalogConnection);
                Honua.Infrastructure.Rendering.VectorAwareRasterMapRendererServiceCollectionExtensions
                    .AddVectorAwareRasterMapRendering(services);
                services.Any(descriptor => descriptor.ServiceType == typeof(IFileImportService))
                    .Should().BeTrue("the production Postgres import pipeline must be registered");
                // Test skips infrastructure before AddServerFeatures evaluates its
                // capability-gated MCP roster. Re-add the actual ingest tool after
                // registering the real Postgres importer, as ImportAuthorizationParityTests does.
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, IngestDatasetTool>());
            });
        }, "Test");

    private static async Task<JsonElement> CallToolAsync(HttpClient client, string name, object arguments)
    {
        using var response = await client.PostAsJsonAsync("/mcp", new
        {
            jsonrpc = "2.0",
            id = "catalog-ingest",
            method = "tools/call",
            @params = new { name, arguments },
        });
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        root.TryGetProperty("error", out _).Should().BeFalse(payload);
        var result = root.GetProperty("result");
        if (result.TryGetProperty("isError", out var isError))
        {
            isError.GetBoolean().Should().BeFalse(payload);
        }

        return result.GetProperty("structuredContent").Clone();
    }

    private static async Task AssertApproverReadsAsync(HttpClient person, string proposalId, string kind, string summary)
    {
        using var response = await person.GetAsync($"/api/v1/admin/proposals/{proposalId}");
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var proposal = JsonDocument.Parse(payload);
        proposal.RootElement.GetProperty("kind").GetString().Should().Be(kind);
        proposal.RootElement.GetProperty("summary").GetString().Should().Be(summary);
        proposal.RootElement.GetProperty("requestedByName").GetString().Should().Be("publication-fixture", payload);
    }

    private static async Task<string> AssertAgentIngestFilesAProposalAsync(HttpClient client, object arguments)
    {
        using var response = await client.PostAsJsonAsync("/mcp", new
        {
            jsonrpc = "2.0",
            id = "catalog-ingest-agent",
            method = "tools/call",
            @params = new { name = IngestDatasetTool.ToolName, arguments },
        });
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        var result = document.RootElement.GetProperty("result");
        result.GetProperty("isError").GetBoolean().Should().BeFalse(payload);
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("status").GetString().Should().Be("AwaitingApproval", payload);
        structured.GetProperty("requiresApproval").GetBoolean().Should().BeTrue(payload);
        var proposalId = structured.GetProperty("proposalId").GetString();
        proposalId.Should().NotBeNullOrWhiteSpace(payload);
        return proposalId!;
    }

    private static async Task<JsonElement> CallHumanIngestToolAsync(IServiceProvider services, object arguments)
    {
        var surface = services.GetRequiredService<McpDataAccessSurface>();
        using var scope = services.CreateScope();
        var context = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "catalog-operator"), new Claim(ClaimTypes.Role, "admin")],
                "TestAdmin")),
        };
        var paramsJson = JsonSerializer.Serialize(new { name = IngestDatasetTool.ToolName, arguments });
        using var paramsDoc = JsonDocument.Parse(paramsJson);
        using var idDoc = JsonDocument.Parse("\"catalog-ingest-human\"");
        var response = await surface.DispatchAsync(
            context,
            new McpJsonRpcRequest
            {
                JsonRpc = "2.0",
                Id = idDoc.RootElement.Clone(),
                Method = "tools/call",
                Params = paramsDoc.RootElement.Clone(),
            },
            CancellationToken.None);
        response.Should().NotBeNull();
        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse(result.GetRawText());
        return result.GetProperty("structuredContent").Clone();
    }
}
