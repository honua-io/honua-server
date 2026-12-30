// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Protocols.Ogc.Api.Tiles.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Tiles;

public sealed partial class OgcTilesEndpointTests
{
    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/collections")]
    public async Task GetCollections_WithInactiveConnectionOnOneLayer_ReturnsHealthyCollections()
    {
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var brokenPublication = graph.Publications.First(publication =>
            publication.LayerIndex is int id && id != WebAppFixture.TestLayerId && publication.IsAdvertised());
        var brokenLayerId = brokenPublication.LayerIndex!.Value;

        await using var scope = _fixture.Services.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<ISecureConnectionRegistry>();
        var source = CreateInactiveConnection();
        await registry.CreateConnectionAsync(source);
        try
        {
            BindResourceToInactiveConnection((brokenPublication.ResourceId, brokenLayerId), source.Name);

            using var response = await _fixture.Client.GetAsync("/ogc/tiles/collections");
            var body = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            var collections = JsonSerializer.Deserialize<Collections>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            collections.Should().NotBeNull();
            collections!.CollectionList.Should().Contain(collection =>
                string.Equals(
                    collection.Id,
                    WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture),
                    StringComparison.OrdinalIgnoreCase));
            collections.CollectionList.Should().NotContain(collection =>
                string.Equals(
                    collection.Id,
                    brokenLayerId.ToString(CultureInfo.InvariantCulture),
                    StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await registry.DeleteConnectionAsync(source.ConnectionId);
        }
    }

    private static DataConnection CreateInactiveConnection()
    {
        var source = DataConnection.CreateWithSecretReference(
            $"inactive-tiles-{Guid.NewGuid():N}",
            "localhost",
            5432,
            "testdb",
            "testuser",
            "env:TEST_DB_CONNECTION",
            "environment",
            "test-user");
        source.IsActive = false;
        return source;
    }

    private void BindResourceToInactiveConnection(
        (string ResourceId, int StorageLayerId) target,
        string connectionName)
    {
        var bindingId = $"binding-inactive-{target.StorageLayerId}";
        var connection = new MetadataV2Connection
        {
            Metadata = new MetadataV2ObjectMetadata { Id = connectionName, Name = connectionName },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            Type = MetadataV2ConnectionType.Database,
            Provider = "postgis",
        };
        var binding = CreateInactiveStorageBinding(target, connectionName, bindingId);

        _fixture.MutateV2Graph(graph => graph with
        {
            Connections = graph.Connections.Append(connection).ToArray(),
            StorageBindings = graph.StorageBindings.Append(binding).ToArray(),
            Resources = graph.Resources.Select(resource => resource.Metadata.Id == target.ResourceId
                ? resource with { StorageBindingIds = [bindingId] }
                : resource).ToArray(),
            Publications = graph.Publications.Select(publication => publication.ResourceId == target.ResourceId
                ? publication with { StorageBindingId = bindingId }
                : publication).ToArray(),
        });
    }

    private MetadataV2StorageBinding CreateInactiveStorageBinding(
        (string ResourceId, int StorageLayerId) target,
        string connectionName,
        string bindingId)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = bindingId, Name = bindingId },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            ResourceId = target.ResourceId,
            ConnectionId = connectionName,
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = "inactive_tiles_source",
            StorageLayerId = target.StorageLayerId,
            Options = new Dictionary<string, JsonElement>
            {
                ["schemaName"] = JsonSerializer.SerializeToElement(_fixture.CurrentSchema ?? "public"),
                ["tableName"] = JsonSerializer.SerializeToElement("inactive_tiles_source"),
                ["sourceBacked"] = JsonSerializer.SerializeToElement(true),
            },
        };
}
