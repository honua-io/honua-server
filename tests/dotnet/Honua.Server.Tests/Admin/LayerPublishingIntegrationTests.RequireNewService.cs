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
            (await GetPublishedLayerRowCountAsync()).Should().Be(1);

            var duplicate = await PostPublishLayerAsync(NewServiceRequest(tableB, serviceName, requireNewService: true));
            duplicate.StatusCode.Should().Be(HttpStatusCode.Conflict, duplicate.Payload);
            duplicate.Payload.Should().Contain("A service with this name already exists.");
            (await GetPublishedLayerRowCountAsync()).Should().Be(1);

            var caseDuplicate = await PostPublishLayerAsync(
                NewServiceRequest(tableB, serviceName.ToUpperInvariant(), requireNewService: true));
            caseDuplicate.StatusCode.Should().Be(HttpStatusCode.Conflict, caseDuplicate.Payload);
            (await GetPublishedLayerRowCountAsync()).Should().Be(1);

            string internalId;
            using (var scope = _fixture.Services.CreateScope())
            {
                var graphStore = scope.ServiceProvider.GetRequiredService<IMetadataV2GraphStore>();
                var current = await graphStore.GetCurrentAsync();
                internalId = current.Graph.Services
                    .Single(service => string.Equals(service.Metadata.Name, serviceName, StringComparison.OrdinalIgnoreCase))
                    .Metadata.Id;
            }

            var idCollision = await PostPublishLayerAsync(NewServiceRequest(tableC, internalId, requireNewService: true));
            idCollision.StatusCode.Should().Be(HttpStatusCode.Conflict, idCollision.Payload);
            idCollision.Payload.Should().Contain("A service with this name already exists.");
            (await GetPublishedLayerRowCountAsync()).Should().Be(1);

            var added = await PostPublishLayerAsync(NewServiceRequest(tableB, serviceName, requireNewService: false));
            added.StatusCode.Should().Be(HttpStatusCode.Created, added.Payload);
            (await GetPublishedLayerRowCountAsync()).Should().Be(2);
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                DROP TABLE IF EXISTS public.{tableA};
                DROP TABLE IF EXISTS public.{tableB};
                DROP TABLE IF EXISTS public.{tableC};
                """);
        }
    }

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
