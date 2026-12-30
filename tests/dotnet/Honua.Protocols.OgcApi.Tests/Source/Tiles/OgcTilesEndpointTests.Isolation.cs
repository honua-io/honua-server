// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Tiles;

public sealed partial class OgcTilesEndpointTests
{
    private const string RestorableTableName = "temp_restorable_collections_tiles";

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
            BindResourcesToConnection([(brokenPublication.ResourceId, brokenLayerId)], source.Name, "inactive_tiles_source");

            foreach (var path in new[] { "/ogc/tiles/collections", "/ogc/features/collections" })
            {
                using var response = await _fixture.Client.GetAsync(path);
                var body = await response.Content.ReadAsStringAsync();

                response.StatusCode.Should().Be(HttpStatusCode.OK, body);
                response.Headers.CacheControl?.NoStore.Should().BeTrue();
                var ids = ReadCollectionIds(body);
                ids.Should().Contain(WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture));
                ids.Should().NotContain(brokenLayerId.ToString(CultureInfo.InvariantCulture));
            }
        }
        finally
        {
            await registry.DeleteConnectionAsync(source.ConnectionId);
        }
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/collections")]
    public async Task GetCollections_WhenEveryVisibleCollectionIsUnavailable_Fails()
    {
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var targets = graph.Publications
            .Where(static publication => publication.LayerIndex is int && publication.IsAdvertised())
            .Select(static publication => (publication.ResourceId, publication.LayerIndex!.Value))
            .Distinct()
            .ToArray();

        await using var scope = _fixture.Services.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<ISecureConnectionRegistry>();
        var source = CreateInactiveConnection();
        await registry.CreateConnectionAsync(source);
        try
        {
            BindResourcesToConnection(targets, source.Name, "inactive_tiles_source");

            foreach (var path in new[] { "/ogc/tiles/collections", "/ogc/features/collections" })
            {
                using var response = await _fixture.Client.GetAsync(path);
                response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            }
        }
        finally
        {
            await registry.DeleteConnectionAsync(source.ConnectionId);
        }
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/collections")]
    public async Task GetCollections_AfterDroppedTableIsRestored_ListsCollectionWithoutMetadataChange()
    {
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var brokenPublication = graph.Publications.First(publication =>
            publication.LayerIndex is int id && id != WebAppFixture.TestLayerId && publication.IsAdvertised());
        var brokenLayerId = brokenPublication.LayerIndex!.Value;
        var brokenIdText = brokenLayerId.ToString(CultureInfo.InvariantCulture);

        await DropRestorableTableAsync();
        BindTemporalResourceToTable((brokenPublication.ResourceId, brokenLayerId), "test", RestorableTableName);
        try
        {
            foreach (var path in new[] { "/ogc/tiles/collections", "/ogc/features/collections" })
            {
                using var partial = await _fixture.Client.GetAsync(path);
                var partialBody = await partial.Content.ReadAsStringAsync();

                partial.StatusCode.Should().Be(HttpStatusCode.OK, partialBody);
                partial.Headers.CacheControl?.NoStore.Should().BeTrue();
                var partialIds = ReadCollectionIds(partialBody);
                partialIds.Should().Contain(WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture));
                partialIds.Should().NotContain(brokenIdText);
            }

            await CreateRestorableTableAsync();

            foreach (var path in new[] { "/ogc/tiles/collections", "/ogc/features/collections" })
            {
                using var restored = await _fixture.Client.GetAsync(path);
                var restoredBody = await restored.Content.ReadAsStringAsync();

                restored.StatusCode.Should().Be(HttpStatusCode.OK, restoredBody);
                ReadCollectionIds(restoredBody).Should().Contain(brokenIdText);
            }
        }
        finally
        {
            await DropRestorableTableAsync();
        }
    }

    private static string[] ReadCollectionIds(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("collections")
            .EnumerateArray()
            .Select(static element => element.GetProperty("id").GetString() ?? string.Empty)
            .ToArray();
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

    private void BindResourcesToConnection(
        IReadOnlyList<(string ResourceId, int StorageLayerId)> targets,
        string connectionName,
        string tableName)
    {
        var bindingByResource = targets.ToDictionary(
            static t => t.ResourceId,
            t => CreateSourceStorageBinding(t, connectionName, tableName),
            StringComparer.Ordinal);
        var connection = CreateDatabaseConnection(connectionName);

        _fixture.MutateV2Graph(graph => graph with
        {
            Connections = graph.Connections.Any(c => string.Equals(c.Metadata.Id, connectionName, StringComparison.Ordinal))
                ? graph.Connections
                : graph.Connections.Append(connection).ToArray(),
            StorageBindings = graph.StorageBindings.Concat(bindingByResource.Values).ToArray(),
            Resources = graph.Resources.Select(resource => bindingByResource.TryGetValue(resource.Metadata.Id, out var binding)
                ? resource with { StorageBindingIds = [binding.Metadata.Id] }
                : resource).ToArray(),
            Publications = graph.Publications.Select(publication => bindingByResource.TryGetValue(publication.ResourceId, out var binding)
                ? publication with { StorageBindingId = binding.Metadata.Id }
                : publication).ToArray(),
        });
    }

    private void BindTemporalResourceToTable(
        (string ResourceId, int StorageLayerId) target,
        string connectionName,
        string tableName)
    {
        var binding = CreateSourceStorageBinding(target, connectionName, tableName);
        var connection = CreateDatabaseConnection(connectionName);
        var timeField = new MetadataV2Field { Name = "recorded_at", Type = MetadataV2FieldType.TimestampOffset, Nullable = true };

        _fixture.MutateV2Graph(graph => graph with
        {
            Connections = graph.Connections.Any(c => string.Equals(c.Metadata.Id, connectionName, StringComparison.Ordinal))
                ? graph.Connections
                : graph.Connections.Append(connection).ToArray(),
            StorageBindings = graph.StorageBindings.Append(binding).ToArray(),
            Resources = graph.Resources.Select(resource => resource.Metadata.Id == target.ResourceId
                ? resource with
                {
                    StorageBindingIds = [binding.Metadata.Id],
                    SchemaFields = resource.SchemaFields
                        .Where(static f => !string.Equals(f.Name, "recorded_at", StringComparison.OrdinalIgnoreCase))
                        .Append(timeField)
                        .ToArray(),
                    Temporal = new MetadataV2ObjectTemporal { StartTimeField = "recorded_at" },
                }
                : resource).ToArray(),
            Publications = graph.Publications.Select(publication => publication.ResourceId == target.ResourceId
                ? publication with { StorageBindingId = binding.Metadata.Id }
                : publication).ToArray(),
        });
    }

    private static MetadataV2Connection CreateDatabaseConnection(string connectionName)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = connectionName, Name = connectionName },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            Type = MetadataV2ConnectionType.Database,
            Provider = "postgis",
        };

    private MetadataV2StorageBinding CreateSourceStorageBinding(
        (string ResourceId, int StorageLayerId) target,
        string connectionName,
        string tableName)
    {
        var bindingId = $"binding-isolation-{target.StorageLayerId}-{Guid.NewGuid():N}";
        return new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = bindingId, Name = bindingId },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            ResourceId = target.ResourceId,
            ConnectionId = connectionName,
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = tableName,
            StorageLayerId = target.StorageLayerId,
            Options = new Dictionary<string, JsonElement>
            {
                ["schemaName"] = JsonSerializer.SerializeToElement(_fixture.CurrentSchema ?? "public"),
                ["tableName"] = JsonSerializer.SerializeToElement(tableName),
                ["sourceBacked"] = JsonSerializer.SerializeToElement(true),
            },
        };
    }

    private async Task CreateRestorableTableAsync()
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {RestorableTableName} (
                objectid bigint PRIMARY KEY,
                geom geometry(Point, 4326) NOT NULL,
                recorded_at timestamptz
            );
            """;
        await command.ExecuteNonQueryAsync();
    }

    private async Task DropRestorableTableAsync()
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP TABLE IF EXISTS {RestorableTableName};";
        await command.ExecuteNonQueryAsync();
    }
}
