// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.Core.Features.Query;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures, TestProtocols.ODataV4, TestProtocols.Wfs20, TestProtocols.Stac)]
public sealed class SortTermLimitTests(EditableLayerRoundTrip roundTrip)
    : IClassFixture<EditableLayerRoundTrip>, IDisposable
{
    private const string CountStatistic =
        """[{"statisticType":"count","onStatisticField":"name","outStatisticFieldName":"total"}]""";

    private readonly HttpClient _client = roundTrip.Host.CreateAdminClient();
    private readonly PublishedEditableLayer _layer = roundTrip.Layer;

    public void Dispose() => _client.Dispose();

    public static TheoryData<string, string> SortParameters => new()
    {
        { "FeatureServer query", "orderByFields" },
        { "FeatureServer statistics", "orderByFields" },
        { "FeatureServer top features", "topFilter.orderByFields" },
        { "OGC API Features items", "sortby" },
        { "OData features", "$orderby" },
        { "WFS GetFeature", "sortBy" },
        { "STAC search", "sortby" },
        { "STAC search body", "sortby" },
    };

    [IntegrationTheory]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{id}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /wfs")]
    [Endpoint("POST /stac/search")]
    [MemberData(nameof(SortParameters))]
    public async Task Sort_BeyondTheTermLimit_IsRefusedWithTheLimit(string request, string parameter)
    {
        var (status, body) = await SendAsync(request, RequestedSort.MaxTerms + 1);

        // GeoServices REST sends its error code in the body of a 200 response.
        var (expectedStatus, expectedStart) = request.StartsWith("FeatureServer", StringComparison.Ordinal)
            ? (HttpStatusCode.OK, "{\"error\":{\"code\":400,")
            : (HttpStatusCode.BadRequest, string.Empty);
        status.Should().Be(expectedStatus, body);
        body.Should().StartWith(expectedStart);
        body.Should().Contain($"{parameter} accepts at most {RequestedSort.MaxTerms} sort terms.");
    }

    [IntegrationTheory]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{id}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /wfs")]
    [Endpoint("POST /stac/search")]
    [MemberData(nameof(SortParameters))]
    public async Task Sort_AtTheTermLimit_IsAnswered(string request, string parameter)
    {
        var (status, body) = await SendAsync(request, RequestedSort.MaxTerms);

        status.Should().Be(HttpStatusCode.OK, "{0} takes {1} terms: {2}", parameter, RequestedSort.MaxTerms, body);
        body.Should().NotContain("\"error\"");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Grpc)]
    [Operation(Operations.Query)]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task GrpcSort_BeyondTheTermLimit_IsRefusedWithTheLimit()
    {
        var refusal = await FluentActions.Awaiting(() => QueryOverGrpcAsync(RequestedSort.MaxTerms + 1)).Should().ThrowAsync<RpcException>();

        refusal.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        refusal.Which.Status.Detail.Should().Contain($"accepts at most {RequestedSort.MaxTerms} sort terms.");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Grpc)]
    [Operation(Operations.Query)]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task GrpcSort_AtTheTermLimit_IsAnswered()
        => (await QueryOverGrpcAsync(RequestedSort.MaxTerms)).Should().NotBeNull();

    private async Task<Proto.QueryFeaturesResponse> QueryOverGrpcAsync(int terms)
    {
        using var channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, roundTrip.Host.CreateHandler())
        });
        var headers = new Metadata { { "X-API-Key", WebAppFixture.SharedAdminPassword } };
        if (roundTrip.Host.CurrentSchema is { } schema)
        {
            headers.Add("X-Honua-Test-Schema", schema);
        }

        return await new Proto.FeatureService.FeatureServiceClient(channel).QueryFeaturesAsync(
            new Proto.QueryFeaturesRequest
            {
                ServiceId = _layer.ServiceName,
                LayerId = _layer.LayerIndex,
                OrderBy = Terms("name", terms)
            },
            headers);
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(string request, int terms)
    {
        using var response = request == "STAC search body"
            ? await _client.PostAsync("/stac/search", StacBody(terms))
            : await _client.GetAsync(await PathAsync(request, terms));
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<string> PathAsync(string request, int terms)
    {
        var byName = Terms("name", terms);
        var layerPath = $"/rest/services/{_layer.ServiceName}/FeatureServer/{_layer.LayerIndex}";
        return request switch
        {
            "FeatureServer query" => $"{layerPath}/query?f=json&where=1%3D1&orderByFields={byName}",
            "FeatureServer statistics" =>
                $"{layerPath}/query?f=json&where=1%3D1&groupByFieldsForStatistics=name"
                + $"&outStatistics={Uri.EscapeDataString(CountStatistic)}&orderByFields={byName}",
            "FeatureServer top features" => $"{layerPath}/queryTopFeatures?f=json&topFilter=" + Uri.EscapeDataString(
                $$"""{"groupByFields":"name","topCount":1,"orderByFields":"{{byName}}"}"""),
            "OGC API Features items" => $"/ogc/features/collections/{_layer.CatalogLayerId}/items?f=json&sortby={byName}",
            "OData features" => $"/odata/Features({await EditableLayerRoundTrip.FindODataLayerIdAsync(_client)})?$orderby={byName}",
            "WFS GetFeature" =>
                $"/wfs?service=WFS&version=2.0.0&request=GetFeature"
                + $"&typeNames={_layer.ServiceName}:{EditableLayerRoundTrip.LayerName.Replace(' ', '_')}&sortBy={byName}",
            "STAC search" => $"/stac/search?sortby={Terms("id", terms)}",
            _ => throw new ArgumentOutOfRangeException(nameof(request), request, null),
        };
    }

    private static string Terms(string field, int count) => string.Join(',', Enumerable.Repeat(field, count));

    private static StringContent StacBody(int terms) => new(
        $$"""{"sortby":[{{Terms("""{"field":"id","direction":"asc"}""", terms)}}]}""", Encoding.UTF8, "application/json");
}
