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

        var objectId = await CreateFeatureAsync(fixture);
        await UpdateFeatureAsync(fixture, objectId);
        await DeleteFeatureAsync(fixture, objectId);

        var rows = await ReadOutboxRowsAsync(fixture, new OutboxQuery(targetService, objectId, since));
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

        using var content = new StringContent(
            JsonSerializer.Serialize(CreateAtomicBatchRequest(), ODataJsonContext.Default.ODataBatchRequest),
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

        var rows = await ReadOutboxRowsAsync(fixture, new OutboxQuery(targetService, objectId, since));
        rows.Should().Equal((targetService, StorageLayerId, "create", "OData"));
    }

    private static StringContent SerializeFeatureRequest(string namePrefix, long population)
    {
        var payload = new ODataFeatureRequest
        {
            Attributes = new Dictionary<string, object?>
            {
                ["name"] = $"{namePrefix} {Guid.NewGuid():N}",
                ["population"] = population
            }
        };
        return new StringContent(
            JsonSerializer.Serialize(payload, ODataJsonContext.Default.ODataFeatureRequest),
            Encoding.UTF8,
            "application/json");
    }

    private static async Task<long> CreateFeatureAsync(WebAppFixture fixture)
    {
        using var content = SerializeFeatureRequest("Aliased CRUD", 100L);
        using var response = await fixture.Client.PostAsync($"/odata/Layers({AliasedPublicLayerId})/Features", content);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, body);

        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("ObjectId").GetInt64();
    }

    private static async Task UpdateFeatureAsync(WebAppFixture fixture, long objectId)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Patch,
            $"/odata/Layers({AliasedPublicLayerId})/Features({objectId})")
        {
            Content = SerializeFeatureRequest("Aliased CRUD Updated", 250L)
        };
        using var response = await fixture.Client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private static async Task DeleteFeatureAsync(WebAppFixture fixture, long objectId)
    {
        using var response = await fixture.Client.DeleteAsync(
            $"/odata/Layers({AliasedPublicLayerId})/Features({objectId})");
        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }

    private static ODataBatchRequest CreateAtomicBatchRequest() => new()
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

    private readonly record struct OutboxQuery(string TargetService, long ObjectId, DateTimeOffset Since);

    private static async Task<IReadOnlyList<(string ServiceId, int LayerId, string Operation, string Protocol)>>
        ReadOutboxRowsAsync(WebAppFixture fixture, OutboxQuery query)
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
        command.Parameters.AddWithValue("targetService", query.TargetService);
        command.Parameters.AddWithValue("objectId", query.ObjectId);
        command.Parameters.AddWithValue("since", query.Since);

        var rows = new List<(string ServiceId, int LayerId, string Operation, string Protocol)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3)));
        }

        return rows;
    }
}
