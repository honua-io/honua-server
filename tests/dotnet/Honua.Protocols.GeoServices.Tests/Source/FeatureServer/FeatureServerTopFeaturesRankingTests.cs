// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerTopFeaturesRankingTests(FeatureServerTopFeaturesRankingFixture fixture)
    : IClassFixture<FeatureServerTopFeaturesRankingFixture>
{
    [IntegrationTheory]
    [InlineData("population desc", "largest")]
    [InlineData("population asc", "smallest")]
    [InlineData("POPULATION desc", "largest")]
    [InlineData("rating desc", "largest")]
    [InlineData("timestamp desc", "largest")]
    [InlineData("timestamp asc", "oldest")]
    [InlineData("created_date desc", "largest")]
    [InlineData("updated_at desc", "smallest")]
    [InlineData("updated_at asc", "largest")]
    [InlineData("state asc", "oldest")]
    [Operation(Operations.QueryTopFeatures)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryTopFeatures")]
    public async Task QueryTopFeatures_OrderByField_RanksByFieldTypeThenObjectId(string orderByFields, string expectedName)
        => (await QueryTopFeatureNamesAsync("category", orderByFields, "category='ranking'")).Should().Equal(expectedName);

    [IntegrationTest]
    [Operation(Operations.QueryTopFeatures)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryTopFeatures")]
    public async Task QueryTopFeatures_GroupByFieldInOtherCase_RanksWithinEachGroup()
        => (await QueryTopFeatureNamesAsync("CATEGORY", "population desc", "category='ranking' OR category='ranking-other'"))
            .Should().BeEquivalentTo("largest", "other");

    private async Task<string?[]> QueryTopFeatureNamesAsync(string groupByFields, string orderByFields, string where)
    {
        var topFilter = JsonSerializer.Serialize(new { groupByFields, topCount = 1, orderByFields });

        using var response = await fixture.App.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryTopFeatures"
            + $"?where={Uri.EscapeDataString(where)}&topFilter={Uri.EscapeDataString(topFilter)}&f=json");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return [.. document.RootElement.GetProperty("features").EnumerateArray()
            .Select(feature => feature.GetProperty("attributes").GetProperty("name").GetString())];
    }
}

public sealed class FeatureServerTopFeaturesRankingFixture : IAsyncLifetime
{
    public WebAppFixture App { get; } = new();

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        App.UpdateV2ResourceSchemaField(
            WebAppFixture.TestLayerId,
            new MetadataV2Field { Name = "updated_at", Type = MetadataV2FieldType.DateTime, Nullable = true });

        // The updated_at attribute values are ordered differently from the updated_at row timestamps.
        // 1717200000000 is 2024-06-01T00:00:00Z, stored the way an edit that posts epoch milliseconds stores it.
        await App.Postgres.ExecuteAsync(
            """
            INSERT INTO features (objectid, layer_id, geometry, updated_at, attributes) VALUES
                (7003, 0, NULL, '2024-01-01T00:00:00Z', '{"name":"smallest","category":"ranking","state":"same","population":9,"rating":9.5,"timestamp":"2023-05-01T00:00:00Z","created_date":"2023-05-01","updated_at":"2023-03-01T00:00:00Z"}'),
                (7002, 0, NULL, '2024-03-01T00:00:00Z', '{"name":"largest","category":"ranking","state":"same","population":1000000,"rating":10.5,"timestamp":1717200000000,"created_date":1717200000000,"updated_at":"2023-01-01T00:00:00Z"}'),
                (7001, 0, NULL, '2024-02-01T00:00:00Z', '{"name":"oldest","category":"ranking","state":"same","population":250,"rating":1.5,"timestamp":"2022-01-01T00:00:00Z","created_date":"2022-01-01","updated_at":"2023-02-01T00:00:00Z"}'),
                (7004, 0, NULL, '2024-01-01T00:00:00Z', '{"name":"other","category":"ranking-other","state":"same","population":1}');
            """,
            App.CurrentSchema);
    }

    public Task DisposeAsync() => App.DisposeAsync();
}
