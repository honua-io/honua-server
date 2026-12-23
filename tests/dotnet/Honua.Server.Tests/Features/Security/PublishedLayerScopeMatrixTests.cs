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

// One dataset, published by one service without a filter and by another with one. Every surface that reads it has to
// return all rows through the first layer and only the matching rows through the second.
public sealed class PublishedLayerScopeMatrixFixture : IAsyncLifetime
{
    public const string ShownRow = "scope-shown";
    public const string HiddenRow = "scope-hidden";
    public const string FilteredService = "filtered-view";
    public const int FilteredIndex = 41;
    private const string FilteredSuffix = "-filtered";

    public WebAppFixture App { get; } = new WebAppFixture().WithTestLicense(HonuaEdition.Pro).WithTestAuthorization();

    public long AllRows { get; private set; }

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        await InsertRowAsync(ShownRow, 37.45, "2001-01-01T00:00:00Z");
        await InsertRowAsync(HiddenRow, 37.55, "1950-01-01T00:00:00Z");
        AllRows = await App.CountStoredFeaturesAsync(WebAppFixture.TestLayerId);
        App.MutateV2Graph(AddFilteredLayer);
    }

    public Task DisposeAsync() => App.DisposeAsync();

    public void MakePrimary(string layerId) => App.MutateV2Graph(graph => graph with
    {
        Publications =
        [
            .. graph.Publications.Select(layer => layer.Metadata.Id is "pub-layer-0" or "pub-layer-0-filtered"
                ? layer with { IsPrimary = layer.Metadata.Id == layerId }
                : layer),
        ],
    });

    public void SetDatasetFilter(MetadataV2PermanentFilter? filter) => App.MutateV2Graph(graph => graph with
    {
        Resources = [.. graph.Resources.Select(resource => resource.Metadata.Id == "res-layer-0" ? resource with { PermanentFilter = filter } : resource)],
    });

    // The storage layer number of the dataset is 0, which is also the layer number of the unfiltered layer. Here neither
    // layer has that number or is the primary one. Returns the graph to restore.
    public MetadataV2Graph LeaveStorageNumberToNoLayer()
    {
        MetadataV2Graph? previous = null;
        App.MutateV2Graph(graph =>
        {
            previous = graph;
            return graph with
            {
                Publications =
                [
                    .. graph.Publications.Select(layer => layer.ResourceId != "res-layer-0"
                        ? layer
                        : layer.LayerIndex == FilteredIndex
                            ? layer with { IsPrimary = false }
                            : layer with { IsPrimary = false, LayerIndex = 7, ServiceLocalId = "7" }),
                ],
            };
        });
        return previous!;
    }

    public void RestrictUnfilteredLayerTo(string? role) => App.MutateV2Graph(graph =>
    {
        var hosts = graph.Publications
            .Where(static layer => layer.ResourceId == "res-layer-0" && !layer.Metadata.Id.EndsWith(FilteredSuffix, StringComparison.Ordinal))
            .Select(static layer => layer.ServiceId)
            .ToHashSet(StringComparer.Ordinal);
        return graph with
        {
            Services =
            [
                .. graph.Services.Select(service => hosts.Contains(service.Metadata.Id)
                    ? service with { AccessPolicy = role is null ? null : new AccessPolicy { AllowedRoles = [role] } }
                    : service),
            ],
        };
    });

    // Returns the graph to restore.
    public MetadataV2Graph ShowOnlyTheFilteredLayerToEveryone()
    {
        MetadataV2Graph? previous = null;
        App.MutateV2Graph(graph =>
        {
            previous = graph;
            var hosts = graph.Publications.Where(static layer => layer.ResourceId == "res-layer-0")
                .Select(static layer => layer.ServiceId).ToHashSet(StringComparer.Ordinal);
            return graph with
            {
                Services =
                [
                    .. graph.Services.Select(service => hosts.Contains(service.Metadata.Id)
                        ? service with
                        {
                            AccessPolicy = new AccessPolicy { AllowAnonymous = service.Metadata.Id.EndsWith(FilteredSuffix, StringComparison.Ordinal) },
                        }
                        : service),
                ],
            };
        });
        return previous!;
    }

    // Requests read the graph of the test's own schema; work outside a request, such as the refresh of a stream's
    // routes, reads the default one.
    public void ShowLayersToBackgroundWork()
    {
        MetadataV2Graph? current = null;
        App.MutateV2Graph(graph => current = graph);
        ((TestMetadataV2GraphProvider)App.GetService<IMetadataV2GraphProvider>()).SetGraph(current!);
    }

    public string Address(string template, bool filtered) => template
        .Replace("{service}", filtered ? FilteredService : WebAppFixture.TestServiceId, StringComparison.Ordinal)
        .Replace("{layer}", filtered ? "41" : "0", StringComparison.Ordinal)
        .Replace("{suffix}", filtered ? FilteredSuffix : string.Empty, StringComparison.Ordinal);

    private Task InsertRowAsync(string name, double latitude, string timestamp)
        => App.Postgres.ExecuteAsync(
            FormattableString.Invariant($$"""
                INSERT INTO features (layer_id, geometry, attributes)
                VALUES (0, ST_SetSRID(ST_MakePoint(-122.5, {{latitude}}), 4326),
                    jsonb_build_object('name', '{{name}}', 'timestamp', '{{timestamp}}'));
                """),
            App.CurrentSchema);

    // The test graph serves each protocol family from a service of its own, all under one public name.
    private static MetadataV2Graph AddFilteredLayer(MetadataV2Graph graph)
    {
        var layers = graph.Publications.Where(static layer => layer.ResourceId == "res-layer-0").ToArray();
        var hosts = layers.Select(static layer => layer.ServiceId).ToHashSet(StringComparer.Ordinal);
        return graph with
        {
            Services =
            [
                .. graph.Services,
                .. graph.Services.Where(service => hosts.Contains(service.Metadata.Id)).Select(static service => service with
                {
                    Metadata = service.Metadata with { Id = service.Metadata.Id + FilteredSuffix, Name = FilteredService },
                    PublicName = null,
                }),
            ],
            Publications =
            [
                .. graph.Publications.Select(static layer => layer.Metadata.Id == "pub-layer-0" ? layer with { IsPrimary = true } : layer),
                .. layers.Select(static layer => layer with
                {
                    Metadata = layer.Metadata with { Id = layer.Metadata.Id + FilteredSuffix },
                    ServiceId = layer.ServiceId + FilteredSuffix,
                    ServiceLocalId = "41",
                    LayerIndex = FilteredIndex,
                    IsPrimary = false,
                    PermanentFilter = new MetadataV2PermanentFilter { Expression = $"name = '{ShownRow}'" },
                }),
            ],
        };
    }
}

[Collection("Database")]
[Operation(Operations.Query)]
public sealed class PublishedLayerScopeMatrixTests(PublishedLayerScopeMatrixFixture fixture)
    : IClassFixture<PublishedLayerScopeMatrixFixture>
{
    private const string Rest = "/rest/services/{service}/FeatureServer/{layer}";
    private const string Wfs = "/wfs?service=WFS&version=2.0.0&request=GetFeature&typeNames={service}:Test_Layer&count=1000";
    private const string Items = "/ogc/features/collections/pub-layer-0{suffix}/items?limit=1000";
    private const string UniqueNames = "%7B%22type%22%3A%22uniqueValueDef%22%2C%22uniqueValueFields%22%3A%5B%22name%22%5D%7D";
    private const string NameBins = "%7B%22classificationBin%22%3A%7B%22field%22%3A%22name%22%7D%7D";
    private const string MapExtent = "geometryType=esriGeometryPoint&geometry=-122.5,37.5&mapExtent=-123,37,-122,38&imageDisplay=400,400,96&sr=4326";
    private const string FeatureInfo =
        "SERVICE=WMS&REQUEST=GetFeatureInfo&VERSION=1.3.0&CRS=CRS:84&BBOX=-123,37,-122,38&WIDTH=8&HEIGHT=8&I=4&J=4&TIME=1900-01-01/2030-01-01&FEATURE_COUNT=50&INFO_FORMAT=application/json";

    [IntegrationTheory]
    [Protocol(
        TestProtocols.FeatureServer, TestProtocols.MapServer, TestProtocols.OgcApiFeatures, TestProtocols.ODataV4,
        TestProtocols.Stac, TestProtocols.Wfs20, TestProtocols.Admin)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /odata/Features({layerId})")]
    [Endpoint("GET /stac/collections/{collectionId}/items")]
    [InlineData("query", Rest + "/query?where=1%3D1&outFields=name&f=json")]
    [InlineData("query geojson", Rest + "/query?where=1%3D1&outFields=name&f=geojson")]
    [InlineData("query pbf", Rest + "/query?where=1%3D1&outFields=name&f=pbf")]
    [InlineData("query statistics", Rest + "/query?f=json&groupByFieldsForStatistics=name&outStatistics=%5B%7B%22statisticType%22%3A%22count%22%2C%22onStatisticField%22%3A%22name%22%2C%22outStatisticFieldName%22%3A%22n%22%7D%5D")]
    [InlineData("query distinct", Rest + "/query?where=1%3D1&outFields=name&returnDistinctValues=true&returnGeometry=false&f=json")]
    [InlineData("query bins", Rest + "/queryBins?f=json&bin=" + NameBins)]
    [InlineData("generate renderer", Rest + "/generateRenderer?f=json&classificationDef=" + UniqueNames)]
    [InlineData("service query", "/rest/services/{service}/FeatureServer/query?layerDefs=%7B%22{layer}%22%3A%221%3D1%22%7D&outFields=name&f=json")]
    [InlineData("map query", "/rest/services/{service}/MapServer/{layer}/query?where=1%3D1&outFields=name&f=json")]
    [InlineData("map identify", "/rest/services/{service}/MapServer/identify?f=json&tolerance=40&layers=all:{layer}&" + MapExtent)]
    [InlineData("map find", "/rest/services/{service}/MapServer/find?searchText=scope-&layers={layer}&searchFields=name&f=json")]
    [InlineData("items", Items + "&f=json")]
    [InlineData("items csv", Items + "&f=csv")]
    [InlineData("items gml", Items + "&f=gml")]
    [InlineData("odata query", "/odata/Features({layer})?$top=1000")]
    [InlineData("odata search", "/odata/Features({layer})/$search?$search=scope")]
    [InlineData("odata apply", "/odata/Features({layer})/$apply?$apply=groupby((name))")]
    [InlineData("stac items", "/stac/collections/pub-stac-0{suffix}/items?limit=1000")]
    [InlineData("stac search", "/stac/search?collections=pub-stac-0{suffix}&limit=1000")]
    [InlineData("wfs", Wfs)]
    [InlineData("wfs geojson", Wfs + "&outputFormat=application/geo%2Bjson")]
    [InlineData("wms feature info", "/ogc/services/{service}/wms?LAYERS={service}:Test_Layer&QUERY_LAYERS={service}:Test_Layer&" + FeatureInfo)]
    [InlineData("admin export", "/api/v1/admin/services/{service}/layers/{layer}/export?format=csv")]
    [InlineData("vector tile", "/tiles/{layer}/8/40/99.mvt")]
    [InlineData("ogc tile", "/ogc/tiles/collections/pub-layer-0{suffix}/tiles/WebMercatorQuad/8/99/40?f=mvt")]
    public async Task Rows_DatasetPublishedWithAndWithoutAFilter_FollowTheLayerThatWasAsked(string surface, string url)
    {
        var all = await ReadAsync(url, filtered: false);
        var some = await ReadAsync(url, filtered: true);

        all.Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow, surface)
            .And.Contain(PublishedLayerScopeMatrixFixture.HiddenRow, "the layer without a filter shows every row ({0})", surface);
        some.Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow, surface)
            .And.NotContain(PublishedLayerScopeMatrixFixture.HiddenRow, "the filtered layer hides it ({0})", surface);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Endpoint("POST /api/v1/admin/metadata/layers/{storageLayerId}/suggest-style")]
    public async Task SuggestStyle_DatasetHasAFilter_ReadsEveryRowOfTheDatasetThatTheFilterAdmits()
    {
        (await SuggestStyleByNameAsync()).Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow)
            .And.Contain(PublishedLayerScopeMatrixFixture.HiddenRow, "no published layer narrows a reading of the dataset");

        fixture.SetDatasetFilter(new MetadataV2PermanentFilter { Expression = $"name <> '{PublishedLayerScopeMatrixFixture.HiddenRow}'" });
        try
        {
            (await SuggestStyleByNameAsync()).Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow)
                .And.NotContain(PublishedLayerScopeMatrixFixture.HiddenRow);
        }
        finally
        {
            fixture.SetDatasetFilter(null);
        }
    }

    private async Task<string> SuggestStyleByNameAsync()
    {
        using var client = fixture.App.CreateAdminClient();
        using var response = await client.PostAsJsonAsync(
            $"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/suggest-style",
            new { preferredField = "name", classCount = 12 });
        return await response.Content.ReadAsStringAsync();
    }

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

            var tileSets = await ReadBodyAsync(await visitor.GetAsync("/ogc/maps/collections/pub-layer-0-filtered/map/tiles"));

            tileSets.Should().Contain("/collections/pub-layer-0-filtered/").And.NotContain("/collections/0/");
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Stac)]
    [Endpoint("GET /stac/search")]
    public async Task StacSearch_BothCollectionsOfOneDataset_ReturnsTheItemsOfEach()
    {
        using var client = fixture.App.CreateAdminClient();

        using var found = JsonDocument.Parse(
            await ReadBodyAsync(await client.GetAsync("/stac/search?collections=0,pub-stac-0-filtered&limit=1000")));

        found.RootElement.GetProperty("features").EnumerateArray()
            .CountBy(static item => item.GetProperty("collection").GetString()!)
            .Should().BeEquivalentTo(new Dictionary<string, int> { ["0"] = (int)fixture.AllRows, ["pub-stac-0-filtered"] = 1 });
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
        var whole = await ReadBodyAsync(await client.GetAsync(url));

        fixture.MakePrimary("pub-layer-0-filtered");
        try
        {
            var narrowed = await ReadBodyAsync(await client.GetAsync(url));

            whole.Should().Contain(PublishedLayerScopeMatrixFixture.HiddenRow);
            narrowed.Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow).And.NotContain(PublishedLayerScopeMatrixFixture.HiddenRow);
        }
        finally
        {
            fixture.MakePrimary("pub-layer-0");
        }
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

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures, TestProtocols.ODataV4, TestProtocols.Wfs20)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/getEstimates")]
    [InlineData("count", Rest + "/query?where=1%3D1&returnCountOnly=true&f=json", "count")]
    [InlineData("extent count", Rest + "/query?where=1%3D1&returnExtentOnly=true&returnCountOnly=true&f=json", "count")]
    [InlineData("layer estimates", Rest + "/getEstimates?f=json", "count")]
    [InlineData("service estimates", "/rest/services/{service}/FeatureServer/getEstimates?f=json&layers={layer}", "layers.0.count")]
    [InlineData("items matched", Items + "&f=json", "numberMatched")]
    [InlineData("odata count", "/odata/Features({layer})?$count=true&$top=1", "@odata.count")]
    public async Task Counts_DatasetPublishedWithAndWithoutAFilter_FollowTheLayerThatWasAsked(string surface, string url, string count)
    {
        var all = await ReadAsync(url, filtered: false);
        var some = await ReadAsync(url, filtered: true);

        NumberAt(all, count).Should().Be(fixture.AllRows, "{0}: {1}", surface, all);
        NumberAt(some, count).Should().Be(1, "{0}: {1}", surface, some);
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures, TestProtocols.Stac)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/temporalExtent")]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    [InlineData("temporal extent", Rest + "/temporalExtent?f=json")]
    [InlineData("collection", "/ogc/features/collections/pub-layer-0{suffix}?f=json")]
    [InlineData("tile collection", "/ogc/tiles/collections/pub-layer-0{suffix}?f=json")]
    [InlineData("stac collection", "/stac/collections/pub-stac-0{suffix}")]
    [InlineData("wms capabilities", "/ogc/services/{service}/wms?SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.3.0")]
    [InlineData("wmts capabilities", "/ogc/services/{service}/wmts?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=1.0.0")]
    public async Task TimeExtent_DatasetPublishedWithAndWithoutAFilter_FollowsTheLayerThatWasAsked(string surface, string url)
    {
        (await ReadAsync(url, filtered: false)).Should().Contain("1950-01-01", surface);
        (await ReadAsync(url, filtered: true)).Should().Contain("2001-01-01", surface).And.NotContain("1950-01-01", surface);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiFeatures)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/aggregate")]
    public async Task Aggregate_DatasetPublishedWithAndWithoutAFilter_CountsTheRowsOfTheLayerThatWasAsked()
    {
        const string url = "/ogc/features/collections/pub-layer-0{suffix}/aggregate";
        const string body = """{"figures":{"rows":{"kind":"count"}}}""";

        var all = await PostAsync(url, body, filtered: false);
        var some = await PostAsync(url, body, filtered: true);

        NumberAt(all, "figures.rows.value").Should().Be(fixture.AllRows, all);
        NumberAt(some, "figures.rows.value").Should().Be(1, some);
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.SpatialAnalytics)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/clusters")]
    [Endpoint("POST /ogc/features/collections/{collectionId}/spatial-join")]
    [InlineData("clusters", """{"algorithm":"dbscan","eps":50000,"minPoints":1}""")]
    [InlineData("spatial-join", """{"joinLayerId":1,"predicate":"intersects"}""")]
    public async Task SpatialAnalysis_DatasetPublishedWithAndWithoutAFilter_ReadsTheRowsOfTheLayerThatWasAsked(string analysis, string body)
    {
        var url = $"/ogc/features/collections/pub-layer-0{{suffix}}/{analysis}";

        var all = await PostAsync(url, body, filtered: false);
        var some = await PostAsync(url, body, filtered: true);

        all.Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow).And.Contain(PublishedLayerScopeMatrixFixture.HiddenRow);
        some.Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow).And.NotContain(PublishedLayerScopeMatrixFixture.HiddenRow);
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.Grpc)]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeatures")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    [InlineData(WebAppFixture.TestServiceId, 0, true)]
    [InlineData(PublishedLayerScopeMatrixFixture.FilteredService, PublishedLayerScopeMatrixFixture.FilteredIndex, false)]
    public async Task GrpcQuery_DatasetPublishedWithAndWithoutAFilter_ReturnsTheRowsOfTheLayerThatWasAsked(
        string service, int layer, bool showsHiddenRow)
    {
        using var client = new FeatureServiceGrpcClient(fixture.App);

        var response = await client.Service.QueryFeaturesAsync(
            new Proto.QueryFeaturesRequest { ServiceId = service, LayerId = layer, Where = "1=1", OutFields = { "name" } },
            client.Headers);

        var names = response.Features.Select(static feature => feature.Attributes["name"].StringValue).ToArray();
        names.Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow);
        names.Contains(PublishedLayerScopeMatrixFixture.HiddenRow).Should().Be(showsHiddenRow);
    }

    private async Task<string> ReadAsync(string template, bool filtered)
        => await ReadBodyAsync(await fixture.App.CreateAdminClient().GetAsync(fixture.Address(template, filtered)));

    private async Task<string> PostAsync(string template, string body, bool filtered)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        return await ReadBodyAsync(await fixture.App.CreateAdminClient().PostAsync(fixture.Address(template, filtered), content));
    }

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var bytes = await response.Content.ReadAsByteArrayAsync();
            if (response.Content.Headers.ContentEncoding.Contains("gzip") || bytes is [0x1F, 0x8B, ..])
            {
                using var unzipped = new MemoryStream();
                await using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
                await gzip.CopyToAsync(unzipped);
                bytes = unzipped.ToArray();
            }

            var body = Encoding.UTF8.GetString(bytes);
            response.IsSuccessStatusCode.Should().BeTrue("{0} {1}: {2}", response.StatusCode, response.RequestMessage?.RequestUri, body);
            return body;
        }
    }

    private static long NumberAt(string json, string path)
    {
        using var document = JsonDocument.Parse(json);
        return path.Split(path.StartsWith('@') ? '\n' : '.')
            .Aggregate(document.RootElement, static (element, step) => element.ValueKind == JsonValueKind.Array
                ? element[int.Parse(step, System.Globalization.CultureInfo.InvariantCulture)]
                : element.GetProperty(step))
            .GetInt64();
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
            foreach (var url in new[]
                {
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
                })
            {
                using var refused = await client.GetAsync(url);
                statuses[url] = refused.StatusCode;
            }

            statuses.Should().AllSatisfy(static answer => answer.Value.Should().Be(System.Net.HttpStatusCode.BadRequest, answer.Key));

            using var listing = JsonDocument.Parse(await client.GetStringAsync("/ogc/features/collections?f=json"));
            var collectionIds = listing.RootElement.GetProperty("collections").EnumerateArray()
                .Select(static collection => collection.GetProperty("id").GetString()).ToArray();
            collectionIds.Should().Contain("pub-layer-0").And.NotContain("0");
            foreach (var filtered in new[] { false, true })
            {
                var id = fixture.Address("pub-layer-0{suffix}", filtered);
                var rows = await client.GetStringAsync($"/ogc/features/collections/{id}/items?limit=1000");
                rows.Contains(PublishedLayerScopeMatrixFixture.HiddenRow, StringComparison.Ordinal).Should().Be(!filtered);
            }
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }
}
