// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Progress;
using Honua.Server.Tests.Features.Admin.TileOperations;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Security;

// Both publications of the layer read one storage binding and so share its cached tiles; only one of them has a filter.
[Collection("Database")]
[Operation(Operations.GetTile)]
public sealed class PublishedLayerTileTests : IAsyncLifetime
{
    private const string FilteredTile = "/tiles/1/0/0/0.mvt";
    private const string UnfilteredTile = "/ogc/tiles/collections/pub-layer-1-other/tiles/WebMercatorQuad/0/0/0";

    private const string CatalogEntry = "a-stac-entry-of-layer-1";
    private const string CatalogEntryTile = "/ogc/tiles/collections/" + CatalogEntry + "/tiles/WebMercatorQuad/0/0/0";

    private readonly PublishedLayerReadFixture _fixture = new();

    public async Task InitializeAsync()
    {
        _fixture.App.ReplaceService<ICloudFileStorage>(MvtTileCacheTests.CreateFakeStorage().Storage);
        await _fixture.InitializeAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task LayerTile_LayerPublishedTwice_HoldsTheRowsOfThePublishedLayer()
        => (await ReadRowsAsync(FilteredTile)).Should().Be((true, false));

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiTiles)]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    [InlineData(FilteredTile)]
    [InlineData(UnfilteredTile)]
    public async Task CachedTile_OnePublicationHasAFilter_EachPublicationGetsItsOwnRows(string firstTile)
    {
        RemoveFilterOfTheOtherPublication();
        await ReadRowsAsync(firstTile);

        (await ReadRowsAsync(FilteredTile)).Should().Be((true, false));
        (await ReadRowsAsync(UnfilteredTile)).Should().Be((true, true));
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.OgcApiTiles)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    [InlineData(CatalogEntryTile)]
    [InlineData(UnfilteredTile)]
    public async Task CachedTile_StacEntryOfAFilteredLayer_NeverSharesTilesWithTheUnfilteredLayer(string firstTile)
    {
        RemoveFilterOfTheOtherPublication();
        ListTheFilteredLayerInStac();
        await ReadRowsAsync(firstTile);

        (await ReadRowsAsync(CatalogEntryTile)).Should().Be((true, false));
        (await ReadRowsAsync(UnfilteredTile)).Should().Be((true, true));
    }

    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiTiles)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task SeededTile_StacEntryOfAFilteredLayer_IsNotTakenForAnUnfilteredLayer()
    {
        ListTheFilteredLayerInStac();

        var seeded = await SeedAsync(WebAppFixture.TestServiceId);

        seeded.Warnings.Should().ContainSingle(static warning => warning.Contains("not stored", StringComparison.Ordinal));
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiTiles)]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    [InlineData(WebAppFixture.TestServiceId)]
    [InlineData(PublishedLayerReadFixture.OtherServiceName)]
    public async Task SeededTile_OnePublicationHasAFilter_EachPublicationGetsItsOwnRows(string seededService)
    {
        RemoveFilterOfTheOtherPublication();

        var seeded = await SeedAsync(seededService);

        seeded.SuccessfulTiles.Should().Be(1, seeded.ErrorMessage);
        (await ReadRowsAsync(UnfilteredTile)).Should().Be((true, true));
        (await ReadRowsAsync(FilteredTile)).Should().Be((true, false));
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task SeededTile_EveryPublicationHasAFilter_SaysThatNothingWasStored()
        => (await SeedAsync(WebAppFixture.TestServiceId)).Warnings
            .Should().ContainSingle(static warning => warning.Contains("not stored", StringComparison.Ordinal));

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Endpoint("POST /api/v1/admin/tile-operations/jobs")]
    public async Task Archive_StorageNumberOfADatasetWithDifferentLayers_SaysThatTheLayerIsNotNamed()
    {
        var archived = await RunAsync("archive", service: null);

        archived.ErrorMessage.Should().Contain("does not say which layer");
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.Admin)]
    [Endpoint("POST /api/v1/admin/tile-operations/jobs")]
    [InlineData("pub-layer-1")]
    [InlineData("pub-layer-1" + PublishedLayerReadFixture.OtherLayerSuffix)]
    public async Task Archive_PrimaryLayerIsWithdrawn_DoesNotTakeTheOtherLayer(string listedFirst)
    {
        _fixture.App.MutateV2Graph(graph =>
        {
            var layers = graph.Publications.Select(static layer => layer.ResourceId != "res-layer-1" || IsTheOther(layer)
                ? layer
                : layer with { IsPrimary = true, Status = layer.Status with { Lifecycle = MetadataV2LifecycleStatus.Retired } });
            return graph with { Publications = [.. layers.OrderByDescending(layer => layer.Metadata.Id == listedFirst)] };
        });

        var archived = await RunAsync("archive", service: null);

        archived.ErrorMessage.Should().Contain("does not say which layer");
    }

    private static bool IsTheOther(MetadataV2Layer layer)
        => layer.Metadata.Id.EndsWith(PublishedLayerReadFixture.OtherLayerSuffix, StringComparison.Ordinal);

    private Task<TileOperationProgress> SeedAsync(string service) => RunAsync("seed", service);

    private async Task<TileOperationProgress> RunAsync(string operation, string? service)
    {
        _ = new SchemaContext { CurrentSchema = _fixture.App.CurrentSchema };
        using var scope = _fixture.App.Services.CreateScope();
        return await TileSeedCachePersistenceTests.ExecuteOperationAsync(
            scope.ServiceProvider, operation, (service, PublishedLayerReadFixture.RelatedLayerId));
    }

    // The entry comes first and carries no filter of its own, so only the layer it lists tells that it is filtered.
    private void ListTheFilteredLayerInStac()
        => _fixture.App.MutateV2Graph(static graph =>
        {
            var listed = graph.Publications.Single(static layer => layer.Metadata.Id == "pub-layer-1");
            return graph with
            {
                Publications =
                [
                    listed with
                    {
                        Metadata = listed.Metadata with { Id = CatalogEntry },
                        PublicationType = MetadataV2LayerType.StacCollection,
                        IsPrimary = false,
                        PermanentFilter = null,
                    },
                    .. graph.Publications,
                ],
            };
        });

    private void RemoveFilterOfTheOtherPublication()
        => _fixture.App.MutateV2Graph(static graph => graph with
        {
            Publications = [.. graph.Publications.Select(static layer =>
                layer.Metadata.Id.EndsWith(PublishedLayerReadFixture.OtherLayerSuffix, StringComparison.Ordinal)
                    ? layer with { PermanentFilter = null }
                    : layer)],
        });

    private async Task<(bool Published, bool Other)> ReadRowsAsync(string tile)
    {
        using var response = await _fixture.App.Client.GetAsync(tile);
        var body = Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync());
        response.StatusCode.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.NoContent], body);
        return (body.Contains(PublishedLayerReadFixture.PublishedChild, StringComparison.Ordinal),
            body.Contains(PublishedLayerReadFixture.OtherChild, StringComparison.Ordinal));
    }
}
