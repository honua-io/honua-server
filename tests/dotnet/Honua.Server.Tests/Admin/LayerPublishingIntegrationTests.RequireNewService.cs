// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Protocol(TestProtocols.Admin)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishLayer_RequireNewService_CreatesOnceAndConflictsWhenNameOrIdExists()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var serviceName = $"new_only_{suffix}";
        var tableA = $"new_svc_a_{suffix}";
        var tableB = $"new_svc_b_{suffix}";
        var tableC = $"new_svc_c_{suffix}";

        await CreateSimplePointTableAsync(tableA);
        await CreateSimplePointTableAsync(tableB);
        await CreateSimplePointTableAsync(tableC);
        try
        {
            var created = await PostPublishLayerAsync(NewServiceRequest(tableA, serviceName, requireNewService: true));
            created.StatusCode.Should().Be(HttpStatusCode.Created, created.Payload);
            (await GetLayerRowCountForTablesAsync(tableA, tableB, tableC)).Should().Be(1);

            var duplicate = await PostPublishLayerAsync(NewServiceRequest(tableB, serviceName, requireNewService: true));
            duplicate.StatusCode.Should().Be(HttpStatusCode.Conflict, duplicate.Payload);
            duplicate.Payload.Should().Contain("A service with this name already exists.");
            (await GetLayerRowCountForTablesAsync(tableA, tableB, tableC)).Should().Be(1);

            var caseDuplicate = await PostPublishLayerAsync(
                NewServiceRequest(tableB, serviceName.ToUpperInvariant(), requireNewService: true));
            caseDuplicate.StatusCode.Should().Be(HttpStatusCode.Conflict, caseDuplicate.Payload);
            (await GetLayerRowCountForTablesAsync(tableA, tableB, tableC)).Should().Be(1);

            var internalId = await GetServiceIdByNameAsync(serviceName);
            var idCollision = await PostPublishLayerAsync(NewServiceRequest(tableC, internalId, requireNewService: true));
            idCollision.StatusCode.Should().Be(HttpStatusCode.Conflict, idCollision.Payload);
            idCollision.Payload.Should().Contain("A service with this name already exists.");
            (await GetLayerRowCountForTablesAsync(tableA, tableB, tableC)).Should().Be(1);

            var added = await PostPublishLayerAsync(NewServiceRequest(tableB, serviceName, requireNewService: false));
            added.StatusCode.Should().Be(HttpStatusCode.Created, added.Payload);
            (await GetLayerRowCountForTablesAsync(tableA, tableB, tableC)).Should().Be(2);
        }
        finally
        {
            await CleanupServiceRowsAsync(serviceName);
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                DROP TABLE IF EXISTS public.{tableA};
                DROP TABLE IF EXISTS public.{tableB};
                DROP TABLE IF EXISTS public.{tableC};
                """);
        }
    }

    private async Task<string> GetServiceIdByNameAsync(string serviceName)
    {
        using var scope = _fixture.Services.CreateScope();
        var graphStore = scope.ServiceProvider.GetRequiredService<IMetadataV2GraphStore>();
        var current = await graphStore.GetCurrentAsync();
        return current.Graph.Services
            .Single(service => string.Equals(service.Metadata.Name, serviceName, StringComparison.OrdinalIgnoreCase))
            .Metadata.Id;
    }

    private async Task<int> GetLayerRowCountForTablesAsync(params string[] tables)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)::int
            FROM honua.layers
            WHERE layer_name = ANY(@layerNames);
            """;
        command.Parameters.AddWithValue("layerNames", tables.Select(static table => $"Layer {table}").ToArray());
        var result = await command.ExecuteScalarAsync();
        return Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    private Task CleanupServiceRowsAsync(string serviceName)
        => _fixture.Postgres.RunUnderSchemaMutationLockAsync(async () =>
        {
            await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DELETE FROM features
                WHERE layer_id IN (
                    SELECT layer_id
                    FROM honua.service_layers
                    WHERE service_name = @serviceName
                );

                DELETE FROM honua.layers
                WHERE layer_id IN (
                    SELECT layer_id
                    FROM honua.service_layers
                    WHERE service_name = @serviceName
                );

                DELETE FROM honua.services
                WHERE service_name = @serviceName;
                """;
            command.Parameters.AddWithValue("serviceName", serviceName);
            await command.ExecuteNonQueryAsync();
        });

    private Task CreateSimplePointTableAsync(string table)
        => _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE TABLE public.{table} (
                id integer PRIMARY KEY,
                geom geometry(Point, 4326));
            INSERT INTO public.{table} (id, geom) VALUES (1, ST_SetSRID(ST_Point(1, 2), 4326));
            """);

    private static PublishLayerRequest NewServiceRequest(string table, string serviceName, bool requireNewService)
        => new()
        {
            Schema = "public",
            Table = table,
            LayerName = $"Layer {table}",
            GeometryColumn = "geom",
            PrimaryKey = "id",
            ServiceName = serviceName,
            RequireNewService = requireNewService,
            StorageMode = "managed",
            Capabilities = ["Query"]
        };
}
