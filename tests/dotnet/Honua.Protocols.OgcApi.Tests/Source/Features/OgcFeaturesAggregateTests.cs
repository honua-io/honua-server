// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

// tests/seed/server.yaml layer 0: objectids 1-5, category test (1, 3, 5) or sample (2, 4); feature 3
// has the latest timestamp and no geometry.
[Protocol(TestProtocols.OgcApiFeatures)]
[Operation(Operations.Query)]
[Collection("Database")]
public sealed class OgcFeaturesAggregateTests : IClassFixture<WebAppFixture>
{
    private const string AggregatePath = "/ogc/features/collections/0/aggregate";

    private readonly WebAppFixture _fixture;

    public OgcFeaturesAggregateTests(WebAppFixture fixture) => _fixture = fixture;

    [IntegrationTest]
    [Endpoint("POST /ogc/features/collections/{collectionId}/aggregate")]
    public async Task Aggregate_EveryFigureKind_ReturnsEachByName()
    {
        using var figures = await AggregateAsync("""
            {"figures": {
              "total": {"kind": "count"},
              "idSum": {"kind": "sum", "field": "objectid"},
              "idMean": {"kind": "mean", "field": "objectid"},
              "idMin": {"kind": "min", "field": "objectid"},
              "latest": {"kind": "max", "field": "timestamp"},
              "categories": {"kind": "distinct", "field": "category"},
              "byCategory": {"kind": "grouped-count", "field": "category"},
              "ids": {"kind": "histogram", "field": "objectid", "bins": 2}
            }}
            """);

        Value(figures, "total").GetInt64().Should().Be(5);
        Value(figures, "idSum").GetDouble().Should().Be(15);
        Value(figures, "idMean").GetDouble().Should().Be(3);
        Value(figures, "idMin").GetDouble().Should().Be(1);
        Value(figures, "latest").GetString().Should().StartWith("2023-02-10");
        Figure(figures, "categories").GetProperty("values").EnumerateArray().Select(value => value.GetString())
            .Should().Equal("sample", "test");
        Groups(figures, "byCategory").Should().Equal(("test", 3L), ("sample", 2L));
        Bins(figures, "ids").Should().Equal((1d, 3d, 2L), (3d, 5d, 3L));
    }

    [IntegrationTest]
    [Endpoint("POST /ogc/features/collections/{collectionId}/aggregate")]
    public async Task Aggregate_FilterAndBbox_ApplyToEveryFigure()
    {
        using var filtered = await AggregateAsync(
            """{"figures": {"total": {"kind": "count"}, "idSum": {"kind": "sum", "field": "objectid"}}}""",
            $"filter={Uri.EscapeDataString("category = 'test'")}");
        using var boxed = await AggregateAsync(
            """{"figures": {"total": {"kind": "count"}, "byCategory": {"kind": "grouped-count", "field": "category"}}}""",
            "bbox=-122.6,37.4,-122.2,37.9");

        Value(filtered, "total").GetInt64().Should().Be(3);
        Value(filtered, "idSum").GetDouble().Should().Be(9);
        // Feature 3 has category 'test' and no geometry, so OGC API Features bbox Req 24 C keeps it.
        Value(boxed, "total").GetInt64().Should().Be(3);
        Groups(boxed, "byCategory").Should().Equal(("test", 3L));
    }

    [IntegrationTest]
    [Endpoint("POST /ogc/features/collections/{collectionId}/aggregate")]
    public async Task Aggregate_HistogramWithBounds_PutsTheUpperBoundInTheLastBin()
    {
        using var figures = await AggregateAsync(
            """{"figures": {"ids": {"kind": "histogram", "field": "objectid", "bins": 4, "min": 1, "max": 5}}}""");

        Bins(figures, "ids").Should().Equal((1d, 2d, 1L), (2d, 3d, 1L), (3d, 4d, 1L), (4d, 5d, 2L));
    }

    [IntegrationTest]
    [Endpoint("POST /ogc/features/collections/{collectionId}/aggregate")]
    public async Task Aggregate_FailingFigures_AreReportedWithoutFailingTheOthers()
    {
        using var figures = await AggregateAsync("""
            {"figures": {
              "total": {"kind": "count"},
              "textSum": {"kind": "sum", "field": "name"},
              "unknownField": {"kind": "min", "field": "no_such_field"},
              "unknownKind": {"kind": "median", "field": "objectid"},
              "nullFigure": null,
              "tooManyBins": {"kind": "histogram", "field": "objectid", "bins": 100000},
              "halfRange": {"kind": "histogram", "field": "objectid", "min": 1},
              "countOrderedDistinct": {"kind": "distinct", "field": "category", "orderBy": "count-desc"},
              "byCategory": {"kind": "grouped-count", "field": "category", "limit": 1}
            }}
            """);

        Value(figures, "total").GetInt64().Should().Be(5);
        ErrorCode(figures, "textSum").Should().Be("field-type-unsupported");
        ErrorCode(figures, "unknownField").Should().Be("field-not-found");
        ErrorCode(figures, "unknownKind").Should().Be("invalid-figure");
        ErrorCode(figures, "nullFigure").Should().Be("invalid-figure");
        ErrorCode(figures, "tooManyBins").Should().Be("invalid-figure");
        ErrorCode(figures, "halfRange").Should().Be("invalid-figure");
        ErrorCode(figures, "countOrderedDistinct").Should().Be("invalid-figure");
        Groups(figures, "byCategory").Should().Equal(("test", 3L));
    }

    [IntegrationTest]
    [Endpoint("POST /ogc/features/collections/{collectionId}/aggregate")]
    public async Task Aggregate_RequestBounds_AreRejectedAsAWhole()
    {
        var tooMany = string.Join(",", Enumerable.Range(0, 21).Select(index => $"\"f{index}\": {{\"kind\": \"count\"}}"));

        (await PostAsync($"{{\"figures\": {{{tooMany}}}}}")).Should().Be(HttpStatusCode.BadRequest);
        (await PostAsync("""{"figures": {}}""")).Should().Be(HttpStatusCode.BadRequest);
        (await PostAsync("""{"figures": {"bad name!": {"kind": "count"}}}""")).Should().Be(HttpStatusCode.BadRequest);
        (await PostAsync("""{"figures": {"total": {"kind": "count"}}}""", "limit=5")).Should().Be(HttpStatusCode.BadRequest);
        (await PostAsync("not json")).Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("POST /ogc/features/collections/{collectionId}/aggregate")]
    public async Task Aggregate_PermanentLayerFilter_LimitsEveryFigure()
    {
        _fixture.UpdateV2ResourceMetadata(
            WebAppFixture.TestLayerId,
            permanentFilter: new MetadataV2PermanentFilter { Expression = "category = 'sample'" });
        try
        {
            using var figures = await AggregateAsync("""
                {"figures": {
                  "total": {"kind": "count"},
                  "byCategory": {"kind": "grouped-count", "field": "category"},
                  "ids": {"kind": "histogram", "field": "objectid", "bins": 1}
                }}
                """);

            Value(figures, "total").GetInt64().Should().Be(2);
            Groups(figures, "byCategory").Should().Equal(("sample", 2L));
            Bins(figures, "ids").Should().Equal((2d, 4d, 2L));
        }
        finally
        {
            _fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, clearPermanentFilter: true);
        }
    }

    private async Task<JsonDocument> AggregateAsync(string body, string query = "")
    {
        using var response = await SendAsync(body, query);
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        return JsonDocument.Parse(content);
    }

    private async Task<HttpStatusCode> PostAsync(string body, string query = "")
    {
        using var response = await SendAsync(body, query);
        return response.StatusCode;
    }

    private async Task<HttpResponseMessage> SendAsync(string body, string query)
    {
        var path = string.IsNullOrEmpty(query) ? AggregatePath : $"{AggregatePath}?{query}";
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        return await _fixture.Client.PostAsync(path, content);
    }

    private static JsonElement Figure(JsonDocument response, string name)
        => response.RootElement.GetProperty("figures").GetProperty(name);

    private static JsonElement Value(JsonDocument response, string name)
    {
        var figure = Figure(response, name);
        figure.GetProperty("status").GetString().Should().Be("ok", figure.ToString());
        return figure.GetProperty("value");
    }

    private static string? ErrorCode(JsonDocument response, string name)
    {
        var figure = Figure(response, name);
        figure.GetProperty("status").GetString().Should().Be("error");
        return figure.GetProperty("error").GetProperty("code").GetString();
    }

    private static (string?, long)[] Groups(JsonDocument response, string name)
        => Figure(response, name).GetProperty("groups").EnumerateArray()
            .Select(group => (group.GetProperty("value").GetString(), group.GetProperty("count").GetInt64()))
            .ToArray();

    private static (double, double, long)[] Bins(JsonDocument response, string name)
        => Figure(response, name).GetProperty("bins").EnumerateArray()
            .Select(bin => (bin.GetProperty("min").GetDouble(), bin.GetProperty("max").GetDouble(), bin.GetProperty("count").GetInt64()))
            .ToArray();
}
