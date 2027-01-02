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
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.SpatialAnalytics;

public sealed partial class SpatialAnalyticsRestTests
{
    [IntegrationTest]
    [Operation(Operations.QueryDensity)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryDensity")]
    public async Task QueryDensity_DifferentlyCasedWeightField_SumsStoredValues()
    {
        await StartFixtureWithScoresAsync();

        var rows = await PostSeededAnalyticsAsync("queryDensity", new
        {
            mode = "hex",
            cellSize = 50000,
            weightField = "SCORE",
            f = "json"
        });

        rows.Sum(row => row.GetProperty("weight").GetDouble()).Should().Be(60);
    }

    [IntegrationTest]
    [Operation(Operations.QueryBufferAggregate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryBufferAggregate")]
    public async Task QueryBufferAggregate_DifferentlyCasedFields_GroupsAndSumsStoredValues()
    {
        await StartFixtureWithScoresAsync();

        var rows = await PostSeededAnalyticsAsync("queryBufferAggregate", new
        {
            distance = 10000,
            unit = "meters",
            dissolve = true,
            groupByFields = "CATEGORY,category",
            outStatistics = "[{\"statisticType\":\"sum\",\"onStatisticField\":\"SCORE\",\"outStatisticFieldName\":\"total_score\"}]",
            f = "json"
        });

        rows.ToDictionary(
                row => row.GetProperty("category").GetString()!,
                row => row.GetProperty("total_score").GetDecimal())
            .Should().BeEquivalentTo(new Dictionary<string, decimal> { ["test"] = 40m, ["sample"] = 20m });
    }

    [IntegrationTest]
    [Operation(Operations.QueryClusters)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryClusters")]
    public async Task QueryClusters_DifferentlyCasedStatisticField_SumsStoredValues()
    {
        await StartFixtureWithScoresAsync();

        var rows = await PostSeededAnalyticsAsync("queryClusters", new
        {
            algorithm = "kmeans",
            k = 2,
            returnHullPerCluster = true,
            outStatistics = "[{\"statisticType\":\"sum\",\"onStatisticField\":\"SCORE\",\"outStatisticFieldName\":\"total_score\"}]",
            f = "json"
        });

        rows.Sum(row => row.GetProperty("total_score").GetDecimal()).Should().Be(60m);
    }

    [IntegrationTest]
    [Operation(Operations.SpatialJoin)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    public async Task SpatialJoin_DifferentlyCasedFields_CarriesAndSumsStoredValues()
    {
        var fixture = await StartSeededFixtureAsync();
        await fixture.Postgres.ExecuteAsync(
            """
            INSERT INTO features (objectid, layer_id, geometry, attributes) VALUES
                (97001, 0, ST_SetSRID(ST_MakePoint(0, 0), 4326), jsonb_build_object('objectid', 97001, 'name', 'target')),
                (97101, 1, ST_SetSRID(ST_MakePoint(0, 0), 4326), jsonb_build_object('objectid', 97101, 'name', 'joined', 'weight', 100));
            """,
            fixture.CurrentSchema);
        DeclareIntegerField(fixture, layerId: 1, "weight");

        var rows = await PostSeededAnalyticsAsync("spatialJoin", new
        {
            joinLayerId = 1,
            predicate = "intersects",
            objectIds = "97001",
            carryFields = "NAME",
            outStatistics = "[{\"statisticType\":\"sum\",\"onStatisticField\":\"WEIGHT\",\"outStatisticFieldName\":\"total_weight\"}]",
            f = "json"
        });

        var row = rows.Should().ContainSingle().Subject;
        row.GetProperty("name").EnumerateArray().Select(name => name.GetString()).Should().Equal("joined");
        row.GetProperty("total_weight").GetDecimal().Should().Be(100m);
    }

    private async Task StartFixtureWithScoresAsync()
    {
        var fixture = await StartSeededFixtureAsync();
        await fixture.Postgres.ExecuteAsync(
            """
            UPDATE features
            SET attributes = attributes || jsonb_build_object(
                'score', CASE objectid WHEN 1 THEN 10 WHEN 5 THEN 30 WHEN 2 THEN 5 WHEN 4 THEN 15 END)
            WHERE layer_id = 0 AND objectid IN (1, 2, 4, 5);
            """,
            fixture.CurrentSchema);
        DeclareIntegerField(fixture, layerId: 0, "score");
    }

    private static void DeclareIntegerField(WebAppFixture fixture, int layerId, string fieldName)
        => fixture.UpdateV2ResourceSchemaField(layerId, new MetadataV2Field
        {
            Name = fieldName,
            Type = MetadataV2FieldType.Integer,
            Nullable = true,
        });

    private async Task<JsonElement[]> PostSeededAnalyticsAsync(string operation, object requestBody)
    {
        using var content = new StringContent(JsonSerializer.Serialize(requestBody), Encoding.UTF8, "application/json");
        using var response = await _seededFixture!.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/{operation}",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return [.. document.RootElement.GetProperty("features").EnumerateArray()
            .Select(feature => feature.GetProperty("properties").Clone())];
    }
}
