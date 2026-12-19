// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.OData.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Protocols.OData;

[Collection("Database")]
[Protocol(TestProtocols.ODataV4)]
public sealed class ODataOutboxAliasedLayerTests : IAsyncLifetime
{
    private const int AliasedPublicLayerId = 17;
    private const int StorageLayerId = 0;

    private WebAppFixture? _fixture;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _fixture?.DisposeAsync() ?? Task.CompletedTask;

    [IntegrationTest]
    [Operation(Operations.Create, Operations.Update, Operations.Delete)]
    [Endpoint("POST /odata/Layers({layerId})/Features")]
    [Endpoint("PATCH /odata/Layers({layerId})/Features({objectId})")]
    [Endpoint("DELETE /odata/Layers({layerId})/Features({objectId})")]
    public async Task CrudCreateUpdateDelete_AliasedStorageLayer_PersistsTargetOutboxServiceAndStorageLayerId()
    {
        var fixture = _fixture = await ODataProHost.StartPrivateAsync();
        var targetService = ConfigureAliasedLayer(fixture);
        var since = DateTimeOffset.UtcNow;

        var createPayload = new ODataFeatureRequest
        {
            Attributes = new Dictionary<string, object?>
            {
                ["name"] = $"Aliased CRUD {Guid.NewGuid():N}",
                ["population"] = 100L
            }
        };
        using var createContent = new StringContent(
            JsonSerializer.Serialize(createPayload, ODataJsonContext.Default.ODataFeatureRequest),
            Encoding.UTF8,
            "application/json");
        using var createResponse = await fixture.Client.PostAsync(
            $"/odata/Layers({AliasedPublicLayerId})/Features",
            createContent);
        var createBody = await createResponse.Content.ReadAsStringAsync();
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created, createBody);

        long objectId;
        using (var createdJson = JsonDocument.Parse(createBody))
        {
            objectId = createdJson.RootElement.GetProperty("ObjectId").GetInt64();
        }

        var updatePayload = new ODataFeatureRequest
        {
            Attributes = new Dictionary<string, object?>
            {
                ["name"] = $"Aliased CRUD Updated {Guid.NewGuid():N}",
                ["population"] = 250L
            }
        };
        using var updateRequest = new HttpRequestMessage(
            HttpMethod.Patch,
            $"/odata/Layers({AliasedPublicLayerId})/Features({objectId})")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(updatePayload, ODataJsonContext.Default.ODataFeatureRequest),
                Encoding.UTF8,
                "application/json")
        };
        using var updateResponse = await fixture.Client.SendAsync(updateRequest);
        updateResponse.StatusCode.Should().Be(HttpStatusCode.OK, await updateResponse.Content.ReadAsStringAsync());

        using var deleteResponse = await fixture.Client.DeleteAsync(
            $"/odata/Layers({AliasedPublicLayerId})/Features({objectId})");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent, await deleteResponse.Content.ReadAsStringAsync());

        var rows = await ReadOutboxRowsAsync(fixture, targetService, objectId, since);
        rows.Should().Equal(
            (targetService, StorageLayerId, "create", "OData"),
            (targetService, StorageLayerId, "update", "OData"),
            (targetService, StorageLayerId, "delete", "OData"));
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task AtomicBatchChangeset_AliasedStorageLayer_PersistsTargetOutboxServiceAndStorageLayerId()
    {
        var fixture = _fixture = await ODataProHost.StartPrivateAsync();
        var targetService = ConfigureAliasedLayer(fixture);
        var since = DateTimeOffset.UtcNow;

        var batchRequest = new ODataBatchRequest
        {
            Requests = ImmutableArray.Create(new ODataBatchRequestItem
            {
                Id = "aliased-atomic-create",
                AtomicityGroup = "g1",
                Method = "POST",
                Url = $"Layers({AliasedPublicLayerId})/Features",
                Body = new Dictionary<string, object?>
                {
                    ["Attributes"] = new Dictionary<string, object?>
                    {
                        ["name"] = $"Aliased Atomic {Guid.NewGuid():N}",
                        ["population"] = 42L
                    }
                }
            })
        };

        using var content = new StringContent(
            JsonSerializer.Serialize(batchRequest, ODataJsonContext.Default.ODataBatchRequest),
            Encoding.UTF8,
            "application/json");
        using var response = await fixture.Client.PostAsync("/odata/$batch", content);
        var responseBody = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, responseBody);

        long objectId;
        using (var doc = JsonDocument.Parse(responseBody))
        {
            var item = doc.RootElement.GetProperty("responses")[0];
            item.GetProperty("status").GetInt32().Should().Be((int)HttpStatusCode.Created, responseBody);
            objectId = item.GetProperty("body").GetProperty("ObjectId").GetInt64();
        }

        var rows = await ReadOutboxRowsAsync(fixture, targetService, objectId, since);
        rows.Should().Equal((targetService, StorageLayerId, "create", "OData"));
    }

    private static string ConfigureAliasedLayer(WebAppFixture fixture)
    {
        var targetServiceName = $"aliased-odata-{Guid.NewGuid():N}";
        var graph = fixture.GetCurrentV2GraphSnapshot().Graph;
        var provider = (TestMetadataV2GraphProvider)fixture.GetService<IMetadataV2GraphProvider>();

        var targetPublication = graph.Publications.First(p =>
            p.PublicationType == MetadataV2LayerType.ODataEntitySet &&
            p.LayerIndex == StorageLayerId);

        provider.SetGraph(graph with
        {
            Revision = graph.Revision + 1,
            Services = graph.Services
                .Select(s => s.Metadata.Id == targetPublication.ServiceId
                    ? s with { Metadata = s.Metadata with { Name = targetServiceName } }
                    : s)
                .ToArray(),
            StorageBindings = graph.StorageBindings
                .Select(b => b.Metadata.Id == targetPublication.StorageBindingId
                    ? b with { StorageLayerId = StorageLayerId }
                    : b)
                .ToArray(),
            Publications = graph.Publications
                .Select(p => p.Metadata.Id == targetPublication.Metadata.Id
                    ? p with { LayerIndex = AliasedPublicLayerId }
                    : p)
                .ToArray()
        }, schema: fixture.CurrentSchema);

        return targetServiceName;
    }

    private static async Task<IReadOnlyList<(string ServiceId, int LayerId, string Operation, string Protocol)>>
        ReadOutboxRowsAsync(
            WebAppFixture fixture,
            string targetService,
            long objectId,
            DateTimeOffset since)
    {
        await using var connection = await fixture.Postgres.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT service_id, layer_id, operation, protocol
            FROM honua.feature_change_outbox
            WHERE service_id = @targetService
              AND object_id = @objectId
              AND created_at >= @since
            ORDER BY created_at, outbox_id
            """;
        command.Parameters.AddWithValue("targetService", targetService);
        command.Parameters.AddWithValue("objectId", objectId);
        command.Parameters.AddWithValue("since", since);

        var rows = new List<(string ServiceId, int LayerId, string Operation, string Protocol)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3)));
        }

        return rows;
    }
}
