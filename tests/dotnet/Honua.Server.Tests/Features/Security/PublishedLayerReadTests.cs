// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Security;

[Collection("Database")]
public sealed class PublishedLayerReadTests(PublishedLayerReadFixture fixture) : IClassFixture<PublishedLayerReadFixture>
{
    private const string FeatureLayer = $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/0";
    private const string Collection = "/ogc/features/collections/0";

    [IntegrationTheory]
    [Protocol(TestProtocols.StaticMap, TestProtocols.OgcApiMaps)]
    [Operation(Operations.Render)]
    [Endpoint("GET /static/{serviceId}/bbox/{bbox}/{dimensions}.{format}")]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    [InlineData($"/static/{WebAppFixture.TestServiceId}/bbox/{PublishedLayerReadFixture.Extent}/64x64.png")]
    [InlineData($"/ogc/maps/collections/1/map?bbox={PublishedLayerReadFixture.Extent}&width=64&height=64&f=png")]
    public async Task MapImage_LayerPublishedTwice_DrawsTheRowsOfThePublishedLayer(string url)
    {
        using var response = await fixture.App.Client.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        PublishedLayerReadFixture.ShouldDrawPublishedRowOnly(await response.Content.ReadAsByteArrayAsync());
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.OgcApiMaps)]
    [Operation(Operations.Render)]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/styles/{styleId}/map")]
    [Endpoint("GET /ogc/maps/map")]
    [InlineData("collections/pub-layer-1/map?", new[] { PublishedLayerReadFixture.West })]
    [InlineData("collections/pub-layer-1-other/map?", new[] { PublishedLayerReadFixture.West, PublishedLayerReadFixture.East })]
    [InlineData("collections/pub-layer-1/styles/res-layer-1/map?", new[] { PublishedLayerReadFixture.West })]
    [InlineData("collections/pub-layer-1-other/styles/res-layer-1/map?", new[] { PublishedLayerReadFixture.West, PublishedLayerReadFixture.East })]
    [InlineData("map?collections=pub-layer-1&", new[] { PublishedLayerReadFixture.West })]
    [InlineData("map?collections=pub-layer-1-other&", new[] { PublishedLayerReadFixture.West, PublishedLayerReadFixture.East })]
    [InlineData("map?collections=pub-layer-1,pub-layer-1-other&", new[] { PublishedLayerReadFixture.West, PublishedLayerReadFixture.East })]
    public async Task OgcMap_CollectionOfEachPublication_DrawsTheRowsOfThatPublication(string map, string[] halves)
    {
        await fixture.App.GetService<ILayerStyleCatalog>().SetMapLibreStyleAsync(
            PublishedLayerReadFixture.RelatedLayerId,
            """{"version":8,"sources":{},"layers":[{"id":"rows","type":"circle","source":"rows","paint":{"circle-radius":4,"circle-color":"#ff0000"}}]}""");

        using var response = await fixture.App.Client.GetAsync(
            $"/ogc/maps/{map}bbox={PublishedLayerReadFixture.Extent}&width=64&height=64&f=png");

        var body = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, Encoding.UTF8.GetString(body));
        PublishedLayerReadFixture.ShouldDraw(body, halves);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.QueryBins)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryBins")]
    public async Task QueryBins_LayerPublishedTwice_CountsTheRowsOfThePublishedLayer()
    {
        var bins = await fixture.GetJsonAsync(
            $"{FeatureLayer}/queryBins?f=json&bin={Uri.EscapeDataString("""{"classificationBin":{"field":"name"}}""")}");

        bins.GetRawText().Should().Contain(PublishedLayerReadFixture.PublishedRow).And.NotContain(PublishedLayerReadFixture.OtherRow);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.PrintingTools)]
    [Operation(Operations.Print)]
    [Endpoint("POST /rest/services/Utilities/PrintingTools/GPServer/Export Web Map Task/execute")]
    public async Task Print_LayerPublishedTwice_DrawsTheRowsOfThePublishedLayer()
    {
        using var client = fixture.App.CreateAdminClient();
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Web_Map_as_JSON"] = $$$"""
                {
                  "mapOptions": {"extent": {"xmin":-123,"ymin":37,"xmax":-122,"ymax":38,"spatialReference": {"wkid":4326} } },
                  "operationalLayers": [{"url":"https://host/rest/services/{{{WebAppFixture.TestServiceId}}}/MapServer/0"}],
                  "exportOptions": {"dpi":96,"outputSize":[200,200]}
                }
                """,
            ["Format"] = "PNG32",
            ["Layout_Template"] = "MAP_ONLY",
        });

        using var response = await client.PostAsync(
            "/rest/services/Utilities/PrintingTools/GPServer/Export%20Web%20Map%20Task/execute", form);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        PublishedLayerReadFixture.ShouldDrawPublishedRowOnly(await response.Content.ReadAsByteArrayAsync());
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.PrintingTools)]
    [Operation(Operations.Print)]
    [Endpoint("GET /rest/services/Utilities/PrintingTools/GPServer/Export Web Map Task/submitJob")]
    [Endpoint("POST /rest/services/Utilities/PrintingTools/GPServer/Export Web Map Task/submitJob")]
    [Endpoint("GET /rest/services/Utilities/PrintingTools/GPServer/Export Web Map Task/jobs/{jobId}")]
    [Endpoint("GET /rest/services/Utilities/PrintingTools/GPServer/Export Web Map Task/jobs/{jobId}/results/Output_File")]
    [Endpoint("GET /temp/{fileId}")]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task PrintSubmitJob_LayerPublishedTwice_SubmitterDownloadsMapOfPublishedLayer(string method)
    {
        const string taskPath = "/rest/services/Utilities/PrintingTools/GPServer/Export%20Web%20Map%20Task";
        const string webMapJson = $$$"""
            {
              "mapOptions": {"extent": {"xmin":-123,"ymin":37,"xmax":-122,"ymax":38,"spatialReference": {"wkid":4326} } },
              "operationalLayers": [{"url":"https://host/rest/services/{{{WebAppFixture.TestServiceId}}}/MapServer/0"}],
              "exportOptions": {"dpi":96,"outputSize":[200,200]}
            }
            """;

        using var client = fixture.App.CreateAdminClient();
        using var submitResponse = method == "GET"
            ? await client.GetAsync(
                $"{taskPath}/submitJob?Web_Map_as_JSON={Uri.EscapeDataString(webMapJson)}&Format=PNG32&Layout_Template=MAP_ONLY")
            : await client.PostAsync(
                $"{taskPath}/submitJob",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["Web_Map_as_JSON"] = webMapJson,
                    ["Format"] = "PNG32",
                    ["Layout_Template"] = "MAP_ONLY",
                }));

        var submitBody = await submitResponse.Content.ReadAsStringAsync();
        submitResponse.StatusCode.Should().Be(HttpStatusCode.Accepted, submitBody);
        using var submitDoc = JsonDocument.Parse(submitBody);
        var jobId = submitDoc.RootElement.GetProperty("jobId").GetString();
        jobId.Should().NotBeNullOrWhiteSpace();

        await WaitForPrintJobSuccessAsync(client, taskPath, jobId!);

        using var resultResponse = await client.GetAsync($"{taskPath}/jobs/{jobId}/results/Output_File");
        var resultBody = await resultResponse.Content.ReadAsStringAsync();
        resultResponse.StatusCode.Should().Be(HttpStatusCode.OK, resultBody);
        using var resultDoc = JsonDocument.Parse(resultBody);
        var fileUrl = resultDoc.RootElement.GetProperty("value").GetProperty("url").GetString();
        fileUrl.Should().NotBeNullOrWhiteSpace();

        using var fileResponse = await client.GetAsync(fileUrl);
        var fileBytes = await fileResponse.Content.ReadAsByteArrayAsync();
        fileResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            $"submitter must be able to read {fileUrl} after {method} submitJob");
        fileResponse.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        PublishedLayerReadFixture.ShouldDrawPublishedRowOnly(fileBytes);
    }

    private static async Task WaitForPrintJobSuccessAsync(HttpClient client, string taskPath, string jobId)
    {
        string? jobStatus = null;
        string? statusBody = null;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var statusResponse = await client.GetAsync($"{taskPath}/jobs/{jobId}");
            statusBody = await statusResponse.Content.ReadAsStringAsync();
            statusResponse.StatusCode.Should().Be(HttpStatusCode.OK, statusBody);
            using var statusDoc = JsonDocument.Parse(statusBody);
            jobStatus = statusDoc.RootElement.GetProperty("jobStatus").GetString();
            if (jobStatus is not ("esriJobSubmitted" or "esriJobExecuting"))
            {
                if (jobStatus == "esriJobSucceeded")
                {
                    statusDoc.RootElement.GetProperty("results")
                        .GetProperty("Output_File")
                        .GetProperty("paramUrl").GetString()
                        .Should().Be("results/Output_File");
                }

                break;
            }

            await Task.Delay(50);
        }

        jobStatus.Should().Be("esriJobSucceeded", statusBody);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Mcp)]
    [Operation(Operations.Render)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task RenderMapTool_LayerPublishedTwice_DrawsTheRowsOfThePublishedLayer()
    {
        var output = await fixture.InvokeToolAsync(new RenderMapTool(NullLogger<RenderMapTool>.Instance), new
        {
            layers = new[] { new { serviceId = WebAppFixture.TestServiceId, serviceLayerIndex = PublishedLayerReadFixture.RelatedLayerId } },
            bbox = new[] { -123, 37, -122, 38 },
            width = 64,
            height = 64,
            maxInlineBytes = 90_000,
        });

        PublishedLayerReadFixture.ShouldDrawPublishedRowOnly(
            Convert.FromBase64String(output.Content.Single(static block => block.Type == "image").Data!));
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Mcp)]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_describe_layer")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task DescribeLayerTool_LayerPublishedTwice_CountsTheRowsOfThePublishedLayer()
    {
        var output = await fixture.InvokeToolAsync(
            new DescribeLayerTool(NullLogger<DescribeLayerTool>.Instance),
            new { serviceId = WebAppFixture.TestServiceId, serviceLayerIndex = 0 });

        output.StructuredContent!.Value.GetProperty("rowCount").GetInt64().Should().Be(1);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiFeatures)]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task GetItem_LayerPublishedTwice_ResolvesTheRowsOfThePublishedLayer()
    {
        using var published = await fixture.App.Client.GetAsync($"{Collection}/items/{fixture.PublishedId}");
        using var other = await fixture.App.Client.GetAsync($"{Collection}/items/{fixture.OtherId}");

        published.StatusCode.Should().Be(HttpStatusCode.OK);
        other.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.MapServer)]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}/queryRelatedRecords")]
    [InlineData("FeatureServer")]
    [InlineData("MapServer")]
    public async Task QueryRelatedRecords_LayersPublishedTwice_FiltersOriginsAndRelatedRows(string serviceType)
    {
        var body = await fixture.App.Client.GetStringAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/{serviceType}/0/queryRelatedRecords?f=json" +
            $"&objectIds={fixture.PublishedId},{fixture.OtherId}&relationshipId=1&outFields=name&returnGeometry=false");

        using var json = JsonDocument.Parse(body);
        var related = json.RootElement.GetProperty("relatedRecordGroups").EnumerateArray()
            .Where(static group => group.TryGetProperty("relatedRecords", out var records) && records.ValueKind == JsonValueKind.Array)
            .SelectMany(static group => group.GetProperty("relatedRecords").EnumerateArray().Select(record =>
                (group.GetProperty("objectId").GetInt64(), record.GetProperty("attributes").GetProperty("name").GetString())));
        related.Should().Equal([(fixture.PublishedId, PublishedLayerReadFixture.PublishedChild)], body);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Grpc)]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryRelatedRecords")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryRelatedRecords")]
    public async Task GrpcRelatedRecords_LayersPublishedTwice_FiltersOriginsAndRelatedRows()
    {
        using var client = new FeatureServiceGrpcClient(fixture.App);

        var response = await client.Service.QueryRelatedRecordsAsync(
            new Proto.QueryRelatedRecordsRequest
            {
                ServiceId = WebAppFixture.TestServiceId,
                LayerId = WebAppFixture.TestLayerId,
                RelationshipId = 1,
                ObjectIds = { fixture.PublishedId, fixture.OtherId },
                OutFields = { "name" },
            },
            client.Headers);

        response.Groups.SelectMany(static group => group.Features.Select(
                feature => (group.ObjectId, feature.Attributes["name"].StringValue)))
            .Should().Equal([(fixture.PublishedId, PublishedLayerReadFixture.PublishedChild)]);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.ODataV4)]
    [Operation(Operations.ODataExpand)]
    [Endpoint("GET /odata/Features({layerId})")]
    public async Task ODataExpand_LayersPublishedTwice_FiltersRelatedRows()
    {
        var expanded = await fixture.GetJsonAsync(
            $"/odata/Features(0)?$filter=ObjectId eq {fixture.PublishedId}&$expand=TestRelationship");

        expanded.GetRawText().Should().Contain(PublishedLayerReadFixture.PublishedChild).And.NotContain(PublishedLayerReadFixture.OtherChild);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.ODataV4)]
    [Operation(Operations.ODataExpand)]
    [Endpoint("GET /odata/Features({layerId})")]
    public async Task ODataExpand_RelatedDatasetHasNoPrimaryLayer_AsksWhichLayerIsMeant()
        => await WithRelatedLayersAsync(
            static layers => layers.Select(static layer => layer with { IsPrimary = false }),
            async () =>
            {
                using var client = fixture.App.CreateAdminClient();
                using var response = await client.GetAsync(
                    $"/odata/Features(0)?$filter=ObjectId eq {fixture.PublishedId}&$expand=TestRelationship&$top=7");

                response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            });

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_ServiceListsAnotherLayerOfTheRelatedDatasetFirst_ReadsTheAdvertisedLayer()
        => await WithRelatedLayersAsync(
            static layers =>
            {
                var primary = layers.First(static layer => layer.ServiceId == "svc-test-feature");
                return layers.Prepend(primary with
                {
                    Metadata = primary.Metadata with { Id = "pub-listed-first" },
                    LayerIndex = 90,
                    ServiceLocalId = "90",
                    IsPrimary = false,
                    PermanentFilter = new MetadataV2PermanentFilter { Expression = "name = 'no such row'" },
                });
            },
            async () => (await fixture.App.Client.GetStringAsync(
                    $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/0/queryRelatedRecords?f=json" +
                    $"&objectIds={fixture.PublishedId}&relationshipId=1&outFields=name&returnGeometry=false&resultRecordCount=7"))
                .Should().Contain(PublishedLayerReadFixture.PublishedChild));

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.MapServer)]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}/queryRelatedRecords")]
    [InlineData("FeatureServer", "svc-test-feature")]
    [InlineData("MapServer", "svc-test-map")]
    public async Task QueryRelatedRecords_PrimaryIsNotTheLowestNumber_ReadsTheAdvertisedLayer(string serviceType, string serviceId)
        => await WithRelatedLayersAsync(
            layers => WithASiblingAtTheLowestNumber(layers, serviceId),
            async () =>
            {
                var service = $"/rest/services/{WebAppFixture.TestServiceId}/{serviceType}";
                var origin = await fixture.GetJsonAsync($"{service}/0?f=json");
                var advertised = origin.GetProperty("relationships")[0].GetProperty("relatedTableId").GetInt32();
                var listed = await fixture.GetJsonAsync(
                    $"{service}/{advertised}/query?f=json&where=related_id={fixture.PublishedId}&outFields=name&returnGeometry=false");
                var related = await fixture.GetJsonAsync(
                    $"{service}/0/queryRelatedRecords?f=json&objectIds={fixture.PublishedId}&relationshipId=1" +
                    "&outFields=name&returnGeometry=false&resultRecordCount=8");

                NamesOf(related.GetProperty("relatedRecordGroups")[0].GetProperty("relatedRecords"))
                    .Should().NotBeEmpty().And.BeEquivalentTo(NamesOf(listed.GetProperty("features")));
            });

    [IntegrationTest]
    [Protocol(TestProtocols.Grpc)]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryRelatedRecords")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryRelatedRecords")]
    public async Task GrpcRelatedRecords_PrimaryIsNotTheLowestNumber_ReadsThePrimaryLayer()
        => await WithRelatedLayersAsync(
            static layers => WithASiblingAtTheLowestNumber(layers, "svc-test"),
            async () => (await QueryRelatedNamesOverGrpcAsync()).Should().Equal(PublishedLayerReadFixture.PublishedChild));

    [IntegrationTest]
    [Protocol(TestProtocols.Grpc)]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryRelatedRecords")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryRelatedRecords")]
    public async Task GrpcRelatedRecords_LayersAreAlsoListedInStac_ReadsThePrimaryLayer()
        => await WithRelatedLayersAsync(
            static layers => WithStacEntriesFirst(WithASiblingAtTheLowestNumber(layers, "svc-test")),
            async () => (await QueryRelatedNamesOverGrpcAsync()).Should().Equal(PublishedLayerReadFixture.PublishedChild));

    private async Task<string[]> QueryRelatedNamesOverGrpcAsync()
    {
        using var client = new FeatureServiceGrpcClient(fixture.App);
        var response = await client.Service.QueryRelatedRecordsAsync(
            new Proto.QueryRelatedRecordsRequest
            {
                ServiceId = WebAppFixture.TestServiceId,
                LayerId = WebAppFixture.TestLayerId,
                RelationshipId = 1,
                ObjectIds = { fixture.PublishedId },
                OutFields = { "name" },
            },
            client.Headers);
        return [.. response.Groups.SelectMany(static group => group.Features.Select(static feature => feature.Attributes["name"].StringValue))];
    }

    // As publishing stores them: under the number of the layer they list, and never as the primary one.
    private static IEnumerable<MetadataV2Layer> WithStacEntriesFirst(IEnumerable<MetadataV2Layer> layers)
        => layers.SelectMany(static layer => layer.ServiceId != "svc-test"
            ? [layer]
            : new[]
            {
                layer with
                {
                    Metadata = layer.Metadata with { Id = $"stac-{layer.Metadata.Id}" },
                    PublicationType = MetadataV2LayerType.StacCollection,
                    IsPrimary = false,
                    PermanentFilter = null,
                },
                layer,
            });

    private static IEnumerable<MetadataV2Layer> WithASiblingAtTheLowestNumber(IReadOnlyList<MetadataV2Layer> layers, string serviceId)
    {
        var primary = layers.Single(layer => layer.ServiceId == serviceId);
        return
        [
            .. layers.Except([primary]),
            primary with { LayerIndex = 90, ServiceLocalId = "90", IsPrimary = true },
            primary with
            {
                Metadata = primary.Metadata with { Id = "pub-lowest-number" },
                IsPrimary = false,
                PermanentFilter = new MetadataV2PermanentFilter { Expression = $"name = '{PublishedLayerReadFixture.OtherChild}'" },
            },
        ];
    }

    private static string?[] NamesOf(JsonElement rows)
        => [.. rows.EnumerateArray().Select(static row => row.GetProperty("attributes").GetProperty("name").GetString())];

    private async Task WithRelatedLayersAsync(
        Func<IReadOnlyList<MetadataV2Layer>, IEnumerable<MetadataV2Layer>> change,
        Func<Task> assert)
    {
        MetadataV2Graph? previous = null;
        fixture.App.MutateV2Graph(graph =>
        {
            previous = graph;
            var datasetId = graph.Publications.First(static layer => layer.LayerIndex == PublishedLayerReadFixture.RelatedLayerId
                && layer.ResourceId.StartsWith("res-layer-", StringComparison.Ordinal)).ResourceId;
            var related = graph.Publications.Where(layer => layer.ResourceId == datasetId).ToArray();
            return graph with { Publications = [.. change(related), .. graph.Publications.Except(related)] };
        });
        try
        {
            await assert();
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous!);
        }
    }

    [IntegrationTheory]
    [Protocol(ProtocolNames.DataEnrichment, TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /api/enrich")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    [Endpoint("POST /ogc/features/collections/{collectionId}/spatial-join")]
    [InlineData("/api/enrich")]
    [InlineData($"{FeatureLayer}/spatialJoin")]
    [InlineData($"{Collection}/spatial-join")]
    public async Task SpatialJoin_LayersPublishedTwice_FiltersBothSides(string path)
    {
        var joined = await fixture.PostJsonAsync(path, new
        {
            datasetKey = "related",
            sourceLayerId = WebAppFixture.TestLayerId,
            joinLayerId = PublishedLayerReadFixture.RelatedLayerId,
            predicate = "intersects",
        });

        var row = joined.GetProperty("features").EnumerateArray().Should().ContainSingle(joined.GetRawText()).Subject
            .GetProperty("properties");
        row.GetProperty("objectId").GetInt64().Should().Be(fixture.PublishedId);
        row.GetProperty("matchCount").GetInt64().Should().Be(2, "one published child per origin lies on the published row");
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    [Endpoint("POST /ogc/features/collections/{collectionId}/clusters")]
    [InlineData($"{FeatureLayer}/queryClusters")]
    [InlineData($"{Collection}/clusters")]
    public async Task Clusters_LayerPublishedTwice_ReadThePublishedRows(string path)
    {
        var clusters = await fixture.PostJsonAsync(path, new { algorithm = "dbscan", eps = 100, minPoints = 1 });

        clusters.GetProperty("features").EnumerateArray()
            .Select(static feature => feature.GetProperty("properties").GetProperty("objectId").GetInt64())
            .Should().Equal(fixture.PublishedId);
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Operation(Operations.QueryDensity)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryDensity")]
    [Endpoint("POST /ogc/features/collections/{collectionId}/density")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    [Endpoint("POST /ogc/features/collections/{collectionId}/buffer-aggregate")]
    [InlineData($"{FeatureLayer}/queryDensity")]
    [InlineData($"{Collection}/density")]
    [InlineData($"{FeatureLayer}/queryBufferAggregate")]
    [InlineData($"{Collection}/buffer-aggregate")]
    public async Task Aggregates_LayerPublishedTwice_CountThePublishedRows(string path)
    {
        var aggregate = await fixture.PostJsonAsync(path, new
        {
            mode = "hexGrid",
            cellSize = 1000,
            distance = 500,
            unit = "meters",
            dissolve = true,
        });

        aggregate.GetProperty("features").EnumerateArray()
            .Sum(static feature => feature.GetProperty("properties").GetProperty("featureCount").GetInt64())
            .Should().Be(1);
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.MapServer)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/generateRenderer")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}/generateRenderer")]
    [InlineData("FeatureServer")]
    [InlineData("MapServer")]
    public async Task GenerateRenderer_LayerPublishedTwice_ClassifiesThePublishedRows(string serviceType)
    {
        var renderer = await fixture.GetJsonAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/{serviceType}/0/generateRenderer?f=json&classificationDef=" +
            Uri.EscapeDataString("""{"type":"uniqueValueDef","uniqueValueFields":["name"]}"""));

        renderer.GetProperty("uniqueValueInfos").EnumerateArray()
            .Select(static info => info.GetProperty("value").GetString())
            .Should().Equal(PublishedLayerReadFixture.PublishedRow);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiFeatures)]
    [Operation(Operations.Query)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/aggregate")]
    public async Task Aggregate_StorageBoundLayerPublishedTwice_CountsThePublishedRows()
    {
        using var bindings = fixture.NameStorageBindings();

        var aggregate = await fixture.PostJsonAsync(
            $"{Collection}/aggregate", new { figures = new { total = new { kind = "count" } } });

        aggregate.GetProperty("figures").GetProperty("total").GetProperty("value").GetInt64().Should().Be(1);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiFeatures)]
    [Operation(Operations.Query)]
    [Endpoint("POST /ogc/features/query")]
    public async Task AdHocQuery_StorageBoundLayerPublishedTwice_ReadsThePublishedRows()
    {
        using var bindings = fixture.NameStorageBindings();

        var page = await fixture.PostJsonAsync("/ogc/features/query", new { collections = new[] { Collection.Split('/')[^1] } });

        page.GetProperty("numberMatched").GetInt64().Should().Be(1);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Stac)]
    [Operation(Operations.StacSearch)]
    [Endpoint("GET /stac/collections/{collectionId}/items")]
    public async Task StacItems_StorageBoundLayerPublishedTwice_ListsThePublishedRows()
    {
        using var bindings = fixture.NameStorageBindings();

        var items = await fixture.GetJsonAsync("/stac/collections/Test%20Layer/items?limit=10");

        items.GetProperty("features").EnumerateArray().Select(static item => item.GetProperty("id").ToString())
            .Should().Equal(fixture.PublishedId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
