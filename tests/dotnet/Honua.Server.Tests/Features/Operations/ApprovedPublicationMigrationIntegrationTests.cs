// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Operations.Domain;
using Honua.Server.Features.Operations;
using Honua.Server.Tests.Admin;
using Honua.Server.Tests.Features.Admin;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Hosting;
using Npgsql;

namespace Honua.Server.Tests.Features.OperationsToolset;

[Collection("Database.CoreFeatureStore")]
[Protocol(TestProtocols.Mcp)]
public sealed class ApprovedPublicationMigrationIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Configuration)]
    [Endpoint("POST /mcp")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task ApprovedPublication_OnMigratedIsolatedSource_CompletesAndPreservesJournalAndFeature()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var secretVariable = $"HONUA_PUBLICATION_SOURCE_{suffix}";
        var serviceName = $"migration-baseline-{suffix}";
        var connectionName = $"source-{suffix}";
        using var identity = AdminAuthEndpointsTests.CreateStubFactory();
        var fixture = HumanApprovalHttpClient.ConfigureKestrel(
                new WebAppFixture().WithProductionJobSubstrate(), identity)
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("Licensing:DevGrantEdition", "Pro");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
                builder.UseSetting("Security:RequestSecretReferences:AllowedEnvironmentVariables:0", secretVariable);
            });
        string? sourceDatabase = null;
        await fixture.InitializeAsync();
        try
        {
            var sourceConnection = await fixture.Postgres.ProvisionDatabaseAsync(
                RepositoryPaths.Resolve("tests", "seed", "server.yaml"));
            var source = new NpgsqlConnectionStringBuilder(sourceConnection);
            sourceDatabase = source.Database!;
            Environment.SetEnvironmentVariable(secretVariable, sourceConnection);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var cancellationToken = deadline.Token;
            await using var database = new NpgsqlConnection(sourceConnection);
            await database.OpenAsync(cancellationToken);
            await using (var createTable = database.CreateCommand())
            {
                createTable.CommandTimeout = 15;
                createTable.CommandText = """
                    CREATE TABLE public.publication_points (
                        objectid bigint PRIMARY KEY,
                        geom geometry(Point,4326),
                        name text NOT NULL);
                    INSERT INTO public.publication_points VALUES
                        (1, ST_SetSRID(ST_MakePoint(-157.8583,21.3069),4326), 'Preserve me');
                    """;
                await createTable.ExecuteNonQueryAsync(cancellationToken);
            }
            var journalBefore = await JournalAsync(database, cancellationToken);
            journalBefore.Should().Contain("Honua.Server.Migrations.110_PreserveGovernedLineage.sql");
            using var admin = fixture.CreateAdminClient();
            admin.Timeout = TimeSpan.FromSeconds(60);
            await McpPublicationFixtureSetup.InstallPromotionStoresAsync(fixture);
            await McpPublicationFixtureSetup.UseManagedPublicationKeyAsync(fixture.Services, admin);
            using var human = await HumanApprovalHttpClient.AuthenticateAsync(fixture, identity);
            var created = await CallAsync(admin, "honua_admin_connections_create", new
            {
                name = connectionName,
                host = source.Host,
                port = source.Port,
                databaseName = source.Database,
                username = source.Username,
                secretReference = $"env:{secretVariable}",
                secretType = "env",
                sslRequired = false,
                sslMode = "Disable",
            }, cancellationToken);
            created.GetProperty("status").GetString().Should().Be("Completed", created.GetRawText());
            using var createdBody = JsonDocument.Parse(created.GetProperty("details").GetProperty("response").GetString()!);
            var connectionId = createdBody.RootElement.GetProperty("data").GetProperty("connectionId").GetString();
            var pending = await CallAsync(admin, "honua_admin_layer_publish", new
            {
                connectionId,
                schema = "public",
                table = "publication_points",
                geometryColumn = "geom",
                layerName = "Publication baseline",
                serviceName,
            }, cancellationToken);
            pending.GetProperty("status").GetString().Should().Be("RequiresApproval", pending.GetRawText());
            var proposalId = pending.GetProperty("proposalId").GetString()!;
            var review = await human.OpenReviewAsync(proposalId);
            using var approval = await human.SubmitReviewAsync(proposalId, review, cancellationToken);
            approval.StatusCode.Should().Be(HttpStatusCode.OK,
                await approval.Content.ReadAsStringAsync(cancellationToken));
            using var handle = await admin.GetAsync(
                $"/api/v1/operations/handles/{pending.GetProperty("handleId").GetString()}", cancellationToken);
            handle.StatusCode.Should().Be(HttpStatusCode.OK,
                await handle.Content.ReadAsStringAsync(cancellationToken));
            var envelope = await handle.Content.ReadFromJsonAsync(
                OperationsJsonContext.Default.ApiResponseOperationStatus, cancellationToken);
            var completed = envelope!.Data!;
            completed.Status.Should().Be(OperationHandleStatus.Completed);
            completed.OperationInstanceId.Should().Be(pending.GetProperty("operationInstanceId").GetString());
            completed.OperationInstanceId.Should().NotBeNullOrWhiteSpace();

            (await JournalAsync(database, cancellationToken)).Should().Equal(journalBefore,
                "publication against a migrated source must use its real journal without replaying migrations");
            await using var feature = database.CreateCommand();
            feature.CommandText = "SELECT name FROM public.publication_points WHERE objectid = 1";
            (await feature.ExecuteScalarAsync(cancellationToken)).Should().Be("Preserve me");
            await using var publication = database.CreateCommand();
            publication.CommandText = """
                SELECT COUNT(*)
                FROM honua.services s
                JOIN honua.service_layers sl ON sl.service_name = s.service_name
                JOIN honua.layers l ON l.layer_id = sl.layer_id
                WHERE s.service_name = @serviceName
                  AND l.table_schema = 'public' AND l.table_name = 'publication_points'
                """;
            publication.Parameters.AddWithValue("serviceName", serviceName);
            (await publication.ExecuteScalarAsync(cancellationToken)).Should().Be(1L);
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretVariable, null);
            try
            {
                await fixture.Postgres.ApplyGlobalSeedSqlAsync(
                    """
                    DELETE FROM honua.data_connections WHERE name = @connectionName;
                    """,
                    command =>
                    {
                        command.Parameters.AddWithValue("connectionName", connectionName);
                    });
            }
            finally
            {
                try
                {
                    if (sourceDatabase is not null)
                    {
                        await fixture.Postgres.DropDatabaseAsync(sourceDatabase);
                    }
                }
                finally
                {
                    await fixture.DisposeAsync();
                }
            }
        }
    }

    private static async Task<string[]> JournalAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT scriptname FROM public.schema_versions ORDER BY scriptname";
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        var names = new List<string>();
        while (await rows.ReadAsync(cancellationToken))
        {
            names.Add(rows.GetString(0));
        }
        return names.ToArray();
    }

    private static async Task<JsonElement> CallAsync(
        HttpClient client, string name, object arguments, CancellationToken cancellationToken)
    {
        using var response = await client.PostAsJsonAsync("/mcp", new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name, arguments },
        }, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse(body);
        var result = document.RootElement.GetProperty("result");
        if (result.TryGetProperty("isError", out var isError))
        {
            isError.GetBoolean().Should().BeFalse(body);
        }
        return result.GetProperty("structuredContent").Clone();
    }
}
