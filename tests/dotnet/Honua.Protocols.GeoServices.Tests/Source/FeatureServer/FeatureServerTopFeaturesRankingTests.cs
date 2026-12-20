// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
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
    [InlineData("state asc", "oldest")]
    [Operation(Operations.QueryTopFeatures)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryTopFeatures")]
    public async Task QueryTopFeatures_OrderByField_RanksByFieldTypeThenObjectId(string orderByFields, string expectedName)
    {
        var topFilter = JsonSerializer.Serialize(new { groupByFields = "category", topCount = 1, orderByFields });

        using var response = await fixture.App.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/queryTopFeatures"
            + $"?where={Uri.EscapeDataString("category='ranking'")}&topFilter={Uri.EscapeDataString(topFilter)}&f=json");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("features").EnumerateArray()
            .Select(feature => feature.GetProperty("attributes").GetProperty("name").GetString())
            .Should().Equal(expectedName);
    }
}

public sealed class FeatureServerTopFeaturesRankingFixture : IAsyncLifetime
{
    public WebAppFixture App { get; } = new();

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();

        // 1717200000000 is 2024-06-01T00:00:00Z, stored the way an edit that posts epoch milliseconds stores it.
        await App.Postgres.ExecuteAsync(
            """
            INSERT INTO features (objectid, layer_id, geometry, attributes) VALUES
                (7003, 0, NULL, '{"name":"smallest","category":"ranking","state":"same","population":9,"rating":9.5,"timestamp":"2023-05-01T00:00:00Z","created_date":"2023-05-01"}'),
                (7002, 0, NULL, '{"name":"largest","category":"ranking","state":"same","population":1000000,"rating":10.5,"timestamp":1717200000000,"created_date":1717200000000}'),
                (7001, 0, NULL, '{"name":"oldest","category":"ranking","state":"same","population":250,"rating":1.5,"timestamp":"2022-01-01T00:00:00Z","created_date":"2022-01-01"}');
            """,
            App.CurrentSchema);
    }

    public Task DisposeAsync() => App.DisposeAsync();
}
