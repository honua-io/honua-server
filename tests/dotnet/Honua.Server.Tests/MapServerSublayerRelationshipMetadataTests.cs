// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests;

[Protocol(TestProtocols.MapServer)]
[Collection("Database.CoreFeatureStore")]
public sealed class MapServerSublayerRelationshipMetadataTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);
    private const string TestServiceId = "test";
    private const int TestLayerId = 0;
    private const int MovedRelatedLayerId = 5;

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task FeatureServerLayerMetadata_SurfacesRelationshipsAndHasAttachments()
    {
        using var document = await GetLayerMetadataAsync("FeatureServer");
        var root = document.RootElement;

        AssertRelationshipsPresent(root);
        root.GetProperty("hasAttachments").GetBoolean().Should().BeTrue(
            "the seeded test layer opts into attachments");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}")]
    public async Task MapServerSublayerMetadata_SurfacesRelationshipsAndHasAttachments()
    {
        // The MapServer sublayer must expose relationship metadata and
        // hasAttachments:false even though the same layer's FeatureServer metadata advertised
        // both. Assert the MapServer sublayer now mirrors the underlying layer.
        using var document = await GetLayerMetadataAsync("MapServer");
        var root = document.RootElement;

        AssertRelationshipsPresent(root);
        root.GetProperty("hasAttachments").GetBoolean().Should().BeTrue(
            "the MapServer sublayer must mirror the FeatureServer layer's hasAttachments (#1923)");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}")]
    public async Task MapServerSublayerMetadata_MatchesFeatureServerRelationshipsAndAttachments()
    {
        // Both protocol surfaces must agree on the relationship ids and attachment support so
        // a client consuming either surface sees a consistent layer description.
        using var featureServer = await GetLayerMetadataAsync("FeatureServer");
        using var mapServer = await GetLayerMetadataAsync("MapServer");

        var featureRelationshipIds = ReadRelationshipIds(featureServer.RootElement);
        var mapRelationshipIds = ReadRelationshipIds(mapServer.RootElement);

        mapRelationshipIds.Should().BeEquivalentTo(featureRelationshipIds,
            "the MapServer sublayer relationships must mirror the FeatureServer layer relationships");

        mapServer.RootElement.GetProperty("hasAttachments").GetBoolean()
            .Should().Be(featureServer.RootElement.GetProperty("hasAttachments").GetBoolean());
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}")]
    public async Task MapServerSublayerMetadata_RelatedLayerWithANamedPrimaryPublication_NamesTheIdMapServerServesItAt()
    {
        MoveFirstRelatedLayerBehindANamedPrimaryPublication();

        using var mapServer = await GetLayerMetadataAsync("MapServer");

        ReadRelatedTableIds(mapServer.RootElement).Should().BeEquivalentTo([MovedRelatedLayerId, 2],
            "MapServer serves the first related layer at its moved ID and the second at 2");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}")]
    public async Task MapServerSublayerMetadata_OnlyTheOgcEntryOfTheRelatedLayerIsPrimary_NamesTheLayerFeatureServerNames()
    {
        PublishAgainWithAPrimaryOgcEntry("pub-feature-1");
        PublishAgainWithAPrimaryOgcEntry("pub-map-1");

        using var featureServer = await GetLayerMetadataAsync("FeatureServer");
        using var mapServer = await GetLayerMetadataAsync("MapServer");

        ReadRelatedTableIds(featureServer.RootElement).Should().BeEquivalentTo([MovedRelatedLayerId, 2]);
        ReadRelatedTableIds(mapServer.RootElement).Should().BeEquivalentTo([MovedRelatedLayerId, 2]);
    }

    private void PublishAgainWithAPrimaryOgcEntry(string publicationId)
    {
        var original = _fixture.GetCurrentV2GraphSnapshot().Graph.Publications
            .Single(publication => publication.Metadata.Id == publicationId);
        var again = original with
        {
            Metadata = original.Metadata with { Id = $"{publicationId}-again" },
            Identifier = new MetadataV2LayerIdentifier { Value = "5", IsNumeric = true },
            LayerIndex = MovedRelatedLayerId,
            IsPrimary = false,
        };
        var primaryOgcEntry = again with
        {
            Metadata = original.Metadata with { Id = $"{publicationId}-again-ogc" },
            PublicationType = MetadataV2LayerType.OgcCollection,
            IsPrimary = true,
        };
        ReplacePublication(original, original with { IsPrimary = false }, again, primaryOgcEntry);
    }

    private void ReplacePublication(MetadataV2Layer original, params MetadataV2Layer[] replacements)
    {
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        _fixture.GetService<TestMetadataV2GraphProvider>()!.SetGraph(
            graph with
            {
                Revision = graph.Revision + 1,
                Publications = [.. graph.Publications.Where(publication => publication != original), .. replacements],
            },
            schema: _fixture.CurrentSchema);
    }

    // FeatureServer prefers the primary publication, which has no numeric ID, and falls back to the layer's storage ID.
    private void MoveFirstRelatedLayerBehindANamedPrimaryPublication()
    {
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var firstRelated = graph.Publications.Single(publication => publication.Metadata.Id == "pub-map-1");
        var moved = firstRelated with
        {
            Identifier = new MetadataV2LayerIdentifier { Value = "5", IsNumeric = true },
            LayerIndex = MovedRelatedLayerId,
        };
        var namedPrimary = firstRelated with
        {
            Metadata = firstRelated.Metadata with { Id = "pub-map-1-named" },
            Identifier = new MetadataV2LayerIdentifier { Value = "related", IsNumeric = false },
            LayerIndex = null,
            IsPrimary = true,
        };
        ReplacePublication(firstRelated, moved, namedPrimary);
    }

    private static int[] ReadRelatedTableIds(JsonElement root)
        => [.. root.GetProperty("relationships").EnumerateArray()
            .Select(relationship => relationship.GetProperty("relatedTableId").GetInt32())];

    private static void AssertRelationshipsPresent(JsonElement root)
    {
        root.TryGetProperty("relationships", out var relationships).Should().BeTrue(
            "layer metadata must include a relationships array");
        relationships.ValueKind.Should().Be(JsonValueKind.Array);
        relationships.GetArrayLength().Should().BeGreaterThan(0,
            "the seeded test layer declares at least one relationship");

        foreach (var relationship in relationships.EnumerateArray())
        {
            relationship.GetProperty("id").ValueKind.Should().Be(JsonValueKind.Number);
            relationship.GetProperty("relatedTableId").ValueKind.Should().Be(JsonValueKind.Number);
            relationship.GetProperty("name").ValueKind.Should().Be(JsonValueKind.String);
        }
    }

    private static List<int> ReadRelationshipIds(JsonElement root)
    {
        var ids = new List<int>();
        if (root.TryGetProperty("relationships", out var relationships)
            && relationships.ValueKind == JsonValueKind.Array)
        {
            foreach (var relationship in relationships.EnumerateArray())
            {
                ids.Add(relationship.GetProperty("id").GetInt32());
            }
        }

        ids.Sort();
        return ids;
    }

    private async Task<JsonDocument> GetLayerMetadataAsync(string serviceType)
    {
        using var client = _fixture.CreateClient();
        var response = await client.GetAsync(
            $"/rest/services/{TestServiceId}/{serviceType}/{TestLayerId}?f=json");
        response.Be200Ok();

        var content = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(content);
    }
}
