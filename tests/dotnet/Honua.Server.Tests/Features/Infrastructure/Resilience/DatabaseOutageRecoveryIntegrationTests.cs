// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.Server.Startup;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Honua.Server.Tests.Features.Infrastructure.Resilience;

[Protocol(ProtocolNames.FeatureServer, TestProtocols.Admin)]
public sealed class DatabaseOutageRecoveryIntegrationTests
{
    private const string PostgisImage = PostgresFixture.DefaultImage;
    private const string FeatureQueryPath = "/rest/services/test_service/FeatureServer/0/query?f=json&returnCountOnly=true&where=1%3D1";
    private const string AdminExportPath = "/api/v1/admin/services/test_service/layers/0/export?format=csv";

    private static readonly string[] MapReadPaths =
    [
        "/rest/services/test_service/MapServer/identify?f=json&geometry=-122.4,37.75&geometryType=esriGeometryPoint&sr=4326"
            + "&layers=all&tolerance=5&mapExtent=-123,37,-122,38&imageDisplay=400,400,96",
        "/rest/services/test_service/MapServer/find?f=json&searchText=a&layers=0&searchFields=name",
    ];

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task DatabaseOutage_WhenContainerStopsAndRestarts_ReturnsRetryable503ThenRecovers()
    {
        await using var container = BuildRestartableContainer();
        await container.StartAsync();

        var connectionString = BuildConnectionString(container.GetConnectionString());
        await PrepareDatabaseAsync(connectionString);

        await using var factory = MigratedPostgresTestHost.Create(connectionString);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-API-Key", WebAppFixture.SharedAdminPassword);

        await AssertHealthyCountAsync(client);

        await container.StopAsync();
        await AssertOutageResponsesAsync(client);

        await container.StartAsync();
        await WaitForDatabaseRecoveryAsync(client);
    }

    private static readonly (string Path, string MediaType, string Body)[] Writes =
    [
        ("/rest/services/test_service/FeatureServer/0/addFeatures", "application/x-www-form-urlencoded", "f=json&features=" + Uri.EscapeDataString("""[{"geometry":{"x":-122.4,"y":37.75,"spatialReference":{"wkid":4326}},"attributes":{"name":"interrupted"}}]""")),
        ("/ogc/features/collections/0/items", "application/geo+json", """{"type":"Feature","geometry":{"type":"Point","coordinates":[-122.4,37.75]},"properties":{"name":"interrupted"}}"""),
        ("/ogc/features/collections/0/items/batch", "application/json", """{"operations":[{"id":"a","type":"create","feature":{"type":"Feature","geometry":{"type":"Point","coordinates":[-122.4,37.75]},"properties":{"name":"interrupted"}}}]}"""),
        ("/odata/Layers(0)/Features", "application/json", """{"Attributes":{"name":"interrupted"}}"""),
        ("/wfs", "application/xml", WfsInsert),
    ];

    private static (string Path, string MediaType, string Body)[] WritesTo(long objectId) =>
    [
        ("/rest/services/test_service/FeatureServer/0/updateFeatures", "application/x-www-form-urlencoded", "f=json&features=" + Uri.EscapeDataString($$$"""[{"attributes":{"objectid":{{{objectId}}},"name":"interrupted"}}]""")),
        ("/rest/services/test_service/FeatureServer/0/deleteFeatures", "application/x-www-form-urlencoded", $"f=json&objectIds={objectId}"),
    ];

    private const string WfsInsert = """
        <wfs:Transaction service="WFS" version="2.0.0" xmlns:wfs="http://www.opengis.net/wfs/2.0"
            xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:test="http://honua.io/wfs/test_service">
          <wfs:Insert><test:Test_Layer><test:name>interrupted</test:name></test:Test_Layer></wfs:Insert>
        </wfs:Transaction>
        """;

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/addFeatures")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/updateFeatures")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    [Endpoint("POST /odata/Layers({layerId})/Features")]
    [Endpoint("POST /wfs")]
    public async Task Write_WhenTheDatabaseEndsTheConnectionInsideTheStatement_AnswersRetryable503InEveryProtocol()
    {
        await using var container = BuildRestartableContainer();
        await container.StartAsync();
        var connectionString = BuildConnectionString(container.GetConnectionString());
        await PrepareDatabaseAsync(connectionString);
        await using var factory = MigratedPostgresTestHost.CreateLicensed(connectionString);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-API-Key", WebAppFixture.SharedAdminPassword);
        await AssertHealthyCountAsync(client);
        await ExecuteAsync(connectionString, """
            CREATE FUNCTION public.end_connection() RETURNS trigger LANGUAGE plpgsql
                AS $$ BEGIN PERFORM pg_terminate_backend(pg_backend_pid()); RETURN COALESCE(NEW, OLD); END $$;
            CREATE TRIGGER end_connection BEFORE INSERT OR UPDATE OR DELETE ON honua.features FOR EACH ROW EXECUTE FUNCTION public.end_connection();
            """);

        using var ids = JsonDocument.Parse(await client.GetStringAsync("/rest/services/test_service/FeatureServer/0/query?f=json&returnIdsOnly=true&where=1%3D1"));
        var objectId = ids.RootElement.GetProperty("objectIds")[0].GetInt64();

        using var scope = new AssertionScope();
        foreach (var (path, mediaType, body) in Writes.Concat(WritesTo(objectId)))
        {
            using var content = new StringContent(body, Encoding.UTF8, mediaType);
            using var response = await client.PostAsync(path, content);
            var answer = await response.Content.ReadAsStringAsync();

            (response.StatusCode == HttpStatusCode.ServiceUnavailable || answer.Contains("\"code\":503", StringComparison.Ordinal)).Should().BeTrue($"{path} answered {(int)response.StatusCode}: {answer}");
            response.Headers.Contains("Retry-After").Should().BeTrue($"{path} answered {(int)response.StatusCode}: {answer}");
        }

        using var first = await client.SendAsync(WithIdempotencyKey(Writes[1]));
        using var repeated = await client.SendAsync(WithIdempotencyKey(Writes[1]));
        first.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        repeated.StatusCode.Should().Be(HttpStatusCode.Conflict, "the first write may be stored");
    }

    private static HttpRequestMessage WithIdempotencyKey((string Path, string MediaType, string Body) write)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, write.Path) { Content = new StringContent(write.Body, Encoding.UTF8, write.MediaType) };
        request.Headers.Add("Idempotency-Key", "interrupted-write");
        return request;
    }

    private static PostgreSqlContainer BuildRestartableContainer()
        => new PostgreSqlBuilder()
            .WithImage(PostgisImage)
            .WithPortBinding(ReserveLoopbackPort(), 5432)
            .WithDatabase("honua_db_outage_test")
            .WithUsername("postgres")
            .WithPassword("outage_test_password")
            .WithLabel("honua.test.owner", "honua-server")
            .Build();

    private static string BuildConnectionString(string rawConnectionString)
        => new NpgsqlConnectionStringBuilder(rawConnectionString)
        {
            Timeout = 3,
            CommandTimeout = 10
        }.ToString();

    private static async Task PrepareDatabaseAsync(string connectionString)
    {
        await ExecuteAsync(
            connectionString,
            "CREATE EXTENSION IF NOT EXISTS postgis; CREATE EXTENSION IF NOT EXISTS postgis_raster; "
            + "CREATE EXTENSION IF NOT EXISTS unaccent; CREATE EXTENSION IF NOT EXISTS pgcrypto;");
        var runner = new PostgresDatabaseMigrationRunner(
            new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest),
            ServerCoreSchemaMigrations.Manifest);
        var migrations = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        migrations.Successful.Should().BeTrue(migrations.ErrorMessage);
        var seedSql = await File.ReadAllTextAsync(RepositoryPaths.Resolve("tests", "seed", "client-compat-v1.sql"));
        await ExecuteAsync(connectionString, seedSql);
    }

    private static async Task AssertHealthyCountAsync(HttpClient client)
    {
        using var response = await client.GetAsync(FeatureQueryPath);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        document.RootElement.GetProperty("count").GetInt32().Should().Be(10);
    }

    private static async Task AssertOutageResponsesAsync(HttpClient client)
    {
        using var geoResponse = await client.GetAsync(FeatureQueryPath);
        await geoResponse.AssertGeoServicesErrorAsync(503);
        geoResponse.Headers.GetValues("Honua-Retryable").Should().ContainSingle().Which.Should().Be("true");
        geoResponse.Headers.Contains("Retry-After").Should().BeTrue();
        using var geoDoc = JsonDocument.Parse(await geoResponse.Content.ReadAsStringAsync());
        geoDoc.RootElement.GetProperty("error").GetProperty("retryable").GetBoolean().Should().BeTrue();

        foreach (var mapPath in MapReadPaths)
        {
            using var mapResponse = await client.GetAsync(mapPath);
            await mapResponse.AssertGeoServicesErrorAsync(503);
        }

        using var adminResponse = await client.GetAsync(AdminExportPath);
        adminResponse.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        adminResponse.Headers.GetValues("Honua-Retryable").Should().ContainSingle().Which.Should().Be("true");
        adminResponse.Headers.Contains("Retry-After").Should().BeTrue();
        using var adminDoc = JsonDocument.Parse(await adminResponse.Content.ReadAsStringAsync());
        adminDoc.RootElement.GetProperty("status").GetInt32().Should().Be(503);
        adminDoc.RootElement.GetProperty("retryable").GetBoolean().Should().BeTrue();
        adminDoc.RootElement.GetProperty("code").GetString().Should().Be(
            Honua.Core.Features.Infrastructure.Backpressure.BackpressureMetadata.ConfigurationDatabaseUnavailableCode);
    }

    private static async Task WaitForDatabaseRecoveryAsync(HttpClient client)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            using var response = await client.GetAsync(FeatureQueryPath);
            var payload = await response.Content.ReadAsStringAsync();
            if (response.StatusCode == HttpStatusCode.OK && !payload.Contains("\"error\"", StringComparison.Ordinal))
            {
                using var document = JsonDocument.Parse(payload);
                document.RootElement.GetProperty("count").GetInt32().Should().Be(10);
                return;
            }

            await Task.Delay(250);
        }

        await AssertHealthyCountAsync(client);
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 180;
        await command.ExecuteNonQueryAsync();
    }

    private static int ReserveLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }
}
