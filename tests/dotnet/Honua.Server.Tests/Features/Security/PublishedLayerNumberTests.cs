// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Security;

// A storage number, a layer number and a dataset name are shared by every layer of a dataset.
[Collection("Database")]
[Operation(Operations.Query)]
public sealed class PublishedLayerNumberTests(PublishedLayerScopeMatrixFixture fixture)
    : IClassFixture<PublishedLayerScopeMatrixFixture>
{
    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiTiles)]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task DatasetTile_FilteredLayerIsThePrimaryOne_StillDrawsTheRowsOfTheOtherLayer()
    {
        const string DatasetTile = "/ogc/tiles/tiles/WebMercatorQuad/8/99/40?f=png";
        using var client = fixture.App.CreateAdminClient();
        fixture.MakePrimary("pub-layer-0");
        var expected = await client.GetByteArrayAsync(new Uri(DatasetTile, UriKind.Relative));

        fixture.MakePrimary("pub-layer-0-filtered");
        try
        {
            var tile = await client.GetByteArrayAsync(new Uri(DatasetTile, UriKind.Relative));

            tile.Should().Equal(expected, "both layers are drawn whichever of them is the primary one");
        }
        finally
        {
            fixture.MakePrimary("pub-layer-0");
        }
    }

    // The address is asked first by a caller who may read the primary layer, so that a kept response would show.
    [IntegrationTheory]
    [Protocol(
        TestProtocols.OgcApiFeatures, TestProtocols.OgcApiTiles, TestProtocols.OgcApiMaps, TestProtocols.ODataV4, TestProtocols.Stac)]
    [Endpoint("GET /odata/Features({layerId})")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    [Endpoint("GET /stac/collections/{collectionId}/items")]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    [InlineData("/odata/Features(0)?$top=1000")]
    [InlineData("/ogc/features/collections/0/items?limit=1000")]
    [InlineData("/ogc/features/collections/0")]
    [InlineData("/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/0")]
    [InlineData("/ogc/maps/collections/0/map?bbox=-123,37,-122,38&width=64&height=64&f=png")]
    [InlineData("/stac/collections/0/items?limit=1000")]
    [InlineData("/tiles/0/0/0/0.mvt")]
    public async Task StorageNumber_CallerMayReadOnlyTheOtherLayer_IsRefusedAfterThePrimaryLayerWasServed(string url)
    {
        var previous = fixture.ShowOnlyTheFilteredLayerToEveryone();
        try
        {
            using var owner = fixture.App.CreateAdminClient();
            using var visitor = fixture.App.CreateClient();
            using var served = await owner.GetAsync(url);
            served.StatusCode.Should().Be(System.Net.HttpStatusCode.OK, await served.Content.ReadAsStringAsync());

            using var primary = await visitor.GetAsync("/ogc/features/collections/pub-layer-0/items");
            primary.StatusCode.Should().Be(System.Net.HttpStatusCode.Unauthorized, "the visitor may not read the primary layer");
            using var refused = await visitor.GetAsync(url);
            using var named = await visitor.GetAsync("/ogc/features/collections/pub-layer-0-filtered/items?limit=1000");

            refused.StatusCode.Should().BeOneOf(System.Net.HttpStatusCode.Unauthorized, System.Net.HttpStatusCode.NotFound);
            (await refused.Content.ReadAsStringAsync()).Should().NotContain(PublishedLayerScopeMatrixFixture.ShownRow)
                .And.NotContain(PublishedLayerScopeMatrixFixture.HiddenRow);
            (await named.Content.ReadAsStringAsync()).Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow)
                .And.NotContain(PublishedLayerScopeMatrixFixture.HiddenRow);
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiMaps)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map/tiles")]
    public async Task MapTileSets_CallerMayReadOnlyTheOtherLayer_LinksLeadBackToThatLayer()
    {
        var previous = fixture.ShowOnlyTheFilteredLayerToEveryone();
        try
        {
            using var visitor = fixture.App.CreateClient();

            var tileSets = await PublishedLayerScopeMatrixFixture.ReadBodyAsync(await visitor.GetAsync("/ogc/maps/collections/pub-layer-0-filtered/map/tiles"));

            tileSets.Should().Contain("/collections/pub-layer-0-filtered/").And.NotContain("/collections/0/");
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.OgcApiFeatures, TestProtocols.OgcApiTiles, TestProtocols.ODataV4, TestProtocols.Stac)]
    [Endpoint("GET /odata/Features({layerId})")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    [Endpoint("GET /stac/collections/{collectionId}/items")]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    [InlineData("/odata/Features(0)?$top=1000")]
    [InlineData("/ogc/features/collections/0/items?limit=1000")]
    [InlineData("/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/0")]
    [InlineData("/stac/collections/0/items?limit=1000")]
    [InlineData("/tiles/0/0/0/0.mvt")]
    public async Task StorageNumber_AnotherLayerBecomesPrimary_EveryProtocolFollowsWithoutAKeptResponse(string url)
    {
        using var client = fixture.App.CreateClient();
        fixture.MakePrimary("pub-layer-0");
        var whole = await PublishedLayerScopeMatrixFixture.ReadBodyAsync(await client.GetAsync(url));

        fixture.MakePrimary("pub-layer-0-filtered");
        try
        {
            var narrowed = await PublishedLayerScopeMatrixFixture.ReadBodyAsync(await client.GetAsync(url));

            whole.Should().Contain(PublishedLayerScopeMatrixFixture.HiddenRow);
            narrowed.Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow).And.NotContain(PublishedLayerScopeMatrixFixture.HiddenRow);
        }
        finally
        {
            fixture.MakePrimary("pub-layer-0");
        }
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    [InlineData(LayerView.Unfiltered, 0)]
    [InlineData(LayerView.Filtered, PublishedLayerScopeMatrixFixture.FilteredIndex)]
    public async Task TileJson_DatasetPublishedWithAndWithoutAFilter_NamesTheTilesOfTheLayer(LayerView view, int number)
    {
        using var client = fixture.App.CreateAdminClient();
        using var tileJson = JsonDocument.Parse(await client.GetStringAsync(fixture.Address("/tiles/{layer}/tile.json", view)));

        tileJson.RootElement.GetProperty("tiles")[0].GetString().Should().Contain($"/tiles/{number}/{{z}}/{{x}}/{{y}}.mvt");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    public async Task TileJson_AnotherLayerBecomesPrimary_DescribesThatLayer()
    {
        using var visitor = fixture.App.CreateClient();
        fixture.MakePrimary("pub-layer-0");
        var before = await visitor.GetStringAsync("/tiles/0/tile.json");

        fixture.MakePrimary("pub-layer-0-filtered");
        try
        {
            before.Should().Contain("/api/styles/pub-layer-0.json");
            (await visitor.GetStringAsync("/tiles/0/tile.json")).Should().Contain("/api/styles/pub-layer-0-filtered.json");
        }
        finally
        {
            fixture.MakePrimary("pub-layer-0");
        }
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.OgcApiTiles, TestProtocols.FeatureServer)]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    [InlineData("/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/0")]
    [InlineData("/tiles/0/0/0/0.mvt")]
    public async Task StorageNumber_AnotherLayerBecomesPrimary_KeptResponseIsNotReplayed(string url)
    {
        using var visitor = fixture.App.CreateClient();
        fixture.MakePrimary("pub-layer-0");
        await visitor.GetByteArrayAsync(url);
        using var kept = await visitor.GetAsync(url);

        fixture.MakePrimary("pub-layer-0-filtered");
        try
        {
            using var fresh = await visitor.GetAsync(url);

            kept.Headers.GetValues("Cache-Status").Should().ContainSingle().Which.Should().Contain("; hit");
            fresh.Headers.GetValues("Cache-Status").Should().ContainSingle().Which.Should().NotContain("; hit");
            (await fresh.Content.ReadAsByteArrayAsync()).Should().NotEqual(await kept.Content.ReadAsByteArrayAsync());
        }
        finally
        {
            fixture.MakePrimary("pub-layer-0");
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.ODataV4, TestProtocols.OgcApiFeatures)]
    [Endpoint("GET /odata/Features({layerId})")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /ogc/features/collections")]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task Rows_StorageNumberOfADatasetWithDifferentLayers_AreRefusedUntilALayerIsNamed()
    {
        var previous = fixture.LeaveStorageNumberToNoLayer();
        try
        {
            using var client = fixture.App.CreateAdminClient();
            var datasetName = previous.Resources.Single(static resource => resource.Metadata.Id == "res-layer-0").Metadata.Name;
            var statuses = new Dictionary<string, System.Net.HttpStatusCode>();
            foreach (var url in AddressesByNumberOrName(datasetName))
            {
                using var refused = await client.GetAsync(url);
                statuses[url] = refused.StatusCode;
            }

            statuses.Should().AllSatisfy(static answer => answer.Value.Should().Be(System.Net.HttpStatusCode.BadRequest, answer.Key));

            using var listing = JsonDocument.Parse(await client.GetStringAsync("/ogc/features/collections?f=json"));
            var collectionIds = listing.RootElement.GetProperty("collections").EnumerateArray()
                .Select(static collection => collection.GetProperty("id").GetString()).ToArray();
            collectionIds.Should().Contain("pub-layer-0").And.NotContain("0");
            await ExpectEachNamedLayerToServeItsRowsAsync(client);
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Endpoint("POST /api/v1/analysis/content/definitions/{definitionId}/versions/{contentVersion}/preview")]
    public async Task SavedQueryPreview_PrimaryLayerIsWithdrawn_AsksForTheLayer()
    {
        using var client = fixture.App.CreateAdminClient();
        using var created = await client.PostAsJsonAsync(
            "/api/v1/analysis/content/definitions",
            new { name = "By number", kind = "savedQuery", savedQuery = new { layerId = 0, previewLimit = 10 } });
        using var definition = JsonDocument.Parse(await PublishedLayerScopeMatrixFixture.ReadBodyAsync(created));
        var id = definition.RootElement.GetProperty("item").GetProperty("itemId").GetString();
        var previous = fixture.WithdrawUnfilteredLayer();
        try
        {
            using var preview = await client.PostAsJsonAsync($"/api/v1/analysis/content/definitions/{id}/versions/1/preview", new { limit = 10 });

            var answer = await preview.Content.ReadAsStringAsync();
            preview.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest, answer);
            answer.Should().NotContain(PublishedLayerScopeMatrixFixture.ShownRow);
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }

    private async Task ExpectEachNamedLayerToServeItsRowsAsync(HttpClient client)
    {
        foreach (var view in Enum.GetValues<LayerView>())
        {
            var id = fixture.Address("pub-layer-0{suffix}", view);
            var rows = await client.GetStringAsync($"/ogc/features/collections/{id}/items?limit=1000");
            rows.Contains(PublishedLayerScopeMatrixFixture.HiddenRow, StringComparison.Ordinal).Should().Be(view == LayerView.Unfiltered);
        }
    }

    private static string[] AddressesByNumberOrName(string datasetName) =>
    [
        "/odata/Features(0)",
        "/ogc/features/collections/0",
        "/ogc/features/collections/0/queryables",
        "/ogc/features/collections/0/items",
        "/ogc/features/collections/0/items/1",
        "/ogc/tiles/collections/0",
        "/ogc/maps/collections/0/map?bbox=-123,37,-122,38&width=64&height=64&f=png",
        "/stac/collections/0",
        "/stac/collections/0/queryables",
        "/stac/collections/0/items",
        "/tiles/0/0/0/0.mvt",
        $"/ogc/features/collections/{datasetName}",
        $"/ogc/features/collections/{datasetName}/queryables",
        $"/ogc/features/collections/{datasetName}/items",
        $"/ogc/tiles/collections/{datasetName}/tiles/WebMercatorQuad/0/0/0",
    ];
}
