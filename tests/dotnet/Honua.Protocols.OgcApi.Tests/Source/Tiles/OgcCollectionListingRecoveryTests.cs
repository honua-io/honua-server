// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Tiles;

[Protocol(TestProtocols.OgcApiTiles)]
[Collection("Database.OgcApiTiles")]
public sealed class OgcCollectionListingRecoveryTests : IAsyncLifetime
{
    private const string RestorableTableName = "temp_restorable_collections";
    private const string CacheHit = "Honua; hit";
    private static readonly string[] ListingPaths = ["/ogc/tiles/collections", "/ogc/features/collections"];

    // The caches under test serve only anonymous callers of a host licensed for output caching.
    private readonly WebAppFixture _fixture = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Pro)
        .WithTestAuthorization();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/collections")]
    public async Task GetCollections_AfterDroppedTableIsRestored_ListsCollectionToAnonymousCallers()
    {
        var restorable = _fixture.GetCurrentV2GraphSnapshot().Graph.Publications.First(publication =>
            publication.LayerIndex is int id && id != WebAppFixture.TestLayerId && publication.IsAdvertised());
        var restorableId = restorable.LayerIndex!.Value.ToString(CultureInfo.InvariantCulture);
        using var anonymous = _fixture.CreateClient();
        await AssertHealthyListingsAreReplayedAsync(anonymous, restorableId);

        await DropRestorableTableAsync();
        BindTemporalResourceToTable((restorable.ResourceId, restorable.LayerIndex.Value), "test", RestorableTableName);
        try
        {
            foreach (var path in ListingPaths)
            {
                using var partial = await anonymous.GetAsync(path);
                var partialIds = await ReadListedIdsAsync(partial);
                partial.Headers.CacheControl!.NoStore.Should().BeTrue();
                partialIds.Should().Contain(WebAppFixture.TestLayerId.ToString(CultureInfo.InvariantCulture));
                partialIds.Should().NotContain(restorableId);
            }

            await CreateRestorableTableAsync();

            foreach (var path in ListingPaths)
            {
                using var restored = await anonymous.GetAsync(path);
                (await ReadListedIdsAsync(restored)).Should().Contain(restorableId);
            }
        }
        finally
        {
            await DropRestorableTableAsync();
        }
    }

    private static async Task AssertHealthyListingsAreReplayedAsync(HttpClient client, string expectedId)
    {
        foreach (var path in ListingPaths)
        {
            using var rendered = await client.GetAsync(path);
            (await ReadListedIdsAsync(rendered)).Should().Contain(expectedId);

            using var replayed = await client.GetAsync(path);
            (await ReadListedIdsAsync(replayed)).Should().Contain(expectedId);
            replayed.Headers.GetValues("Cache-Status").Should().ContainSingle()
                .Which.Should().StartWith(CacheHit, "{0} must be cached for this test to detect a cached partial list", path);
        }
    }

    private static async Task<string[]> ReadListedIdsAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return CollectionListingSources.ReadCollectionIds(body);
    }

    private void BindTemporalResourceToTable(
        (string ResourceId, int StorageLayerId) target,
        string connectionName,
        string tableName)
    {
        var binding = CollectionListingSources.CreateStorageBinding(_fixture, target, (connectionName, tableName));
        var connection = CollectionListingSources.CreateDatabaseConnection(connectionName);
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
