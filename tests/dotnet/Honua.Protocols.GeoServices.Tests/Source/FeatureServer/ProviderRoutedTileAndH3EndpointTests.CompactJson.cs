// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed partial class ProviderRoutedTileAndH3EndpointTests
{
    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_CompactPointPages_ResolvesSourceOncePerRequest()
    {
        var rawStore = (IPagedRawGeoServicesFeatureStore)_fixture.SecondaryReader;
        rawStore.QueryGeoServicesRawPointPageAsync(41, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var offset = call.Arg<FeatureQuery>().Offset.GetValueOrDefault();
                return Task.FromResult(PagedQueryResult<RawGeoServicesFeature>.Create(
                    [RawGeoServicesFeature.Create(100 + offset, "{}", 1.5, 2.5)], hasMoreResults: offset == 0));
            });

        for (var offset = 0; offset < 2; offset++)
        {
            _fixture.ConnectionRegistry.ClearReceivedCalls();
            using var response = await _fixture.App.Client.GetAsync(
                $"/rest/services/routed/FeatureServer/0/query?where=1%3D1&outFields=*&returnGeometry=true&resultRecordCount=1&resultOffset={offset}&f=json");

            var content = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, content);
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            root.TryGetProperty("features", out var features).Should().BeTrue(content);
            root.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(4326);
            features.GetArrayLength().Should().Be(1);
            features[0].GetProperty("attributes").GetProperty("objectid").GetInt64().Should().Be(100 + offset);
            features[0].GetProperty("geometry").GetProperty("x").GetDouble().Should().Be(1.5);
            features[0].GetProperty("geometry").GetProperty("y").GetDouble().Should().Be(2.5);
            root.GetProperty("exceededTransferLimit").GetBoolean().Should().Be(offset == 0);
            await _fixture.ConnectionRegistry.Received(1).GetConnectionAsync(
                "routed-connection", Arg.Any<CancellationToken>());
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_CompactPointWithoutRawReader_UsesMaterializedPage()
    {
        _fixture.PrimaryReader.QueryAsync(42, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [Feature.Create(123, geometry: null)]));

        using var response = await _fixture.App.Client.GetAsync(
            "/rest/services/routed/FeatureServer/1/query?where=1%3D1&outFields=*&returnGeometry=true&resultRecordCount=1&f=json");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var document = JsonDocument.Parse(content);
        var feature = document.RootElement.GetProperty("features")[0];
        feature.GetProperty("attributes").GetProperty("objectid").GetInt64().Should().Be(123);
        await _fixture.PrimaryReader.Received(1).QueryAsync(
            42, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_CompactPageWithReorderedKeys_RechecksVisibilityAndTemporalType()
    {
        string[] rows = [
            """{"observed_at":"1970-01-01T00:00:01Z","extra":1}""",
            """{"observed_at":"1970-01-01T00:00:02Z","extra":2}""",
            """{"extra":[{"observed_at":"hidden"}],"observed_at":"1970-01-01T00:00:03Z"}""",
            """{"__internal":4,"observed_at":"1970-01-01T00:00:04Z"}""",
            """{"objectid":99,"observed_at":"1970-01-01T00:00:05Z"}""",
            """{"\u006fbserved_at":"1970-01-01T00:00:06Z"}""",
            """{"observed_at":"1970-01-01T00:00:07Z"}""",
            """{"extra":8,"__internal":8,"observed_at":"1970-01-01T00:00:08Z"}""",
            """{"observed_at":"1970-01-01T00:00:09Z","extra":9}"""
        ];
        var rawStore = (IPagedRawGeoServicesFeatureStore)_fixture.SecondaryReader;
        var page = PagedQueryResult<RawGeoServicesFeature>.Create(
            [.. rows.Select((row, index) => RawGeoServicesFeature.Create(index + 1, row, 1.5, 2.5))]);
        rawStore.QueryGeoServicesRawPointPageAsync(41, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(page));

        using var response = await _fixture.App.Client.GetAsync(
            "/rest/services/routed/FeatureServer/0/query?where=1%3D1&outFields=*&returnGeometry=true&resultRecordCount=9&f=json");
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var document = JsonDocument.Parse(content);
        var features = document.RootElement.GetProperty("features");
        features.GetArrayLength().Should().Be(rows.Length);
        for (var index = 0; index < rows.Length; index++)
        {
            var attributes = features[index].GetProperty("attributes");
            attributes.EnumerateObject().Select(attribute => attribute.Name).Should().Equal("observed_at", "objectid");
            attributes.GetProperty("observed_at").GetInt64().Should().Be((index + 1) * 1000L);
            attributes.GetProperty("objectid").GetInt64().Should().Be(index + 1);
        }
    }
}
