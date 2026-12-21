// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Extensions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.Server.Tests.Features.OperationsToolset;

[Collection("Database")]
[Protocol(TestProtocols.Mcp)]
public sealed class OperatorJourneyMcpIntegrationTests
{
    private const string SecretVariable = "HONUA_OPERATOR_ROSTER_PG";
    private const string SourceUrl = "https://s3.amazonaws.com/sample-bucket/parcels.geojson";

    private const string GeoJson = """
        {"type":"FeatureCollection","features":[{"type":"Feature","properties":{"name":"Parcel"},"geometry":{"type":"Point","coordinates":[-157.8583,21.3069]}}]}
        """;

    [IntegrationTest]
    [Operation(Operations.Import)]
    [Endpoint("POST /mcp")]
    [SecurityTest]
    public async Task AdminKey_ConfiguresThroughMcp_AndNonAdminCreatesNoRow()
    {
        var fixture = PostgresJobHost.Create()
            .UseKestrel()
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("Licensing:DevGrantEdition", "Pro");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
                builder.UseSetting(
                    "Security:RequestSecretReferences:AllowedEnvironmentVariables:0",
                    SecretVariable);
            })
            .ConfigureServices(services =>
            {
                services.AddHttpClient("import-source")
                    .AddHttpMessageHandler(() => new StaticGeoJsonHandler());
            });
        var previousSecret = Environment.GetEnvironmentVariable(SecretVariable);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var connectionName = $"roster{suffix}";
        var serviceName = $"roster{suffix}";
        await fixture.InitializeAsync();
        try
        {
            PostgresJobHost.AssertPostgresJobs(fixture);
            Environment.SetEnvironmentVariable(SecretVariable, fixture.Postgres.ConnectionString);
            var key = await fixture.Services.GetRequiredService<IAdminApiKeyStore>().CreateAsync(
                $"roster-admin-{suffix}", ["admin:*"], DateTimeOffset.UtcNow.AddMinutes(30), "test", CancellationToken.None);
            using var admin = fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", key.Key));
            using var personAdmin = fixture.CreateAdminClient();
            var operatorClients = new OperatorClients(admin, personAdmin);
            var deniedName = $"denied{suffix}";

            using var createdKey = await admin.PostAsJsonAsync(
                "/api/v1/admin/api-keys",
                new { name = $"reader-{suffix}", permissions = new[] { "read:*" } });
            var createdKeyBody = await createdKey.Content.ReadAsStringAsync();
            createdKey.StatusCode.Should().Be(HttpStatusCode.Created, createdKeyBody);
            using var createdKeyDocument = JsonDocument.Parse(createdKeyBody);
            var readerKey = createdKeyDocument.RootElement.GetProperty("data").GetProperty("key").GetString()!;
            using var reader = fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", readerKey));

            var denied = await CallAsync(reader, "honua_admin_connections_create", new
            {
                name = deniedName,
                host = "127.0.0.1",
                port = 5432,
                databaseName = "honua",
                username = "honua",
                secretReference = $"env:{SecretVariable}",
                secretType = "env",
                sslRequired = false,
                sslMode = "Disable",
            });
            DeniedCode(denied).Should().Be("permission_denied", denied.GetRawText());
            denied.GetRawText().Should().NotContain("RequiresApproval");
            (await ConnectionNamesAsync(admin)).Should().NotContain(deniedName);

            var builder = new NpgsqlConnectionStringBuilder(fixture.Postgres.ConnectionString);
            var inlineName = $"inline{suffix}";
            var inlineSecret = await CallAsync(admin, "honua_admin_connections_create", new
            {
                name = inlineName,
                host = builder.Host,
                port = builder.Port,
                databaseName = builder.Database,
                username = builder.Username,
                password = "inline-value-must-not-be-echoed",
                secretReference = $"env:{SecretVariable}",
                secretType = "env",
                sslRequired = false,
                sslMode = "Disable",
            });
            DeniedCode(inlineSecret).Should().Be("invalid_argument", inlineSecret.GetRawText());
            inlineSecret.GetRawText().Should().NotContain("inline-value-must-not-be-echoed");
            (await ConnectionNamesAsync(admin)).Should().NotContain(inlineName);
            await AssertReferenceOutsideAllowlistFilesNothingAsync(admin, builder, $"refused{suffix}");
            using var connectionBody = await ProposeThenApplyAsync(operatorClients, ("honua_admin_connections_create", "connections"), new
            {
                name = connectionName,
                host = builder.Host,
                port = builder.Port,
                databaseName = builder.Database,
                username = builder.Username,
                secretReference = $"env:{SecretVariable}",
                secretType = "env",
                sslRequired = false,
                sslMode = "Disable",
            });
            (await ConnectionNamesAsync(admin)).Should().ContainSingle(name => name == connectionName);
            var connectionId = connectionBody.RootElement.GetProperty("data").GetProperty("connectionId").GetString();
            connectionId.Should().NotBeNullOrWhiteSpace();

            var tested = await CallOkAsync(admin, "honua_admin_connections_test", new { id = connectionId });
            using var testBody = ResponseJson(tested);
            testBody.RootElement.GetProperty("data").GetProperty("connectionId").GetString()
                .Should().Be(connectionId);

            var tableName = $"roster{suffix}";
            using var importBody = await ProposeThenApplyAsync(operatorClients, ("honua_admin_import_upload_url", "import/upload-url"), new
            {
                sourceUrl = SourceUrl,
                fileName = "parcels.geojson",
                tableName,
                sourceSrid = 4326,
                targetSrid = 4326,
                loadMode = "Replace",
                forceBackground = false,
            });
            importBody.RootElement.TryGetProperty("success", out var success).Should().BeTrue(importBody.RootElement.GetRawText());
            success.GetBoolean().Should().BeTrue(importBody.RootElement.GetRawText());
            var schema = importBody.RootElement.TryGetProperty("schema", out var schemaValue)
                && schemaValue.ValueKind == JsonValueKind.String
                ? schemaValue.GetString()
                : "public";
            var table = importBody.RootElement.TryGetProperty("physicalTableName", out var physical)
                && physical.ValueKind == JsonValueKind.String
                ? physical.GetString()
                : tableName;

            await AssertPublishInspectionAsync(admin, (connectionId!, schema!, table!));

            // MCP callers are agents: publishing and access-policy changes file a proposal for
            // one human approval instead of executing, even with an administrator key.
            await CallProposalAsync(admin, "honua_admin_layer_publish", new
            {
                connectionId,
                schema,
                table,
                layerName = "Parcels",
                serviceName,
            });
            await CallProposalAsync(admin, "honua_admin_services_access_policy_set", new
            {
                serviceName,
                allowAnonymous = true,
                allowAnonymousWrite = false,
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(SecretVariable, previousSecret);
            try
            {
                // Publishing also writes the global compatibility catalog, outside the
                // fixture schema. Remove this journey's service before the next seed
                // deletes connections, otherwise its connection FK blocks initialization.
                await fixture.Postgres.ApplyGlobalSeedSqlAsync(
                    """
                    DELETE FROM honua.services WHERE service_name = @serviceName;
                    DELETE FROM honua.data_connections WHERE name = @connectionName;
                    """,
                    command =>
                    {
                        command.Parameters.AddWithValue("serviceName", serviceName);
                        command.Parameters.AddWithValue("connectionName", connectionName);
                    });
            }
            finally
            {
                await fixture.DisposeAsync();
            }
        }
    }

    // The read-only Publish inspection tools run end to end through tools/call: a multipart file
    // preview, a URL preview through the import source, and a dry-run table validation by route id.
    private static async Task AssertPublishInspectionAsync(
        HttpClient admin, (string ConnectionId, string Schema, string Table) source)
    {
        var (connectionId, schema, table) = source;
        var filePreview = await CallOkAsync(admin, "honua_admin_import_preview", new
        {
            file = Convert.ToBase64String(Encoding.UTF8.GetBytes(GeoJson)),
            fileName = "parcels.geojson",
        });
        using var filePreviewBody = ResponseJson(filePreview);
        filePreviewBody.RootElement.GetRawText().Should().Contain("Parcel");

        await AssertMalformedPreviewRefusedAsync(admin, "{not-json");
        await AssertMalformedPreviewRefusedAsync(admin, "{\"type\":\"FeatureCollecti");

        var urlPreview = await CallOkAsync(admin, "honua_admin_import_preview_url", new
        {
            sourceUrl = SourceUrl,
            fileName = "parcels.geojson",
        });
        using var urlPreviewBody = ResponseJson(urlPreview);
        urlPreviewBody.RootElement.GetRawText().Should().Contain("Parcel");

        var validated = await CallOkAsync(admin, "honua_admin_connections_tables_validate", new
        {
            id = connectionId,
            schema,
            table,
            layerName = "Parcels",
        });
        using var validatedBody = ResponseJson(validated);
        validatedBody.RootElement.GetProperty("data").GetProperty("table").GetString().Should().Be(table);
    }

    private static async Task AssertMalformedPreviewRefusedAsync(HttpClient admin, string json)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var malformed = await CallAsync(admin, "honua_admin_import_preview", new
        {
            file = Convert.ToBase64String(Encoding.UTF8.GetBytes(json)),
            fileName = "invalid.geojson",
        }, timeout.Token);
        var malformedResult = malformed.GetProperty("result");
        var refusal = malformedResult.GetProperty("structuredContent");
        refusal.GetProperty("status").GetString().Should().Be("Failed");
        // Operation details keep HTTP status as text, matching the admin executor dictionary.
        refusal.GetProperty("details").GetProperty("statusCode").GetString().Should().Be("400");
        var previewResponse = refusal.GetProperty("details").GetProperty("response").GetString();
        previewResponse.Should().Contain("Failed to preview file");
        previewResponse.Should().NotContain("JsonException").And.NotContain("BytePositionInLine");
        var refusalText = malformedResult.GetProperty("content")[1].GetProperty("text").GetString();
        using var refusalDocument = JsonDocument.Parse(refusalText!);
        JsonElement.DeepEquals(refusalDocument.RootElement, refusal).Should().BeTrue();
    }

    private static async Task CallProposalAsync(HttpClient client, string name, object arguments)
    {
        var root = await CallAsync(client, name, arguments);
        var structured = root.GetProperty("result").GetProperty("structuredContent");
        structured.GetProperty("status").GetString().Should().Be("RequiresApproval", structured.GetRawText());
        structured.GetProperty("proposalId").GetString().Should().NotBeNullOrWhiteSpace(structured.GetRawText());
    }

    private sealed record OperatorClients(HttpClient McpAdmin, HttpClient PersonAdmin);

    // MCP callers are agents, so a change over MCP is only a proposal and creates nothing. The
    // administrator then makes the same change in the admin API, as a person in Console would.
    private static async Task<JsonDocument> ProposeThenApplyAsync(
        OperatorClients clients, (string Tool, string AdminRoute) change, object arguments)
    {
        await CallProposalAsync(clients.McpAdmin, change.Tool, arguments);
        using var response = await clients.PersonAdmin.PostAsJsonAsync($"/api/v1/admin/{change.AdminRoute}", arguments);
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonDocument.Parse(body);
    }

    private static async Task<JsonElement> CallOkAsync(HttpClient client, string name, object arguments)
    {
        var root = await CallAsync(client, name, arguments);
        root.TryGetProperty("error", out var error).Should().BeFalse(root.GetRawText());
        var result = root.GetProperty("result");
        if (result.TryGetProperty("isError", out var isError) && isError.GetBoolean())
        {
            throw new Xunit.Sdk.XunitException(result.GetRawText());
        }

        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("requiresApproval").GetBoolean().Should().BeFalse(structured.GetRawText());
        structured.GetProperty("status").GetString().Should().Be("Completed", structured.GetRawText());
        return structured.Clone();
    }

    // A reference outside the allowlist would only fail after a person approved it, so it is
    // refused before any proposal is filed and the agent is sent to the Console.
    private static async Task AssertReferenceOutsideAllowlistFilesNothingAsync(
        HttpClient admin, NpgsqlConnectionStringBuilder builder, string refusedName)
    {
        var refusedReference = await CallAsync(admin, "honua_admin_connections_create", new
        {
            name = refusedName,
            host = builder.Host,
            port = builder.Port,
            databaseName = builder.Database,
            username = builder.Username,
            secretReference = "env:HONUA_REFERENCE_NOT_ALLOWED",
            secretType = "env",
            sslRequired = false,
            sslMode = "Disable",
        });
        DeniedCode(refusedReference).Should().Be("invalid_argument", refusedReference.GetRawText());
        refusedReference.GetRawText().Should().Contain("Console")
            .And.NotContain("proposalId").And.NotContain("HONUA_REFERENCE_NOT_ALLOWED");
        (await ConnectionNamesAsync(admin)).Should().NotContain(refusedName);
    }

    private static async Task<JsonElement> CallAsync(
        HttpClient client, string name, object arguments, CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name, arguments },
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/mcp", content, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    private static JsonDocument ResponseJson(JsonElement structured)
    {
        var response = structured.GetProperty("details").GetProperty("response").GetString();
        response.Should().NotBeNullOrWhiteSpace(structured.GetRawText());
        return JsonDocument.Parse(response!);
    }

    private static string? DeniedCode(JsonElement root)
    {
        if (root.TryGetProperty("error", out var error)
            && error.TryGetProperty("data", out var data)
            && data.TryGetProperty("code", out var code))
        {
            return code.GetString();
        }

        if (root.TryGetProperty("result", out var result)
            && result.TryGetProperty("structuredContent", out var structured)
            && structured.TryGetProperty("code", out var structuredCode))
        {
            return structuredCode.GetString();
        }

        return null;
    }

    private static async Task<string[]> ConnectionNamesAsync(HttpClient admin)
    {
        using var response = await admin.GetAsync("/api/v1/admin/connections");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("data").EnumerateArray()
            .Select(connection => connection.GetProperty("name").GetString()!)
            .ToArray();
    }

    private sealed class StaticGeoJsonHandler : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            // HttpClient transfers ownership of the returned response to the import caller.
            // codeql[cs/local-not-disposed]: HttpClient disposes the response after the caller reads it
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(GeoJson, Encoding.UTF8, "application/geo+json"),
            });
    }
}
