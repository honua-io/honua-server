// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Grpc.Core;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Geoprocessing;
using Honua.Infrastructure.Middleware;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Security;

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
        var all = await ReadAsync(url, LayerView.Unfiltered);
        var some = await ReadAsync(url, LayerView.Filtered);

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

    [IntegrationTheory]
    [Protocol(TestProtocols.Wfs20)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wfs")]
    [InlineData("version=2.0.0&request=GetCapabilities")]
    [InlineData("version=1.1.0&request=GetCapabilities")]
    [InlineData("version=1.0.0&request=GetCapabilities")]
    [InlineData("version=2.0.0&request=DescribeFeatureType")]
    public async Task WfsListing_DatasetPublishedWithAndWithoutAFilter_NamesBothLayers(string request)
    {
        using var client = fixture.App.CreateAdminClient();

        var listing = await PublishedLayerScopeMatrixFixture.ReadBodyAsync(await client.GetAsync($"/wfs?service=WFS&{request}"));

        // A schema refers to the types of another namespace by their DescribeFeatureType address.
        Uri.UnescapeDataString(listing).Should().Contain($"{WebAppFixture.TestServiceId}:Test_Layer")
            .And.Contain($"{PublishedLayerScopeMatrixFixture.FilteredService}:Test_Layer");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Stac)]
    [Endpoint("GET /stac/search")]
    public async Task StacSearch_BothCollectionsOfOneDataset_ReturnsTheItemsOfEach()
    {
        using var client = fixture.App.CreateAdminClient();

        using var found = JsonDocument.Parse(
            await PublishedLayerScopeMatrixFixture.ReadBodyAsync(await client.GetAsync("/stac/search?collections=0,pub-stac-0-filtered&limit=1000")));

        found.RootElement.GetProperty("features").EnumerateArray()
            .CountBy(static item => item.GetProperty("collection").GetString()!)
            .Should().BeEquivalentTo(new Dictionary<string, int> { ["0"] = (int)fixture.AllRows, ["pub-stac-0-filtered"] = 1 });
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
        var all = await ReadAsync(url, LayerView.Unfiltered);
        var some = await ReadAsync(url, LayerView.Filtered);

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
        (await ReadAsync(url, LayerView.Unfiltered)).Should().Contain("1950-01-01", surface);
        (await ReadAsync(url, LayerView.Filtered)).Should().Contain("2001-01-01", surface).And.NotContain("1950-01-01", surface);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiFeatures)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/aggregate")]
    public async Task Aggregate_DatasetPublishedWithAndWithoutAFilter_CountsTheRowsOfTheLayerThatWasAsked()
    {
        const string url = "/ogc/features/collections/pub-layer-0{suffix}/aggregate";
        const string body = """{"figures":{"rows":{"kind":"count"}}}""";

        var all = await PostAsync(url, body, LayerView.Unfiltered);
        var some = await PostAsync(url, body, LayerView.Filtered);

        NumberAt(all, "figures.rows.value").Should().Be(fixture.AllRows, all);
        NumberAt(some, "figures.rows.value").Should().Be(1, some);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiFeatures)]
    [Endpoint("POST /ogc/features/query")]
    public async Task AdHocQuery_DatasetPublishedWithAndWithoutAFilter_ReadsTheRowsOfTheLayerThatWasAsked()
    {
        var all = await QueryAsync(LayerView.Unfiltered);
        var some = await QueryAsync(LayerView.Filtered);

        NumberAt(all, "numberMatched").Should().Be(fixture.AllRows, all);
        NumberAt(some, "numberMatched").Should().Be(1, some);
        some.Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow).And.NotContain(PublishedLayerScopeMatrixFixture.HiddenRow);

        Task<string> QueryAsync(LayerView view)
            => PostAsync("/ogc/features/query", fixture.Address("""{"collections":["pub-layer-0{suffix}"]}""", view), view);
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

        var all = await PostAsync(url, body, LayerView.Unfiltered);
        var some = await PostAsync(url, body, LayerView.Filtered);

        all.Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow).And.Contain(PublishedLayerScopeMatrixFixture.HiddenRow);
        some.Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow).And.NotContain(PublishedLayerScopeMatrixFixture.HiddenRow);
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.Grpc)]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeatures")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    [InlineData(WebAppFixture.TestServiceId, 0, 1)]
    [InlineData(PublishedLayerScopeMatrixFixture.FilteredService, PublishedLayerScopeMatrixFixture.FilteredIndex, 0)]
    public async Task GrpcQuery_DatasetPublishedWithAndWithoutAFilter_ReturnsTheRowsOfTheLayerThatWasAsked(
        string service, int layer, int hiddenRows)
    {
        using var client = new FeatureServiceGrpcClient(fixture.App);

        var response = await client.Service.QueryFeaturesAsync(
            new Proto.QueryFeaturesRequest { ServiceId = service, LayerId = layer, Where = "1=1", OutFields = { "name" } },
            client.Headers);

        var names = response.Features.Select(static feature => feature.Attributes["name"].StringValue).ToArray();
        names.Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow);
        names.Count(static name => name == PublishedLayerScopeMatrixFixture.HiddenRow).Should().Be(hiddenRows);
    }

    // The visitor is not signed in. Only the services of the filtered layer admit anyone; the others admit no one but the owner.
    [IntegrationTheory]
    [Protocol(
        TestProtocols.FeatureServer, TestProtocols.MapServer, TestProtocols.ODataV4, TestProtocols.Stac, TestProtocols.Wfs20,
        TestProtocols.Wms13, TestProtocols.Wmts10, TestProtocols.OgcApiFeatures)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /odata/Features({layerId})")]
    [Endpoint("GET /stac/collections/{collectionId}/items")]
    [InlineData(Rest + "/query?where=1%3D1&outFields=name&f=json", PublishedLayerScopeMatrixFixture.ShownRow)]
    [InlineData("/rest/services/{service}/MapServer/{layer}/query?where=1%3D1&outFields=name&f=json", PublishedLayerScopeMatrixFixture.ShownRow)]
    [InlineData("/rest/services/{service}/MapServer/identify?f=json&tolerance=40&layers=all:{layer}&" + MapExtent, PublishedLayerScopeMatrixFixture.ShownRow)]
    [InlineData(Items + "&f=json", PublishedLayerScopeMatrixFixture.ShownRow)]
    [InlineData("/odata/Features({layer})?$top=1000", PublishedLayerScopeMatrixFixture.ShownRow)]
    [InlineData("/stac/collections/pub-stac-0{suffix}/items?limit=1000", PublishedLayerScopeMatrixFixture.ShownRow)]
    [InlineData(Wfs, PublishedLayerScopeMatrixFixture.ShownRow)]
    [InlineData("/ogc/services/{service}/wms?LAYERS={service}:Test_Layer&QUERY_LAYERS={service}:Test_Layer&" + FeatureInfo, PublishedLayerScopeMatrixFixture.ShownRow)]
    [InlineData("/ogc/services/{service}/wmts?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=1.0.0", "TileMatrixSetLink")]
    [InlineData("/ogc/tiles/collections/pub-layer-0{suffix}/tiles/WebMercatorQuad/8/99/40?f=mvt", PublishedLayerScopeMatrixFixture.ShownRow)]
    public async Task Layer_CallerMayReadOnlyTheOtherLayer_IsRefusedAndTheOtherLayerIsServed(string url, string served)
    {
        var previous = fixture.ShowOnlyTheFilteredLayerToEveryone();
        try
        {
            using var owner = fixture.App.CreateAdminClient();
            using var visitor = fixture.App.CreateClient();
            using var ownersAnswer = await owner.GetAsync(fixture.Address(url, LayerView.Unfiltered));
            ownersAnswer.IsSuccessStatusCode.Should().BeTrue("the owner may read the layer and fills any cache first");

            using var refused = await visitor.GetAsync(fixture.Address(url, LayerView.Unfiltered));
            using var other = await visitor.GetAsync(fixture.Address(url, LayerView.Filtered));

            var answer = await refused.Content.ReadAsStringAsync();
            (refused.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound
                || answer.Contains("\"code\":499", StringComparison.Ordinal)
                || answer.Contains("AccessDenied", StringComparison.Ordinal)).Should().BeTrue("{0}: {1}", refused.StatusCode, answer);
            answer.Should().NotContain(PublishedLayerScopeMatrixFixture.ShownRow).And.NotContain(PublishedLayerScopeMatrixFixture.HiddenRow);
            (await PublishedLayerScopeMatrixFixture.ReadBodyAsync(other)).Should().Contain(served).And.NotContain(PublishedLayerScopeMatrixFixture.HiddenRow);
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Grpc)]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeatures")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    public async Task GrpcQuery_CallerMayReadOnlyTheOtherLayer_IsRefusedAndTheOtherLayerIsServed()
    {
        var previous = fixture.ShowOnlyTheFilteredLayerToEveryone();
        try
        {
            using var visitor = new FeatureServiceGrpcClient(fixture.App);
            Task<string[]> NamesAsync(string service, int layer) => QueryNamesAsync(visitor, service, layer);

            var primary = () => NamesAsync(WebAppFixture.TestServiceId, 0);

            (await primary.Should().ThrowAsync<RpcException>()).Which.StatusCode
                .Should().BeOneOf(StatusCode.Unauthenticated, StatusCode.PermissionDenied, StatusCode.NotFound);
            (await NamesAsync(PublishedLayerScopeMatrixFixture.FilteredService, PublishedLayerScopeMatrixFixture.FilteredIndex))
                .Should().Equal(PublishedLayerScopeMatrixFixture.ShownRow);
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }

    private static async Task<string[]> QueryNamesAsync(FeatureServiceGrpcClient client, string service, int layer)
    {
        var response = await client.Service.QueryFeaturesAsync(
            new Proto.QueryFeaturesRequest { ServiceId = service, LayerId = layer, Where = "1=1", OutFields = { "name" } },
            client.Headers);
        return [.. response.Features.Select(static feature => feature.Attributes["name"].StringValue)];
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Mcp)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task QueryFeaturesTool_CallerMayReadOnlyTheOtherLayer_IsRefusedAndTheOtherLayerIsServed()
    {
        fixture.RestrictUnfilteredLayerTo("dataset-owner");
        try
        {
            var primary = () => QueryThroughToolAsync(WebAppFixture.TestServiceId, 0, "analyst");

            await primary.Should().ThrowAsync<GeoprocessingAuthorizationException>()
                .Where(ex => !ex.RequiresAuthentication && ex.Message.Contains("read access", StringComparison.OrdinalIgnoreCase));
            (await QueryThroughToolAsync(PublishedLayerScopeMatrixFixture.FilteredService, PublishedLayerScopeMatrixFixture.FilteredIndex, "analyst"))
                .Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow).And.NotContain(PublishedLayerScopeMatrixFixture.HiddenRow);
            (await QueryThroughToolAsync(WebAppFixture.TestServiceId, 0, "dataset-owner"))
                .Should().Contain(PublishedLayerScopeMatrixFixture.HiddenRow, "a caller with the role may read the same layer");
        }
        finally
        {
            fixture.RestrictUnfilteredLayerTo(null);
        }
    }

    private async Task<string> QueryThroughToolAsync(string serviceId, int serviceLayerIndex, string role)
    {
        using var scope = fixture.App.Services.CreateScope();
        _ = new SchemaContext { CurrentSchema = fixture.App.CurrentSchema };
        var context = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, role), new Claim(ClaimTypes.Role, role)], "Test")),
        };
        var result = await new QueryFeaturesTool(NullLogger<QueryFeaturesTool>.Instance).InvokeAsync(
            context, JsonSerializer.SerializeToElement(new { serviceId, serviceLayerIndex, limit = 1000 }), CancellationToken.None);
        return result.StructuredContent?.GetRawText() ?? "";
    }

    private async Task<string> ReadAsync(string template, LayerView view)
        => await PublishedLayerScopeMatrixFixture.ReadBodyAsync(await fixture.App.CreateAdminClient().GetAsync(fixture.Address(template, view)));

    private async Task<string> PostAsync(string template, string body, LayerView view)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        return await PublishedLayerScopeMatrixFixture.ReadBodyAsync(await fixture.App.CreateAdminClient().PostAsync(fixture.Address(template, view), content));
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
}
