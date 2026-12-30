// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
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
                response.Headers.CacheControl!.NoStore.Should().BeTrue();
                var ids = CollectionListingSources.ReadCollectionIds(body);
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
            t => CollectionListingSources.CreateStorageBinding(_fixture, t, (connectionName, tableName)),
            StringComparer.Ordinal);
        var connection = CollectionListingSources.CreateDatabaseConnection(connectionName);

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
}
